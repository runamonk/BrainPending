using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using AvaloniaRichEditor.Controls;
using AvaloniaRichEditor.Documents;
using AvaloniaRichEditor.Formatters;

namespace BrainPending.Tests;

public sealed class EditorClipboardTests
{
    private static byte[]? _imageBytes;
    private static byte[] ImageBytes
    {
        get
        {
            if (_imageBytes != null) return _imageBytes;
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(8, 8));
            using var stream = new MemoryStream();
            bitmap.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            return _imageBytes = stream.ToArray();
        }
    }

    [AvaloniaFact]
    public async Task CopyToAnotherThoughtPreservesParagraphSpacing()
    {
        var editor = new RichEditor();
        editor.LoadHtml("<p>First line</p><p>Second line</p>");
        var paragraphs = editor.Document!.Blocks.OfType<Paragraph>().ToArray();
        paragraphs[0].MarginTop = 2;
        paragraphs[0].MarginBottom = 0;
        paragraphs[0].LineSpacing = 1.25;
        paragraphs[1].MarginTop = 0;
        paragraphs[1].MarginBottom = 3;
        paragraphs[1].LineSpacing = 1.5;
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            editor.Focus();
            window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
            var copied = await Copy(window);
            var clipboardDocument = RtfDocumentFormatter.Parse(copied.rtf);
            Assert.Equal(0, clipboardDocument.Blocks.OfType<Paragraph>().First().MarginBottom);
            editor.LoadHtml("<p></p>");
            await editor.PasteFromClipboardAsync();
            var pasted = editor.Document!.Blocks.OfType<Paragraph>().ToArray();
            Assert.Equal(2, pasted.Length);
            Assert.Equal(2, pasted[0].MarginTop);
            Assert.Equal(0, pasted[0].MarginBottom);
            Assert.Equal(1.25, pasted[0].LineSpacing);
            Assert.Equal(0, pasted[1].MarginTop);
            Assert.Equal(3, pasted[1].MarginBottom);
            Assert.Equal(1.5, pasted[1].LineSpacing);
            Assert.Equal("First line\nSecond line", editor.GetPlainText().TrimEnd().ReplaceLineEndings("\n"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PastingOneRichParagraphInTextDoesNotInsertAnotherLine()
    {
        var editor = new RichEditor();
        editor.LoadHtml("<p>BeforeAfter</p>");
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            editor.RestoreTextPosition(new(0, 6, 0, 6, 0, 6));
            var item = new DataTransferItem();
            item.Set(DataFormat.CreateBytesPlatformFormat("Rich Text Format"), Encoding.ASCII.GetBytes(@"{\rtf1\ansi\b Pasted}"));
            var data = new DataTransfer();
            data.Add(item);
            await window.Clipboard!.SetDataAsync(data);
            await editor.PasteFromClipboardAsync();
            Assert.Single(editor.Document!.Blocks);
            Assert.Equal("BeforePastedAfter", editor.GetPlainText().TrimEnd());
            Assert.Equal(12, editor.CaptureTextPosition().CaretOffset);
        }
        finally { window.Close(); }
    }

    // Trimmed from a real Chrome copy of markdowntorichtext.com: every top-level block carries the
    // page's computed colors, the heading size is in em, and the header cell has a grey tint.
    [AvaloniaFact]
    public async Task BrowserPasteDropsPageColorsAndKeepsHeadingSize()
    {
        const string page = "color: rgb(10, 10, 10); font-size: medium; background-color: rgb(255, 255, 255);";
        string fragment =
            $"<p style=\"border: 0px solid rgb(229, 229, 229); {page}\">Intro <span style=\"background-color: rgb(255, 255, 0)\">marked</span></p>" +
            $"<h2 style=\"font-size: 1.5em; font-weight: bold; {page}\">Heading</h2>" +
            $"<table style=\"border-collapse: collapse; {page}\"><tr><th style=\"background-color: rgb(249, 249, 249)\">Talent</th>" +
            "<th style=\"background-color: rgb(255, 200, 0)\">Points</th></tr><tr><td>A</td><td>5/5</td></tr></table>";
        var editor = new RichEditor();
        editor.LoadHtml("<p></p>");
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            var item = new DataTransferItem();
            item.Set(DataFormat.CreateBytesPlatformFormat("HTML Format"),
                Encoding.UTF8.GetBytes("Version:0.9\r\n<html><body><!--StartFragment-->" + fragment + "<!--EndFragment--></body></html>"));
            var data = new DataTransfer();
            data.Add(item);
            await window.Clipboard!.SetDataAsync(data);
            await editor.PasteFromClipboardAsync();

            var paragraphs = editor.Document!.Blocks.OfType<Paragraph>().ToArray();
            var intro = paragraphs.First(p => p.Inlines.OfType<Run>().Any(r => r.Text?.Contains("Intro") == true));
            Assert.Null(intro.Background);
            Assert.All(intro.Inlines.OfType<Run>().Where(r => r.Text?.Contains("Intro") == true), r =>
            {
                Assert.Null(r.Foreground);
                Assert.Null(r.Background);
            });
            Assert.NotNull(intro.Inlines.OfType<Run>().Single(r => r.Text == "marked").Background); // real highlight stays
            var heading = paragraphs.First(p => p.HeadingLevel == 2);
            Assert.Null(heading.Background);
            Assert.All(heading.Inlines.OfType<Run>(), r => Assert.True(r.FontSize >= 12, $"heading size {r.FontSize}"));
            var table = editor.Document.Blocks.OfType<TableBlock>().Single();
            Assert.Null(table.Cells[0][0].Background);    // grey tint dropped
            Assert.NotNull(table.Cells[0][1].Background); // real color kept
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task BrowserPasteKeepsBlockSpacing()
    {
        // The site's own styles: h2 0.83em at 1.5em size, list 1em, items 0.5em, paragraphs 0.
        string fragment =
            "<p style=\"margin: 0px\">Intro</p>" +
            "<h2 style=\"font-size: 1.5em; margin: 0.83em 0px\">Heading</h2>" +
            "<ul style=\"margin: 1em 0px\"><li style=\"margin: 0.5em 0px\">One</li><li style=\"margin: 0.5em 0px\">Two</li></ul>" +
            "<p style=\"margin: 0px\">After</p>";
        var editor = new RichEditor();
        editor.LoadHtml("<p></p>");
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            var item = new DataTransferItem();
            item.Set(DataFormat.CreateBytesPlatformFormat("HTML Format"),
                Encoding.UTF8.GetBytes("Version:0.9\r\n<html><body><!--StartFragment-->" + fragment + "<!--EndFragment--></body></html>"));
            var data = new DataTransfer();
            data.Add(item);
            await window.Clipboard!.SetDataAsync(data);
            await editor.PasteFromClipboardAsync();

            var p = editor.Document!.Blocks.OfType<Paragraph>()
                .Where(b => b.Inlines.OfType<Run>().Any(r => !string.IsNullOrWhiteSpace(r.Text)))
                .ToDictionary(b => string.Concat(b.Inlines.OfType<Run>().Select(r => r.Text)).Trim());
            Assert.InRange(p["Heading"].MarginTop, 16, 17.5); // 0.83 × 24px, scaled to a 10pt body
            Assert.InRange(p["One"].MarginTop, 16, 17.5);     // heading's bottom wins over the list's 1em
            Assert.InRange(p["Two"].MarginTop, 6, 7.5);       // 0.5em between items, collapsed
            Assert.InRange(p["After"].MarginTop, 13, 14);     // list's 1em bottom
            Assert.All(p.Values, b => Assert.Equal(0, b.MarginBottom));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PastedTableWithoutWidthsSizesColumnsToContent()
    {
        string why = string.Join(" ", Enumerable.Repeat("Drain Life drains and heals more.", 12));
        string fragment = $"<table><tr><th>Points</th><th>Why</th></tr><tr><td>5/5</td><td>{why}</td></tr></table>";
        var editor = new RichEditor();
        editor.LoadHtml("<p></p>");
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            var item = new DataTransferItem();
            item.Set(DataFormat.CreateBytesPlatformFormat("HTML Format"),
                Encoding.UTF8.GetBytes("Version:0.9\r\n<html><body><!--StartFragment-->" + fragment + "<!--EndFragment--></body></html>"));
            var data = new DataTransfer();
            data.Add(item);
            await window.Clipboard!.SetDataAsync(data);
            await editor.PasteFromClipboardAsync();

            var widths = editor.Document!.Blocks.OfType<TableBlock>().Single().ColumnWidths;
            Assert.True(widths[1] > widths[0] * 3, $"widths {widths[0]}, {widths[1]}");
            Assert.True(widths[0] >= 40);
            Assert.InRange(widths.Sum(), 560, 581); // fills the 600px editor, minus the 20px margin
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectAllHighlightsAndCopiesImages(bool blockImage)
    {
        var editor = CreateEditor(blockImage);
        editor.SelectionBrush = Brushes.Magenta;
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            editor.Focus();
            window.UpdateLayout();
            using var before = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(600, 400));
            before.Render(window);
            Point point = blockImage ? new Point(35, 60) : InlineImageRect(editor).Center;
            window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
            using var after = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(600, 400));
            after.Render(window);
            Assert.False(ReadPixel(before, point).SequenceEqual(ReadPixel(after, point)), "Selected image must have a visible overlay.");
            AssertImage(RtfDocumentFormatter.Parse((await Copy(window)).rtf));
        }
        finally { window.Close(); }
    }

    private static Rect InlineImageRect(RichEditor editor)
    {
        var rects = (List<(Rect rect, Paragraph p, InlineImage img)>)typeof(RichEditor)
            .GetField("_inlineImageRects", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
        return Assert.Single(rects).rect;
    }

    private static byte[] ReadPixel(Avalonia.Media.Imaging.Bitmap bitmap, Point point)
    {
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
        try
        {
            bitmap.CopyPixels(new PixelRect((int)point.X, (int)point.Y, 1, 1), buffer, 4, 4);
            var bytes = new byte[4];
            System.Runtime.InteropServices.Marshal.Copy(buffer, bytes, 0, 4);
            return bytes;
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PartialTextAndImageSelectionCopiesRichFormats(bool blockImage, bool reversed)
    {
        var editor = CreateEditor(blockImage);
        var window = new Window { Content = editor, Width = 600, Height = 400 };
        window.Show();
        try
        {
            editor.Focus();
            int endParagraph = blockImage ? 1 : 0;
            int endOffset = blockImage ? 5 : 12;
            editor.RestoreTextPosition(reversed
                ? new(0, 2, endParagraph, endOffset, 0, 2)
                : new(endParagraph, endOffset, 0, 2, endParagraph, endOffset));
            var formats = await Copy(window);
            Assert.Contains("<img", formats.html);
            Assert.Contains("data:image/png;base64,", formats.html);
            Assert.Contains(@"\pict", formats.rtf);
            Assert.DoesNotContain("Before", formats.text);
            Assert.DoesNotContain("After!", formats.text);
            var restored = RtfDocumentFormatter.Parse(formats.rtf);
            AssertImage(restored);
            Assert.Contains("fore", formats.text);
            Assert.Contains("After", formats.text);
        }
        finally { window.Close(); }
    }

    private static RichEditor CreateEditor(bool blockImage)
    {
        var editor = new RichEditor();
        var doc = new FlowDocument();
        var first = new Paragraph();
        first.Inlines.Add(new Run { Text = "Before" });
        doc.Blocks.Add(first);
        if (blockImage)
        {
            var image = new ImageBlock { Width = 80, Height = 80 };
            image.SetImageData(ImageBytes, "image/png");
            doc.Blocks.Add(image);
            var last = new Paragraph();
            last.Inlines.Add(new Run { Text = "After!" });
            doc.Blocks.Add(last);
        }
        else
        {
            var image = new InlineImage { Width = 80, Height = 80 };
            image.SetImageData(ImageBytes, "image/png");
            first.Inlines.Add(image);
            first.Inlines.Add(new Run { Text = "After!" });
        }
        editor.Document = doc;
        return editor;
    }

    private static void AssertImage(FlowDocument doc)
    {
        var images = doc.Blocks.OfType<ImageBlock>().Select(i => i.RawBytes)
            .Concat(doc.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<InlineImage>()).Select(i => i.RawBytes));
        Assert.Equal(ImageBytes, Assert.Single(images));
    }

    private static async Task<(string text, string html, string rtf)> Copy(Window window)
    {
        var clipboard = window.Clipboard!;
        await clipboard.SetTextAsync("stale clipboard");
        window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
        // Copy is async void; allow the clipboard write to finish before inspecting formats.
        for (int i = 0; i < 30 && await clipboard.TryGetTextAsync() == "stale clipboard"; i++)
            await Task.Delay(10);
        var text = await clipboard.TryGetTextAsync() ?? "";
        var data = await clipboard.TryGetDataAsync();
        Assert.NotNull(data);
        string html = "", rtf = "";
        try
        {
            foreach (var item in data.Items)
                foreach (var format in item.Formats)
                {
                    if (await item.TryGetRawAsync(format) is not byte[] bytes) continue;
                    if (format.Identifier == "HTML Format") html = Encoding.UTF8.GetString(bytes);
                    if (format.Identifier == "Rich Text Format") rtf = Encoding.ASCII.GetString(bytes);
                }
        }
        finally { (data as IDisposable)?.Dispose(); }
        Assert.NotEmpty(html);
        Assert.NotEmpty(rtf);
        return (text, html, rtf);
    }
}
