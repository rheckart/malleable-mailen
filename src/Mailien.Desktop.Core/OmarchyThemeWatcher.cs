using Mailien.UI.Services;

namespace Mailien.Desktop;

public sealed partial class OmarchyThemeWatcher(string? themeDirectory = null) : IDisposable
{
    public const string DefaultThemeDirectory = ".local/state/omarchy/current/theme";
    FileSystemWatcher? watcher;
    readonly Lock gate = new();
    DateTimeOffset lastReload = DateTimeOffset.MinValue;

    public event Action<ThemePalette, IReadOnlyDictionary<string, string>>? ThemeChanged;

    public string ThemeDirectory { get; } = string.IsNullOrWhiteSpace(themeDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DefaultThemeDirectory)
            : themeDirectory;

    public (ThemePalette Palette, IReadOnlyDictionary<string, string> ExtraTokens)? ReadCurrentTheme()
    {
        string colorsPath = Path.Combine(ThemeDirectory, "colors.toml");
        if (!File.Exists(colorsPath))
            return null;

        try
        {
            string colorsToml = File.ReadAllText(colorsPath);
            var palette = ParseColorsToml(colorsToml);
            var extra = new Dictionary<string, string>(StringComparer.Ordinal);
            string shellPath = Path.Combine(ThemeDirectory, "shell.toml");
            if (File.Exists(shellPath))
            {
                foreach (var (k, v) in ParseShellToml(File.ReadAllText(shellPath)))
                    extra[k] = v;
            }
            return (palette, extra);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void AttachToWorkspace(WorkspaceStateService state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (ReadCurrentTheme() is { } initial)
            state.ApplyThemePalette(initial.Palette, initial.ExtraTokens);

        ThemeChanged += (palette, extra) => state.ApplyThemePalette(palette, extra);
        Start();
    }

    public void Start()
    {
        lock (gate)
        {
            if (watcher is not null || !Directory.Exists(ThemeDirectory))
                return;

            watcher = new FileSystemWatcher(ThemeDirectory)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Renamed += OnFileEvent;
        }
    }

    void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        string name = Path.GetFileName(e.FullPath);
        if (!string.Equals(name, "colors.toml", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(name, "shell.toml", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - lastReload < TimeSpan.FromMilliseconds(100))
                return;
            lastReload = now;
        }

        if (ReadCurrentTheme() is { } theme)
            ThemeChanged?.Invoke(theme.Palette, theme.ExtraTokens);
    }

    public static ThemePalette ParseColorsToml(string toml)
    {
        if (string.IsNullOrWhiteSpace(toml))
            return ThemePalette.DefaultDark;

        var kv = ParseTomlSectionlessKeyValues(toml);
        string mode = kv.TryGetValue("mode", out string? rawMode) && string.Equals(rawMode, "light", StringComparison.OrdinalIgnoreCase)
            ? "light"
            : "dark";
        var basePalette = mode == "light" ? ThemePalette.DefaultLight : ThemePalette.DefaultDark;

        string Pick(string key, string fallback) =>
            kv.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;

        string background = Pick("background", basePalette.Background);
        string backgroundDark = Pick("dark_background", Pick("darker_background", basePalette.BackgroundDark));
        string surface = Pick("lighter_background", Pick("dark_background", basePalette.Surface));
        string surfaceHover = Pick("selection", Pick("lighter_background", basePalette.SurfaceHover));
        string foreground = Pick("foreground", basePalette.Foreground);
        string foregroundMuted = Pick("dark_foreground", Pick("muted", basePalette.ForegroundMuted));
        string accent = Pick("accent", basePalette.Accent);
        string border = Pick("selection", Pick("muted", basePalette.Border));
        string danger = Pick("red", basePalette.Danger);
        string warning = Pick("yellow", Pick("orange", basePalette.Warning));
        string success = Pick("green", accent);

        return new ThemePalette(
            Mode: mode,
            Background: background,
            BackgroundDark: backgroundDark,
            Surface: surface,
            SurfaceHover: surfaceHover,
            Foreground: foreground,
            ForegroundMuted: foregroundMuted,
            Accent: accent,
            Border: border,
            Danger: danger,
            Warning: warning,
            Success: success);
    }

    public static IReadOnlyDictionary<string, string> ParseShellToml(string toml)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(toml))
            return result;

        string section = string.Empty;
        foreach (string rawLine in toml.Split('\n'))
        {
            string line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToLowerInvariant();
                continue;
            }

            if (!TrySplitKeyValue(line, out string? key, out string? value))
                continue;

            if (section == "hyprland" && key == "active-border")
                result["--accent"] = value;
            else if (section == "bar" && key == "background")
                result["--bg-dark"] = value;
            else if (section == "bar" && key == "text")
                result["--fg"] = value;
            else if (section == "font" && key == "base-size")
                result["--omarchy-base-font-size"] = value;
        }
        return result;
    }

    static Dictionary<string, string> ParseTomlSectionlessKeyValues(string toml)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in toml.Split('\n'))
        {
            string line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0 || line.StartsWith('['))
                continue;

            if (TrySplitKeyValue(line, out string? key, out string? value))
                map[key] = value;
        }
        return map;
    }

    static string StripTomlComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"' && (i == 0 || line[i - 1] != '\\'))
                inQuotes = !inQuotes;
            else if (ch == '#' && !inQuotes)
                return line[..i];
        }
        return line;
    }

    static bool TrySplitKeyValue(string line, out string key, out string value)
    {
        int eq = line.IndexOf('=');
        if (eq <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        key = line[..eq].Trim();
        string rawValue = line[(eq + 1)..].Trim();
        if (rawValue.Length >= 2 &&
            ((rawValue[0] == '"' && rawValue[^1] == '"') || (rawValue[0] == '\'' && rawValue[^1] == '\'')))
        {
            rawValue = rawValue[1..^1];
        }
        value = rawValue.Trim();
        return key.Length > 0;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (watcher is not null)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnFileEvent;
                watcher.Created -= OnFileEvent;
                watcher.Renamed -= OnFileEvent;
                watcher.Dispose();
                watcher = null;
            }
        }
    }
}
