using System;
using System.Collections.Generic;
using System.Linq;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using Xunit;

namespace Mailien.Desktop.Tests;

public sealed class LinuxFontConfigurationTests
{
    sealed class SyntheticSystemFontProvider(
        IReadOnlyList<string> fontFiles,
        string defaultFamilyName = "DejaVu Sans") : SystemFontProvider
    {
        public override IReadOnlyList<string> FontFiles => fontFiles;

        public override string DefaultFamilyName => defaultFamilyName;

        public override IReadOnlyList<string> GetFallbackFamilies(int codePoint, string? language) => [];
    }

    [Fact]
    public void PrioritizeFontFiles_PutsProportionalSansFirstAndEmojiLast()
    {
        string[] raw =
        [
            "/usr/share/fonts/noto/NotoColorEmoji.ttf",
            "/usr/share/fonts/Adwaita/AdwaitaMono-Regular.ttf",
            "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
            "/usr/share/fonts/liberation/LiberationSans-Regular.ttf",
            "/usr/share/fonts/noto/NotoSans-Regular.ttf"
        ];

        var ordered = LinuxFontConfiguration.PrioritizeFontFiles(raw);

        Assert.Equal("/usr/share/fonts/liberation/LiberationSans-Regular.ttf", ordered[0]);
        Assert.Equal("/usr/share/fonts/noto/NotoSans-Regular.ttf", ordered[1]);
        Assert.Equal("/usr/share/fonts/Adwaita/AdwaitaMono-Regular.ttf", ordered[2]);
        Assert.Equal("/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc", ordered[3]);
        Assert.Equal("/usr/share/fonts/noto/NotoColorEmoji.ttf", ordered[^1]);
    }

    [Fact]
    public void ConfigureCore_WithoutDejaVuAndWithEmojiFirst_ResolvesProportionalSansAndKeepsDigitsOutOfEmoji()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var allFiles = SystemFonts.Default.FontFiles;
        List<string> emojiFirstWithoutDejaVu =
        [
            .. allFiles.Where(p => p.Contains("NotoColorEmoji", StringComparison.OrdinalIgnoreCase)),
            .. allFiles.Where(p => !p.Contains("DejaVu", StringComparison.OrdinalIgnoreCase)
                && !p.Contains("NotoColorEmoji", StringComparison.OrdinalIgnoreCase))
        ];

        if (!emojiFirstWithoutDejaVu.Any(p => p.Contains("NotoSans-Regular", StringComparison.OrdinalIgnoreCase)
                || p.Contains("LiberationSans-Regular", StringComparison.OrdinalIgnoreCase)
                || p.Contains("AdwaitaSans-Regular", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var fonts = new FontCollection();
        LinuxFontConfiguration.ConfigureCore(fonts, new SyntheticSystemFontProvider(emojiFirstWithoutDejaVu));

        var emptyQuery = new FontQuery(string.Empty);
        var sansQuery = new FontQuery("sans-serif");
        var systemUiQuery = new FontQuery("system-ui");
        var monoQuery = new FontQuery("monospace");

        var emptyFace = fonts.Match(in emptyQuery);
        var sansFace = fonts.Match(in sansQuery);
        var systemUiFace = fonts.Match(in systemUiQuery);
        var monoFace = fonts.Match(in monoQuery);

        Assert.NotNull(emptyFace);
        Assert.NotNull(sansFace);
        Assert.NotNull(systemUiFace);
        Assert.NotNull(monoFace);

        Assert.DoesNotContain("Mono", emptyFace.Descriptor.FamilyName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Emoji", emptyFace.Descriptor.FamilyName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(emptyFace.Descriptor.FamilyName, sansFace.Descriptor.FamilyName);
        Assert.Equal(emptyFace.Descriptor.FamilyName, systemUiFace.Descriptor.FamilyName);
        Assert.Contains("Mono", monoFace.Descriptor.FamilyName, StringComparison.OrdinalIgnoreCase);

        foreach (char ch in new[] { 'A', 'a', '0', '1', '9', '*', '#', '©', '&', '/', ':' })
        {
            var fallback = fonts.Fallback(ch, in sansQuery, null);
            Assert.NotNull(fallback);
            Assert.DoesNotContain("Emoji", fallback.Descriptor.FamilyName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Mono", fallback.Descriptor.FamilyName, StringComparison.OrdinalIgnoreCase);
        }

        if (emojiFirstWithoutDejaVu.Any(p => p.Contains("NotoColorEmoji", StringComparison.OrdinalIgnoreCase)))
        {
            var chartEmoji = fonts.Fallback(0x1F4CA, in sansQuery, null);
            Assert.NotNull(chartEmoji);
            Assert.Contains("Emoji", chartEmoji.Descriptor.FamilyName, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ConfigureCore_WithOnlyAdwaitaAndEmoji_ResolvesAdwaitaSansNotAdwaitaMono()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var allFiles = SystemFonts.Default.FontFiles;
        List<string> adwaitaAndEmoji =
        [
            .. allFiles.Where(p => p.Contains("NotoColorEmoji", StringComparison.OrdinalIgnoreCase)),
            .. allFiles.Where(p => p.Contains("Adwaita", StringComparison.OrdinalIgnoreCase))
        ];

        if (!adwaitaAndEmoji.Any(p => p.Contains("AdwaitaSans-Regular", StringComparison.OrdinalIgnoreCase)))
            return;

        var fonts = new FontCollection();
        LinuxFontConfiguration.ConfigureCore(fonts, new SyntheticSystemFontProvider(adwaitaAndEmoji));

        var emptyQuery = new FontQuery(string.Empty);
        var sansQuery = new FontQuery("sans-serif");
        var emptyFace = fonts.Match(in emptyQuery);
        var sansFace = fonts.Match(in sansQuery);

        Assert.NotNull(emptyFace);
        Assert.NotNull(sansFace);
        Assert.Equal("Adwaita Sans", emptyFace.Descriptor.FamilyName);
        Assert.Equal("Adwaita Sans", sansFace.Descriptor.FamilyName);

        foreach (char ch in new[] { '0', '9', '*', '#' })
        {
            var fallback = fonts.Fallback(ch, in sansQuery, null);
            Assert.NotNull(fallback);
            Assert.Equal("Adwaita Sans", fallback.Descriptor.FamilyName);
        }
    }
}
