using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

internal static class MockStressLogLineSplitter
{
    // Called only after parsing a numbered record has failed. The generator
    // can switch modes while a regular sample is still in the RX queue.
    public static bool LooksMalformed(string text)
    {
        if (IsRegularSample(text)) return false;
        return text.Contains("simulated fault", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("mock", StringComparison.OrdinalIgnoreCase) &&
            (text.Contains("serial sample", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("threshold reached", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("bus fault", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRegularSample(ReadOnlySpan<char> text)
    {
        const string info = "INFO mock serial sample #", port = " on MOCK at ";
        const string warning = "WARN mock threshold reached #", error = "ERROR simulated fault #";
        static bool Number(ReadOnlySpan<char> digits, out int value) =>
            int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value)
            && (digits.Length == 1 || digits[0] != '0');

        if (text.StartsWith(warning, StringComparison.Ordinal))
            return Number(text[warning.Length..], out var w) && w > 0 && w % 11 == 0 && w % 29 != 0;
        if (text.StartsWith(error, StringComparison.Ordinal))
            return Number(text[error.Length..], out var e) && e > 0 && e % 29 == 0;
        if (!text.StartsWith(info, StringComparison.Ordinal)) return false;
        var body = text[info.Length..];
        var end = body.IndexOf(port, StringComparison.OrdinalIgnoreCase);
        return end > 0 && Number(body[..end], out var index) &&
            (index == 0 || index % 11 != 0 && index % 29 != 0) &&
            Number(body[(end + port.Length)..], out var baud) && baud > 0;
    }

    public static IEnumerable<string> Split(LogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (line.ContentMode != LogRuleMatchMode.Hex)
        {
            yield return line.Text;
            yield break;
        }

        var text = line.Text;
        var lineStart = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not ('\r' or '\n'))
            {
                continue;
            }

            if (index > lineStart)
            {
                yield return text[lineStart..index];
            }

            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
            {
                index++;
            }

            lineStart = index + 1;
        }

        if (lineStart < text.Length)
        {
            yield return text[lineStart..];
        }
    }
}
