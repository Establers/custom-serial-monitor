using System.Text;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

internal enum VariableError { None, Syntax, TooMany, TooLong, Missing, InvalidValue, InvalidHex }

// Parse once per edit/send. Slots refer to the immutable literal buffer, never
// to substituted text. Repeated parameters cannot recursively expand a value.
internal sealed class QuickCommandTemplate
{
    internal const int MaxValueLength = 256;
    private const int MaxLength = 16_384;
    private const int MaxNames = 8;
    private const int MaxSlots = 128;
    private readonly record struct Slot(int Offset, int Name);
    private readonly string _literal;
    private readonly Slot[] _slots;
    internal string[] Names { get; }
    internal TxSendMode Mode { get; }

    private QuickCommandTemplate(string literal, Slot[] slots, string[] names, TxSendMode mode) =>
        (_literal, _slots, Names, Mode) = (literal, slots, names, mode);

    private static bool HexDelimiter(char c) => c is ' ' or '\t' or '\r' or '\n' or ',';

    internal static bool TryParse(string source, TxSendMode mode,
        out QuickCommandTemplate? template, out VariableError error)
    {
        template = null;
        error = VariableError.TooLong;
        if (source.Length > MaxLength) return false;
        var names = new List<string>();
        var slots = new List<Slot>();
        var literal = new StringBuilder(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c is not ('{' or '}')) { literal.Append(c); continue; }
            if (i + 1 < source.Length && source[i + 1] == c)
            {
                literal.Append(c);
                i++;
                continue;
            }
            error = VariableError.Syntax;
            if (c == '}') return false;
            var end = source.IndexOf('}', i + 1);
            if (end - i is < 2 or > 33) return false;
            var name = source.AsSpan(i + 1, end - i - 1);
            for (var j = 0; j < name.Length; j++)
                if (name[j] != '_' && !char.IsLetter(name[j]) && (j == 0 || !char.IsDigit(name[j])))
                    return false;
            if (mode == TxSendMode.Hex &&
                (i > 0 && !HexDelimiter(source[i - 1]) || end + 1 < source.Length && !HexDelimiter(source[end + 1])))
            {
                error = VariableError.InvalidHex;
                return false;
            }
            error = VariableError.TooMany;
            if (slots.Count == MaxSlots) return false;
            var index = 0;
            while (index < names.Count && !name.SequenceEqual(names[index])) index++;
            if (index == names.Count)
            {
                if (names.Count == MaxNames) return false;
                names.Add(name.ToString());
            }
            slots.Add(new(literal.Length, index));
            i = end;
        }
        error = VariableError.Syntax;
        if (slots.Count == 0 || mode is not (TxSendMode.Terminal or TxSendMode.Hex)) return false;
        var parsed = new QuickCommandTemplate(literal.ToString(), slots.ToArray(), names.ToArray(), mode);
        if (mode == TxSendMode.Hex)
        {
            // Every slot replaces complete tokens. Validate fixed bytes once, not per keystroke.
            var sample = new string[names.Count];
            Array.Fill(sample, "00");
            if (!parsed.TryExpand(sample, out var command, out error)) return false;
            error = VariableError.InvalidHex;
            if (!HexPayloadParser.IsValid(command)) return false;
        }
        template = parsed;
        error = VariableError.None;
        return true;
    }

    internal bool TryExpand(string[] values, out string command, out VariableError error)
    {
        command = string.Empty;
        error = VariableError.Missing;
        if (values.Length != Names.Length) return false;
        foreach (var value in values)
        {
            error = VariableError.TooLong;
            if (value is { Length: > MaxValueLength }) return false;
            error = VariableError.Missing;
            if (string.IsNullOrWhiteSpace(value)) return false;
            error = VariableError.InvalidValue;
            for (var i = 0; i < value.Length; i++)
            {
                if (char.IsControl(value[i]) || value[i] is '\u2028' or '\u2029') return false;
                if (!char.IsSurrogate(value[i])) continue;
                if (!char.IsSurrogatePair(value, i)) return false;
                i++;
            }
            error = VariableError.InvalidHex;
            if (Mode == TxSendMode.Hex && !HexPayloadParser.IsValid(value)) return false;
        }
        var length = _literal.Length;
        foreach (var slot in _slots) length += values[slot.Name].Length;
        error = VariableError.TooLong;
        if (length > MaxLength) return false;
        command = string.Create(length, (self: this, values), static (target, state) =>
        {
            var from = 0;
            foreach (var slot in state.self._slots)
            {
                var prefix = state.self._literal.AsSpan(from, slot.Offset - from);
                prefix.CopyTo(target);
                target = target[prefix.Length..];
                var value = state.values[slot.Name];
                value.AsSpan().CopyTo(target);
                target = target[value.Length..];
                from = slot.Offset;
            }
            state.self._literal.AsSpan(from).CopyTo(target);
        });
        error = VariableError.None;
        return true;
    }
}
