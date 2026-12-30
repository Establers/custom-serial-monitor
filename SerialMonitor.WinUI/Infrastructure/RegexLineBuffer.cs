using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// Each immutable link shares the text of one RX segment. Retained pages and
// an asynchronous filter can use an older prefix while RX appends the next.
internal readonly struct RegexPrefix
{
    private sealed record Link(Link? Previous, string Part, int Length);
    private static readonly Link Overflow = new(null, "", RuleRegex.MaxInputLength + 1);
    private readonly Link? _last;
    private RegexPrefix(Link last) => _last = last;
    internal static RegexPrefix Invalid => new(Overflow);
    internal bool IsInvalid => ReferenceEquals(_last, Overflow);
    internal int Length => _last?.Length ?? 0;
    // Charge each link once, including its text in case the original row
    // expires. The shared overflow marker carries no text.
    internal long StorageBytes => _last is null || IsInvalid ? 0 : 48L + 2L * _last.Part.Length;

    internal RegexPrefix Append(string part) => part.Length == 0 ? this :
        new RegexPrefix(new Link(_last, part, Length + part.Length));

    internal string Complete(string last) => _last is null ? last :
        string.Create(Length + last.Length, (Head: _last, Last: last), static (span, state) =>
        {
            state.Last.AsSpan().CopyTo(span[state.Head.Length..]);
            for (var link = state.Head; link is not null; link = link.Previous)
                link.Part.AsSpan().CopyTo(span[(link.Length - link.Part.Length)..]);
        });
}

internal sealed class RegexLineBuffer
{
    internal RegexPrefix Prefix { get; private set; }
    internal int Length => Prefix.IsInvalid ? 0 : Prefix.Length;
    internal void Invalidate() => Prefix = RegexPrefix.Invalid;
    internal void Reset() => Prefix = default;

    internal string? Append(LogLine line, RegexPrefix restoredPrefix = default)
    {
        if (line.IsRxStreamBoundary) { Reset(); return null; }
        if (line.Direction != LogDirection.Rx)
            return line.Text.Length <= RuleRegex.MaxInputLength ? line.Text : null;
        if (restoredPrefix.Length > Prefix.Length) Prefix = restoredPrefix;
        if ((long)Prefix.Length + line.Text.Length > RuleRegex.MaxInputLength) Invalidate();
        if (line.IsPartialRxSegment && !line.IsPartialRxTerminator)
        {
            if (!Prefix.IsInvalid) Prefix = Prefix.Append(line.Text);
            return null;
        }
        var completed = Prefix.IsInvalid ? null : Prefix.Complete(line.Text);
        Reset();
        return completed;
    }

    internal RegexLineBuffer Copy() => new() { Prefix = Prefix };
}
