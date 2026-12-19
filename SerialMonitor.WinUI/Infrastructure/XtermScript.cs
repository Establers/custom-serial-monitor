using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;

namespace SerialMonitor.WinUI.Infrastructure;

internal static class XtermScript
{
    public static string Append(string text, bool autoScroll, long requestId, long? sessionId)
    {
        var scroll = autoScroll ? "true" : "false";
        return sessionId.HasValue
            ? Build("window.serialMonitorAppendDirectOutput && window.serialMonitorAppendDirectOutput(",
                text, string.Create(CultureInfo.InvariantCulture, $", {sessionId.Value}, {scroll}, {requestId});"))
            : Build("window.serialMonitorAppendLog ? window.serialMonitorAppendLog(",
                text, string.Create(CultureInfo.InvariantCulture, $", {scroll}, {requestId}) : false;"));
    }

    public static string Replace(string text, long requestId) =>
        Build("window.serialMonitorQueueReplaceChunk && window.serialMonitorCommitReplaceLog && window.serialMonitorQueueReplaceChunk(",
            text, string.Create(CultureInfo.InvariantCulture, $") && window.serialMonitorCommitReplaceLog(false, {requestId});"));

    // Measure with fixed scratch space instead of renting worst-case buffers
    // for the entire chunk on each worker. Encode only data, never script syntax.
    private static string Build(string prefix, string text, string suffix)
    {
        var remaining = text.AsSpan();
        Span<char> scratch = stackalloc char[2048];
        var length = prefix.Length + 2 + suffix.Length;
        while (!remaining.IsEmpty)
        {
            JavaScriptEncoder.Default.Encode(remaining, scratch, out var consumed, out var written);
            if (consumed == 0) throw new InvalidOperationException("Terminal text encoding made no progress.");
            length = checked(length + written);
            remaining = remaining[consumed..];
        }

        return string.Create(length, (prefix, text, suffix), static (destination, state) =>
        {
            state.prefix.AsSpan().CopyTo(destination);
            destination[state.prefix.Length] = '"';
            var literal = destination.Slice(state.prefix.Length + 1, destination.Length - state.prefix.Length - state.suffix.Length - 2);
            var status = JavaScriptEncoder.Default.Encode(state.text.AsSpan(), literal, out _, out var written);
            if (status != OperationStatus.Done || written != literal.Length)
                throw new InvalidOperationException("Terminal text encoding length mismatch.");
            destination[^(state.suffix.Length + 1)] = '"';
            state.suffix.AsSpan().CopyTo(destination[^state.suffix.Length..]);
        });
    }
}
