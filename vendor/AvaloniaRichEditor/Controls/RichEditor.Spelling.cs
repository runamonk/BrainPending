using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaRichEditor.Documents;

namespace AvaloniaRichEditor.Controls;

/// <summary>A spelling engine supplied by the host. The editor only asks it questions.</summary>
public interface IRichEditorSpelling
{
    /// <summary>Misspelled ranges in <paramref name="text"/>, as start offset and length.</summary>
    IReadOnlyList<(int Start, int Length)> Check(string text);
    IReadOnlyList<string> Suggest(string word);
    /// <summary>Adds the word to the user's dictionary for good.</summary>
    void Add(string word);
    /// <summary>Stops flagging the word for the rest of the session.</summary>
    void Ignore(string word);
}

public partial class RichEditor
{
    private sealed record SpellResult(string Text, IReadOnlyList<(int Start, int Length)> Errors);

    private IRichEditorSpelling? _spelling;
    // Last result per paragraph, kept while its text is unchanged. Only painted paragraphs are checked.
    private ConditionalWeakTable<Paragraph, SpellResult> _spellResults = new();
    // Paragraphs waiting for a check. Checks run off the UI thread and never while painting:
    // the Windows checker is a COM object that can pump messages, which wedges a frame in progress.
    private readonly HashSet<Paragraph> _spellQueue = new();
    private bool _spellRunning;
    // Added or ignored this session; the engine can take a moment to stop flagging them.
    private readonly HashSet<string> _spellAccepted = new(StringComparer.Ordinal);

    private static readonly IPen SpellingPen =
        new Avalonia.Media.Immutable.ImmutablePen(new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(229, 57, 53)), 1);

    /// <summary>The spelling engine, or <see langword="null"/> for no spell checking. It is called from
    /// a background thread for checks, and from the UI thread for suggestions and dictionary changes.</summary>
    public IRichEditorSpelling? Spelling
    {
        get => _spelling;
        set
        {
            _spelling = value;
            _spellAccepted.Clear();
            ForgetSpelling();
        }
    }

    /// <summary>Re-checks everything, e.g. after the dictionary changed outside the editor.</summary>
    public void ForgetSpelling()
    {
        _spellResults = new();
        _spellQueue.Clear();
        InvalidateVisual();
    }

    /// <summary>The paragraph's known misspelled ranges. A new or edited paragraph is checked in the
    /// background and has none until then. Code blocks and link text are never flagged.</summary>
    public IReadOnlyList<(int Start, int Length)> SpellingErrors(Paragraph p)
    {
        if (_spelling == null || p.IsCode) return [];
        string text = BuildPlain(p);
        if (!_spellResults.TryGetValue(p, out var result) || result.Text != text)
        {
            QueueSpellCheck(p);
            return [];
        }
        if (result.Errors.Count == 0) return result.Errors;

        // Links can change without the text changing, so they are skipped here, not cached.
        var links = new List<(int Start, int End)>();
        int at = 0;
        foreach (var inline in p.Inlines)
        {
            int len = InlineLen(inline);
            if (inline is Run { NavigateUri.Length: > 0 }) links.Add((at, at + len));
            at += len;
        }
        var kept = new List<(int Start, int Length)>();
        foreach (var e in result.Errors)
            if (!links.Exists(l => e.Start < l.End && l.Start < e.Start + e.Length)
                && !_spellAccepted.Contains(text.Substring(e.Start, e.Length)))
                kept.Add(e);
        return kept;
    }

    private void QueueSpellCheck(Paragraph p)
    {
        _spellQueue.Add(p);
        if (_spellRunning) return;
        _spellRunning = true;
        // Posted, so a check requested while painting starts after the frame.
        Avalonia.Threading.Dispatcher.UIThread.Post(RunSpellChecks, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void RunSpellChecks()
    {
        var engine = _spelling;
        var results = _spellResults;
        var work = new List<(Paragraph Paragraph, string Text)>();
        foreach (var p in _spellQueue) work.Add((p, BuildPlain(p)));
        _spellQueue.Clear();
        if (engine == null || work.Count == 0) { _spellRunning = false; return; }

        System.Threading.Tasks.Task.Run(() =>
        {
            var found = new List<(Paragraph, SpellResult)>();
            foreach (var (p, text) in work)
            {
                IReadOnlyList<(int, int)> errors = [];
                try { if (text.Length > 0) errors = engine.Check(text); } catch { }
                found.Add((p, new SpellResult(text, errors)));
            }
            return found;
        }).ContinueWith(t => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _spellRunning = false;
            // Dropped if the engine was swapped or everything was forgotten meanwhile.
            if (ReferenceEquals(engine, _spelling) && ReferenceEquals(results, _spellResults) && t.IsCompletedSuccessfully)
                foreach (var (p, r) in t.Result) _spellResults.AddOrUpdate(p, r);
            InvalidateVisual();
            if (_spellQueue.Count > 0)
            {
                _spellRunning = true;
                RunSpellChecks();
            }
        }));
    }

    private (int Start, int Length)? MisspellingAt(Paragraph p, int offset)
    {
        foreach (var e in SpellingErrors(p))
            if (offset >= e.Start && offset <= e.Start + e.Length) return e;
        return null;
    }

    // Wavy red line under each misspelling. Screen only, never printed.
    private void DrawSpellingErrors(DrawingContext context, Paragraph p, Avalonia.Media.TextFormatting.TextLayout layout,
        double originX, double originY)
    {
        if (_spelling == null) return;
        bool caretHere = ReferenceEquals(_caretPosition?.Paragraph, p);
        // Composition text shifts the offsets until it is committed.
        if (caretHere && !string.IsNullOrEmpty(_preeditText)) return;
        foreach (var (start, length) in SpellingErrors(p))
        {
            // The word being typed isn't flagged until the caret leaves it.
            if (caretHere && _caretPosition!.Offset > start && _caretPosition.Offset <= start + length) continue;
            foreach (var rect in layout.HitTestTextRange(start, length))
                DrawWave(context, originX + rect.X, originX + rect.Right, originY + BaselineAt(layout, rect.Y) + 2.5);
        }
    }

    // The baseline of the layout line that starts at or contains y.
    private static double BaselineAt(Avalonia.Media.TextFormatting.TextLayout layout, double y)
    {
        double top = 0;
        foreach (var line in layout.TextLines)
        {
            if (y < top + line.Height - 0.5) return top + line.Baseline;
            top += line.Height;
        }
        return top;
    }

    private static void DrawWave(DrawingContext context, double x0, double x1, double y)
    {
        if (x1 - x0 < 2) return;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(x0, y), false);
            bool up = true;
            for (double x = x0 + 2; x <= x1; x += 2, up = !up)
                g.LineTo(new Point(x, up ? y - 1.5 : y));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, SpellingPen, geometry);
    }

    // Suggestions, Add to Dictionary and Ignore, for a right-click on a misspelled word.
    private void AddSpellingItems(List<Control> items, Paragraph p, int offset)
    {
        if (_spelling is not { } spelling || MisspellingAt(p, offset) is not { } error) return;
        string word = BuildPlain(p).Substring(error.Start, error.Length);
        var suggestions = spelling.Suggest(word);
        if (suggestions.Count == 0)
            items.Add(Mi(Loc("NoSuggestions"), () => { }, enabled: false));
        foreach (var s in System.Linq.Enumerable.Take(suggestions, 5))
        {
            var mi = Mi(s, () => ReplaceMisspelling(p, error.Start, error.Length, s));
            mi.FontWeight = FontWeight.SemiBold;
            items.Add(mi);
        }
        items.Add(Mi(Loc("AddToDictionary"), () => AcceptSpelling(word, spelling.Add)));
        items.Add(Mi(Loc("IgnoreSpelling"), () => AcceptSpelling(word, spelling.Ignore)));
        items.Add(new Separator());
    }

    private void AcceptSpelling(string word, Action<string> tellEngine)
    {
        tellEngine(word);
        _spellAccepted.Add(word);
        InvalidateVisual();
    }

    private void ReplaceMisspelling(Paragraph p, int start, int length, string replacement)
    {
        // The text may have changed while the menu was open.
        if (start + length > GetParagraphLength(p)) return;
        PushUndo();
        SelectMatch(p, start, length);
        ReplaceSelectionText(replacement);
        NotifyStatus();
        InvalidateVisual();
    }
}
