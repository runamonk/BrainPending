using Avalonia.Markup.Xaml.MarkupExtensions;
using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaRichEditor.Documents;

namespace AvaloniaRichEditor.Controls;

public partial class RichEditor
{

    /// <summary>When <see langword="true"/>, the right-click menu includes the full character/paragraph/
    /// list/heading formatting groups. Default <see langword="false"/> (slim): clipboard, select all, word wrap
    /// and clear formatting — the rich formatting lives on the toolbar.
    /// A standalone host without a toolbar can opt in.</summary>
    public static readonly StyledProperty<bool> ShowFormattingMenuProperty =
        AvaloniaProperty.Register<RichEditor, bool>(nameof(ShowFormattingMenu));

    public bool ShowFormattingMenu
    {
        get => GetValue(ShowFormattingMenuProperty);
        set => SetValue(ShowFormattingMenuProperty, value);
    }

    // Menu labels come from the shared localization table (ko/en built in, host-extensible).
    // Menus are rebuilt on every right-click, so a runtime language switch needs no extra wiring.
    private static string Loc(string key) => RichEditorLocalization.GetString(key);

    // The currently open context menu, so an interactive submenu item (the table-size grid picker)
    // can dismiss it after acting. Set just before Open.
    private ContextMenu? _openContextMenu;

    private static MenuItem Mi(string header, Action action, bool enabled = true, RichEditorIcon? icon = null, KeyGesture? gesture = null)
    {
        var mi = new MenuItem { Header = header, IsEnabled = enabled };
        // Menus are rebuilt per right-click, so a host-provided icon (RichEditorIcons.Provider)
        // shows up immediately; null keeps the text-only item.
        if (icon is { } k && RichEditorIcons.TryCreate(k) is { } ic) mi.Icon = ic;
        // Display-only shortcut hint (the editor handles keys itself in OnKeyDown, so InputGesture must not
        // be bound as a live accelerator — Avalonia's MenuItem shows it without invoking it).
        if (gesture != null) mi.InputGesture = gesture;
        mi.Click += (_, _) => action();
        return mi;
    }

    private static MenuItem CheckItem(string header, bool isChecked, Action action, bool enabled = true, KeyGesture? gesture = null)
    {
        var mi = new MenuItem { Header = header, IsEnabled = enabled, ToggleType = MenuItemToggleType.CheckBox, IsChecked = isChecked };
        if (gesture != null) mi.InputGesture = gesture;
        mi.Click += (_, _) => action();
        return mi;
    }

    private static MenuItem RadioItem(string header, string group, bool isChecked, Action action, KeyGesture? gesture = null)
    {
        var mi = new MenuItem { Header = header, ToggleType = MenuItemToggleType.Radio, GroupName = group, IsChecked = isChecked };
        if (gesture != null) mi.InputGesture = gesture;
        mi.Click += (_, _) => action();
        return mi;
    }

    private static MenuItem Sub(string header, params Control[] children)
    {
        var mi = new MenuItem { Header = header };
        mi.ItemsSource = children;
        return mi;
    }

    private MenuItem BuildInsertTableMenu()
    {
        const int rows = 8, cols = 10;
        var cells = new Border[rows, cols];
        var grid = new Avalonia.Controls.Primitives.UniformGrid { Columns = cols, Rows = rows };
        var label = new TextBlock
        {
            Text = Loc("DragToSelectSize"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var active = new SolidColorBrush(Color.Parse("#90CAF9"));
        void Highlight(int hr, int hc)
        {
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    cells[r, c].Background = (r <= hr && c <= hc) ? active : Brushes.White;
            label.Text = $"{hr + 1} × {hc + 1}";
        }
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                int rr = r, cc = c;
                var cell = new Border
                {
                    Width = 16, Height = 16, Margin = new Thickness(1),
                    Background = Brushes.White, [!Border.BorderBrushProperty] = new DynamicResourceExtension("SystemControlForegroundBaseLowBrush"), BorderThickness = new Thickness(1),
                };
                cell.PointerEntered += (_, _) => Highlight(rr, cc);
                cell.PointerPressed += (_, _) => { BeginTableDraw(rr + 1, cc + 1); _openContextMenu?.Close(); };
                cells[r, c] = cell;
                grid.Children.Add(cell);
            }
        var panel = new StackPanel { Margin = new Thickness(8, 6) };
        panel.Children.Add(grid);
        panel.Children.Add(label);
        var mi = new MenuItem { Header = Loc("InsertTable") };
        if (RichEditorIcons.TryCreate(RichEditorIcon.InsertTable) is { } ic) mi.Icon = ic;
        mi.ItemsSource = new Control[] { panel };
        return mi;
    }

    // "Margin" submenu with per-side presets for a block (paragraph, image, or table). The current
    // value is radio-checked; picking one pushes an undo checkpoint and re-measures. Left maps to
    // Block.Indent (the existing left offset); right exists for paragraphs only — nothing flows
    // around images/tables, so a right margin would be invisible there.
    private MenuItem MarginMenu(Block target)
    {
        Control[] Presets(Func<double> get, Action<double> set)
        {
            var items = new List<Control>();
            foreach (double v in new[] { 0d, 5, 10, 20, 30 })
            {
                var mi = new MenuItem
                {
                    Header = $"{v:0} px",
                    ToggleType = MenuItemToggleType.Radio,
                    IsChecked = Math.Abs(get() - v) < 0.5,
                };
                mi.Click += (_, _) =>
                {
                    if (Document != null) PushUndo();
                    set(v);
                    NotifyStatus(); // content size changed -> re-measure scroll extent
                    InvalidateVisual();
                };
                items.Add(mi);
            }
            return items.ToArray();
        }
        var sides = new List<Control>
        {
            Sub(Loc("MarginTop"), Presets(() => target.MarginTop, v => target.MarginTop = v)),
            Sub(Loc("MarginBottom"), Presets(() => target.MarginBottom, v => target.MarginBottom = v)),
            Sub(Loc("MarginLeft"), Presets(() => target.Indent, v => target.Indent = v)),
        };
        if (target is Paragraph mp)
            sides.Add(Sub(Loc("MarginRight"), Presets(() => mp.MarginRight, v => mp.MarginRight = v)));
        return Sub(Loc("Margin"), sides.ToArray());
    }

    private ContextMenu NewContextMenu()
    {
        // Pin the menu's font to the editor's UI font. A ContextMenu opened on this control otherwise
        // inherits FontFamily down from it, so it would drift with whatever the host/theme sets — the
        // menu is chrome and must stay on a stable UI face, never the document's per-run font.
        var menu = new ContextMenu { Placement = PlacementMode.Pointer, FontFamily = DefaultFontFamily };
        menu.Styles.Add(new Style(x => x.OfType<MenuItem>())
        {
            Setters =
            {
                new Setter(MenuItem.FontSizeProperty, 12.0),
                new Setter(MenuItem.MinHeightProperty, 0.0),
                new Setter(MenuItem.PaddingProperty, new Thickness(10, 2)),
            }
        });
        return menu;
    }

    private void CollapseSelectionToCaret()
    {
        _selectionStart = new TextPointer(_caretPosition.Paragraph, _caretPosition.Offset);
        _selectionEnd = new TextPointer(_caretPosition.Paragraph, _caretPosition.Offset);
    }

    private void ShowContextMenu(Point point)
    {
        ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, null);
        if (Document == null) return;

        bool hasSelection = _selectionStart.Paragraph != null && _selectionEnd.Paragraph != null
            && _selectionStart.CompareTo(_selectionEnd) != 0;

        if (IsReadOnly)
        {
            // In read-only mode, right-clicking an image must copy the image rather than the unrelated text selection.
            var roImage = GetBlockAtPoint(point) as ImageBlock ?? CellImageAtPoint(point);
            if (roImage != null)
            {
                var imgItems = new List<Control>();
                BuildImageMenu(imgItems, roImage);
                var imgMenu = NewContextMenu();
                imgMenu.ItemsSource = imgItems;
                _openContextMenu = imgMenu;
                imgMenu.Open(this);
                return;
            }

            var roItems = new List<Control> { Mi(Loc("Copy"), CopySelectionToClipboard, hasSelection, RichEditorIcon.Copy, RichEditorShortcuts.Gesture(ShortcutId.Copy)), Mi(Loc("SelectAll"), SelectAll, icon: RichEditorIcon.SelectAll, gesture: RichEditorShortcuts.Gesture(ShortcutId.SelectAll)) };
            var roMenu = NewContextMenu();
            roMenu.ItemsSource = roItems;
            _openContextMenu = roMenu;
            roMenu.Open(this);
            return;
        }

        var items = new List<Control>();
        var block = GetBlockAtPoint(point);

        if (block is ImageBlock ib)
        {
            _selectedBlock = ib;
            CollapseSelectionToCaret();
            BuildImageMenu(items, ib);
        }
        else if (CellImageAtPoint(point) is { } cellImg)
        {
            // A block image inside a table cell: GetBlockAtPoint returns the enclosing table, so
            // detect the image via its rendered rect and give it the same image menu as a top-level one.
            _selectedBlock = cellImg;
            CollapseSelectionToCaret();
            BuildImageMenu(items, cellImg);
        }
        else if (block is TableBlock tbk)
        {
            _selectedBlock = null;
            var tp = GetPositionFromPoint(point);
            _caretPosition = tp;
            if (!hasSelection) CollapseSelectionToCaret();
            // The table is "selected as a structure" when in cell-selection mode, when the whole table
            // carries the block caret, or when the drag selection spans cells. In those cases show the
            // table-structure menu. Otherwise the user is editing inside a cell (bare caret or text within
            // one cell) -> text-formatting menu with the table ops tucked into a "Table" submenu.
            bool tableStructureMode = (_cellSelMode && _cellSelTable == tbk)
                || ReferenceEquals(_caretBlock, tbk)
                || (hasSelection && SelectedCellRange(tbk) != null);
            if (tableStructureMode)
                BuildTableMenu(items, tbk, tp.Paragraph, hasSelection);
            else
                // Editing inside a cell: same caret menu as a top-level paragraph, with the table ops in a
                // submenu. Target the INNERMOST table the caret is in (a nested table), not the
                // top-level one GetBlockAtPoint returned, so row/column/merge act on the right table.
                BuildCaretMenu(items, point, hasSelection, ContextMenuTargetTable(point) ?? tbk);
        }
        else
        {
            _selectedBlock = null;
            // A right-click inside an INLINE table's cell lands here: its grid hangs off a paragraph's
            // inlines, so GetBlockAtPoint — top-level blocks only — never sees it and the menu used to
            // come up with no table operations at all. Resolving the target from the hit position covers
            // it, exactly as the block-table branch above does.
            BuildCaretMenu(items, point, hasSelection, ContextMenuTargetTable(point));
        }

        ResetCaretBlink();
        InvalidateVisual();

        if (items.Count == 0) return;
        var menu = NewContextMenu();
        menu.ItemsSource = items;
        _openContextMenu = menu;
        menu.Open(this);
    }

    // Resolve the innermost table from the hit position; top-level block lookup cannot find inline tables.
    private TableBlock? ContextMenuTargetTable(Point point)
        => GetPositionFromPoint(point).Paragraph is { } p ? FindCell(p)?.tb : null;

    private ImageBlock? CellImageAtPoint(Point p)
    {
        foreach (var ci in _cellImageRects)
            if (ci.rect.Contains(p)) return ci.img;
        return null;
    }

    // The caret-position menu (inline-image / hyperlink / text), shared by top-level paragraphs and
    // table cells so the two stay identical. `cellTable` non-null means the caret is inside that table's
    // cell: BuildTextMenu then drops the table-insert picker and appends a "Table" submenu.
    private void BuildCaretMenu(List<Control> items, Point point, bool hasSelection, TableBlock? cellTable)
    {
        var tp = GetPositionFromPoint(point);
        var inlineImg = !hasSelection && tp.Paragraph != null ? InlineImageAt(tp.Paragraph, tp.Offset) : null;
        if (!hasSelection)
        {
            _caretPosition = tp;
            CollapseSelectionToCaret();
        }
        if (inlineImg != null && tp.Paragraph != null)
        {
            _selectedInline = (tp.Paragraph, inlineImg);
            BuildInlineImageMenu(items, tp.Paragraph, inlineImg);
        }
        else
        {
            _selectedInline = null;
            // With a selection it's all text: link items belong to a plain right-click on a link.
            var link = hasSelection ? null : GetLinkRunAtPoint(point);
            if (link != null && !string.IsNullOrEmpty(link.NavigateUri))
                BuildLinkMenu(items, hasSelection, link);
            else
            {
                if (!hasSelection && tp.Paragraph != null) AddSpellingItems(items, tp.Paragraph, tp.Offset);
                BuildTextMenu(items, hasSelection, link, cellTable);
            }
        }
    }

    private void AddClipboardItems(List<Control> items, bool hasSelection)
    {
        items.Add(CutItem(hasSelection));
        items.Add(CopyItem(hasSelection));
        items.Add(PasteItem());
        items.Add(DeleteItem(hasSelection));
    }

    private MenuItem CutItem(bool hasSelection) => Mi(Loc("Cut"), () =>
    {
        if (Document != null) PushUndo();
        CopySelectionToClipboard();
        DeleteSelection();
        InvalidateVisual();
    }, hasSelection, RichEditorIcon.Cut, RichEditorShortcuts.Gesture(ShortcutId.Cut));

    private MenuItem CopyItem(bool hasSelection) =>
        Mi(Loc("Copy"), CopySelectionToClipboard, hasSelection, RichEditorIcon.Copy, RichEditorShortcuts.Gesture(ShortcutId.Copy));

    private MenuItem PasteItem() =>
        Mi(Loc("Paste"), () => { _ = PasteFromClipboardAsync(); }, icon: RichEditorIcon.Paste, gesture: RichEditorShortcuts.Gesture(ShortcutId.Paste));

    private MenuItem DeleteItem(bool hasSelection) => Mi(Loc("Delete"), () =>
    {
        if (Document != null) PushUndo();
        DeleteSelection();
        InvalidateVisual();
    }, hasSelection, RichEditorIcon.Delete);

    private MenuItem AlignSub(CaretFormat fmt) => Sub(Loc("Alignment"),
        RadioItem(Loc("AlignLeft"), "ctxAlign", fmt.Align == TextAlignment.Left, () => SetTextAlignment(TextAlignment.Left), RichEditorShortcuts.Gesture(ShortcutId.AlignLeft)),
        RadioItem(Loc("AlignCenter"), "ctxAlign", fmt.Align == TextAlignment.Center, () => SetTextAlignment(TextAlignment.Center), RichEditorShortcuts.Gesture(ShortcutId.AlignCenter)),
        RadioItem(Loc("AlignRight"), "ctxAlign", fmt.Align == TextAlignment.Right, () => SetTextAlignment(TextAlignment.Right), RichEditorShortcuts.Gesture(ShortcutId.AlignRight)),
        RadioItem(Loc("AlignJustify"), "ctxAlign", fmt.Align == TextAlignment.Justify, () => SetTextAlignment(TextAlignment.Justify), RichEditorShortcuts.Gesture(ShortcutId.AlignJustify)));

    // The three spacings that have shortcuts; unset spacing counts as single.
    private MenuItem SpacingSub(CaretFormat fmt)
    {
        var current = double.IsNaN(fmt.LineSpacing) || fmt.LineSpacing <= 1 ? 1.0 : fmt.LineSpacing;
        MenuItem Item(double spacing, ShortcutId shortcut) => RadioItem(spacing.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture),
            "ctxSpacing", Math.Abs(current - spacing) < 0.01, () => SetLineSpacing(spacing), RichEditorShortcuts.Gesture(shortcut));
        var mi = Sub(Loc("LineSpacing"), Item(1.0, ShortcutId.LineSpacingSingle), Item(1.5, ShortcutId.LineSpacingOneHalf), Item(2.0, ShortcutId.LineSpacingDouble));
        if (RichEditorIcons.TryCreate(RichEditorIcon.LineSpacing) is { } ic) mi.Icon = ic;
        return mi;
    }

    // Same palette as the toolbar's pickers.
    private MenuItem ColorSub(bool highlight)
    {
        var grid = new Avalonia.Controls.Primitives.UniformGrid { Columns = 8 };
        foreach (var hex in RichEditorToolbar.Palette)
        {
            if (!Color.TryParse(hex, out var color)) continue;
            var swatch = new Border
            {
                Width = 18, Height = 18, Margin = new Thickness(1), Background = new SolidColorBrush(color),
                [!Border.BorderBrushProperty] = new DynamicResourceExtension("SystemControlForegroundBaseLowBrush"), BorderThickness = new Thickness(1),
            };
            ToolTip.SetTip(swatch, hex);
            swatch.PointerPressed += (_, _) =>
            {
                if (highlight) SetHighlight(new SolidColorBrush(color));
                else SetForeground(new SolidColorBrush(color));
                _openContextMenu?.Close();
            };
            grid.Children.Add(swatch);
        }
        var children = new List<Control> { new Border { Padding = new Thickness(8, 6), Child = grid } };
        if (highlight) children.Add(Mi(Loc("NoHighlight"), () => SetHighlight(null)));
        var mi = Sub(Loc(highlight ? "Highlight" : "TextColor"), children.ToArray());
        if (RichEditorIcons.TryCreate(highlight ? RichEditorIcon.Highlight : RichEditorIcon.TextColor) is { } ic) mi.Icon = ic;
        return mi;
    }

    private MenuItem CharacterFormatSub(CaretFormat fmt, bool hasSelection) => Sub(Loc("CharacterFormat"),
        CheckItem(Loc("Bold"), fmt.Bold, ToggleBold, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Bold)),
        CheckItem(Loc("Italic"), fmt.Italic, ToggleItalic, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Italic)),
        CheckItem(Loc("Underline"), fmt.Underline, ToggleUnderline, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Underline)),
        CheckItem(Loc("Strikethrough"), fmt.Strike, ToggleStrikethrough, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Strikethrough)),
        new Separator(),
        Mi(Loc("FontSizeIncrease"), IncreaseFontSize, true, RichEditorIcon.FontSizeIncrease, RichEditorShortcuts.Gesture(ShortcutId.FontLarger)),
        Mi(Loc("FontSizeDecrease"), DecreaseFontSize, true, RichEditorIcon.FontSizeDecrease, RichEditorShortcuts.Gesture(ShortcutId.FontSmaller)),
        new Separator(),
        Mi(Loc("ClearFormatting"), ClearFormatting, hasSelection, RichEditorIcon.ClearFormatting));

    private MenuItem BuildParagraphFormatSub(CaretFormat fmt)
    {
        var children = new List<Control>
        {
            RadioItem(Loc("AlignLeft"), "ctxAlign", fmt.Align == TextAlignment.Left, () => SetTextAlignment(TextAlignment.Left), RichEditorShortcuts.Gesture(ShortcutId.AlignLeft)),
            RadioItem(Loc("AlignCenter"), "ctxAlign", fmt.Align == TextAlignment.Center, () => SetTextAlignment(TextAlignment.Center), RichEditorShortcuts.Gesture(ShortcutId.AlignCenter)),
            RadioItem(Loc("AlignRight"), "ctxAlign", fmt.Align == TextAlignment.Right, () => SetTextAlignment(TextAlignment.Right), RichEditorShortcuts.Gesture(ShortcutId.AlignRight)),
            RadioItem(Loc("AlignJustify"), "ctxAlign", fmt.Align == TextAlignment.Justify, () => SetTextAlignment(TextAlignment.Justify), RichEditorShortcuts.Gesture(ShortcutId.AlignJustify)),
            new Separator(),
            Mi(Loc("IndentIncrease"), () => Indent(20), true, RichEditorIcon.IndentIncrease, RichEditorShortcuts.Gesture(ShortcutId.IndentIncrease)),
            Mi(Loc("IndentDecrease"), () => Indent(-20), true, RichEditorIcon.IndentDecrease, RichEditorShortcuts.Gesture(ShortcutId.IndentDecrease)),
        };
        // Margin (top-level paragraphs only — cell paragraphs lay out inside the cell).
        if (_caretPosition.Paragraph is { } mp && Document != null && Document.Blocks.IndexOf(mp) >= 0)
        {
            children.Add(new Separator());
            children.Add(MarginMenu(mp));
        }
        return Sub(Loc("ParagraphFormat"), children.ToArray());
    }

    private MenuItem ListSub(CaretFormat fmt) => Sub(Loc("List"),
        CheckItem(Loc("BulletList"), fmt.List == ListKind.Bullet, ToggleBullet, gesture: RichEditorShortcuts.Gesture(ShortcutId.BulletList)),
        Sub(Loc("BulletStyle"),
            Mi("•", () => SetListStyle(ListMarkerStyle.Disc)),
            Mi("◦", () => SetListStyle(ListMarkerStyle.Circle)),
            Mi("▪", () => SetListStyle(ListMarkerStyle.Square)),
            Mi("–", () => SetListStyle(ListMarkerStyle.Dash))),
        CheckItem(Loc("NumberedList"), fmt.List == ListKind.Ordered, ToggleNumbering),
        Sub(Loc("NumberStyle"),
            Mi("1.", () => SetListStyle(ListMarkerStyle.Decimal)),
            Mi("1)", () => SetListStyle(ListMarkerStyle.DecimalParen)),
            Mi("a)", () => SetListStyle(ListMarkerStyle.LowerAlpha)),
            Mi("A)", () => SetListStyle(ListMarkerStyle.UpperAlpha)),
            Mi("i)", () => SetListStyle(ListMarkerStyle.LowerRoman))));

    private MenuItem HeadingSub(CaretFormat fmt) => Sub(Loc("Heading"),
        HeadingRadio(Loc("Heading1"), 1, fmt.Heading), HeadingRadio(Loc("Heading2"), 2, fmt.Heading),
        HeadingRadio(Loc("Heading3"), 3, fmt.Heading), HeadingRadio(Loc("Heading4"), 4, fmt.Heading),
        HeadingRadio(Loc("Heading5"), 5, fmt.Heading), HeadingRadio(Loc("Heading6"), 6, fmt.Heading),
        new Separator(),
        HeadingRadio(Loc("BodyText"), 0, fmt.Heading));

    private MenuItem HeadingRadio(string header, int level, int current)
    {
        // Heading1..6 are consecutive enum values; level 0 = body text.
        var sc = level == 0 ? ShortcutId.BodyText : (ShortcutId)((int)ShortcutId.Heading1 + level - 1);
        return RadioItem(header, "ctxHeading", current == level, () => SetHeading(level), RichEditorShortcuts.Gesture(sc));
    }

    public void InsertDivider()
    {
        if (Document == null) return;
        PushUndo();
        InsertBlockAtCaret(new DividerBlock());
        InvalidateVisual();
    }

    // Cell text uses the normal text menu plus operations on its enclosing table.
    private void BuildTextMenu(List<Control> items, bool hasSelection, Run? link, TableBlock? cellTable = null)
    {
        var fmt = GetCaretFormat();
        var seen = new HashSet<string>();
        foreach (var id in TextMenuItems ?? DefaultTextMenuItems)
        {
            if (id == MenuSeparatorItem) { items.Add(new Separator()); continue; }
            if (!seen.Add(id)) continue;
            switch (id)
            {
                case "cut": items.Add(CutItem(hasSelection)); break;
                case "copy": items.Add(CopyItem(hasSelection)); break;
                case "paste": items.Add(PasteItem()); break;
                case "pastetext": items.Add(Mi(Loc("PasteAsText"), () => { _ = PastePlainTextAsync(); }, icon: RichEditorIcon.Paste, gesture: RichEditorShortcuts.Gesture(ShortcutId.PastePlain))); break;
                case "pastecode": items.Add(Mi(Loc("PasteAsCode"), () => { _ = PasteAsCodeAsync(); }, icon: RichEditorIcon.CodeBlock, gesture: RichEditorShortcuts.Gesture(ShortcutId.PasteCode))); break;
                case "code": if (_caretPosition.Paragraph?.Parent is FlowDocument) items.Add(CheckItem(Loc("CodeBlock"), fmt.Code, ToggleCodeBlock, gesture: RichEditorShortcuts.Gesture(ShortcutId.CodeBlock))); break;
                case "delete": items.Add(DeleteItem(hasSelection)); break;
                case "bold": items.Add(CheckItem(Loc("Bold"), fmt.Bold, ToggleBold, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Bold))); break;
                case "italic": items.Add(CheckItem(Loc("Italic"), fmt.Italic, ToggleItalic, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Italic))); break;
                case "underline": items.Add(CheckItem(Loc("Underline"), fmt.Underline, ToggleUnderline, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Underline))); break;
                case "strike": items.Add(CheckItem(Loc("Strikethrough"), fmt.Strike, ToggleStrikethrough, hasSelection, RichEditorShortcuts.Gesture(ShortcutId.Strikethrough))); break;
                case "clear": items.Add(Mi(Loc("ClearFormatting"), ClearFormatting, hasSelection, RichEditorIcon.ClearFormatting)); break;
                case "color": items.Add(ColorSub(highlight: false)); break;
                case "highlight": items.Add(ColorSub(highlight: true)); break;
                case "charformat": items.Add(CharacterFormatSub(fmt, hasSelection)); break;
                case "paraformat": items.Add(BuildParagraphFormatSub(fmt)); break;
                case "list": items.Add(ListSub(fmt)); break;
                case "heading": items.Add(HeadingSub(fmt)); break;
                case "bullets": items.Add(CheckItem(Loc("BulletList"), fmt.List == ListKind.Bullet, ToggleBullet, gesture: RichEditorShortcuts.Gesture(ShortcutId.BulletList))); break;
                case "numbers": items.Add(CheckItem(Loc("NumberedList"), fmt.List == ListKind.Ordered, ToggleNumbering)); break;
                case "align": items.Add(AlignSub(fmt)); break;
                case "indent": items.Add(Mi(Loc("IndentIncrease"), () => Indent(20), true, RichEditorIcon.IndentIncrease, RichEditorShortcuts.Gesture(ShortcutId.IndentIncrease))); break;
                case "outdent": items.Add(Mi(Loc("IndentDecrease"), () => Indent(-20), true, RichEditorIcon.IndentDecrease, RichEditorShortcuts.Gesture(ShortcutId.IndentDecrease))); break;
                case "spacing": items.Add(SpacingSub(fmt)); break;
                case "link":
                    if (link != null && !string.IsNullOrEmpty(link.NavigateUri))
                    {
                        items.Add(Mi(Loc("OpenLink"), () => OpenUrl(link.NavigateUri!), icon: RichEditorIcon.OpenLink));
                        items.Add(Mi(Loc("EditLink"), () => { _ = EditHyperlinkAsync(link.NavigateUri, link); }, icon: RichEditorIcon.EditLink));
                        items.Add(Mi(Loc("RemoveLink"), () => SetHyperlink(null, link), icon: RichEditorIcon.RemoveLink));
                    }
                    else
                        items.Add(Mi(Loc("InsertLink"), () => { _ = EditHyperlinkAsync(null, null); }, _caretPosition.Paragraph != null, RichEditorIcon.InsertLink, RichEditorShortcuts.Gesture(ShortcutId.InsertLink)));
                    break;
                // Page view always wraps, so the toggle would do nothing there.
                case "wrap": if (!IsPaged) items.Add(CheckItem(Loc("WordWrap"), WordWrap, () => WordWrap = !WordWrap)); break;
                case "selectall": items.Add(Mi(Loc("SelectAll"), SelectAll, icon: RichEditorIcon.SelectAll, gesture: RichEditorShortcuts.Gesture(ShortcutId.SelectAll))); break;
                case "undo": items.Add(Mi(Loc("Undo"), DoUndo, CanUndo, RichEditorIcon.Undo, RichEditorShortcuts.Gesture(ShortcutId.Undo))); break;
                case "redo": items.Add(Mi(Loc("Redo"), DoRedo, CanRedo, RichEditorIcon.Redo, RichEditorShortcuts.Gesture(ShortcutId.Redo))); break;
                case "table": if (AllowTables) items.Add(BuildInsertTableMenu()); break;
                case "image": if (AllowImages) items.Add(Mi(Loc("InsertImage"), () => { _ = InsertImageFromFileAsync(); }, icon: RichEditorIcon.InsertImage)); break;
                case "divider": if (AllowTables || AllowImages) items.Add(Mi(Loc("InsertDivider"), InsertDivider, icon: RichEditorIcon.InsertDivider)); break;
                // Only inside a table cell.
                case "tableops":
                    if (cellTable != null)
                    {
                        var tableItems = new List<Control>();
                        AddTableStructureItems(tableItems, cellTable, _caretPosition.Paragraph, hasSelection);
                        items.Add(Sub(Loc("TableOps"), tableItems.ToArray()));
                    }
                    break;
                default:
                    if (HostTextMenuItems.TryGetValue(id, out var host)) items.Add(Mi(host.Label, host.Action));
                    break;
            }
        }
        if (TextMenuPinnedItems?.Invoke() is { } pinned)
        {
            items.Add(new Separator());
            items.AddRange(pinned);
        }
        // Items that didn't apply here can leave separators doubled up or at either end.
        for (int i = items.Count - 1; i >= 0; i--)
            if (items[i] is Separator && (i == 0 || i == items.Count - 1 || items[i - 1] is Separator))
                items.RemoveAt(i);
    }

    /// <summary>The separator id in <see cref="TextMenuItems"/>.</summary>
    public const string MenuSeparatorItem = "|";

    /// <summary>Item ids for the text right-click menu, in order, with <see cref="MenuSeparatorItem"/> for a
    /// divider. Unknown ids are skipped. Null uses <see cref="DefaultTextMenuItems"/>. Image, link and
    /// table-structure menus are not affected.</summary>
    public IReadOnlyList<string>? TextMenuItems { get; set; }

    /// <summary>The built-in text menu, slim or full depending on <see cref="ShowFormattingMenu"/>.</summary>
    public IReadOnlyList<string> DefaultTextMenuItems => ShowFormattingMenu
        ? ["cut", "copy", "paste", "delete", "|", "charformat", "paraformat", "list", "heading", "|", "link", "|", "wrap",
           "|", "selectall", "undo", "redo", "|", "table", "image", "divider", "|", "tableops"]
        : ["cut", "copy", "paste", "selectall", "|", "wrap", "clear"];

    /// <summary>Every item id the text menu can show, separator excluded.</summary>
    public IReadOnlyList<string> AvailableTextMenuItems
    {
        get
        {
            var ids = new List<string> { "cut", "copy", "paste", "pastetext", "pastecode", "delete", "bold", "italic", "underline", "strike", "clear",
                "color", "highlight", "list", "heading",
                "bullets", "numbers", "align", "indent", "outdent", "spacing",
                "link", "wrap", "code", "selectall", "undo", "redo" };
            if (AllowTables) ids.Add("table");
            if (AllowImages) ids.Add("image");
            if (AllowTables || AllowImages) ids.Add("divider");
            ids.Add("tableops");
            ids.AddRange(HostTextMenuItems.Keys);
            return ids;
        }
    }

    /// <summary>A readable name for a text menu item id.</summary>
    public string TextMenuItemLabel(string id) => id switch
    {
        MenuSeparatorItem => "── Separator ──",
        "cut" => Loc("Cut"),
        "copy" => Loc("Copy"),
        "paste" => Loc("Paste"),
        "pastetext" => Loc("PasteAsText"),
        "pastecode" => Loc("PasteAsCode"),
        "code" => Loc("CodeBlock"),
        "delete" => Loc("Delete"),
        "bold" => Loc("Bold"),
        "italic" => Loc("Italic"),
        "underline" => Loc("Underline"),
        "strike" => Loc("Strikethrough"),
        "clear" => Loc("ClearFormatting"),
        "color" => Loc("TextColor") + " ▸",
        "highlight" => Loc("Highlight") + " ▸",
        "charformat" => Loc("CharacterFormat") + " ▸",
        "paraformat" => Loc("ParagraphFormat") + " ▸",
        "list" => Loc("List") + " ▸",
        "heading" => Loc("Heading") + " ▸",
        "bullets" => Loc("BulletList"),
        "numbers" => Loc("NumberedList"),
        "align" => Loc("Alignment") + " ▸",
        "indent" => Loc("IndentIncrease"),
        "outdent" => Loc("IndentDecrease"),
        "spacing" => Loc("LineSpacing") + " ▸",
        "link" => Loc("InsertLink").TrimEnd('.'),
        "wrap" => Loc("WordWrap"),
        "selectall" => Loc("SelectAll"),
        "undo" => Loc("Undo"),
        "redo" => Loc("Redo"),
        "table" => Loc("InsertTable") + " ▸",
        "image" => Loc("InsertImage"),
        "divider" => Loc("InsertDivider"),
        "tableops" => Loc("TableOps") + " ▸ (in tables)",
        _ => HostTextMenuItems.TryGetValue(id, out var host) ? host.Label : id,
    };

    /// <summary>Host items the text menu can show by id; list an id in <see cref="TextMenuItems"/> to show it.</summary>
    public Dictionary<string, (string Label, Action Action)> HostTextMenuItems { get; } = new();

    /// <summary>Host items always shown at the end of the text right-click menu.</summary>
    public Func<IEnumerable<Control>?>? TextMenuPinnedItems { get; set; }

    private void BuildImageMenu(List<Control> items, ImageBlock img)
    {
        items.Add(Mi(Loc("Copy"), () => { _ = CopyImageToClipboardAsync(img.RawBytes, img.Image, inline: false, img.Width, img.Height); }, img.RawBytes != null || img.Image != null, RichEditorIcon.Copy, RichEditorShortcuts.Gesture(ShortcutId.Copy)));
        // A read-only image menu exposes Copy only; the generic text menu cannot copy the selected image.
        if (IsReadOnly) return;
        // BrainPending: size, inline, margin and replace are left out of the menu.
        items.Add(Mi(Loc("SaveImageAs"), () => { _ = SaveImageAsync(img); }, img.Image != null, RichEditorIcon.SaveImageAs));
        items.Add(new Separator());
        items.Add(Mi(Loc("Delete"), () => DeleteBlock(img), icon: RichEditorIcon.Delete));
    }

    /// <summary>Lets the host replace a link's right-click items (e.g. for its own link schemes).
    /// Return null to keep the editor's link items.</summary>
    public Func<string, IEnumerable<MenuItem>?>? LinkMenuItems { get; set; }

    private void BuildLinkMenu(List<Control> items, bool hasSelection, Run link)
    {
        if (LinkMenuItems?.Invoke(link.NavigateUri!) is { } own)
        {
            items.AddRange(own);
            return;
        }
        items.Add(Mi(Loc("OpenLink"), () => OpenUrl(link.NavigateUri!), icon: RichEditorIcon.OpenLink));
        items.Add(Mi(Loc("EditLink"), () => { _ = EditHyperlinkAsync(link.NavigateUri, link); }, icon: RichEditorIcon.EditLink));
        items.Add(Mi(Loc("RemoveLink"), () => SetHyperlink(null, link), icon: RichEditorIcon.RemoveLink));
        items.Add(Mi(Loc("CopyLink"), () =>
        {
            if (link.NavigateUri != null) TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(link.NavigateUri);
        }, !string.IsNullOrEmpty(link.NavigateUri), RichEditorIcon.CopyLink));
    }

    private void BuildInlineImageMenu(List<Control> items, Paragraph p, InlineImage img)
    {
        items.Add(Mi(Loc("Copy"), () => { _ = CopyImageToClipboardAsync(img.RawBytes, img.Image, inline: true, img.Width, img.Height); }, img.RawBytes != null || img.Image != null, RichEditorIcon.Copy, RichEditorShortcuts.Gesture(ShortcutId.Copy)));
        if (IsReadOnly) return;
        // BrainPending: size, inline and replace are left out of the menu.
        items.Add(Mi(Loc("SaveImageAs"), () => { _ = SaveBitmapAsync(img.Image); }, img.Image != null, RichEditorIcon.SaveImageAs));
        items.Add(new Separator());
        items.Add(Mi(Loc("Delete"), () => DeleteInlineImage(p, img), icon: RichEditorIcon.Delete));
    }

    private void BuildTableMenu(List<Control> items, TableBlock tb, Paragraph? cell, bool hasSelection)
    {
        AddClipboardItems(items, hasSelection);
        items.Add(new Separator());
        AddTableStructureItems(items, tb, cell, hasSelection);
    }

    private void AddTableStructureItems(List<Control> items, TableBlock tb, Paragraph? cell, bool hasSelection)
    {
        var loc = cell != null ? FindCell(cell) : null;
        int r = loc?.r ?? -1;
        int c = loc?.c ?? -1;
        // Explicit way into cell-selection mode. Dragging across cells is the other one, but that can
        // never produce a ONE-cell block, so without this a single cell couldn't be selected as a unit.
        items.Add(Mi(Loc("SelectCell"), () =>
        {
            if (loc is not { } lc) return;
            var (ar, ac) = lc.tb.AnchorOf(lc.r, lc.c);
            SelectCellAsBlock(lc.tb, lc.tb.Cells[ar][ac]);
        }, loc != null));
        items.Add(new Separator());
        items.Add(Mi(Loc("InsertRowAbove"), () => TableInsertRow(tb, r), r >= 0, RichEditorIcon.InsertRowAbove));
        items.Add(Mi(Loc("InsertRowBelow"), () => TableInsertRow(tb, r + 1), r >= 0, RichEditorIcon.InsertRowBelow));
        items.Add(Mi(Loc("DeleteRow"), () => TableDeleteRow(tb, r), r >= 0 && tb.Rows > 1, RichEditorIcon.DeleteRow));
        items.Add(new Separator());
        items.Add(Mi(Loc("InsertColumnLeft"), () => TableInsertColumn(tb, c), c >= 0, RichEditorIcon.InsertColumnLeft));
        items.Add(Mi(Loc("InsertColumnRight"), () => TableInsertColumn(tb, c + 1), c >= 0, RichEditorIcon.InsertColumnRight));
        items.Add(Mi(Loc("DeleteColumn"), () => TableDeleteColumn(tb, c), c >= 0 && tb.Columns > 1, RichEditorIcon.DeleteColumn));
        items.Add(new Separator());
        var range = SelectedCellRange(tb);
        bool canMerge = range is { } rg && IsCleanRect(tb, rg.r0, rg.c0, rg.r1, rg.c1);
        items.Add(Mi(Loc("MergeCells"), () =>
        {
            if (range is not { } g) return;
            if (Document != null) PushUndo();
            tb.MergeCells(g.r0, g.c0, g.r1, g.c1);
            if (Document != null) UpdateParents(Document);
            FocusCell(tb.Cells[g.r0][g.c0].Para);
            InvalidateVisual();
        }, canMerge, RichEditorIcon.MergeCells));
        bool canUnmerge = r >= 0 && c >= 0 && (tb.SpanOf(r, c).cs > 1 || tb.SpanOf(r, c).rs > 1);
        items.Add(Mi(Loc("UnmergeCells"), () =>
        {
            if (Document != null) PushUndo();
            tb.UnmergeCell(r, c);
            if (Document != null) UpdateParents(Document);
            FocusCell(tb.Cells[r][c].Para);
            InvalidateVisual();
        }, canUnmerge, RichEditorIcon.UnmergeCells));
        items.Add(new Separator());
        items.Add(MarginMenu(tb));
        // HWP-style "treat as character": a top-level block table can become inline; an inline table can
        // promote back to a block (only when its host paragraph is top-level).
        if (tb.Parent is FlowDocument)
        {
            var asChar = new MenuItem { Header = Loc("InlineWithText"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = false };
            asChar.Click += (_, _) => ConvertTableBlockToInline(tb);
            items.Add(asChar);
        }
        else if (tb.Parent is InlineTable itw && itw.Parent is Paragraph itHost)
        {
            var asChar = new MenuItem
            {
                Header = Loc("InlineWithText"),
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = true,
                IsEnabled = Document != null && Document.Blocks.IndexOf(itHost) >= 0,
            };
            asChar.Click += (_, _) => ConvertInlineTableToBlock(itHost, itw);
            items.Add(asChar);
        }
        items.Add(Mi(Loc("DeleteTable"), () =>
        {
            if (tb.Parent is InlineTable it2 && it2.Parent is Paragraph host2) DeleteInlineTable(host2, it2);
            else DeleteBlock(tb);
        }, icon: RichEditorIcon.DeleteTable));
    }
}
