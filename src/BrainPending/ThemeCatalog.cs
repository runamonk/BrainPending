using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using BrainPending.Core;

namespace BrainPending;

internal sealed class ThemeCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly AppColorTheme RetiredDark = new("Dark", true, "#252525", "#EEEEEE", "#BB86D9", "#44384F", "#C5A3DB", "#64516E", "#82B1FF");

    public string FilePath { get; }
    public IReadOnlyList<AppColorTheme> Themes { get; private set; } = AppThemes.All;

    public ThemeCatalog(string? settingsPath = null)
    {
        var directory = settingsPath == null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrainPending")
            : Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
        FilePath = Path.Combine(directory, "themes.json");
    }

    public AppColorTheme Resolve(BrainSettings settings, bool? systemDark = null)
    {
        var fallback = AppThemes.Resolve(settings, systemDark);
        return Themes.FirstOrDefault(t => string.Equals(t.Name, AppThemes.CurrentName(settings.ColorTheme), StringComparison.OrdinalIgnoreCase))
            ?? Themes.FirstOrDefault(t => t.Name == fallback.Name)
            ?? fallback;
    }

    public void EnsureFile()
    {
        if (!File.Exists(FilePath)) Write(AppThemes.All);
    }

    // Built-ins as they used to ship. An unchanged copy of one that was dropped leaves the file, unless it's the one in use;
    // an unchanged copy of one that was restyled is swapped for the new look in its place.
    private static readonly AppColorTheme[] Retired =
    [
        new("Tokyo Night", true, "#1A1B26", "#C0CAF5", "#7AA2F7", "#283457", "#7DCFFF", "#3B4261", "#BB9AF7", Code: "#24283B"),
        new("Futura", true, "#292C34", "#F5F0E5", "#F2B134", "#514634", "#F2C66D", "#75613C", "#80CBC4", Code: "#393C42"),
        new("Midnight", true, "#182238", "#E2E9F7", "#729EFF", "#2D4269", "#91B7FF", "#405D8A", "#82CFFF", Code: "#283247"),
        new("Titanium", true, "#302F3F", "#F0EBF7", "#C293EF", "#514365", "#D3AEF2", "#75608C", "#E6A0D8", Code: "#3F3E4E")
    ];

    public void Reload(string? inUse = null)
    {
        EnsureFile();
        var read = Read();
        // Bring older catalogs up to date without replacing edited palettes: drop the old purple
        // "Dark" unless it was edited, rename Default / Default Dark, and add Dark if it is missing.
        var themes = read.Where(t => t != RetiredDark).ToArray();
        foreach (var (old, name) in new[] { ("Default", "Light"), ("Default Dark", "Dark") })
        {
            if (themes.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            var swatch = AppThemes.All.Single(t => t.Name == name).Swatch;
            themes = themes.Select(t => string.Equals(t.Name, old, StringComparison.OrdinalIgnoreCase)
                ? t with { Name = name, Swatch = t.Swatch ?? swatch } : t).ToArray();
        }
        if (!themes.Any(t => string.Equals(t.Name, "Dark", StringComparison.OrdinalIgnoreCase)))
            themes = themes.Append(AppThemes.All.Single(t => t.Name == "Dark")).ToArray();
        // Built-ins added later go in, and retired ones that weren't changed come out, unless one is in use.
        var kept = themes
            .Select(t => Retired.Contains(t) && AppThemes.All.FirstOrDefault(b => string.Equals(b.Name, t.Name, StringComparison.OrdinalIgnoreCase)) is { } now ? now : t)
            .Where(t => !Retired.Contains(t) || string.Equals(t.Name, inUse, StringComparison.OrdinalIgnoreCase)).ToList();
        themes = [.. kept, .. AppThemes.All.Where(b => !kept.Any(t => string.Equals(t.Name, b.Name, StringComparison.OrdinalIgnoreCase)))];
        if (!themes.SequenceEqual(read))
        {
            File.Copy(FilePath, FilePath + $".{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak");
            Write(themes);
        }
        // Only publish a fully validated catalog; failed reloads keep the current palette.
        Themes = themes;
    }

    private AppColorTheme[] Read() => Parse(File.ReadAllText(FilePath));

    internal static AppColorTheme[] Parse(string json)
    {
        var themes = JsonSerializer.Deserialize<AppColorTheme[]>(json, JsonOptions);
        if (themes == null || themes.Length == 0) throw new InvalidDataException("Themes must be a non-empty JSON array.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var theme in themes)
        {
            if (theme == null || string.IsNullOrWhiteSpace(theme.Name) || theme.Name != theme.Name.Trim())
                throw new InvalidDataException("Every theme needs a name without leading or trailing spaces.");
            if (!names.Add(theme.Name)) throw new InvalidDataException($"Duplicate theme name: {theme.Name}.");
            foreach (var property in typeof(AppColorTheme).GetProperties().Where(p => p.PropertyType == typeof(string) && p.Name != "Name"))
            {
                var value = (string?)property.GetValue(theme);
                if (value == null && property.Name is nameof(AppColorTheme.Swatch) or nameof(AppColorTheme.Code) or nameof(AppColorTheme.Tooltip)
                    or nameof(AppColorTheme.AccentText) or nameof(AppColorTheme.Notice) or nameof(AppColorTheme.NoticeText) or nameof(AppColorTheme.Error)) continue; // Optional.
                if (value == null || !Color.TryParse(value, out _))
                    throw new InvalidDataException($"Theme '{theme.Name}' has an invalid or missing {property.Name} color.");
            }
        }
        return themes;
    }

    public void SaveText(string json, string original)
    {
        var themes = Parse(json);
        if (!File.Exists(FilePath) || File.ReadAllText(FilePath) != original)
            throw new IOException("The theme file changed outside this window. Reopen the editor to load those changes before saving.");
        File.Copy(FilePath, FilePath + $".{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak");
        AtomicFile.WriteAllText(FilePath, json);
        Themes = themes;
    }

    private void Write(IEnumerable<AppColorTheme> themes) => AtomicFile.WriteAllText(FilePath, Serialize(themes));

    internal static string Serialize(IEnumerable<AppColorTheme> themes) =>
        JsonSerializer.Serialize(themes, JsonOptions) + Environment.NewLine;
}
