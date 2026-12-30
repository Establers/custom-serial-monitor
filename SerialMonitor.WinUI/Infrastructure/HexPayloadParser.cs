namespace SerialMonitor.WinUI.Infrastructure;

public static class HexPayloadParser
{
    public static bool TryParse(string? input, out byte[] bytes, out string error)
    {
        var result = new List<byte>(Math.Min((input?.Length ?? 0) / 3 + 1, 8192));
        var valid = TryRead(input.AsSpan(), result, out error);
        bytes = valid ? result.ToArray() : [];
        return valid;
    }

    internal static bool IsValid(string input) => TryRead(input.AsSpan(), null, out _);

    // Share the wire parser with live validation. A null sink validates the
    // tokens in place without creating substrings or a temporary byte array.
    private static bool TryRead(ReadOnlySpan<char> input, List<byte>? result, out string error)
    {
        var any = false;
        foreach (var range in input.SplitAny(" \t\r\n,"))
        {
            var token = input[range].Trim();
            if (token.IsEmpty) continue;
            any = true;
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) token = token[2..];

            if (token.Length == 0 || token.Length % 2 != 0)
            {
                error = "HEX input has an odd number of digits.";
                return false;
            }

            for (var index = 0; index < token.Length; index += 2)
            {
                if (!byte.TryParse(
                        token.Slice(index, 2),
                        System.Globalization.NumberStyles.AllowHexSpecifier,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var value))
                {
                    error = "HEX input contains a non-hex digit.";
                    return false;
                }

                result?.Add(value);
            }
        }

        error = any ? string.Empty : "HEX input is empty.";
        return any;
    }
}
