using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;

namespace SerialMonitor.WinUI.Infrastructure;

internal static class XtermScript
{
    public static string Start(long throughId) => string.Create(CultureInfo.InvariantCulture,
        $"window.serialMonitorStartLogMessages && window.serialMonitorStartLogMessages({throughId});");

    public static string BeginReplace(long throughId) => string.Create(CultureInfo.InvariantCulture,
        $"window.serialMonitorBeginReplaceLog && window.serialMonitorBeginReplaceLog({throughId});");

    public static string Cancel(long throughId) => string.Create(CultureInfo.InvariantCulture,
        $"window.serialMonitorCancelPendingWrites && window.serialMonitorCancelPendingWrites({throughId});");

    // User data goes through WebView2 messaging. Only the small control calls
    // above are scripts, so Chromium never has to compile a batch of log text.
    public static string AppendMessage(string text, bool autoScroll, long requestId, long? sessionId, bool catchUp = false) =>
        Build(text, requestId, replace: false, autoScroll, sessionId ?? 0, catchUp);

    public static string ReplaceMessage(string text, long requestId) =>
        Build(text, requestId, replace: true, autoScroll: false, sessionId: 0, catchUp: false);

    // Measure with fixed scratch space instead of renting worst-case buffers
    // for the entire chunk on each worker. Escape controls including NUL.
    private static string Build(string text, long requestId, bool replace, bool autoScroll, long sessionId, bool catchUp)
    {
        var replay = catchUp ? "\"catchUp\":true," : "";
        var prefix = string.Create(CultureInfo.InvariantCulture,
            $"{{\"type\":\"terminalWrite\",\"requestId\":{requestId},{replay}\"replace\":{(replace ? "true" : "false")},\"autoScroll\":{(autoScroll ? "true" : "false")},\"sessionId\":{sessionId},\"text\":");
        const string suffix = "}";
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
