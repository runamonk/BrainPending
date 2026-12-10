# Vendored editor

Source: https://github.com/centwon/AvaloniaRichEditor
Version: 1.2.1, commit `837242c5769407dbabd3b6c201409fb586d05905`.
Licence: MIT; see LICENSE and THIRD-PARTY-NOTICES.md.

The library is built from pinned source because its released RTF formatter drops
hyperlink destinations, font families on read, and text highlighting. Brain Pending
requires those properties to survive reopening a note.

Local changes:
- List markers align with the text baseline, including custom line spacing and table cells.
- Tab at the start of a paragraph applies paragraph indentation so wrapped lines align.
  Tab within text still inserts spaces; Shift+Tab removes spaces or outdents.
- Reopening RTF converts leading tabs and groups of four spaces from older Tab presses
  to paragraph indentation, retaining their measured width so existing notes wrap correctly.
- Simplified project file for local builds; Avalonia pinned to 12.1.3.
- RTF formatter: standard hyperlink fields, font table reading, highlight colour
  read/write, scoped character state, paragraph alignment, indentation, headings,
  margins, and line spacing.
- Formatting toolbar: expose insert/edit hyperlink and clear-formatting actions.
- Opt-in `Compact` toolbar layout puts common character controls, lists, image insertion,
  and table insertion directly in the wrapping toolbar, with no overflow menu.
- Theme-aware toolbar icons, popup surfaces and status text; transparent toolbar
  and status backgrounds inherit the application's canvas.
- Opt-in `UseThemeColors` lightens dark document ink for a dark canvas at render
  time, without modifying RTF formatting. Explicit text highlights and paper mode
  retain their original ink colours.
- Configurable `ThemeForeground` lets the host match document text and caret to
  its theme without changing the saved document.

Regression coverage lives in tests/BrainPending.Tests/EditorTests.cs. Review these
patches before updating upstream; do not replace this project with the unpatched
NuGet package without passing the persistence tests.

- Toolbar dividers, control outlines, and popup borders use dynamic theme brushes instead of fixed gray colors.
- Link tooltips prefer above the hovered text, flip below at screen edges, and stay hidden
  while the editor context menu is open.
- Tooltip anchors use window coordinates so editor offsets do not displace them into the sidebar.
- Clipboard paragraph fragments retain all spacing properties; pasted boundary paragraphs use
  source formatting when appropriate, and single-paragraph pastes do not add a trailing line.
  RTF explicitly writes zero paragraph spacing so it survives clipboard and save/reopen round trips.
- HTML paste leaves default link ink unset so it follows LinkForeground; themed rendering also
  recognizes legacy blue link ink. Explicit custom link colours remain supported.
- Images show text-selection overlays and allow drag selection from/through the image.
  Mixed clipboard selections include HTML and RTF with embedded pictures, and trim boundary
  paragraphs instead of copying unselected text. Selections within a cell retain block images.
- `LinkHandler` lets the app handle notebook attachment links before the editor's
  normal HTTP/HTTPS-only launcher. Other local/custom schemes remain blocked.
- `FileDropHandler` lets the app take dropped files (as attachments) before the editor's
  image-only drop, and says whether Shift was held.
- `LinkMenuItems` lets the app replace a link's right-click items (attachment open/save/delete).
- Image right-click menus drop Size, Inline with Text, Margin and Replace Image.
- ↑ from a top-level paragraph aims at the bottom of the block above instead of a fixed 20px step,
  which skipped empty lines shorter than 20px. Hit testing also gives a shared paragraph edge to
  the lower paragraph.
- `WordWrap` (default on) lets top-level paragraphs run unwrapped with horizontal scrolling in the
  continuous layout; page view and table cells always wrap. Toggled by a toolbar button
  (`RichEditorIcon.WordWrap`) and a Word Wrap check item in the text right-click menu.
- `RemoveLinkedText(uri)` removes an attachment link (and its emptied paragraph) as one undo step.
- Regex find highlight (`SetFindHighlight(Regex?)`), `SelectFindMatch` and static
  `ParagraphTexts` support searching inside thoughts with whole-word and regex options.
- Code blocks: `Paragraph.IsCode` marks a paragraph as code (monospace, shaded, lines split by
  soft `\n`). Enter keeps the line's indent, Tab/Shift+Tab indent lines with spaces, and leading
  whitespace is never converted to paragraph indent. `CodeWrap` (default off) chooses wrapping
  with a continuation mark; otherwise long lines scroll inside the block (Shift+wheel, a
  draggable bar, and the caret pulls the scroll along). RTF writes the private `{\*\arcode}`
  marker, HTML writes and reads `<pre>`, JSON stores `IsCode`. `ToggleCodeBlock`,
  `InsertCodeBlock` and `PasteAsCodeAsync` (Ctrl+Alt+C / Ctrl+Alt+V) are public. `CodeLineNumbers`
  (default on) adds a fixed line-number gutter; Ctrl+A in a code block selects the block first.
  `CodeMaxLines` cuts tall blocks to that many lines (0 = all) and they scroll up/down (wheel with
  hand-off to the page at either end, a draggable bar, caret follow; arrow keys enter at the
  first/last line). `Paragraph.CodeMaxLines` is a block's own limit from its resize grip: >0 lines,
  0 follows the editor, <0 always full. Saved as `{\*\arcodeN}`, JSON, and `data-are-lines`.
  Page view always shows every line.
- Toolbar `ActiveBackground` sets the background of toggle buttons that are on (Bold, Word Wrap, …);
  the default is the original slate blue, and Brain Pending binds it to the theme's selection color.
- The link dialog opens with the URL box focused and its text selected, ready for a paste.
- `CodeBarBrush` colors the code block scroll bars and resize grip (default a translucent gray).
- HTML paste: when every top-level block shares one inlined `background-color` (a browser copy
  carries the page's computed colors), that background, the shared text color and near-grey
  cell shading are dropped. Paste only; loading HTML is unchanged. `font-size` in em/rem/% keeps
  the inherited size instead of being read as px.
- HTML paste: a table without `<col>` widths is sized like a browser's auto layout (columns
  grow to their text, wrap down to their longest word, capped at the editor width) instead
  of flat 100px columns.
- HTML paste: CSS block margins (px, pt, em, rem, %) become the editor's own spacing marker,
  collapsed between neighbours as in CSS and scaled from a 16px browser body to the 10pt editor
  body. Paste only; loading HTML still ignores foreign margins.
- Markdown paste (`AllowMarkdownPaste`, default on): a plain-text-only clipboard that is clearly
  Markdown (a code fence pair, a pipe table, or two kinds of heading/list/bold/link/code/quote over
  2+ lines) converts through Markdig (raw HTML disabled) and the HTML paste path. Adds the Markdig
  package (BSD 2-Clause). HTML `<th>` cells are bold unless their style says otherwise.
- Spell checking (`Spelling`, an `IRichEditorSpelling` the host supplies; null = off). Painted
  paragraphs are checked on a background thread, never while painting, and cached until their
  text changes. (The Windows checker is COM; calling it mid-paint pumped messages and stopped the
  window from ever redrawing.) Misspellings get a wavy red line on the text baseline (screen only).
  Code blocks and link text are skipped, and the word under the caret isn't marked until the caret
  leaves it. Right-clicking a misspelled word puts up to five suggestions, Add to Dictionary and
  Ignore at the top of the text menu; added or ignored words stop showing at once.
  `SpellingErrors(p)` (known results; queues a check) and `ForgetSpelling()` are public.
