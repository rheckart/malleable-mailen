using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwAUI.Graphics.Text;
using AwAUI.Text;

namespace Mailien.Desktop;

/// <summary>
/// Configures AwAUI's <see cref="FontCollection"/> on Linux so UI text and native HTML emails
/// resolve to an installed proportional sans-serif font instead of falling back in raw filesystem
/// order to monospace or color-emoji fonts when DejaVu Sans is not installed.
/// </summary>
static class LinuxFontConfiguration
{
    internal static readonly string[] PreferredSansFamilies =
    [
        "Inter",
        "Noto Sans",
        "Liberation Sans",
        "Open Sans",
        "DejaVu Sans",
        "Roboto",
        "Cantarell",
        "Ubuntu",
        "Adwaita Sans",
        "Droid Sans",
        "FreeSans"
    ];

    internal static readonly string[] PreferredSerifFamilies =
    [
        "Noto Serif",
        "Liberation Serif",
        "DejaVu Serif",
        "FreeSerif"
    ];

    internal static readonly string[] PreferredMonospaceFamilies =
    [
        "JetBrainsMono Nerd Font",
        "JetBrains Mono",
        "Adwaita Mono",
        "Liberation Mono",
        "DejaVu Sans Mono",
        "Noto Sans Mono",
        "FreeMono"
    ];

    static readonly string[] PreferredEmojiFamilies =
    [
        "Noto Color Emoji",
        "Twemoji",
        "EmojiOne Color",
        "Noto Sans Symbols 2",
        "Noto Sans Symbols"
    ];

    static readonly (string FamilyName, string[] FileStems)[] WellKnownSansFileStems =
    [
        ("Inter", ["Inter-Regular", "InterVariable", "Inter."]),
        ("Noto Sans", ["NotoSans-Regular", "NotoSans["]),
        ("Liberation Sans", ["LiberationSans-Regular"]),
        ("Open Sans", ["OpenSans-Regular", "OpenSans["]),
        ("DejaVu Sans", ["DejaVuSans.ttf"]),
        ("Roboto", ["Roboto-Regular", "Roboto["]),
        ("Cantarell", ["Cantarell-Regular", "Cantarell-VF"]),
        ("Ubuntu", ["Ubuntu-R.ttf", "Ubuntu-Regular", "Ubuntu["]),
        ("Adwaita Sans", ["AdwaitaSans-Regular"]),
        ("Droid Sans", ["DroidSans.ttf"]),
        ("FreeSans", ["FreeSans.ttf", "FreeSans.otf"])
    ];

    public static void Configure(FontCollection fonts)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        if (!OperatingSystem.IsLinux())
            return;

        ConfigureCore(fonts, fonts.SystemFonts ?? SystemFonts.Default);
    }

    internal static void ConfigureCore(FontCollection fonts, SystemFontProvider baseProvider)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        ArgumentNullException.ThrowIfNull(baseProvider);

        var prioritizedFiles = PrioritizeFontFiles(baseProvider.FontFiles);
        string defaultFamily = DetectDefaultSansFamily(prioritizedFiles, baseProvider.DefaultFamilyName);
        var provider = new PrioritizedLinuxSystemFontProvider(baseProvider, prioritizedFiles, defaultFamily);

        fonts.SystemFonts = provider;

        string[] sansChain = BuildFamilyChain(defaultFamily, PreferredSansFamilies);
        fonts.SetGenericFamily("sans-serif", sansChain);
        fonts.SetGenericFamily("system-ui", sansChain);
        fonts.SetGenericFamily("ui-sans-serif", sansChain);
        fonts.SetGenericFamily("-apple-system", sansChain);
        fonts.SetGenericFamily("blinkmacsystemfont", sansChain);

        fonts.SetGenericFamily("serif", PreferredSerifFamilies);
        fonts.SetGenericFamily("ui-serif", PreferredSerifFamilies);

        fonts.SetGenericFamily("monospace", PreferredMonospaceFamilies);
        fonts.SetGenericFamily("ui-monospace", PreferredMonospaceFamilies);
        fonts.SetGenericFamily("sfmono-regular", PreferredMonospaceFamilies);
    }

    internal static IReadOnlyList<string> PrioritizeFontFiles(IReadOnlyList<string> fontFiles) =>
        fontFiles.Count <= 1
            ? fontFiles
            : [.. fontFiles
                .OrderBy(GetFontFilePriorityBucket)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)];

    internal static string DetectDefaultSansFamily(IReadOnlyList<string> fontFiles, string? fallbackFamily)
    {
        if (fontFiles.Count > 0)
        {
            foreach (var (familyName, stems) in WellKnownSansFileStems)
            {
                if (fontFiles.Any(path => MatchesAnyStem(path, stems)))
                    return familyName;
            }
        }

        return string.IsNullOrWhiteSpace(fallbackFamily) ? "DejaVu Sans" : fallbackFamily;
    }

    static bool MatchesAnyStem(string path, string[] stems)
    {
        string fileName = Path.GetFileName(path);
        foreach (string stem in stems)
        {
            if (fileName.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    static int GetFontFilePriorityBucket(string path)
    {
        string fileName = Path.GetFileName(path);

        if (ContainsAny(fileName, "Emoji", "Twemoji", "JoyPixels"))
            return 4;

        if (ContainsAny(fileName, "CJK", "Symbol", "Awesome", "Nerd", "omarchy", "Math", "TUI", "Arabic", "Hebrew", "Devanagari", "Bengali", "Tamil", "Telugu", "Kannada", "Malayalam", "Sinhala", "Oriya", "Thai", "Nastaliq", "Kufi", "Naskh", "Fangsong", "Khitan", "Khojki", "Vithkuqi"))
            return 3;

        if (ContainsAny(fileName, "Mono", "Code", "Consola", "Writer", "Courier"))
            return 2;

        if (ContainsAny(fileName, "Inter-", "Inter.", "InterVariable", "NotoSans-", "NotoSans[", "LiberationSans", "OpenSans", "DejaVuSans", "Roboto-", "Roboto[", "Cantarell", "Ubuntu-", "Ubuntu[", "AdwaitaSans", "DroidSans", "FreeSans")
            && !ContainsAny(fileName, "Condensed", "Display"))
        {
            return 0;
        }

        return 1;
    }

    static bool ContainsAny(string value, params ReadOnlySpan<string> needles)
    {
        foreach (string needle in needles)
        {
            if (value.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    static string[] BuildFamilyChain(string primaryFamily, string[] preferredFamilies)
    {
        var list = new List<string>(preferredFamilies.Length + 1);
        if (!string.IsNullOrWhiteSpace(primaryFamily))
            list.Add(primaryFamily);

        foreach (string family in preferredFamilies)
        {
            if (!list.Contains(family, StringComparer.OrdinalIgnoreCase))
                list.Add(family);
        }

        return [.. list];
    }

    static bool IsEmojiPreferredCodePoint(int codePoint) =>
        codePoint is (>= 0x2300 and <= 0x2BFF) or >= 0x1F000;

    sealed class PrioritizedLinuxSystemFontProvider(
        SystemFontProvider inner,
        IReadOnlyList<string> prioritizedFiles,
        string defaultFamily) : SystemFontProvider
    {
        readonly string[] textFallbacks = BuildFamilyChain(defaultFamily, PreferredSansFamilies);
        readonly string[] emojiFallbacks = [.. PreferredEmojiFamilies, .. BuildFamilyChain(defaultFamily, PreferredSansFamilies)];

        public override IReadOnlyList<string> FontFiles => prioritizedFiles;

        public override string DefaultFamilyName => defaultFamily;

        public override IReadOnlyList<string> GetFallbackFamilies(int codePoint, string? language)
        {
            var innerFallbacks = inner.GetFallbackFamilies(codePoint, language);
            string[] preferred = IsEmojiPreferredCodePoint(codePoint) ? emojiFallbacks : textFallbacks;
            if (innerFallbacks.Count == 0)
                return preferred;

            var merged = new List<string>(preferred.Length + innerFallbacks.Count);
            merged.AddRange(preferred);
            foreach (string fam in innerFallbacks)
            {
                if (!merged.Contains(fam, StringComparer.OrdinalIgnoreCase))
                    merged.Add(fam);
            }

            return merged;
        }
    }
}
