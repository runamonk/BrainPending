using System.Text.Json;
using BrainPending.Core;

namespace BrainPending;

internal sealed record BrainSettings(string? BrainPath = null, bool? DarkTheme = null, int? WindowX = null, int? WindowY = null,
    string[]? RecentBrains = null, bool SkipAutomaticBrain = false,
    double? WindowWidth = null, double? WindowHeight = null, bool WindowMaximized = false,
    Dictionary<string, string>? LastOpenThoughts = null, string? ColorTheme = null, bool SidebarPinned = true,
    SearchSettings? Search = null, EditorSettings? Editor = null, UpdateSettings? Updates = null,
    Dictionary<string, BackupSettings>? Backups = null, bool AllowMultipleCopies = false)
{
    public string? LastThought(string brain) => LastOpenThoughts?.FirstOrDefault(p =>
        PathRules.AreEqual(p.Key, brain)).Value;

    // Kept in this computer's settings, not the brain: each computer decides where, or whether, it backs up.
    public BackupSettings? Backup(string brain) => Backups?.FirstOrDefault(p => PathRules.AreEqual(p.Key, brain)).Value;

    public BrainSettings RememberBackup(string brain, BackupSettings? backup)
    {
        var backups = new Dictionary<string, BackupSettings>(Backups ?? [], PathRules.Comparer);
        if (backup == null) backups.Remove(brain);
        else backups[brain] = backup;
        return this with { Backups = backups };
    }

    public BrainSettings RememberThought(string brain, string? relativePath)
    {
        var thoughts = new Dictionary<string, string>(LastOpenThoughts ?? [], PathRules.Comparer);
        if (relativePath == null) thoughts.Remove(brain);
        else thoughts[brain] = relativePath;
        return this with { LastOpenThoughts = thoughts };
    }

    public BrainSettings RememberBrain(string path)
    {
        var recent = new[] { path }.Concat(RecentBrains ?? (BrainPath is null ? [] : new[] { BrainPath }))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .Distinct(PathRules.Comparer).Take(10).ToArray();
        return this with { BrainPath = recent[0], RecentBrains = recent, SkipAutomaticBrain = false };
    }

    public BrainSettings RemoveRecentBrain(string path)
    {
        var recent = RecentBrains ?? (BrainPath is null ? [] : new[] { BrainPath });
        return this with { RecentBrains = recent.Where(p => !PathRules.AreEqual(p, path)).ToArray() };
    }

    private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrainPending", "settings.json");
    public static BrainSettings Read(string? filePath = null)
    {
        try { return JsonSerializer.Deserialize<BrainSettings>(File.ReadAllText(filePath ?? FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    public void Save(string? filePath = null) =>
        AtomicFile.WriteAllText(filePath ?? FilePath, JsonSerializer.Serialize(this));
}

internal sealed record SearchSettings(bool WholeBrain = false, bool MatchCase = false, bool WholeWord = false,
    bool UseRegex = false, int ContextLines = 2, int? X = null, int? Y = null, double? Width = null, double? Height = null,
    string[]? History = null, string? LastQuery = null, string? SelectedPath = null, int SelectedMatch = -1);

// A null Color means new text uses the theme's text color.
// EditAttachmentsInPlace opens the stored file itself, so saved edits change the attachment.
// OpenAttachmentsOnClick skips the attachment dialog, except for files that can run programs.
// WordWrap is toggled from the editor toolbar or right-click menu, not the settings dialog.
// ToolbarItems and MenuItems come from the Customize dialogs; null means the default layout.
// CodeWrap wraps long code lines; otherwise they scroll sideways inside the block.
// CodeLineNumbers shows line numbers in code blocks. A null CodeFontFamily uses the editor's default list.
// CodeMaxLines is how many lines a code block shows before it scrolls; 0 shows them all.
internal sealed record EditorSettings(string FontFamily = "Segoe UI", double FontSize = 12, string? Color = null,
    bool EditAttachmentsInPlace = false, bool OpenAttachmentsOnClick = false, bool WordWrap = true,
    string[]? ToolbarItems = null, string[]? MenuItems = null, bool CodeWrap = false, bool CodeLineNumbers = true, string? CodeFontFamily = null, int CodeMaxLines = 0,
    bool ConvertMarkdownPaste = true, bool SpellCheck = true);

// There is no default folder: nothing is copied anywhere until the user picks one.
internal sealed record BackupSettings(string Folder, int KeepDays = 30);

// EveryDays = 0 checks on every startup.
internal sealed record UpdateSettings(bool CheckOnStartup = true, int EveryDays = 0, DateTime? LastCheckUtc = null);
