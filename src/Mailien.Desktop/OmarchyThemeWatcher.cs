using System.Text.RegularExpressions;
using Mailien.UI.Services;

namespace Mailien.Desktop;

public sealed partial class OmarchyThemeWatcher : IDisposable
{
    public const string DefaultThemeDirectory = ".local/state/omarchy/current/theme";

    private readonly string _themeDirectory;
    private FileSystemWatcher? _watcher;
    private readonly object _gate = new();
    private DateTimeOffset _lastReload = DateTimeOffset.MinValue;

    public event Action<ThemePalette, IReadOnlyDictionary<string, string>>? ThemeChanged;

    public OmarchyThemeWatcher(string? themeDirectory = null)
    {
        _themeDirectory = string.IsNullOrWhiteSpace(themeDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DefaultThemeDirectory)
            : themeDirectory;
    }

    public string ThemeDirectory => _themeDirectory;

    public (ThemePalette Palette, IReadOnlyDictionary<string, string> ExtraTokens)? ReadCurrentTheme()
    {
        var colorsPath = Path.Combine(_themeDirectory, "colors.toml");
        if (!File.Exists(colorsPath))
            return null;

        try
        {
            var colorsToml = File.ReadAllText(colorsPath);
            var palette = ParseColorsToml(colorsToml);
            var extra = new Dictionary<string, string>(StringComparer.Ordinal);
            var shellPath = Path.Combine(_themeDirectory, "shell.toml");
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
        lock (_gate)
        {
            if (_watcher is not null || !Directory.Exists(_themeDirectory))
                return;

            _watcher = new FileSystemWatcher(_themeDirectory)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnFileEvent;
            _watcher.Created += OnFileEvent;
            _watcher.Renamed += OnFileEvent;
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.FullPath);
        if (!string.Equals(name, "colors.toml", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(name, "shell.toml", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastReload < TimeSpan.FromMilliseconds(100))
                return;
            _lastReload = now;
        }

        if (ReadCurrentTheme() is { } theme)
            ThemeChanged?.Invoke(theme.Palette, theme.ExtraTokens);
    }

    public static ThemePalette ParseColorsToml(string toml)
    {
        if (string.IsNullOrWhiteSpace(toml))
            return ThemePalette.DefaultDark;

        var kv = ParseTomlSectionlessKeyValues(toml);
        var mode = kv.TryGetValue("mode", out var rawMode) && string.Equals(rawMode, "light", StringComparison.OrdinalIgnoreCase)
            ? "light"
            : "dark";
        var basePalette = mode == "light" ? ThemePalette.DefaultLight : ThemePalette.DefaultDark;

        string Pick(string key, string fallback) =>
            kv.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;

        var background = Pick("background", basePalette.Background);
        var backgroundDark = Pick("dark_background", Pick("darker_background", basePalette.BackgroundDark));
        var surface = Pick("lighter_background", Pick("dark_background", basePalette.Surface));
        var surfaceHover = Pick("selection", Pick("lighter_background", basePalette.SurfaceHover));
        var foreground = Pick("foreground", basePalette.Foreground);
        var foregroundMuted = Pick("dark_foreground", Pick("muted", basePalette.ForegroundMuted));
        var accent = Pick("accent", basePalette.Accent);
        var border = Pick("selection", Pick("muted", basePalette.Border));
        var danger = Pick("red", basePalette.Danger);
        var warning = Pick("yellow", Pick("orange", basePalette.Warning));
        var success = Pick("green", accent);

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
        foreach (var rawLine in toml.Split('\n'))
        {
            var line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToLowerInvariant();
                continue;
            }

            if (!TrySplitKeyValue(line, out var key, out var value))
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

    private static Dictionary<string, string> ParseTomlSectionlessKeyValues(string toml)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in toml.Split('\n'))
        {
            var line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0 || line.StartsWith('['))
                continue;

            if (TrySplitKeyValue(line, out var key, out var value))
                map[key] = value;
        }
        return map;
    }

    private static string StripTomlComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"' && (i == 0 || line[i - 1] != '\\'))
                inQuotes = !inQuotes;
            else if (ch == '#' && !inQuotes)
                return line[..i];
        }
        return line;
    }

    private static bool TrySplitKeyValue(string line, out string key, out string value)
    {
        var eq = line.IndexOf('=');
        if (eq <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        key = line[..eq].Trim();
        var rawValue = line[(eq + 1)..].Trim();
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
        lock (_gate)
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Changed -= OnFileEvent;
                _watcher.Created -= OnFileEvent;
                _watcher.Renamed -= OnFileEvent;
                _watcher.Dispose();
                _watcher = null;
            }
        }
    }
}
