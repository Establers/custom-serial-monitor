using System.Globalization;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    internal readonly record struct XtermRow(long Id, long Time, string Text, bool HasEnding);

    internal XtermSnapshot CaptureXtermSnapshot()
    {
        FlushActivePartialRxLineToNodes();
        return _visibleLines.CaptureDisplay(VisibleCharacterCount);
    }

    internal sealed class XtermSnapshot(IEnumerable<XtermRow> rows, int characters)
    {
        internal int Measure(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return characters;
        }

        internal IEnumerable<string> Chunks(int limit)
        {
            using var buffer = new XtermRestoreBuffer(limit);
            foreach (var _ in WriteChunks(buffer)) yield return buffer.ToString();
        }

        // The caller reserves room for both signed Int64 values and the OSC framing.
        // Format directly to avoid boxing both numbers per row in Debug builds.
        internal static int WriteHeader(Span<char> destination, long lineId, long timestamp)
        {
            XtermLineIdentityOscPrefix.AsSpan().CopyTo(destination);
            var used = XtermLineIdentityOscPrefix.Length;
            if (!lineId.TryFormat(destination[used..], out var id, provider: CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Terminal row ID exceeds transfer limit.");
            used += id;
            destination[used++] = ',';
            if (!timestamp.TryFormat(destination[used..], out var time, provider: CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Terminal timestamp exceeds transfer limit.");
            used += time;
            XtermOscTerminator.AsSpan().CopyTo(destination[used..]);
            return used + XtermOscTerminator.Length;
        }

        // Each MoveNext fills the same scratch space. The caller must finish
        // consuming it before advancing to the next acknowledged chunk.
        internal IEnumerable<int> WriteChunks(XtermRestoreBuffer buffer, CancellationToken cancellationToken = default)
        {
            const int maxHeaderAndEnding = 64;
            var limit = buffer.Capacity;
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, maxHeaderAndEnding);
            var used = 0;
            var empty = true;
            var index = 0;
            foreach (var row in rows)
            {
                if ((index++ & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                empty = false;
                if (used > 0 && used + row.Text.Length + maxHeaderAndEnding > limit)
                {
                    yield return buffer.Commit(used);
                    used = 0;
                }
                used += WriteHeader(buffer.Characters[used..], row.Id, row.Time);
                var offset = 0;
                var ending = row.HasEnding ? Environment.NewLine : "";
                while (used + row.Text.Length - offset + ending.Length > limit)
                {
                    var count = Math.Min(limit - used, row.Text.Length - offset);
                    var end = offset + count;
                    if (count > 0 && end < row.Text.Length &&
                        (char.IsHighSurrogate(row.Text[end - 1]) ||
                         (row.Text[end - 1] == '\r' && row.Text[end] == '\n'))) count--;
                    row.Text.AsSpan(offset, count).CopyTo(buffer.Characters[used..]);
                    offset += count;
                    yield return buffer.Commit(used + count);
                    cancellationToken.ThrowIfCancellationRequested();
                    used = 0;
                }
                row.Text.AsSpan(offset).CopyTo(buffer.Characters[used..]);
                used += row.Text.Length - offset;
                ending.AsSpan().CopyTo(buffer.Characters[used..]);
                used += ending.Length;
            }
            // BeginReplace needs a matching commit even for an empty history.
            if (empty || used > 0) yield return buffer.Commit(used);
        }
    }
}
