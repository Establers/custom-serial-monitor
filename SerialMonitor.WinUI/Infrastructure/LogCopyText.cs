using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Infrastructure;

internal sealed record LogCopyText(string Text, int LineCount)
{
    public static Task<LogCopyText?> PrepareAsync(LogViewModel log, LogDirection? from, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<LogCopyText?>(token);
        // Freeze the selected window on its owner thread. The worker sees
        // only completed search text and the value of the last open row.
        var lines = log.GetVisibleSearchContentSnapshot();
        return Task.Run(() => Build(lines, from, token), token);
    }

    public static LogCopyText? Build(IReadOnlyList<VisibleLogSearchLine> lines, LogDirection? from, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var first = 0;
        if (from.HasValue)
        {
            first = lines.Count - 1;
            for (; first >= 0; first--)
            {
                if ((first & 255) == 0) token.ThrowIfCancellationRequested();
                var row = lines[first];
                if (from == LogDirection.Mark ? row.FullText.Contains("MARK >", StringComparison.Ordinal)
                    : row.Direction == from) break;
            }
            if (first < 0) return null;
        }
        var count = lines.Count - first;
        if (count == 0) return new("", 0);
        if (count == 1) return new(lines[first].FullText, 1);
        var length = checked((count - 1) * Environment.NewLine.Length);
        for (int i = first; i < lines.Count; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            length = checked(length + lines[i].FullText.Length);
        }
        token.ThrowIfCancellationRequested();
        var text = string.Create(length, (lines, first, token), static (output, state) =>
        {
            for (int i = state.first; i < state.lines.Count; i++)
            {
                if ((i & 255) == 0) state.token.ThrowIfCancellationRequested();
                if (i > state.first)
                {
                    Environment.NewLine.AsSpan().CopyTo(output);
                    output = output[Environment.NewLine.Length..];
                }
                var row = state.lines[i].FullText;
                row.AsSpan().CopyTo(output);
                output = output[row.Length..];
            }
        });
        return new(text, count);
    }
}
