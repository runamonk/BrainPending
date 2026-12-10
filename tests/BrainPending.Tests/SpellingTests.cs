using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AvaloniaRichEditor.Controls;
using AvaloniaRichEditor.Documents;

namespace BrainPending.Tests;

public sealed class SpellingTests
{
    // Flags any word starting with "zz", so the tests don't depend on the machine's dictionary.
    // Like Windows, adding a word doesn't change what Check says straight away.
    private sealed class FakeSpelling : IRichEditorSpelling
    {
        public int Checks;
        public readonly List<string> Added = [];
        public readonly System.Collections.Concurrent.ConcurrentBag<int> CheckThreads = [];

        public IReadOnlyList<(int Start, int Length)> Check(string text)
        {
            Interlocked.Increment(ref Checks);
            CheckThreads.Add(Environment.CurrentManagedThreadId);
            return [.. Regex.Matches(text, @"\bzz\w*").Select(m => (m.Index, m.Length))];
        }

        public IReadOnlyList<string> Suggest(string word) => ["fixed"];
        public void Add(string word) => Added.Add(word);
        public void Ignore(string word) => Added.Add(word);
    }

    private static string Text(Paragraph p) => string.Concat(p.Inlines.OfType<Run>().Select(r => r.Text));

    private static (RichEditor editor, Window window, FakeSpelling spelling) Open(string html)
    {
        var spelling = new FakeSpelling();
        var editor = new RichEditor { Spelling = spelling };
        editor.LoadHtml(html);
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        editor.Focus();
        return (editor, window, spelling);
    }

    // Checks run in the background; wait for them to finish and land.
    private static void Settle(RichEditor editor)
    {
        var running = typeof(RichEditor).GetField("_spellRunning", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
            Dispatcher.UIThread.RunJobs();
        } while ((bool)running.GetValue(editor)! && DateTime.UtcNow < deadline);
    }

    private static IReadOnlyList<(int Start, int Length)> Errors(RichEditor editor, Paragraph p)
    {
        editor.SpellingErrors(p);
        Settle(editor);
        return editor.SpellingErrors(p);
    }

    // The editor builds its menu on each right-click and keeps the open one in a private field.
    private static ContextMenu RightClick(RichEditor editor, Window window, Point at)
    {
        window.MouseDown(at, MouseButton.Right);
        window.MouseUp(at, MouseButton.Right);
        var field = typeof(RichEditor).GetField("_openContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return Assert.IsType<ContextMenu>(field.GetValue(editor));
    }

    [AvaloniaFact]
    public void FlagsWordsButNotCodeOrLinks()
    {
        var (editor, window, _) = Open("<p>one zzap two</p><pre>zzcode</pre><p><a href='https://zzlink.example'>zzlink</a> zzend</p>");
        try
        {
            var paras = editor.Document!.Blocks.OfType<Paragraph>().ToArray();
            Assert.Equal([(4, 4)], Errors(editor, paras[0]));
            Assert.Empty(Errors(editor, Assert.Single(paras, p => p.IsCode)));
            Assert.Equal([(7, 5)], Errors(editor, paras[^1]));

            editor.Spelling = null;
            Assert.Empty(editor.SpellingErrors(paras[0]));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ChecksAgainOnlyWhenTheTextChanges()
    {
        var (editor, window, spelling) = Open("<p>one zzap</p>");
        try
        {
            var p = Assert.IsType<Paragraph>(editor.Document!.Blocks[0]);
            Errors(editor, p);
            int checks = spelling.Checks;
            Errors(editor, p);
            Assert.Equal(checks, spelling.Checks);

            window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
            window.KeyTextInput("zzx ");
            Assert.Equal([(0, 3), (8, 4)], Errors(editor, p));
            Assert.Equal(checks + 1, spelling.Checks);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void RightClickOffersSuggestionsAndFixesTheWord()
    {
        var (editor, window, spelling) = Open("<p>zzzzzzzzzzzzzzzzzzzz after</p>");
        try
        {
            Errors(editor, Assert.IsType<Paragraph>(editor.Document!.Blocks[0]));
            var menu = RightClick(editor, window, new Point(40, 12));
            var items = menu.ItemsSource!.OfType<MenuItem>().ToArray();
            Assert.Equal(["fixed", "Add to Dictionary", "Ignore"], items.Take(3).Select(i => i.Header));

            items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            var p = Assert.IsType<Paragraph>(editor.Document!.Blocks[0]);
            Assert.Equal("fixed after", Text(p));
            Assert.Empty(Errors(editor, p));
            Assert.True(editor.IsModified);

            editor.Undo();
            Assert.Equal("zzzzzzzzzzzzzzzzzzzz after", Text(Assert.IsType<Paragraph>(editor.Document!.Blocks[0])));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AddToDictionaryStopsFlaggingTheWord()
    {
        var (editor, window, spelling) = Open("<p>zzzzzzzzzzzzzzzzzzzz after</p>");
        try
        {
            var p = Assert.IsType<Paragraph>(editor.Document!.Blocks[0]);
            Assert.NotEmpty(Errors(editor, p));
            var menu = RightClick(editor, window, new Point(40, 12));
            menu.ItemsSource!.OfType<MenuItem>().Single(i => Equals(i.Header, "Add to Dictionary"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.Equal(["zzzzzzzzzzzzzzzzzzzz"], spelling.Added);
            // Gone at once, though the engine still flags it.
            Assert.Empty(editor.SpellingErrors(p));
            editor.ForgetSpelling();
            Assert.Empty(Errors(editor, p));
        }
        finally { window.Close(); }
    }

    // The Windows checker is COM and can pump messages; called while painting, it wedged the window.
    [AvaloniaFact]
    public void PaintingNeverCallsTheEngine()
    {
        var (editor, window, spelling) = Open("<p>one zzap</p><p>two zzop</p>");
        try
        {
            int ui = Environment.CurrentManagedThreadId;
            window.CaptureRenderedFrame();
            Settle(editor);
            window.KeyTextInput("zzy ");
            window.CaptureRenderedFrame();
            Settle(editor);
            Assert.True(spelling.Checks >= 3);
            Assert.DoesNotContain(ui, spelling.CheckThreads);
            Assert.Equal([(0, 3), (8, 4)], editor.SpellingErrors(Assert.IsType<Paragraph>(editor.Document!.Blocks[0])));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void WindowsCheckerFindsAndFixesAMisspelling()
    {
        var spelling = WindowsSpelling.Create();
        Assert.SkipWhen(spelling == null, "No Windows spell checker for this language.");
        Assert.Equal([(6, 3)], spelling!.Check("I saw teh dog"));
        Assert.Contains("the", spelling.Suggest("teh"));
        Assert.Empty(spelling.Check("I saw the dog"));
    }
}
