using System.Text.RegularExpressions;
using SerialMonitor.WinUI.Infrastructure;
using Windows.UI;

namespace SerialMonitor.WinUI.Tests;

public sealed class RuleColorTests
{
    private static readonly string[] Colors =
        ["Red", "Orange", "Green", "Yellow", "Blue", "Magenta", "Cyan", "White", "Gray"];

    [Fact]
    public void PresetsHaveOneResetAndKeepTheOriginalKeys()
    {
        string[] choices = ["Default", "Red", "None", "Grey", "Gray", "(none)", "red"];
        Assert.Equal(new[] { "Default", "Red", "Gray" }, RuleColors.Choices(choices, false));
        Assert.Equal(new[] { "(none)", "Red", "Gray" }, RuleColors.Choices(choices, true));
        Assert.Equal("Default", RuleColors.Key(null, false));
        Assert.Equal("(none)", RuleColors.Key(null, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwatchesMatchTheTerminalAnsiPalette(bool light)
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "xterm", "index.html"));
        var theme = html.Split(light ? "const lightTerminalTheme = {" : "const darkTerminalTheme = {")[1].Split("};")[0];
        var extended = Regex.Matches(theme.Split("extendedAnsi: [")[1], "#[0-9a-f]{6}");
        static string Hex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";
        for (var i = 0; i < Colors.Length; i++)
        {
            var name = Colors[i];
            Assert.Equal(extended[i + 1].Value, Hex(RuleColors.Resolve(name, light, true)));
            var field = name == "Gray" ? "brightBlack" : name.ToLowerInvariant();
            var expected = name == "Orange" ? "#ff8700" : Regex.Match(theme, $@"\b{field}: '(#[0-9a-f]{{6}})'").Groups[1].Value;
            Assert.Equal(expected, Hex(RuleColors.Resolve(name, light, false)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewKeepsEveryBackgroundAndMakesTheSampleReadable(bool light)
    {
        static double Channel(byte b) => b <= 10 ? b / 3294.6 : Math.Pow((b / 255d + .055) / 1.055, 2.4);
        static double Value(Color c) => .05 + .2126 * Channel(c.R) + .7152 * Channel(c.G) + .0722 * Channel(c.B);
        foreach (var text in RuleColors.Choices(Colors, false))
        foreach (var fill in RuleColors.Choices(Colors, true))
        {
            var (foreground, background) = RuleColors.Preview(text, fill, light);
            Assert.Equal(RuleColors.Resolve(fill, light, true), background);
            var ratio = Value(foreground) / Value(background);
            Assert.True(Math.Max(ratio, 1 / ratio) >= 4.5, $"{text} on {fill}");
        }
    }
}
