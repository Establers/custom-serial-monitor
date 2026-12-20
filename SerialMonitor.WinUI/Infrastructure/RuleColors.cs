using Windows.UI;

namespace SerialMonitor.WinUI.Infrastructure;

// Use the terminal's base colors (Assets/xterm/index.html). ANSI 208 is the
// foreground orange. Background colors use the separate extended ANSI palette.
internal static class RuleColors
{
    internal const string Default = "Default";
    internal const string None = "(none)";

    internal static string Key(string? value, bool background)
    {
        var key = value?.Trim();
        if (string.IsNullOrEmpty(key) || key.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            key.Equals(None, StringComparison.OrdinalIgnoreCase) || key.Equals(Default, StringComparison.OrdinalIgnoreCase))
            return background ? None : Default;
        return key.Equals("Grey", StringComparison.OrdinalIgnoreCase) ? "Gray" : key;
    }

    internal static string[] Choices(IEnumerable<string> presets, bool background) =>
        presets.Select(preset => Key(preset, background)).Prepend(background ? None : Default)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static string Label(string key) => key == None
        ? UiText.Get("RuleColorNone", "None")
        : UiText.Get("RuleColor" + key, key);

    internal static string Field(bool background) => background
        ? UiText.Get("RuleBackgroundCaption", "Background")
        : UiText.Get("RuleForegroundCaption", "Text color");

    internal static Color Resolve(string key, bool light, bool background)
    {
        var rgb = key switch
        {
            "Red" => light ? 0xc50f1f : 0xd9534f,
            "Orange" when !background => 0xff8700,
            "Orange" => light ? 0x9a4b00 : 0xd16a00,
            "Yellow" => light ? 0x765b00 : 0xf0ad4e,
            "Green" => light ? 0x107c10 : 0x5cb85c,
            "Cyan" => light ? 0x00666f : 0x5bc0de,
            "Blue" => light ? 0x005a9e : 0x61afef,
            "Magenta" => light ? 0x7a1f7a : 0xb066d8,
            "White" => light ? 0x595959 : 0xd6d6d6,
            "Gray" => light ? 0x686868 : background ? 0x808080 : 0x6b6d70,
            None => light ? 0xffffff : 0x121314,
            _ => light ? 0x1b1b1b : 0xd6d6d6
        };
        return Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte component)
        {
            var srgb = component / 255d;
            return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    internal static Color Contrast(Color fill) => Luminance(fill) > 0.179
        ? Color.FromArgb(255, 0, 0, 0) : Color.FromArgb(255, 255, 255, 255);

    internal static (Color Foreground, Color Background) Preview(string text, string fill, bool light)
    {
        var background = Resolve(fill, light, true);
        // ANSI 16 supplies the automatic text color on a highlighted background.
        var foreground = text == Default && fill != None ? Resolve(None, light, true) : Resolve(text, light, false);
        var backdrop = Luminance(background);
        double Ratio(double luminance) => (Math.Max(backdrop, luminance) + .05) / (Math.Min(backdrop, luminance) + .05);

        // Match the terminal's 4.5 minimum contrast without changing the stored preset.
        var brighter = Luminance(foreground) >= backdrop;
        if (Ratio(brighter ? 1 : 0) < 4.5) brighter = !brighter;
        byte Step(byte value) => brighter ? (byte)(value + (255 - value + 9) / 10) : (byte)(value - (value + 9) / 10);
        while (Ratio(Luminance(foreground)) < 4.5)
            foreground = Color.FromArgb(255, Step(foreground.R), Step(foreground.G), Step(foreground.B));
        return (foreground, background);
    }
}
