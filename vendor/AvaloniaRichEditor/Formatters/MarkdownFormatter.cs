using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Markdig;

namespace AvaloniaRichEditor.Formatters;

// Plain text that is clearly Markdown (copied from a code editor or a chat window) is pasted as
// formatting. Detection is strict so ordinary text with a #hashtag, a dash list or a stray
// asterisk stays plain; Ctrl+Shift+V always pastes the raw text.
internal static class MarkdownFormatter
{
    private static readonly Regex Fence = new(@"^\s{0,3}(```|~~~)", RegexOptions.Multiline);
    private static readonly Regex TableRule = new(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$");
    private static readonly Regex[] Signals =
    {
        new(@"^#{1,6}\s+\S", RegexOptions.Multiline),                  // heading
        new(@"^\s*([-*+]|\d+[.)])\s+\S", RegexOptions.Multiline),      // list item
        new(@"\*\*[^*\s][^*\n]*\*\*|__[^_\s][^_\n]*__"),               // bold
        new(@"\[[^\]\n]+\]\((https?://|mailto:|/|#)[^)\s]*\)"),        // link
        new(@"`[^`\n]+`"),                                             // inline code
        new(@"^\s{0,3}>\s?\S", RegexOptions.Multiline),                // quote
    };

    // Raw HTML is disabled, so pasted text can't carry markup of its own. Single newlines stay line
    // breaks, as they were in the text.
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras()
        .UseAutoLinks()
        .UseSoftlineBreakAsHardlineBreak()
        .DisableHtml()
        .Build();

    // A browser's default block margins, so the paste gets the spacing a rendered page would have
    // (see HtmlDocumentFormatter.ApplyCopiedMargins). Markdig writes these tags without attributes.
    private static readonly (string tag, string style)[] DefaultMargins =
    {
        ("<p>", "margin: 1em 0"),
        ("<h1>", "font-size: 2em; margin: 0.67em 0"),
        ("<h2>", "font-size: 1.5em; margin: 0.83em 0"),
        ("<h3>", "font-size: 1.17em; margin: 1em 0"),
        ("<h4>", "margin: 1.33em 0"),
        ("<ul>", "margin: 1em 0"),
        ("<ol>", "margin: 1em 0"),
        ("<blockquote>", "margin: 1em 0"),
        ("<pre>", "margin: 1em 0"),
        ("<table>", "margin: 1em 0"),
    };

    internal static bool LooksLikeMarkdown(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Count(l => !string.IsNullOrWhiteSpace(l)) < 2) return false;
        if (Fence.Matches(text).Count >= 2) return true;
        for (int i = 1; i < lines.Length; i++)
            if (lines[i - 1].Contains('|') && TableRule.IsMatch(lines[i])) return true;
        return Signals.Count(s => s.IsMatch(text)) >= 2;
    }

    internal static string ToHtml(string markdown)
    {
        // Markdig puts a newline after each <br />; dropped so the next line doesn't start with a space.
        string html = Markdown.ToHtml(markdown.Replace("\r\n", "\n"), Pipeline).Replace("<br />\n", "<br />", StringComparison.Ordinal);
        foreach (var (tag, style) in DefaultMargins)
            html = html.Replace(tag, tag.Insert(tag.Length - 1, $" style=\"{style}\""), StringComparison.Ordinal);
        return html;
    }
}
