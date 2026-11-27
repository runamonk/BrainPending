using HtmlAgilityPack;
using System.Collections.Generic;
using System.Linq;
using AvaloniaRichEditor.Documents;
using Avalonia.Media;
using System;
using System.Text;

namespace AvaloniaRichEditor.Formatters
{
    /// <summary>Converts between <see cref="FlowDocument"/> and HTML.
    /// Supports full round-trip for bold/italic/underline/strikethrough, colors, sizes, alignment,
    /// headings, lists, tables (with cell merge, per-cell background, nested tables), images,
    /// hyperlinks, and horizontal rules.
    /// <para>HTML has no inline table, so an <see cref="InlineTable"/> is emitted as a
    /// <c>&lt;table&gt;</c> carrying a <c>data-are-inline</c> marker; this parser reads that back onto the
    /// text line, while HTML from other applications keeps producing a block-level
    /// <see cref="TableBlock"/>.</para></summary>
    public static class HtmlDocumentFormatter
    {
        // Tags that introduce/contain block-level structure. Their presence means we must
        // recurse rather than flatten a container's whole subtree into one paragraph.
        private static readonly HashSet<string> BlockOrMedia = new(StringComparer.OrdinalIgnoreCase)
        {
            "div","p","table","ul","ol","li","img","h1","h2","h3","h4","h5","h6",
            "section","article","figure","figcaption","header","footer","main","aside","tr","blockquote","hr","pre"
        };

        // Block-level leaf tags that map to their own Paragraph when they have no nested blocks.
        private static readonly HashSet<string> BlockLeaf = new(StringComparer.OrdinalIgnoreCase)
        {
            "p","h1","h2","h3","h4","h5","h6","li","blockquote","div","section","article",
            "figure","figcaption","header","footer","main","aside","pre","caption"
        };

        // Shared across all parses: a new HttpClient per <img> leaks sockets.
        private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
        private static readonly TimeSpan RemoteImageBudget = TimeSpan.FromSeconds(5);
        // Per-parse flags (set from the parameters below); LoadImage is deeply nested, so these ride
        // on the thread instead of being threaded through every walker.
        [ThreadStatic] private static bool _blockLocalFileImages;
        // When set, remote (http) <img> sources are skipped entirely (no fetch) — the privacy opt-out
        // pasting HTML otherwise issues HTTP requests, e.g. to tracking pixels.
        [ThreadStatic] private static bool _blockRemoteImages;
        // When set (by ParseHtmlAsync), remote <img> bytes have already been fetched off the UI
        // thread; LoadImage reads them from here instead of blocking on a synchronous download.
        [ThreadStatic] private static System.Collections.Generic.Dictionary<string, byte[]?>? _prefetchedRemoteImages;

        /// <summary>Parses an HTML string into a <see cref="FlowDocument"/>.
        /// When <paramref name="allowLocalFileImages"/> is false, <c>file://</c> image sources are
        /// skipped instead of read from disk (see <see cref="Controls.RichEditor.AllowLocalFileImages"/>).
        /// Remote (<c>http</c>) images are <b>not</b> loaded: this overload never performs network I/O,
        /// so it cannot stall the calling thread. Use <see cref="ParseHtmlAsync"/> to fetch them.</summary>
        public static FlowDocument ParseHtml(string html, bool allowLocalFileImages = true, bool allowRemoteImages = true)
        {
            _blockLocalFileImages = !allowLocalFileImages;
            _blockRemoteImages = !allowRemoteImages;
            _prefetchedRemoteImages = null; // no prefetch => remote images are skipped, never fetched here
            var doc = LoadHtmlDoc(ref html);
            return BuildDocument(doc, html);
        }

        /// <summary>Same as <see cref="ParseHtml"/> but downloads remote (<c>http</c>) images
        /// concurrently off the UI thread first, so a slow network can't freeze the UI while pasting
        /// web content. The document model is still built on the calling thread (Avalonia model
        /// objects are thread-affine), so await this from the UI thread.</summary>
        public static async System.Threading.Tasks.Task<FlowDocument> ParseHtmlAsync(string html, bool allowLocalFileImages = true, bool allowRemoteImages = true)
        {
            var doc = LoadHtmlDoc(ref html);
            // Off-thread: network only — no model objects created here. Skip the network entirely when
            // remote images are opted out (privacy).
            var prefetched = allowRemoteImages
                ? await PrefetchRemoteImagesAsync(doc).ConfigureAwait(true)
                : new System.Collections.Generic.Dictionary<string, byte[]?>();
            // Back on the calling (UI) thread: build the model, reading the prefetched image bytes.
            _blockLocalFileImages = !allowLocalFileImages;
            _blockRemoteImages = !allowRemoteImages;
            _prefetchedRemoteImages = prefetched;
            try { return BuildDocument(doc, html); }
            finally { _prefetchedRemoteImages = null; }
        }

        // Excel's CF_HTML fragment markers can sit *inside* the <table>, so the extracted fragment
        // has orphan <tr>/<td> with no wrapping <table>. Wrap it so it's recognized.
        private static HtmlDocument LoadHtmlDoc(ref string html)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(html, "<tr[\\s>]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                && !System.Text.RegularExpressions.Regex.IsMatch(html, "<table", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                html = "<table>" + html + "</table>";
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            return doc;
        }

        private static FlowDocument BuildDocument(HtmlDocument doc, string html)
        {
            var flowDoc = new FlowDocument();
            var root = doc.DocumentNode.Descendants("body").FirstOrDefault() ?? doc.DocumentNode;
            WalkBlocks(root, flowDoc);

            if (flowDoc.Blocks.Count == 0)
            {
                // Plain text may fall back to its original input; empty markup must stay empty rather than appear as literal tags.
                bool wasMarkup = root.Descendants().Any(n => n.NodeType == HtmlNodeType.Element);
                var p = new Paragraph();
                if (!wasMarkup) p.Inlines.Add(new Run { Text = HtmlEntity.DeEntitize(html) });
                flowDoc.Blocks.Add(p);
            }
            // Coalesce source-node fragments so repeated HTML round trips retain the same run structure.
            TextRange.CoalesceAll(flowDoc);
            return flowDoc;
        }

        // Downloads every distinct remote <img src="http…"> concurrently, sharing one 5 s budget for
        // the whole batch. Failures/timeouts map to null (the image is skipped, the rest is kept).
        private static async System.Threading.Tasks.Task<System.Collections.Generic.Dictionary<string, byte[]?>> PrefetchRemoteImagesAsync(HtmlDocument doc)
        {
            var result = new System.Collections.Generic.Dictionary<string, byte[]?>();
            var urls = doc.DocumentNode.Descendants("img")
                .Select(n => n.GetAttributeValue("src", ""))
                .Where(s => s.StartsWith("http"))
                .Distinct()
                .ToList();
            if (urls.Count == 0) return result;

            using var cts = new System.Threading.CancellationTokenSource(RemoteImageBudget);
            async System.Threading.Tasks.Task<(string, byte[]?)> Fetch(string url)
            {
                try { return (url, await Http.GetByteArrayAsync(url, cts.Token).ConfigureAwait(false)); }
                catch (Exception ex) { RichEditorDiagnostics.Report(ex); return (url, null); }
            }
            foreach (var (url, bytes) in await System.Threading.Tasks.Task.WhenAll(urls.Select(Fetch)).ConfigureAwait(false))
                result[url] = bytes;
            return result;
        }

        // Recursively walks the DOM, emitting Paragraph/TableBlock/ImageBlock as it goes.
        // Consecutive inline siblings are accumulated into a single paragraph and flushed
        // whenever a block-level element is encountered.
        private static void WalkBlocks(HtmlNode node, FlowDocument flow, string? linkUri = null)
        {
            Paragraph? current = null;

            // Defer whitespace between inline nodes until content follows: it separates words, but trailing whitespace is padding.
            bool pendingSpace = false;
            void Flush()
            {
                if (current != null && current.Inlines.Count > 0) flow.Blocks.Add(current);
                current = null;
                pendingSpace = false; // never carries across a block boundary
            }

            void TakeSpace()
            {
                if (!pendingSpace) return;
                pendingSpace = false;
                if (current is { } p && p.Inlines.Count > 0 && p.Inlines[^1] is Run prev
                    && !string.IsNullOrEmpty(prev.Text)
                    && !prev.Text.EndsWith(" ", StringComparison.Ordinal)
                    && !prev.Text.EndsWith("\n", StringComparison.Ordinal))
                    p.Inlines.Add(new Run { Text = " " });
            }

            foreach (var child in node.ChildNodes)
            {
                string name = child.Name.ToLowerInvariant();

                // Propagate hyperlink context: an <a href> may wrap block-level content
                // (cards, headings, images). Children rendered as their own paragraphs must
                // still carry the link so the whole card is clickable.
                string? childLink = linkUri;
                if (name == "a")
                {
                    var href = child.GetAttributeValue("href", "");
                    if (!string.IsNullOrEmpty(href)) childLink = href;
                }
                bool hasLink = !string.IsNullOrEmpty(childLink);

                if (name == "table")
                {
                    var tbl = ParseTable(child);
                    // Our own export marks a table that was inline (see EmitTable): put it back on the text
                    // line instead of flushing the paragraph, following the same ladder as the small-icon
                    // <img> case — the pending paragraph, else the preceding one, else a new one.
                    if (tbl != null && child.GetAttributeValue("data-are-inline", "") == "1")
                    {
                        var it = new InlineTable { Table = tbl };
                        // `data-are-opens` says the table was the FIRST thing in its paragraph. There is
                        // then no earlier paragraph of its own to rejoin, and taking the preceding one
                        // merges two paragraphs and swallows it — and "a paragraph holding nothing but
                        // the table" is the ordinary shape of an inline table, so this is the common case.
                        bool opensParagraph = child.GetAttributeValue("data-are-opens", "") == "1";
                        if (current == null && !opensParagraph
                            && flow.Blocks.Count > 0 && flow.Blocks[flow.Blocks.Count - 1] is Paragraph lastPara)
                        {
                            // Reopen that paragraph as the pending one (Flush re-adds it): HTML parsers
                            // close a <p> when a <table> starts, so the text that followed the table
                            // arrives as a later sibling and has to land back on the same line.
                            flow.Blocks.RemoveAt(flow.Blocks.Count - 1);
                            current = lastPara;
                        }
                        current ??= new Paragraph();
                        TakeSpace();
                        current.Inlines.Add(it);
                        continue;
                    }
                    Flush();
                    if (tbl != null) flow.Blocks.Add(tbl);
                }
                else if (name == "img")
                {
                    var (bytes, bmp, w, h) = LoadImage(child);
                    if (bmp != null && bytes != null)
                    {
                        if (w < IconMaxSize && h < IconMaxSize)
                        {
                            var icon = new InlineImage { Width = w, Height = h };
                            icon.SetImageData(bytes, ImageMime.Detect(bytes), bmp);
                            TakeSpace();
                            // Same rule as an inline table: `data-are-opens` says the image began its own
                            // paragraph. A <p> holding nothing but an image is walked as a block (an <img>
                            // is block-or-media), so `current` is null by the time we get here, and
                            // rejoining the PRECEDING paragraph swallowed the image's line — on every
                            // second round trip a picture on its own line jumped up into the paragraph
                            // above it.
                            bool imgOpens = child.GetAttributeValue("data-are-opens", "") == "1";
                            if (current != null)
                                current.Inlines.Add(icon);
                            else if (!imgOpens && flow.Blocks.Count > 0 && flow.Blocks[flow.Blocks.Count - 1] is Paragraph lastP)
                                lastP.Inlines.Add(icon);
                            else
                            {
                                current = new Paragraph();
                                current.Inlines.Add(icon);
                            }
                        }
                        else
                        {
                            Flush();
                            var ib = new ImageBlock { Width = w, Height = h };
                            ib.SetImageData(bytes, ImageMime.Detect(bytes), bmp);
                            flow.Blocks.Add(ib);
                        }
                    }
                }
                else if (name == "pre")
                {
                    // Preformatted text becomes a code block, whitespace and all.
                    Flush();
                    string code = PreText(child).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');
                    if (code.Length > 0)
                    {
                        var cp = new Paragraph { IsCode = true, MarginTop = 6, MarginBottom = 6,
                            CodeMaxLines = child.GetAttributeValue("data-are-lines", 0) };
                        cp.Inlines.Add(new Run { Text = code });
                        flow.Blocks.Add(cp);
                    }
                }
                else if (name == "ul" || name == "ol")
                {
                    Flush();
                    ParseList(child, flow, name == "ol" ? ListKind.Ordered : ListKind.Bullet, 0, linkUri);
                }
                else if (name == "hr")
                {
                    Flush();
                    flow.Blocks.Add(new DividerBlock());
                }
                else if (name == "br")
                {
                    // A bare space before a <br/> is padding: it renders at the end of a line, invisibly.
                    // A space this library MEANT to keep there is written as &nbsp; (see EmitInline), so
                    // it arrives as content and never reaches this branch.
                    pendingSpace = false;
                    current ??= new Paragraph();
                    current.Inlines.Add(new Run { Text = "\n" });
                }
                else if (name == "#text")
                {
                    string t = HtmlEntity.DeEntitize(child.InnerText);
                    if (!IsCollapsibleWhitespace(t))
                    {
                        TakeSpace();
                        current ??= new Paragraph();
                        current.Inlines.Add(new Run
                        {
                            Text = CollapseWhitespace(t),
                            NavigateUri = linkUri,
                            Foreground = null
                        });
                    }
                    else if (current is { Inlines.Count: > 0 })
                    {
                        // Only between inline siblings: after a Flush() there is no pending paragraph, so
                        // the newlines a pretty-printer puts BETWEEN blocks stay ignored as before.
                        pendingSpace = true;
                    }
                }
                else if (name == "#comment" || name == "script" || name == "style" || name == "head" || name == "meta" || name == "link")
                {
                }
                else if (HasBlockOrMedia(child))
                {
                    Flush();
                    // Media-only children still belong to this paragraph and inherit its formatting; real block children recurse.
                    if (BlockLeaf.Contains(name) && !HasBlockChild(child))
                    {
                        int at = flow.Blocks.Count;
                        WalkBlocks(child, flow, childLink);
                        for (int i = at; i < flow.Blocks.Count; i++)
                            if (flow.Blocks[i] is Paragraph made) ApplyBlockLeafFormat(child, name, made);
                    }
                    else WalkBlocks(child, flow, childLink);
                }
                else if (BlockLeaf.Contains(name))
                {
                    Flush();
                    var p = new Paragraph();
                    ApplyBlockLeafFormat(child, name, p);
                    double size = HeadingSize(name, out var headingWeight);
                    ParseInlines(child, p, headingWeight, FontStyle.Normal, null, childLink, size, hasLink);
                    // Empty elements are dropped — foreign HTML uses them for spacing — unless this export
                    // marked one as a blank line the author actually typed (see data-are-empty).
                    bool markedEmpty = child.GetAttributeValue("data-are-empty", "") == "1";
                    // A marked paragraph carries a <br> so a browser gives it a line; that <br> is the
                    // blank line's rendering, not its content, and reading it back would make every
                    // save/load turn one blank line into two.
                    if (markedEmpty) p.Inlines.Clear();
                    if (p.Inlines.Count > 0 || markedEmpty)
                        flow.Blocks.Add(p);
                }
                else
                {
                    current ??= new Paragraph();
                    // Unlike the branches above, this one may contribute NOTHING (an empty or ignorable
                    // element), and a separator with no content after it is a trailing space — so take
                    // it back if nothing followed.
                    int before = current.Inlines.Count;
                    TakeSpace();
                    int afterSpace = current.Inlines.Count;
                    ParseInlines(child, current, uri: childLink, inLink: hasLink);
                    if (afterSpace > before && current.Inlines.Count == afterSpace)
                        current.Inlines.RemoveAt(afterSpace - 1);
                }
            }

            Flush();
        }

        private static void ParseList(HtmlNode listNode, FlowDocument flow, ListKind kind, int level, string? linkUri)
        {
            var marker = ListMarkerFromCss(ReadStyleValue(listNode, "list-style-type"));
            int? start = kind == ListKind.Ordered ? Math.Max(1, listNode.GetAttributeValue("start", 1)) : null;

            // Walk items and directly nested lists together in document order; separate passes lose or reorder nested items.
            foreach (var child in listNode.ChildNodes)
            {
                bool isSub = child.Name.Equals("ul", StringComparison.OrdinalIgnoreCase)
                          || child.Name.Equals("ol", StringComparison.OrdinalIgnoreCase);
                if (isSub)
                {
                    ParseList(child, flow, child.Name.Equals("ol", StringComparison.OrdinalIgnoreCase) ? ListKind.Ordered : ListKind.Bullet,
                              level + 1, linkUri);
                    continue;
                }
                if (!child.Name.Equals("li", StringComparison.OrdinalIgnoreCase)) continue;

                var content = HtmlNode.CreateNode("<div></div>");
                foreach (var itemChild in child.ChildNodes.Where(n => n.Name is not ("ul" or "ol")))
                    content.AppendChild(itemChild.CloneNode(true));
                content.SetAttributeValue("style", child.GetAttributeValue("style", ""));
                var item = new FlowDocument();
                if (HasBlockChild(content)) WalkBlocks(content, item, linkUri);
                else
                {
                    var inlineParagraph = new Paragraph();
                    ParseInlines(child, inlineParagraph, uri: linkUri, inLink: !string.IsNullOrEmpty(linkUri));
                    item.Blocks.Add(inlineParagraph);
                }
                var p = item.Blocks.FirstOrDefault() as Paragraph;
                if (p == null) { p = new Paragraph(); item.Blocks.Insert(0, p); }
                p.ListType = kind;
                p.ListLevel = level;
                p.ListMarker = marker;
                p.ListStart = kind == ListKind.Ordered && child.Attributes["value"] != null
                    ? Math.Max(1, child.GetAttributeValue("value", 1)) : start;
                start = null;
                ApplyBlockLeafFormat(child, "li", p);
                // An <li> that was also a heading (see the export's data-are-h): HTML has no tag for both.
                int liHeading = child.GetAttributeValue("data-are-h", 0);
                if (liHeading >= 1 && liHeading <= 6) p.HeadingLevel = liHeading;
                foreach (var block in item.Blocks) flow.Blocks.Add(block);

                // A sublist nested INSIDE the item (the shape most other producers emit) still follows it.
                foreach (var nested in child.ChildNodes.Where(n => n.Name.Equals("ul", StringComparison.OrdinalIgnoreCase) || n.Name.Equals("ol", StringComparison.OrdinalIgnoreCase)))
                    ParseList(nested, flow, nested.Name.Equals("ol", StringComparison.OrdinalIgnoreCase) ? ListKind.Ordered : ListKind.Bullet, level + 1, linkUri);
            }
        }

        private static string? ReadStyleValue(HtmlNode node, string prop)
        {
            var style = node.GetAttributeValue("style", "");
            if (string.IsNullOrEmpty(style)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(style, prop + @"\s*:\s*([^;]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        private static TextAlignment ReadAlign(HtmlNode node)
        {
            string a = node.GetAttributeValue("align", "").ToLowerInvariant();
            var style = node.GetAttributeValue("style", "").ToLowerInvariant();
            var m = System.Text.RegularExpressions.Regex.Match(style, "text-align\\s*:\\s*(left|center|right|justify)");
            if (m.Success) a = m.Groups[1].Value;
            return a switch { "center" => TextAlignment.Center, "right" => TextAlignment.Right, "justify" => TextAlignment.Justify, _ => TextAlignment.Left };
        }

        // Heading sizes in points (pt), mirroring RichEditor.HeadingFontSize so headings render and
        // round-trip consistently.
        private static double HeadingSize(string name, out FontWeight weight)
        {
            switch (name)
            {
                case "h1": weight = FontWeight.Bold; return 20;
                case "h2": weight = FontWeight.Bold; return 16;
                case "h3": weight = FontWeight.Bold; return 14;
                case "h4": weight = FontWeight.Bold; return 12;
                case "h5": weight = FontWeight.Bold; return 11;
                case "h6": weight = FontWeight.Bold; return 10;
                default: weight = FontWeight.Normal; return 10;
            }
        }

        private static bool HasBlockOrMedia(HtmlNode n) => n.Descendants().Any(d => BlockOrMedia.Contains(d.Name));

        // Block-level content only — BlockOrMedia without <img>. The distinction is what separates "this
        // element is a container of paragraphs" from "this element IS a paragraph that happens to hold a
        // picture", and only the second can carry its formatting onto what the walk produces.
        private static bool HasBlockChild(HtmlNode n) => n.Descendants()
            .Any(d => BlockOrMedia.Contains(d.Name) && !d.Name.Equals("img", StringComparison.OrdinalIgnoreCase));

        // The paragraph-level formatting an element carries. Only values the element actually states are
        // written, so applying this to a paragraph the walk already produced cannot clobber that
        // paragraph's own formatting with defaults.
        private static void ApplyBlockLeafFormat(HtmlNode node, string name, Paragraph p)
        {
            if (name.Length == 2 && name[0] == 'h' && name[1] >= '1' && name[1] <= '6') p.HeadingLevel = name[1] - '0';
            if (ReadBackground(node) is { } bg) p.Background = bg;
            if (ReadIndentPx(node) is > 0 and var ind) p.Indent = ind;
            if (name == "blockquote") p.IsQuote = true;
            if (ReadAlign(node) is var al && al != TextAlignment.Left) p.TextAlignment = al;
            ApplyMarginMarker(node, p);
        }

        // Paragraph spacing, read ONLY from this library's own marker (see EmitParagraphElement). Foreign
        // margin-top/bottom is ignored here; a paste converts it to this marker first (ApplyCopiedMargins).
        private static void ApplyMarginMarker(HtmlNode node, Block p)
        {
            var v = node.GetAttributeValue("data-are-m", "");
            if (string.IsNullOrEmpty(v)) return;
            var parts = v.Split(',');
            if (parts.Length != 3) return;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (double.TryParse(parts[0], System.Globalization.NumberStyles.Float, inv, out double t)) p.MarginTop = t;
            if (double.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out double b)) p.MarginBottom = b;
            if (p is Paragraph para && double.TryParse(parts[2], System.Globalization.NumberStyles.Float, inv, out double r)) para.MarginRight = r;
        }

        // The text of a <pre>, with <br> as a line break.
        private static string PreText(HtmlNode node)
        {
            var sb = new StringBuilder();
            foreach (var n in node.DescendantsAndSelf())
            {
                if (n.NodeType == HtmlNodeType.Text) sb.Append(HtmlEntity.DeEntitize(n.InnerText));
                else if (n.Name.Equals("br", StringComparison.OrdinalIgnoreCase)) sb.Append('\n');
            }
            return sb.ToString();
        }

        // Collapse HTML whitespace before converting nbsp to spaces. Regex \s would collapse nbsp and lose authored spacing.
        private static string CollapseWhitespace(string s)
        {
            s = System.Text.RegularExpressions.Regex.Replace(s, "[ \t\r\n\f\v]+", " ");
            return s.Replace(' ', ' ');
        }

        // Whitespace that HTML would collapse away, i.e. what makes a text node pure layout rather than
        // content. A node of nothing but &nbsp; is CONTENT and must not be mistaken for a separator,
        // which is why this is not string.IsNullOrWhiteSpace (that counts U+00A0 as whitespace).
        private static bool IsCollapsibleWhitespace(string s)
        {
            if (s.Length == 0) return true;
            foreach (char ch in s)
                if (ch is not (' ' or '\t' or '\r' or '\n' or '\f' or '\v')) return false;
            return true;
        }

        // Ceiling on the column count an imported table may claim. Foreign HTML controls colspan, and
        // the grid is allocated from it. Far beyond any real document (Word tops out at 63 columns).
        private const int MaxTableColumns = 1000;

        private static TableBlock? ParseTable(HtmlNode node)
        {
            var rows = node.Descendants("tr")
                .Where(tr => tr.Ancestors("table").FirstOrDefault() == node)
                .ToList();
            if (rows.Count == 0) return null;
            int R = rows.Count;

            var cellNodes = new List<List<HtmlNode>>();
            foreach (var tr in rows)
                cellNodes.Add(tr.ChildNodes.Where(n => n.Name == "td" || n.Name == "th").ToList());

            // Occupancy-fill pass: place each <td>/<th> at the next free column of its row, reserving
            // colspan×rowspan cells in a growable grid. This yields each cell's anchor column and the
            // true column count (which colspan/rowspan can push beyond a single row's cell count).
            var occupied = new List<List<bool>>();
            for (int i = 0; i < R; i++) occupied.Add(new List<bool>());
            var placements = new List<List<(int col, int cs, int rs, HtmlNode node)>>();
            for (int i = 0; i < R; i++) placements.Add(new List<(int, int, int, HtmlNode)>());
            int colCount = 0;

            static void Ensure(List<bool> row, int upTo) { while (row.Count <= upTo) row.Add(false); }

            for (int r = 0; r < R; r++)
            {
                int col = 0;
                foreach (var td in cellNodes[r])
                {
                    Ensure(occupied[r], col);
                    while (col < occupied[r].Count && occupied[r][col]) col++;
                    // Bound spans before allocating the occupancy grid; pasted HTML controls both values.
                    int cs = Math.Clamp(td.GetAttributeValue("colspan", 1), 1, MaxTableColumns);
                    int rs = Math.Max(1, Math.Min(td.GetAttributeValue("rowspan", 1), R - r));
                    placements[r].Add((col, cs, rs, td));
                    for (int rr = r; rr < r + rs; rr++)
                    {
                        Ensure(occupied[rr], col + cs - 1);
                        for (int cc = col; cc < col + cs; cc++) occupied[rr][cc] = true;
                    }
                    col += cs;
                    colCount = Math.Max(colCount, col);
                }
            }
            if (colCount == 0) return null;
            if (colCount > MaxTableColumns) colCount = MaxTableColumns;

            var tb = new TableBlock(R, colCount);
            // Restore per-column widths from <colgroup><col style="width:Npx">, if the export emitted them
            // (excludes a nested table's own cols). Falls back to the default width when absent.
            var colNodes = node.Descendants("col")
                .Where(co => co.Ancestors("table").FirstOrDefault() == node)
                .ToList();
            tb.AutoWidth = colNodes.Count == 0;
            ApplyMarginMarker(node, tb);
            if (colNodes.Count > 0)
            {
                tb.ColumnWidths.Clear();
                for (int c = 0; c < colCount; c++)
                {
                    double cw = c < colNodes.Count ? ReadPx(colNodes[c], "width", "width") : 0;
                    tb.ColumnWidths.Add(cw > 0 ? cw : 100);
                }
            }
            for (int r = 0; r < R; r++)
                foreach (var (col, cs, rs, td) in placements[r])
                {
                    if (cs > 1 || rs > 1) tb.SetSpan(r, col, cs, rs);
                    var cell = tb.Cells[r][col];
                    cell.Background = ReadBackground(td);
                    // Parse the cell as blocks so nested tables / block images / multiple paragraphs survive
                    // the round-trip (mirrors the export's per-cell block emit). WalkBlocks yields the same
                    // block types as a top-level walk; a plain inline cell yields a single paragraph.
                    var cellFlow = new FlowDocument();
                    WalkBlocks(td, cellFlow);
                    // A header cell is bold, as in a browser, unless its style says otherwise.
                    if (td.Name == "th" && StyleDeclaration(td, "font-weight") is not ("normal" or "lighter" or "100" or "200" or "300" or "400" or "500"))
                        foreach (var run in cellFlow.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Run>()))
                            run.FontWeight = FontWeight.Bold;
                    cell.Blocks.Clear();
                    foreach (var b in cellFlow.Blocks) cell.Blocks.Add(b);
                    if (cell.Blocks.Count == 0) cell.Blocks.Add(new Paragraph { Inlines = { new Run { Text = "" } } });
                }
            return tb;
        }

        // Images below this size on both axes are treated as inline content.
        private const double IconMaxSize = 64;

        // Loads an <img> and returns the original encoded bytes, the decoded bitmap, and its
        // intended display size (declared px when present, otherwise natural size).
        // Returns (null,null,0,0) on failure/unsupported source.
        private static (byte[]?, Avalonia.Media.Imaging.Bitmap?, double, double) LoadImage(HtmlNode node)
        {
            var src = node.GetAttributeValue("src", "");
            if (string.IsNullOrEmpty(src)) return (null, null, 0, 0);

            double declW = ReadPx(node, "width", "width");
            double declH = ReadPx(node, "height", "height");

            try
            {
                byte[]? bytes = null;
                if (src.StartsWith("data:image"))
                {
                    var comma = src.IndexOf(',');
                    if (comma >= 0) bytes = System.Convert.FromBase64String(src.Substring(comma + 1));
                }
                else if (src.StartsWith("http"))
                {
                    if (_blockRemoteImages) return (null, null, 0, 0);
                    // Only the async path fetches. The synchronous parse never touches the network:
                    // downloading on the calling thread froze the UI for up to the whole budget, and a
                    // hung UI is a worse failure than a missing image (ParseHtmlAsync loads them).
                    if (_prefetchedRemoteImages == null) return (null, null, 0, 0);
                    // ParseHtmlAsync already fetched these off the UI thread; null = failed/timed out.
                    _prefetchedRemoteImages.TryGetValue(src, out bytes);
                    if (bytes == null) return (null, null, 0, 0);
                }
                else if (src.StartsWith("file:"))
                {
                    if (_blockLocalFileImages) return (null, null, 0, 0);
                    var path = new Uri(src).LocalPath;
                    if (System.IO.File.Exists(path)) bytes = System.IO.File.ReadAllBytes(path);
                }
                if (bytes == null) return (null, null, 0, 0);
                using var ms = new System.IO.MemoryStream(bytes);
                var bitmap = new Avalonia.Media.Imaging.Bitmap(ms);
                // Only ONE of width/height declared is the common case in foreign HTML, and it means
                // "scale to this" — the other axis follows the aspect ratio. Taking the natural size for
                // the missing axis stretched a 200-wide thumbnail of a 1000-tall photo to 200x1000.
                bool hasW = !double.IsNaN(declW) && declW > 0;
                bool hasH = !double.IsNaN(declH) && declH > 0;
                double natW = bitmap.Size.Width, natH = bitmap.Size.Height;
                double w = natW, h = natH;
                if (hasW && hasH) { w = declW; h = declH; }
                else if (hasW) { w = declW; if (natW > 0) h = declW * (natH / natW); }
                else if (hasH) { h = declH; if (natH > 0) w = declH * (natW / natH); }
                return (bytes, bitmap, w, h);
            }
            catch (Exception ex) { RichEditorDiagnostics.Report(ex); return (null, null, 0, 0); }
        }

        private static double ReadPx(HtmlNode node, string attr, string cssProp)
        {
            var a = node.GetAttributeValue(attr, "");
            if (double.TryParse(a, System.Globalization.CultureInfo.InvariantCulture, out var v)) return v;
            var style = node.GetAttributeValue("style", "");
            if (!string.IsNullOrEmpty(style))
            {
                var m = System.Text.RegularExpressions.Regex.Match(style, cssProp + "\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)px",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var px)) return px;
            }
            return double.NaN;
        }

        // `ownColor` is set once a `data-are-fg` span has been entered: the colour in scope is the
        // document's own, so the link-blue rule below must leave it alone. It is INHERITED rather than
        // re-read per node, because the marker sits on the span while the text it colours is its child.
        private static void ParseInlines(HtmlNode node, Paragraph p, FontWeight weight = FontWeight.Normal, FontStyle style = FontStyle.Normal, IBrush? color = null, string? uri = null, double baseSize = 10, bool inLink = false, IBrush? background = null, string? family = null, bool underline = false, bool strike = false, bool ownColor = false)
        {
            ApplyInlineStyle(node.GetAttributeValue("style", ""), ref weight, ref style, ref color, ref baseSize,
                ref background, ref family, ref underline, ref strike);
            ownColor |= node.GetAttributeValue("data-are-fg", "") == "1";
            foreach (var child in node.ChildNodes)
            {
                var cw = weight;
                var cs = style;
                var cc = color;
                var cu = uri;
                double sz = baseSize;
                var cbg = background;
                var cfam = family;
                bool cunder = underline;
                bool cstrike = strike;

                string name = child.Name.ToLowerInvariant();

                if (name == "br") { p.Inlines.Add(new Run { Text = "\n" }); continue; }
                // Nested lists are block-level (handled by ParseList) — don't fold their text inline.
                if (name == "ul" || name == "ol") continue;

                if (name == "b" || name == "strong") cw = FontWeight.Bold;
                if (name == "i" || name == "em") cs = FontStyle.Italic;
                if (name == "u") cunder = true;
                if (name == "s" || name == "strike" || name == "del") cstrike = true;
                if (name == "h1") { cw = FontWeight.Bold; sz = 20; } // pt, mirrors HeadingSize
                if (name == "h2") { cw = FontWeight.Bold; sz = 16; }
                if (name == "h3") { cw = FontWeight.Bold; sz = 14; }

                bool childInLink = inLink || name == "a";
                if (name == "a")
                {
                    var href = child.GetAttributeValue("href", "");
                    if (!string.IsNullOrEmpty(href)) cu = href;
                }

                bool childOwnColor = ownColor || child.GetAttributeValue("data-are-fg", "") == "1";

                ApplyInlineStyle(child.GetAttributeValue("style", ""), ref cw, ref cs, ref cc, ref sz, ref cbg, ref cfam, ref cunder, ref cstrike);

                // Let the editor's LinkForeground style pasted links. Preserve colours explicitly
                // saved by this editor, identified by data-are-fg.
                if (childInLink && !childOwnColor) cc = null;

                if (name == "#text")
                {
                    string text = HtmlEntity.DeEntitize(child.InnerText);
                    if (IsCollapsibleWhitespace(text))
                    {
                        // Keep a single separating space between inline runs, but skip pure indentation.
                        // A node of nothing but &nbsp; is content, not indentation, and falls through.
                        if (p.Inlines.Count > 0 && p.Inlines[^1] is Run last && last.Text != null &&
                            !last.Text.EndsWith(" ") && !last.Text.EndsWith("\n"))
                            p.Inlines.Add(new Run { Text = " " });
                        continue;
                    }
                    p.Inlines.Add(new Run { Text = CollapseWhitespace(text), FontWeight = cw, FontStyle = cs, Foreground = cc, FontSize = sz, NavigateUri = cu, Background = cbg, FontFamily = cfam, TextDecorations = MakeDecorations(cunder, cstrike) });
                }
                else if (name == "img")
                {
                    var (bytes, bmp, w, h) = LoadImage(child);
                    if (bmp != null && bytes != null)
                    {
                        var im = new InlineImage { Width = w, Height = h };
                        im.SetImageData(bytes, ImageMime.Detect(bytes), bmp);
                        p.Inlines.Add(im);
                    }
                }
                else
                {
                    ParseInlines(child, p, cw, cs, cc, cu, sz, childInLink, cbg, cfam, cunder, cstrike, childOwnColor);
                }
            }
        }

        private static TextDecorationCollection? MakeDecorations(bool underline, bool strike)
        {
            if (!underline && !strike) return null;
            var c = new TextDecorationCollection();
            if (underline) c.Add(new TextDecoration { Location = TextDecorationLocation.Underline });
            if (strike) c.Add(new TextDecoration { Location = TextDecorationLocation.Strikethrough });
            return c;
        }

        private static void ApplyInlineStyle(string styleAttr, ref FontWeight weight, ref FontStyle style, ref IBrush? color, ref double size, ref IBrush? background, ref string? family, ref bool underline, ref bool strike)
        {
            if (string.IsNullOrEmpty(styleAttr)) return;
            string s = styleAttr.ToLowerInvariant();

            // Scope to the declaration's own value: searching the whole style string made
            // "font-weight:normal;width:600px" bold. A number is compared (>= 600), so 650 works too.
            var fw = System.Text.RegularExpressions.Regex.Match(s, @"(?<![\w-])font-weight\s*:\s*([^;]+)");
            if (fw.Success)
            {
                string v = fw.Groups[1].Value.Trim();
                if (v.Contains("bold") // bold / bolder
                    || (double.TryParse(v, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out double n) && n >= 600))
                    weight = FontWeight.Bold;
                else if (v == "normal" || v == "400") weight = FontWeight.Normal;
            }
            var fs = System.Text.RegularExpressions.Regex.Match(s, @"font-style\s*:\s*(italic|normal)");
            if (fs.Success) style = fs.Groups[1].Value == "italic" ? FontStyle.Italic : FontStyle.Normal;
            if (System.Text.RegularExpressions.Regex.IsMatch(s, @"text-decoration(?:-line)?\s*:\s*none"))
                underline = strike = false;
            if (System.Text.RegularExpressions.Regex.IsMatch(s, "text-decoration[^;]*underline")) underline = true;
            if (System.Text.RegularExpressions.Regex.IsMatch(s, "text-decoration[^;]*line-through")) strike = true;

            var m = System.Text.RegularExpressions.Regex.Match(s, "(?<!background-)color\\s*:\\s*([^;]+)");
            if (m.Success)
            {
                var brush = ParseCssColor(m.Groups[1].Value.Trim());
                if (brush != null) color = brush;
            }

            var bm = System.Text.RegularExpressions.Regex.Match(s, "background(?:-color)?\\s*:\\s*([^;]+)");
            if (bm.Success)
            {
                var brush = ParseCssColor(bm.Groups[1].Value.Trim());
                if (brush != null) background = brush;
            }

            // font-family: read from the original (non-lowercased) attribute to preserve casing.
            var famMatch = System.Text.RegularExpressions.Regex.Match(styleAttr, "font-family\\s*:\\s*([^;]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (famMatch.Success)
            {
                // Take the first family from a fallback list and strip quotes, e.g. "'Times New Roman', serif" -> Times New Roman.
                string fam = famMatch.Groups[1].Value.Split(',')[0].Trim().Trim('\'', '"').Trim();
                if (!string.IsNullOrEmpty(fam)) family = fam;
            }

            // Accept px and pt (external editors/HWP paste often uses pt). The model stores pt, so pt
            // passes through and px (or a bare number) converts px -> pt (×72/96 = ×0.75).
            // Other units (em, rem, %) are skipped and the inherited size stays; "1.5em" used to read as 1.5px.
            var fm = System.Text.RegularExpressions.Regex.Match(s, "font-size\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)\\s*(px|pt)?(?![\\w%.])");
            if (fm.Success && double.TryParse(fm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out double val) && val > 0)
                size = fm.Groups[2].Value == "pt" ? val : val * 72.0 / 96.0;
        }

        private static double ReadIndentPx(HtmlNode node)
        {
            var style = node.GetAttributeValue("style", "").ToLowerInvariant();
            var m = System.Text.RegularExpressions.Regex.Match(style, "margin-left\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)\\s*(px|pt)?");
            if (!m.Success) m = System.Text.RegularExpressions.Regex.Match(style, "padding-left\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)\\s*(px|pt)?");
            if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0)
                return m.Groups[2].Value == "pt" ? v * 96.0 / 72.0 : v;
            return 0;
        }

        // A browser copy (Chrome's execCommand/selection copy) inlines the page's computed text and
        // background color on every top-level block. That is the page theme, not formatting, and in
        // a different editor theme it shows up as black or white bands. When every top-level element
        // has the same background, strip it and the shared text color, plus near-grey cell shading
        // (a site's header tint that fights the theme). Paste only: saved documents never go through here.
        internal static string StripCopiedPageColors(string html)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var top = doc.DocumentNode.ChildNodes.Where(n => n.NodeType == HtmlNodeType.Element).ToList();
            if (top.Count == 0) return html;
            var backgrounds = top.Select(n => StyleDeclaration(n, "background-color")).Distinct().ToList();
            if (backgrounds.Count != 1 || backgrounds[0] == null) return html;
            var colors = top.Select(n => StyleDeclaration(n, "color")).Where(c => c != null).Distinct().Count();
            foreach (var n in top)
            {
                RemoveStyleDeclaration(n, "background-color");
                if (colors == 1) RemoveStyleDeclaration(n, "color");
            }
            foreach (var cell in doc.DocumentNode.Descendants().Where(d => d.Name is "td" or "th"))
                if (StyleDeclaration(cell, "background-color") is { } bg
                    && ParseCssColor(bg) is ISolidColorBrush { Color: var c }
                    && Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B)) <= 8)
                    RemoveStyleDeclaration(cell, "background-color");
            return doc.DocumentNode.OuterHtml;
        }

        // Turns the CSS margins of pasted HTML into this library's own spacing marker (data-are-m), so
        // a web paste keeps its vertical rhythm. Margins collapse between neighbours as in CSS, a
        // list's or wrapper's margins go to its first/last child, and sizes are scaled from the
        // browser's 16px body to the editor's 10pt one. Skipped when the HTML already has our markers.
        internal static string ApplyCopiedMargins(string html)
        {
            if (html.Contains("data-are-m", StringComparison.Ordinal)) return html;
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var leaves = new List<(HtmlNode node, double top, double bottom)>();
            CollectMarginLeaves(doc.DocumentNode, 16, leaves);
            if (!leaves.Any(l => l.top > 0 || l.bottom > 0)) return html;
            const double scale = 10 * 4.0 / 3.0 / 16; // 10pt body in px over a browser's 16px
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            for (int i = 0; i < leaves.Count; i++)
            {
                // The gap above each block; the first block's top and the last one's bottom are dropped.
                double gap = i == 0 ? 0 : Math.Max(leaves[i - 1].bottom, leaves[i].top) * scale;
                leaves[i].node.SetAttributeValue("data-are-m", string.Create(inv, $"{Math.Round(gap, 1)},0,0"));
            }
            return doc.DocumentNode.OuterHtml;
        }

        private static void CollectMarginLeaves(HtmlNode parent, double parentPx, List<(HtmlNode, double, double)> leaves)
        {
            foreach (var child in parent.ChildNodes.Where(n => n.NodeType == HtmlNodeType.Element))
            {
                string name = child.Name.ToLowerInvariant();
                double px = CssFontPx(StyleDeclaration(child, "font-size"), parentPx);
                var (top, bottom) = CssMargins(child, px);
                bool list = name is "ul" or "ol";
                if (name == "table" || (!list && BlockLeaf.Contains(name) && !HasBlockChild(child)))
                {
                    leaves.Add((child, top, bottom));
                    continue;
                }
                if (!list && !HasBlockChild(child)) continue; // inline content: no block spacing
                int start = leaves.Count;
                if (list)
                {
                    foreach (var li in child.ChildNodes.Where(n => n.Name.Equals("li", StringComparison.OrdinalIgnoreCase)))
                    {
                        double liPx = CssFontPx(StyleDeclaration(li, "font-size"), px);
                        var (t, b) = CssMargins(li, liPx);
                        leaves.Add((li, t, b));
                    }
                }
                else CollectMarginLeaves(child, px, leaves);
                if (leaves.Count == start) continue;
                var first = leaves[start];
                leaves[start] = (first.Item1, Math.Max(first.Item2, top), first.Item3);
                var last = leaves[^1];
                leaves[^1] = (last.Item1, last.Item2, Math.Max(last.Item3, bottom));
            }
        }

        // A CSS font-size in px, given the parent's.
        private static double CssFontPx(string? v, double parentPx)
        {
            if (v == "medium") return 16;
            return CssLengthPx(v, parentPx) is > 0 and var px ? px : parentPx;
        }

        // A CSS length in px: px, pt, em/% (of fontPx) and rem (of 16px). Anything else is 0.
        private static double CssLengthPx(string? v, double fontPx)
        {
            if (string.IsNullOrEmpty(v)) return 0;
            var m = System.Text.RegularExpressions.Regex.Match(v.Trim(), @"^([0-9]*\.?[0-9]+)(px|pt|em|rem|%)?$");
            if (!m.Success || !double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double n)) return 0;
            return m.Groups[2].Value switch
            {
                "pt" => n * 4 / 3,
                "em" => n * fontPx,
                "rem" => n * 16,
                "%" => n / 100 * fontPx,
                _ => n
            };
        }

        // Top and bottom margin in px from the margin shorthand and its longhands.
        private static (double top, double bottom) CssMargins(HtmlNode node, double fontPx)
        {
            double top = 0, bottom = 0;
            if (StyleDeclaration(node, "margin") is { } all)
            {
                var parts = all.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                top = CssLengthPx(parts[0], fontPx);
                bottom = CssLengthPx(parts.Length >= 3 ? parts[2] : parts[0], fontPx);
            }
            if (StyleDeclaration(node, "margin-top") is { } t) top = CssLengthPx(t, fontPx);
            if (StyleDeclaration(node, "margin-bottom") is { } b) bottom = CssLengthPx(b, fontPx);
            return (top, bottom);
        }

        private const string DeclarationPrefix = @"(?<![\w-])"; // so "color" skips "border-color"

        private static string? StyleDeclaration(HtmlNode node, string prop)
        {
            var m = System.Text.RegularExpressions.Regex.Match(node.GetAttributeValue("style", ""),
                DeclarationPrefix + prop + @"\s*:\s*([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim().ToLowerInvariant() : null;
        }

        private static void RemoveStyleDeclaration(HtmlNode node, string prop)
        {
            var style = node.GetAttributeValue("style", "");
            if (style.Length == 0) return;
            node.SetAttributeValue("style", System.Text.RegularExpressions.Regex.Replace(style,
                DeclarationPrefix + prop + @"\s*:[^;]*;?", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        }

        private static IBrush? ReadBackground(HtmlNode node)
        {
            var style = node.GetAttributeValue("style", "");
            if (!string.IsNullOrEmpty(style))
            {
                var m = System.Text.RegularExpressions.Regex.Match(style.ToLowerInvariant(), "background(?:-color)?\\s*:\\s*([^;]+)");
                if (m.Success)
                {
                    var b = ParseCssColor(m.Groups[1].Value.Trim());
                    if (b != null) return b;
                }
            }
            var bg = node.GetAttributeValue("bgcolor", "");
            return string.IsNullOrEmpty(bg) ? null : ParseCssColor(bg.Trim());
        }

        // One rgb() channel: "200" is absolute, "78%" is a fraction of 255. False when the token is not a
        // number at all (the regex lets a bare "." through) or does not fit — never throws.
        private static bool TryChannel(string s, out byte value)
        {
            bool percent = s.EndsWith("%", StringComparison.Ordinal);
            value = 0;
            if (!double.TryParse(percent ? s.Substring(0, s.Length - 1) : s,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double n))
                return false;
            value = (byte)Math.Clamp((int)Math.Round(percent ? n * 2.55 : n), 0, 255);
            return true;
        }

        private static IBrush? ParseCssColor(string value)
        {
            value = value.Trim();
            // Accept numeric and percentage RGB channels. Malformed or overflowing values must not abort the paste.
            var rgb = System.Text.RegularExpressions.Regex.Match(
                value, "rgba?\\(\\s*([0-9]*\\.?[0-9]+%?)\\s*,\\s*([0-9]*\\.?[0-9]+%?)\\s*,\\s*([0-9]*\\.?[0-9]+%?)");
            if (rgb.Success
                && TryChannel(rgb.Groups[1].Value, out byte r)
                && TryChannel(rgb.Groups[2].Value, out byte g)
                && TryChannel(rgb.Groups[3].Value, out byte b))
            {
                return new SolidColorBrush(Color.FromRgb(r, g, b));
            }
            if (value.StartsWith("#"))
            {
                try { return new SolidColorBrush(Color.Parse(value)); }
                catch (Exception ex) { RichEditorDiagnostics.Report(ex); return null; }
            }
            return value switch
            {
                "red" => Brushes.Red,
                "blue" => Brushes.Blue,
                "green" => Brushes.Green,
                "black" => Brushes.Black,
                "white" => Brushes.White,
                "gray" or "grey" => Brushes.Gray,
                "orange" => Brushes.Orange,
                _ => null
            };
        }

        // Maps a list marker style to the closest CSS list-style-type. Dash bullets and the ")" number
        // suffix have no CSS equivalent and degrade to disc/decimal (HTML export is lossy by design).
        private static string CssListStyle(ListKind kind, ListMarkerStyle marker) => marker switch
        {
            ListMarkerStyle.Circle => "circle",
            ListMarkerStyle.Square => "square",
            ListMarkerStyle.LowerAlpha => "lower-alpha",
            ListMarkerStyle.UpperAlpha => "upper-alpha",
            ListMarkerStyle.LowerRoman => "lower-roman",
            _ => kind == ListKind.Ordered ? "decimal" : "disc",
        };

        private static ListMarkerStyle ListMarkerFromCss(string? cssValue) => (cssValue ?? "").Trim().ToLowerInvariant() switch
        {
            "circle" => ListMarkerStyle.Circle,
            "square" => ListMarkerStyle.Square,
            "lower-alpha" or "lower-latin" => ListMarkerStyle.LowerAlpha,
            "upper-alpha" or "upper-latin" => ListMarkerStyle.UpperAlpha,
            "lower-roman" => ListMarkerStyle.LowerRoman,
            _ => ListMarkerStyle.Default,
        };

        public static string ToHtml(FlowDocument doc)
        {
            var sb = new StringBuilder();
            var listStack = new System.Collections.Generic.List<ListKind>(); // open <ul>/<ol> per nesting level

            void CloseOne()
            {
                sb.Append(listStack[^1] == ListKind.Ordered ? "</ol>\n" : "</ul>\n");
                listStack.RemoveAt(listStack.Count - 1);
            }
            void CloseAll() { while (listStack.Count > 0) CloseOne(); }
            void SyncList(ListKind kind, ListMarkerStyle marker, int level)
            {
                while (listStack.Count > level + 1) CloseOne();
                if (listStack.Count == level + 1 && listStack[^1] != kind) CloseOne();
                // Explicit list-style-type: Word's clipboard import otherwise renders <ol> as bullets
                // instead of numbers. The bullet glyph / number format maps to the closest CSS value
                // (the ")" suffix and the dash bullet have no CSS equivalent — lossy, by design for HTML).
                while (listStack.Count < level + 1)
                {
                    string lst = CssListStyle(kind, marker);
                    sb.Append(kind == ListKind.Ordered ? $"<ol style=\"list-style-type:{lst}\">\n" : $"<ul style=\"list-style-type:{lst}\">\n");
                    listStack.Add(kind);
                }
            }

            foreach (var block in doc.Blocks)
            {
                if (block is Paragraph p)
                {
                    if (p.IsListItem) SyncList(p.ListType, p.ListMarker, p.ListLevel);
                    else CloseAll();
                    EmitParagraphElement(sb, p, newlineAfter: true);
                }
                else if (block is DividerBlock)
                {
                    CloseAll();
                    sb.Append("<hr/>\n");
                }
                else if (block is TableBlock tb)
                {
                    CloseAll();
                    EmitTable(sb, tb);
                }
                else if (block is ImageBlock ib && (ib.RawBytes != null || ib.Image != null))
                {
                    // RawBytes checked first so export doesn't force a lazy bitmap decode.
                    CloseAll();
                    sb.Append($"<p>{ImgTag(ib.RawBytes, ib.MimeType, ib.RawBytes == null ? ib.Image : null, ib.Width, ib.Height)}</p>\n");
                }
            }
            CloseAll();
            return sb.ToString();
        }

        // Only write paragraph spacing when it differs from the default.
        private const double DefaultMarginBottom = 0;

        // Opens and closes the <ul>/<ol> nesting around a run of list-item paragraphs. One instance per
        // block list — the document's top level has its own, and so does each <td>, because a list inside
        // a cell has to open and close inside that cell.
        private sealed class ListNesting
        {
            private readonly StringBuilder _sb;
            private readonly System.Collections.Generic.List<ListKind> _open = new();
            // Inside a <td> the pretty-printing newlines are not decoration: the cell's content is parsed
            // as inline, so each one becomes a whitespace text node and comes back as content.
            private readonly string _nl;

            public ListNesting(StringBuilder sb, bool tight = false) { _sb = sb; _nl = tight ? "" : "\n"; }

            private void CloseOne()
            {
                _sb.Append(_open[^1] == ListKind.Ordered ? "</ol>" : "</ul>").Append(_nl);
                _open.RemoveAt(_open.Count - 1);
            }

            public void CloseAll() { while (_open.Count > 0) CloseOne(); }

            public void Sync(ListKind kind, ListMarkerStyle marker, int level)
            {
                while (_open.Count > level + 1) CloseOne();
                if (_open.Count == level + 1 && _open[^1] != kind) CloseOne();
                while (_open.Count < level + 1)
                {
                    string lst = CssListStyle(kind, marker);
                    _sb.Append(kind == ListKind.Ordered ? $"<ol style=\"list-style-type:{lst}\">" : $"<ul style=\"list-style-type:{lst}\">").Append(_nl);
                    _open.Add(kind);
                }
            }
        }

        // Share paragraph-element output between document and cells so paragraph formatting survives clipboard/export.
        private static void EmitParagraphElement(StringBuilder sb, Paragraph p, bool newlineAfter)
        {
            if (p.IsCode)
            {
                sb.Append(p.CodeMaxLines != 0 ? $"<pre data-are-lines=\"{p.CodeMaxLines}\">" : "<pre>");
                foreach (var inline in p.Inlines)
                    if (inline is Run { Text: { } code }) sb.Append(System.Net.WebUtility.HtmlEncode(code));
                sb.Append("</pre>");
                if (newlineAfter) sb.Append('\n');
                return;
            }
            string tag = p.IsListItem ? "li"
                : p.IsQuote ? "blockquote"
                : (p.HeadingLevel >= 1 && p.HeadingLevel <= 6 ? $"h{p.HeadingLevel}" : "p");
            string align = p.TextAlignment switch { TextAlignment.Center => "center", TextAlignment.Right => "right", TextAlignment.Justify => "justify", _ => "left" };
            string pStyle = $"text-align:{align};";
            if (p.Background is ISolidColorBrush pbg) pStyle += $"background-color:{CssColor(pbg.Color)};";
            if (p.Indent > 0) pStyle += $"margin-left:{p.Indent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}px;";
            // A paragraph can be a list item AND a heading, but the tag can only be one of
            // <li>/<h1..6>, and <li> wins because the list structure is what HTML cannot
            // otherwise express. The heading level would then be dropped outright, so it rides
            // along as a marker. An empty paragraph is likewise a blank LINE the author typed,
            // and the importer drops elements with no inline content (foreign HTML is full of
            // empty <p>/<div> used for spacing) — so it is marked too.
            string extraAttr = p.IsListItem && p.HeadingLevel >= 1 && p.HeadingLevel <= 6
                ? $" data-are-h=\"{p.HeadingLevel}\"" : "";
            // Emit spacing as CSS for other consumers and as our marker for round trips; foreign vertical margins are ignored.
            string Px(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            if (p.MarginTop != 0) pStyle += $"margin-top:{Px(p.MarginTop)}px;";
            if (p.MarginBottom != DefaultMarginBottom) pStyle += $"margin-bottom:{Px(p.MarginBottom)}px;";
            if (p.MarginRight != 0) pStyle += $"margin-right:{Px(p.MarginRight)}px;";
            if (p.MarginTop != 0 || p.MarginBottom != DefaultMarginBottom || p.MarginRight != 0)
                extraAttr += $" data-are-m=\"{Px(p.MarginTop)},{Px(p.MarginBottom)},{Px(p.MarginRight)}\"";
            if (p.Inlines.Count == 0) extraAttr += " data-are-empty=\"1\"";
            if (p.ListType == ListKind.Ordered && p.ListStart is { } start) extraAttr += $" value=\"{start}\"";
            sb.Append($"<{tag}{extraAttr} style=\"{pStyle}\">");
            for (int i = 0; i < p.Inlines.Count; i++)
                EmitInline(sb, p.Inlines[i], i == 0, i == p.Inlines.Count - 1);
            // A marked blank paragraph needs <br> to occupy a line in other consumers; our importer drops that structural break.
            if (p.Inlines.Count == 0) sb.Append("<br>");
            sb.Append($"</{tag}>");
            if (newlineAfter) sb.Append('\n');
        }

        // Whether a cell paragraph has to go out as its own element. The bare-inline form is kept for plain
        // cell text — it is what makes a one-line cell come back as one line — so only a paragraph carrying
        // something the bare form cannot express is promoted.
        private static bool NeedsOwnElement(Paragraph p)
            => p.IsListItem || p.IsQuote
               || (p.HeadingLevel >= 1 && p.HeadingLevel <= 6)
               || p.TextAlignment != TextAlignment.Left
               || p.Background != null
               || p.Indent > 0
               || p.MarginTop != 0 || p.MarginBottom != DefaultMarginBottom || p.MarginRight != 0;

        // Emits a table as an HTML <table>. Shared by block tables and inline tables. Cell
        // content emits every paragraph (separated by <br>), block images, and nested tables (recursing),
        // so the structure survives a copy to Word/HWP.
        private static double SumColumnWidths(TableBlock tb)
        {
            double w = 0;
            for (int c = 0; c < tb.Columns; c++) w += c < tb.ColumnWidths.Count ? tb.ColumnWidths[c] : 100;
            return w;
        }

        // `opensParagraph` says this inline table was the FIRST thing in its paragraph, so on import there
        // is no earlier paragraph of its own to rejoin — see the reader's data-are-opens handling.
        private static void EmitTable(StringBuilder sb, TableBlock tb, bool asInline = false, bool opensParagraph = false)
        {
            // `data-are-inline` is ours: HTML has no inline table, so an InlineTable came back from our own
            // export as a block table, splitting the paragraph it lived in. External HTML never carries the
            // attribute and keeps landing as a block table, as before.
            string mark = asInline ? " data-are-inline=\"1\"" : "";
            if (asInline && opensParagraph) mark += " data-are-opens=\"1\"";
            // A block table fills the text column; an inline table is a character-sized object, so
            // stretching it to 100% turned it into a full-width band on its own line in every consumer
            // but our own importer. Size it to its own columns and let it sit in the line instead.
            string sizing = asInline
                ? $"width:{(int)System.Math.Max(1, SumColumnWidths(tb))}px; display:inline-table; vertical-align:middle;"
                : "width:100%;";
            sb.Append($"<table{mark} border=\"1\" style=\"border-collapse:collapse; {sizing}\">\n");
            // Per-column widths as a <colgroup> so the import restores the exact column proportions
            // (without it every column came back at the default width — the table looked squished).
            if (tb.ColumnWidths.Count > 0)
            {
                sb.Append("<colgroup>");
                for (int c = 0; c < tb.Columns; c++)
                {
                    double cw = c < tb.ColumnWidths.Count ? tb.ColumnWidths[c] : 100;
                    sb.Append($"<col style=\"width:{(int)System.Math.Max(1, cw)}px\"/>");
                }
                sb.Append("</colgroup>\n");
            }
            for (int r = 0; r < tb.Rows; r++)
            {
                sb.Append("<tr>\n");
                for (int c = 0; c < tb.Columns; c++)
                {
                    if (tb.IsCovered(r, c)) continue; // covered cells are emitted via their anchor's span
                    var cell = tb.Cells[r][c];
                    var (cs, rs) = tb.SpanOf(r, c);
                    var span = (cs > 1 ? $" colspan=\"{cs}\"" : "") + (rs > 1 ? $" rowspan=\"{rs}\"" : "");
                    if (cell.Background is ISolidColorBrush cbg)
                        sb.Append($"<td{span} style=\"background-color:{CssColor(cbg.Color)}\">");
                    else
                        sb.Append($"<td{span}>");
                    // Add <br> only between consecutive bare paragraphs; block elements already supply a boundary.
                    bool prevWasBareParagraph = false;
                    // A cell can hold list items, so it needs its own nesting — opened and closed inside
                    // this <td>, never spanning cells, and tight because a newline here becomes content.
                    var cellLists = new ListNesting(sb, tight: true);
                    // Multiple paragraphs, paragraph formatting, or a following block image require paragraph elements.
                    // Bare inlines cannot preserve those boundaries; a lone plain cell keeps the compact representation.
                    bool needsElementForm = cell.Blocks.Count(b => b is Paragraph) > 1
                                            || cell.Blocks.Any(b => b is ImageBlock);
                    foreach (var cblk in cell.Blocks)
                    {
                        if (cblk is Paragraph styled && (needsElementForm || NeedsOwnElement(styled)))
                        {
                            // Element form: the paragraph's own formatting survives. It is block-level, so
                            // it is its own boundary and takes no <br> on either side.
                            if (styled.IsListItem) cellLists.Sync(styled.ListType, styled.ListMarker, styled.ListLevel);
                            else cellLists.CloseAll();
                            EmitParagraphElement(sb, styled, newlineAfter: false);
                            prevWasBareParagraph = false;
                        }
                        else if (cblk is Paragraph cpara)
                        {
                            cellLists.CloseAll();
                            if (prevWasBareParagraph) sb.Append("<br>");
                            prevWasBareParagraph = true;
                            // Same boundary rule as a top-level paragraph: a <td>'s content is parsed as
                            // inline, so a space at its end is dropped unless it goes out non-breaking.
                            for (int i = 0; i < cpara.Inlines.Count; i++)
                                EmitInline(sb, cpara.Inlines[i], i == 0, i == cpara.Inlines.Count - 1);
                        }
                        else if (cblk is ImageBlock cib && (cib.RawBytes != null || cib.Image != null))
                        { cellLists.CloseAll(); sb.Append(ImgTag(cib.RawBytes, cib.MimeType, cib.RawBytes == null ? cib.Image : null, cib.Width, cib.Height)); prevWasBareParagraph = false; }
                        else if (cblk is TableBlock nt)
                        { cellLists.CloseAll(); EmitTable(sb, nt); prevWasBareParagraph = false; }
                        else if (cblk is DividerBlock)
                        { cellLists.CloseAll(); sb.Append("<hr/>"); prevWasBareParagraph = false; }
                    }
                    cellLists.CloseAll();
                    sb.Append("</td>\n");
                }
                sb.Append("</tr>\n");
            }
            // An inline table sits INSIDE a text line, so the pretty-printing newline after </table>
            // becomes a whitespace text node between the table and the text that follows it — which the
            // parser normalizes to a space, inserting one after every inline table on each save/load.
            sb.Append(asInline ? "</table>" : "</table>\n");
        }

        // Emits a single inline (Run with all its styling, an inline image, or an inline table) as HTML.
        // `opensParagraph`/`closesParagraph` mark the first and last inline of their paragraph. The first
        // drives the "this opened its own paragraph" marker on images and tables; the last gates the
        // trailing-space encoding, because HTML drops whitespace at the end of a block.
        private static void EmitInline(StringBuilder sb, Inline inline, bool opensParagraph = false, bool closesParagraph = false)
        {
            if (inline is InlineImage im && (im.RawBytes != null || im.Image != null))
            {
                sb.Append(ImgTag(im.RawBytes, im.MimeType, im.RawBytes == null ? im.Image : null, im.Width, im.Height, opensParagraph));
                return;
            }
            // An inline table has no HTML inline equivalent; emit it as a <table> so its content survives
            // (it pastes as a block-level table into Word/HWP rather than truly in-line — best effort).
            if (inline is InlineTable itbl)
            {
                EmitTable(sb, itbl.Table, asInline: true, opensParagraph);
                return;
            }
            if (inline is not Run r || r.Text == null) return;

            string t = HtmlEntity.Entitize(r.Text);
            t = PreserveRunsOfSpaces(t);
            t = PreserveDroppableSpaces(t, closesParagraph);
            // Encode soft breaks after preserving spaces, while that pass can still see the newline character.
            t = t.Replace("\n", "<br/>", StringComparison.Ordinal);

            var styles = new System.Collections.Generic.List<string>();
            // Quote the family name: a multi-word value (e.g. Times New Roman) unquoted is invalid CSS,
            // and Word/HWP then drop the ENTIRE style declaration — taking size/colour with it.
            if (!string.IsNullOrEmpty(r.FontFamily)) styles.Add($"font-family:'{AttrEscape(r.FontFamily).Replace("'", "")}'");
            // Size in pt, not px: Word/HWP clipboard import ignores px font-size (a well-known quirk) but
            // honours pt. The model already stores pt, so emit it directly (skip the 10pt body default).
            if (r.FontSize > 0 && System.Math.Abs(r.FontSize - 10) > 0.01)
                styles.Add($"font-size:{r.FontSize.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}pt");
            if (r.Foreground is ISolidColorBrush fg) styles.Add($"color:{CssColor(fg.Color)}");
            if (r.Background is ISolidColorBrush bg) styles.Add($"background-color:{CssColor(bg.Color)}");

            // Mark document-owned link colors so import preserves them instead of applying the current link theme.
            bool markOwnColor = r.Foreground is ISolidColorBrush && !string.IsNullOrEmpty(r.NavigateUri);
            if (styles.Count > 0)
                t = $"<span{(markOwnColor ? " data-are-fg=\"1\"" : "")} style=\"{string.Join(";", styles)}\">{t}</span>";
            // Underline/strikethrough as <u>/<s> TAGS, not CSS text-decoration: clipboard importers
            // (Word/HWP) reliably honour the tags but routinely drop CSS text-decoration — and an
            // unrecognized decoration declaration can make Word discard the whole style (losing colour).
            if (HasDecoration(r.TextDecorations, TextDecorationLocation.Underline)) t = $"<u>{t}</u>";
            if (HasDecoration(r.TextDecorations, TextDecorationLocation.Strikethrough)) t = $"<s>{t}</s>";
            if (r.FontWeight == FontWeight.Bold) t = $"<b>{t}</b>";
            if (r.FontStyle == FontStyle.Italic) t = $"<i>{t}</i>";
            if (!string.IsNullOrEmpty(r.NavigateUri)) t = $"<a href=\"{AttrEscape(r.NavigateUri)}\">{t}</a>";
            sb.Append(t);
        }

        // Escapes a value placed inside a DOUBLE-quoted HTML attribute (style/href/src). Double quotes
        // are used throughout the export because clipboard-HTML consumers (Word/HWP) parse single-quoted
        // attributes unreliably — single-quoted style attributes were silently dropped on paste.
        private static string AttrEscape(string s) =>
            s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");

        private static bool HasDecoration(TextDecorationCollection? decos, TextDecorationLocation loc)
        {
            if (decos == null) return false;
            foreach (var d in decos) if (d.Location == loc) return true;
            return false;
        }

        // CSS-safe color: #RRGGBB when opaque, else rgba(). (Avalonia's Color.ToString() is #AARRGGBB, invalid in CSS.)
        private static string CssColor(Color c) =>
            c.A == 255
                ? $"#{c.R:X2}{c.G:X2}{c.B:X2}"
                : $"rgba({c.R},{c.G},{c.B},{(c.A / 255.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)})";

        // Encode consecutive spaces with nbsp while leaving the first collapsible as a legal wrap point.
        private static string PreserveRunsOfSpaces(string s)
        {
            if (s.Length < 2 || !s.Contains("  ", StringComparison.Ordinal)) return s;
            var sb = new StringBuilder(s.Length + 16);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == ' ' && i > 0 && s[i - 1] == ' ') sb.Append("&nbsp;");
                else sb.Append(s[i]);
            }
            return sb.ToString();
        }

        // Preserve spaces before soft breaks, at block ends, and in whitespace-only runs. Other run-boundary
        // spaces must remain collapsible so words can still wrap independently.
        private static string PreserveDroppableSpaces(string s, bool atEnd)
        {
            if (s.Length == 0) return s;
            if (s.AsSpan().TrimStart(' ').Length == 0)
                return string.Concat(Enumerable.Repeat("&nbsp;", s.Length));
            if (s.Contains(" \n", StringComparison.Ordinal))
            {
                var sb = new StringBuilder(s.Length + 16);
                for (int i = 0; i < s.Length; i++)
                {
                    if (s[i] == ' ' && i + 1 < s.Length && s[i + 1] == '\n') sb.Append("&nbsp;");
                    else sb.Append(s[i]);
                }
                s = sb.ToString();
            }
            if (!atEnd || s.Length == 0 || s[^1] != ' ') return s;
            int j = s.Length;
            while (j > 0 && s[j - 1] == ' ') j--;
            return s[..j] + string.Concat(Enumerable.Repeat("&nbsp;", s.Length - j));
        }

        // Emits a data: URI <img>. RawBytes (with their MIME type) are used verbatim when present;
        // a bitmap set without bytes is PNG-encoded as before.
        // `opensParagraph` carries the same meaning as it does for an inline table: this image was the
        // FIRST thing in its paragraph, so on import there is no earlier paragraph of its own to rejoin.
        private static string ImgTag(byte[]? raw, string? mime, Avalonia.Media.Imaging.Bitmap? bmp, double w, double h, bool opensParagraph = false)
        {
            string b64, m;
            if (raw != null)
            {
                b64 = System.Convert.ToBase64String(raw);
                m = mime ?? "image/png";
            }
            else if (bmp != null)
            {
                try
                {
                    using var ms = new System.IO.MemoryStream();
                    bmp.Save(ms, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    b64 = System.Convert.ToBase64String(ms.ToArray());
                }
                catch (Exception ex) { RichEditorDiagnostics.Report(ex); return ""; }
                m = "image/png";
            }
            else return "";
            string size = "";
            if (!double.IsNaN(w) && w > 0) size += $" width=\"{(int)w}\"";
            if (!double.IsNaN(h) && h > 0) size += $" height=\"{(int)h}\"";
            if (opensParagraph) size += " data-are-opens=\"1\"";
            return $"<img src=\"data:{m};base64,{b64}\"{size}/>";
        }
    }
}
