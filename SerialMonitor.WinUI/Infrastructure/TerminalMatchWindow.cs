using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// All literal rules see the same bounded prefix and new text. Each rule
// searches at most keyword.Length - 1 older characters, never an old hit.
internal readonly struct TerminalMatchWindow(string history, string text)
{
    private readonly string _combined = string.Concat(history, text);
    internal int PrefixLength { get; } = history.Length;
    internal int Length => _combined.Length;
    internal string Suffix(int length) => _combined[^length..];

    internal int Find(string keyword, StringComparison comparison, int prefixLength) =>
        _combined.AsSpan(PrefixLength - prefixLength).IndexOf(keyword.AsSpan(), comparison);

    internal LogLine Evidence(LogLine line, int prefixLength) => prefixLength == 0 ? line :
        new LogLine(line.Timestamp, line.Direction, _combined[(PrefixLength - prefixLength)..],
            sequenceNumber: line.SequenceNumber, isPartialRxSegment: line.IsPartialRxSegment,
            contentMode: LogRuleMatchMode.Terminal).OnStream(line.RxStreamId, line.Receipt, line.IsExternalInput);

    internal static LogLine Complete(LogLine line, string text) =>
        ReferenceEquals(line.Text, text) && ReferenceEquals(line.DisplayText, text) &&
        line.ContentMode == LogRuleMatchMode.Terminal && !line.IsPartialRxSegment && !line.IsPartialRxTerminator
            ? line : StreamingHighlightRuleMatcher.WithCompletedText(line, text);
}
