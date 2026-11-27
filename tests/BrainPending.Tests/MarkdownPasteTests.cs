using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Media;
using AvaloniaRichEditor.Controls;
using AvaloniaRichEditor.Documents;

namespace BrainPending.Tests;

public sealed class MarkdownPasteTests
{
    private const string Post = """
        I pulled the numbers. The main finding: **the guide is weak.**

        ## My level 22 build

        | Talent | Points | Why |
        |---|---|---|
        | **Improved Corruption** | 5/5 | Corruption becomes instant. |
        | Suppression | 5/5 | Fewer resisted Fears. |

        ## Next points
        - **23–25: Fel Concentration 3/3.** Keep healing.
        - **26–28: Pandemic 3/3.** Good damage.

        Source: the [Talent Calculator](https://www.wowhead.com/forever/talent-calc/warlock).
        """;

    [AvaloniaFact]
    public async Task MarkdownPastesAsFormatting()
    {
        var doc = await Paste(Post);
        var paragraphs = doc.Blocks.OfType<Paragraph>().ToArray();
        var heading = paragraphs.First(p => Text(p) == "My level 22 build");
        Assert.Equal(2, heading.HeadingLevel);
        Assert.True(heading.MarginTop > 0, "heading keeps its spacing");
        Assert.Contains(paragraphs[0].Inlines.OfType<Run>(), r => r.FontWeight == FontWeight.Bold && r.Text!.Contains("the guide is weak."));
        Assert.Equal(2, paragraphs.Count(p => p.ListType == ListKind.Bullet));
        Assert.Contains(paragraphs.SelectMany(p => p.Inlines.OfType<Run>()),
            r => r.Text == "Talent Calculator" && r.NavigateUri == "https://www.wowhead.com/forever/talent-calc/warlock");

        var table = doc.Blocks.OfType<TableBlock>().Single();
        Assert.Equal((3, 3), (table.Rows, table.Columns));
        Assert.All(table.Cells[0].SelectMany(c => c.Blocks.OfType<Paragraph>()).SelectMany(p => p.Inlines.OfType<Run>()),
            r => Assert.Equal(FontWeight.Bold, r.FontWeight)); // header row
        Assert.Equal("5/5", Text((Paragraph)table.Cells[1][1].Blocks[0]));
        Assert.True(table.ColumnWidths[2] > table.ColumnWidths[1], "columns sized to content");
        Assert.DoesNotContain("**", string.Concat(paragraphs.Select(Text)));
    }

    [AvaloniaFact]
    public async Task CodeFenceBecomesCodeBlock()
    {
        var doc = await Paste("Run this:\n\n```\ndotnet test\ndotnet build\n```\n");
        var code = doc.Blocks.OfType<Paragraph>().Single(p => p.IsCode);
        Assert.Equal("dotnet test\ndotnet build", Text(code));
    }

    [AvaloniaFact]
    public async Task SingleLineBreaksStay()
    {
        var doc = await Paste("# Shopping\nmilk\neggs\n\n- bread");
        Assert.Equal("milk\neggs", Text(doc.Blocks.OfType<Paragraph>().ToArray()[1]));
    }

    [AvaloniaTheory]
    [InlineData("Meeting notes #work #todo\nCall Sam about the budget")]
    [InlineData("- eggs\n- milk\n- bread")]
    [InlineData("2 * 3 = 6\nand 4 * 5 = 20")]
    [InlineData("**Just one bold line**")]
    [InlineData("Price: $5 | Qty: 2\nTotal: $10")]
    public async Task OrdinaryTextStaysPlain(string text)
    {
        var doc = await Paste(text);
        Assert.Equal(text.Replace("\r\n", "\n"), string.Join("\n", doc.Blocks.OfType<Paragraph>().Select(Text)).Trim('\n'));
        Assert.DoesNotContain(doc.Blocks.OfType<Paragraph>(), p => p.HeadingLevel > 0 || p.ListType != ListKind.None);
    }

    [AvaloniaFact]
    public async Task SettingOffPastesRawText()
    {
        var doc = await Paste(Post, editor => editor.AllowMarkdownPaste = false);
        Assert.Empty(doc.Blocks.OfType<TableBlock>());
        Assert.Contains("## My level 22 build", string.Join("\n", doc.Blocks.OfType<Paragraph>().Select(Text)));
    }

    [AvaloniaFact]
    public async Task PasteIntoCodeBlockStaysRaw()
    {
        var doc = await Paste(Post, editor => editor.LoadHtml("<pre>x</pre>"));
        Assert.Contains("| Talent | Points | Why |", Text(doc.Blocks.OfType<Paragraph>().Single(p => p.IsCode)));
    }

    private static async Task<FlowDocument> Paste(string text, Action<RichEditor>? setup = null)
    {
        var editor = new RichEditor();
        editor.LoadHtml("<p></p>");
        setup?.Invoke(editor);
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            await window.Clipboard!.SetTextAsync(text);
            await editor.PasteFromClipboardAsync();
            return editor.Document!;
        }
        finally { window.Close(); }
    }

    private static string Text(Paragraph p) => string.Concat(p.Inlines.OfType<Run>().Select(r => r.Text));
}
