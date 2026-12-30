namespace SerialMonitor.WinUI.Infrastructure;

internal static class QuickVariableText
{
    public static string Error(VariableError reason) => reason switch
    {
        VariableError.Syntax => UiText.Get("QuickVariablesSyntax", "Add at least one {name}. Start with a letter or _, up to 32 characters."),
        VariableError.TooMany => UiText.Get("QuickVariablesCount", "Use up to 8 distinct names and 128 occurrences."),
        VariableError.TooLong => UiText.Get("QuickVariablesLength", "Use at most 256 characters per value and 16,384 per command."),
        VariableError.InvalidValue => UiText.Get("QuickVariablesValue", "Enter a single line without control characters."),
        VariableError.InvalidHex => UiText.Get("QuickVariablesHex", "Use two-digit HEX bytes and separate each variable with spaces."),
        VariableError.Missing => UiText.Get("QuickVariablesMissing", "Enter a value for every variable."),
        _ => UiText.Get("QuickVariablesFailed", "Quick command failed. Check the TX log.")
    };
}
