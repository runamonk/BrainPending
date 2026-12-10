# Brain Pending

![Brain Pending icon](src/BrainPending/Assets/BrainPending.png)

**A place for thoughts still loading.**

A portable note-taking app built with C# / .NET 10 and Avalonia. No WPF, WinForms,
browser shell, or paid editor components.

## Screenshots

![Brain Pending in the Dracula dark theme, with a project note open](docs/screenshots/dark.png)

*Dracula dark theme: a cluster's thoughts on the left, and a thought with headings, lists, a table and a link.*

![Brain Pending in the default light theme, with clusters and a pinned thought in the sidebar](docs/screenshots/light.png)

*Default light theme: clusters are folders, thoughts are `.rtf` files, and pinned thoughts stay on top.*

![Brain Pending with the sidebar collapsed to a narrow toolbar](docs/screenshots/compact.png)

*Unpin the sidebar to collapse it to a narrow toolbar and give the editor the room.*

## Run in VS Code

Install the .NET 10 SDK and Microsoft's C# extension (C# Dev Kit is recommended).
Open this folder, select **Brain Pending** in Run and Debug, and press **F5**.
The workspace recommends the optional Avalonia extension for XAML editing.

Or run from a terminal:

```powershell
dotnet run --project src/BrainPending -- --brain ./Brain
```

## What works

- Two primary panels, no tabs. Clusters and thoughts share the left panel. Clusters are folders on disk.
- Use the pin at the right end of the left panel's toolbar to auto-hide the panel;
  click the mini sidebar’s toggle to reveal it over the editor, or use Ctrl+Shift+F.
  Escape hides it again and returns to the open thought.
  Pin it again to keep it visible. The pin preference is remembered across launches.
- Nested folders, sliding folder navigation, an Up entry, and brain-home button.
- Individual `.rtf` files in real folders.
- Unpin the sidebar to keep a narrow vertical toolbar. Click its top button
  to toggle the note list. Home and Pin stay below search in the expanded pane;
  its other actions appear there only while pinned.
- Formatting toolbar: fonts, size, bold/italic/underline/strike, colours,
  highlighting, links, bulleted and numbered lists, image insertion, and table insertion.
  Controls wrap onto another row when needed; there is no overflow menu.
- Image insertion, clipboard images, and resize handles. Click an image to select
  it; drag its corner to resize while retaining its proportions.
- **Attach file…** copies files into brain storage and inserts attachment links.
  Follow a link to see its filename and size, **Open copy**, or **Save As…**.
  Opening a copy never changes the stored original. Programs and scripts ask for
  confirmation before opening, and downloaded files keep Windows' downloaded-file warning.
- Insert/edit links from the toolbar; right-click an existing link to edit/remove
  it. Select text before inserting a link to use that text as the label.
- Spelling is checked as you type with the Windows spell checker, in your Windows
  language and dictionary. Right-click a word with a red underline for suggestions,
  Add to Dictionary or Ignore. Code blocks and links aren't checked. Turn it off
  under Settings > Editor.
- Autosave after a short typing pause; save on note switch and close.
- If a thought cannot be saved (for example, the drive holding the brain is disconnected), the
  latest edits are kept in `%LOCALAPPDATA%/BrainPending/recovery` and the app can still close.
  They are restored the next time that brain opens; a thought that changed meanwhile
  gets a conflict copy instead of being overwritten.
- Search note/folder titles recursively in the current folder (Ctrl+Shift+F).
- Quick switch (Ctrl+Shift+O) searches thoughts and clusters across the brain,
  with the previous thought selected first. Open a cluster, then use Ctrl+N to
  add a thought there. Thought bubbles and connected nodes distinguish the two.
- Search inside thoughts (Ctrl+Shift+G) opens a separate window that stays open while you
  open matches. Search the current cluster or the whole brain, with match case, whole word
  and regex options. Results are grouped by thought; expand one with + to preview each match
  with adjustable context lines. Options and window placement are remembered.
  The last 10 searches are in the search box's dropdown (Alt+Down). Reopening the window
  brings back the last search and selected result.
- Ctrl+F opens a slide-down find panel above the editor and focuses its input.
  Matches are highlighted as you type, with a match counter. F3 / Shift+F3
  (or Enter / Shift+Enter in the input) move between matches with wrap-around;
  Escape closes the panel and clears the highlights.
- Right-click entries to rename, move to parent, move to another cluster,
  or delete to recoverable trash. Shift+F10 opens the menu for a selected entry.
- Pin notes from their right-click menu to keep them above other entries. Pins
  are saved in the brain and follow notes when renamed or moved in the app.
- Move to cluster uses an in-app cluster browser with Home, Up, and Move here;
  destinations stay inside the brain.
- Trash is a protected brain folder. Deleted notes and folders stay browsable
  and editable there; move them out to recover them. Deleting from Trash sends
  the item to the Windows Recycle Bin. Trash itself cannot be renamed, moved or deleted.
- Light/dark themes.
- Bottom status bar includes the current brain as a split button: click the
  path to browse, or the arrow for the ten most recently opened brains,
  remembered between sessions. The color theme button sits alongside save status.
- Each recent brain has a trashcan button to remove it from the menu without
  deleting its files or changing the currently open brain.
- Dark mode uses the Dracula palette, including the editor, toolbar, dialogs,
  cyan folder icons, purple accents and muted selection backgrounds.
  Dark document ink is lightened for display without changing saved RTF colours.
- Main-window size, position and maximized state are remembered on close and
  restored within an available monitor.
- Each brain remembers its last open note and restores its folder and selection.
  Missing or unreadable notes are skipped without preventing the brain from opening.
- Double-click the open note's title to rename it inline. Enter saves the name;
  Escape or clicking away cancels the title edit.
- File watching plus a three-second fallback scan for external changes.

## Portable Windows build

```powershell
dotnet publish src/BrainPending -c Release -r win-x64 --self-contained true -o artifacts/BrainPending
```

Copy the **whole output folder** to your synced location. Run `BrainPending.exe`.
No .NET SDK or IDE is needed on the destination computer.

Brain selection order: `--brain <folder>`, the last successfully opened brain
on this computer, then an adjacent `Brain` folder (created on first use).
If automatic reopening fails or is interrupted, startup leaves the app ready for
you to choose a brain instead of retrying on every launch. Opening a brain
successfully enables automatic reopening again. A missing remembered folder is
never silently recreated. **Open brain** can select any other writable folder.

Preferences are per computer, under `%LOCALAPPDATA%/BrainPending`. They are not shared
with the thoughts. Use `--brain` to open multiple independent brains/instances.

## Shared-folder behaviour

Your existing sync service transfers the files; Brain Pending reacts when they arrive.
“Saved locally” does not mean the sync service has uploaded a change.

- Clean open notes reload on an external change.
- If an edit is detected on disk before saving local work, the app creates a
  separate conflict copy and preserves the other version.
- Same-filesystem instances serialize their writes with a short exclusive lock.
  This lock is **not** a distributed lock between cloud replicas.
- Typing in a thought claims it in `.brainpending/presence`, one file per window. Other
  windows, on this computer or one that syncs the brain, show that thought read-only
  with the editing computer's name and an Edit anyway button. A claim ends when its
  window switches thoughts, closes, goes 10 minutes without typing, or stops refreshing
  it for 2 minutes (sleep, crash, lost connection). Changes saved meanwhile load at once
  when the reader is at the top of the thought; otherwise a Reload button waits so the
  page never moves under them. An offline computer can't see claims, so conflict copies
  remain the backstop.
- Deleted items live in `.brainpending/trash/items` and appear in the brain's Trash
  folder. Recover them with Move to cluster or Move to parent.

This is eventual file synchronization, not collaborative live editing. Offline
edits reaching the sync provider simultaneously can still produce provider-level
conflicts; automated reconciliation of those is not implemented.

## Backups and previous versions

Backups are off until you choose a folder in Settings, under Backups. Nothing is
copied anywhere before that: backups are plain, unencrypted copies. The setting
belongs to this computer, so each computer decides where, or whether, it backs up.

- The chosen folder is this brain's backup, so use one folder per brain. It can't be
  inside the brain, contain the brain, or be another brain. Another computer finds the
  same backups when pointed at the same folder.
- Once a day, on opening the brain or on an hourly check while it stays open, every
  thought that changed since its last copy is copied into `<backup folder>/<yyyy-MM-dd>/`,
  keeping its cluster path. Attachments are copied once into `attachments/`, since they
  never change.
- Backing up only reads the brain. If the brain folder is missing, for example renamed
  or moved while open, nothing is backed up and the app closes the brain instead of
  writing to the old location.
- Keep backups for N days (30 by default). Older days are deleted, and a thought that
  hasn't changed gets a fresh copy, so its latest version is always there.
- Previous versions, in the editor's status bar or on a thought's right-click menu,
  lists the backups of that thought. Pick a date to preview it, then Restore as new
  thought: the copy is added next to the original, or at the top of the brain if its
  cluster is gone, with any attachments it needs. The original is never changed.
  Browse all backups lists every backed-up thought, including ones no longer in the brain.
- Backups are filed by path, so a renamed thought's versions from before the rename
  are listed under its old name.
- Earlier versions kept a copy of every save in `.brainpending/history`. It's left alone;
  Settings, under Backups, has a Delete old history button once you no longer need it.

## Validation and current scope

```powershell
dotnet test BrainPending.slnx
```

Tests cover persistence, competing instances, external changes in an open window,
save-on-close and RTF round-trips for links, images, Unicode, fonts,
highlighting, lists and alignment.

This is the first working version. Full-brain content search
and automatic handling
of sync-provider conflict files are still to come. Moving files with Explorer
is supported through refresh; avoid moving a note while actively editing it.

The free editor implements a subset of RTF, not full Word compatibility. Complex
external RTF objects and advanced table/page formatting need further compatibility
testing. Original bytes are retained until the user edits, and backups keep previous
versions when turned on. Windows is the validated target; macOS/Linux have not been validated.

## App icon

The pink brain wears a lopsided smirk, mid-thought. Thinking is pending;
your notes are saved. The window and Windows executable use the same icon.
Regenerate the PNG and multi-size ICO (16–256 px) on Windows with:

```powershell
pwsh -File scripts/Generate-AppIcon.ps1
```

## Source layout

- `src/BrainPending`: Avalonia application and UI.
- `src/BrainPending.Core`: storage and conflict preservation.
- `tests/BrainPending.Tests`: persistence, editor, and window integration tests.
- `vendor/AvaloniaRichEditor`: pinned MIT editor source with documented RTF fixes.

See `THIRD-PARTY-NOTICES.md` and `vendor/AvaloniaRichEditor/BRAINPENDING-PATCHES.md`.

### Custom themes

Open the color-theme menu and choose **Edit themes…** for the built-in two-pane
editor: JSON on the left and a live theme preview on the right. Choose a theme
in the preview list, then edit its colors or copy an entry with a unique `Name`.
**Save themes** (Ctrl+S) validates, backs up, and applies the file; **Cancel** or
Escape discards edits. Invalid JSON keeps the last valid preview and disables
Save. Previewing does not change the app's active theme.

The file lives at `%LOCALAPPDATA%\BrainPending\themes.json` and is created on first
launch. External edits can still be applied with **Reload themes**; themes also
load on startup. `Dark` selects light/dark control styling; `Surface`, `Text`, `Accent`,
`Selection`, `Icon`, `Line`, and `Link` define the palette colors (for example,
`#FF79C6`). The optional `Swatch` sets the color of the theme's circle in the menu;
without it the circle uses `Accent`. JSON comments and trailing commas are supported.

Invalid files show an error without replacing the current palette; startup uses
bundled defaults if loading fails. **Reset built-in themes** restores all supplied
themes, preserves custom entries, and saves a uniquely named `.bak` beside the
file. Correct invalid JSON before resetting so custom entries can be preserved.
The bundled defaults are maintained in `src/BrainPending/DefaultThemes.json`.

## Import from Microsoft OneNote

Choose **Import thoughts** in the sidebar, then **Load notebooks**. This first
import source requires the Windows desktop version of OneNote, with first-run
setup completed and the notebooks open and synced. **Open .one / .onetoc2…** asks
OneNote to open an existing section (`.one`) or notebook (`.onetoc2`). Selecting
`.onetoc2` loads pages from the notebook’s sections and section groups; keep the
accompanying `.one` files and subfolders in place. Brain Pending reads through OneNote,
rather than parsing these binary files directly.

Filter by notebook, section, or page name. Use **Select all shown**, or Ctrl/Shift
selection, and review a page preview. Choose a destination inside the current
brain and click **Import selected**. Each run creates a separate
folder, preserving notebook/section-group/section structure and giving duplicate
titles unique filenames. Existing notes and source OneNote pages are not changed.

Text, basic formatting, links, lists, tables, and embedded supported images are
converted to RTF. Free-positioned content is arranged top-to-bottom, then
left-to-right. Attached files are copied from OneNote's cache into brain storage
and linked from the imported note. Missing cached files are reported individually;
the rest of the page is still imported. Ink, media, and tags are not fully converted; the
preview and import report flag these limitations. Internal OneNote links still
open their original OneNote pages. Password-protected sections must be unlocked
in OneNote. Re-importing creates another copy rather than synchronizing notes.

Escape or **Stop import** cancels remaining pages and keeps completed notes.
The progress bar counts processed pages, including failures, and shows imported
and failed counts. Notebook discovery uses an indeterminate bar. Stopping leaves
the bar at the number of pages processed, rather than marking it complete.
A report note summarizes skipped pages and conversion warnings. A JSON record in
`.brainpending/imports` retains source page IDs and imported paths. OneNote calls run
off the UI thread; an in-flight OneNote call may finish after cancellation, but
its result is discarded. No remote or local-file image references are fetched
by the converter.

Attachment files live in `.brainpending/attachments` and use brain-relative links,
so renaming/moving notes or moving the whole brain preserves them. Duplicate
filenames are stored separately. Copy/back up the **whole brain including
`.brainpending`** to preserve attachments; an individual RTF export contains links,
not embedded attachment bytes. Files are retained for undo and conflict
copies even after their links are removed. When a brain opens, files older than
seven days that no RTF in the brain links to (counting Trash) are deleted; a backup
keeps its own copy. Attachment previews are not implemented.

To run the optional live import test against the generated dummy notebook, set
`BRAINPENDING_TEST_ONENOTE` to its `.onetoc2` path before running `dotnet test`.
