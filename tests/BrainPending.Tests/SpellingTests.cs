using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaRichEditor.Controls;
using AvaloniaRichEditor.Documents;

namespace BrainPending.Tests;

public sealed class SpellingTests
{
    // Flags any word starting with "zz", so the tests don't depend on the machine's dictionary.
    private sealed class FakeSpelling : IRichEditorSpelling
    {
        public int Checks;
        public readonly List<string> Added = [];

        public IReadOnlyList<(int Start, int Length)> Check(string text)
        {
            Checks++;
            return [.. Regex.Matches(text, @"\bzz\w*").Where(m => !Added.Contains(m.Value)).Select(m => (m.Index, m.Length))];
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
            Assert.Equal([(4, 4)], editor.SpellingErrors(paras[0]));
            Assert.Empty(editor.SpellingErrors(Assert.Single(paras, p => p.IsCode)));
            Assert.Equal([(7, 5)], editor.SpellingErrors(paras[^1]));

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
            editor.SpellingErrors(p);
            int checks = spelling.Checks;
            editor.SpellingErrors(p);
            Assert.Equal(checks, spelling.Checks);

            window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
            window.KeyTextInput("zzx ");
            Assert.Equal([(0, 3), (8, 4)], editor.SpellingErrors(p));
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
            var menu = RightClick(editor, window, new Point(40, 12));
            var items = menu.ItemsSource!.OfType<MenuItem>().ToArray();
            Assert.Equal(["fixed", "Add to Dictionary", "Ignore"], items.Take(3).Select(i => i.Header));

            items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            var p = Assert.IsType<Paragraph>(editor.Document!.Blocks[0]);
            Assert.Equal("fixed after", Text(p));
            Assert.Empty(editor.SpellingErrors(p));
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
            var menu = RightClick(editor, window, new Point(40, 12));
            menu.ItemsSource!.OfType<MenuItem>().Single(i => Equals(i.Header, "Add to Dictionary"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Assert.Equal(["zzzzzzzzzzzzzzzzzzzz"], spelling.Added);
            Assert.Empty(editor.SpellingErrors(Assert.IsType<Paragraph>(editor.Document!.Blocks[0])));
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
