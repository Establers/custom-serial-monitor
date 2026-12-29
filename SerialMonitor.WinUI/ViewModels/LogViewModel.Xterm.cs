using System.Globalization;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    internal readonly record struct XtermRow(long Id, long Time, string Text, bool HasEnding);

    internal XtermSnapshot CaptureXtermSnapshot()
    {
        FlushActivePartialRxLineToNodes();
        // A late match may recolor earlier fragments, even across a TX.
        // All rows preceding this group have immutable display values.
        var firstMutable = _terminalHighlightLines.TryPeek(out var first)
            ? first.Id : _lastVisibleLine?.Id ?? long.MaxValue;
        return _visibleLines.CaptureDisplay(firstMutable);
    }

    internal sealed class XtermSnapshot(IEnumerable<XtermRow> rows)
    {
        internal int Measure(CancellationToken cancellationToken = default)
        {
            Span<char> digits = stackalloc char[20];
            var length = 0;
            var index = 0;
            foreach (var row in rows)
            {
                if ((index++ & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                row.Id.TryFormat(digits, out var id, provider: CultureInfo.InvariantCulture);
                row.Time.TryFormat(digits, out var time, provider: CultureInfo.InvariantCulture);
                length += XtermLineIdentityOscPrefix.Length + id + 1 + time + XtermOscTerminator.Length
                    + row.Text.Length + (row.HasEnding ? Environment.NewLine.Length : 0);
            }
            return length;
        }

        internal IEnumerable<string> Chunks(int limit)
        {
            using var buffer = new XtermRestoreBuffer(limit);
            foreach (var _ in WriteChunks(buffer)) yield return buffer.ToString();
        }

        // The caller reserves room for both signed Int64 values and the OSC framing.
        // Format directly to avoid boxing both numbers per row in Debug builds.
        private static int WriteHeader(Span<char> destination, in XtermRow row)
        {
            XtermLineIdentityOscPrefix.AsSpan().CopyTo(destination);
            var used = XtermLineIdentityOscPrefix.Length;
            if (!row.Id.TryFormat(destination[used..], out var id, provider: CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Terminal row ID exceeds transfer limit.");
            used += id;
            destination[used++] = ',';
            if (!row.Time.TryFormat(destination[used..], out var time, provider: CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Terminal timestamp exceeds transfer limit.");
            used += time;
            XtermOscTerminator.AsSpan().CopyTo(destination[used..]);
            return used + XtermOscTerminator.Length;
        }

        // Each MoveNext fills the same scratch space. The caller must finish
        // consuming it before advancing to the next acknowledged chunk.
        internal IEnumerable<int> WriteChunks(XtermRestoreBuffer buffer)
        {
            const int maxHeaderAndEnding = 64;
            var limit = buffer.Capacity;
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, maxHeaderAndEnding);
            var used = 0;
            var empty = true;
            foreach (var row in rows)
            {
                empty = false;
                if (used > 0 && used + row.Text.Length + maxHeaderAndEnding > limit)
                {
                    yield return buffer.Commit(used);
                    used = 0;
                }
                used += WriteHeader(buffer.Characters[used..], row);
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
