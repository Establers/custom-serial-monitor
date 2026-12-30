using SerialMonitor.Core.Protocols;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ProtocolViewModel
{
    private List<IProtocolFrame>? _packetBuffer;
    private Dictionary<long, ProtocolFrameRow>? _rowsById;

    private void ReleaseProjectionBuffers()
    {
        _packetBuffer = null;
        _rowsById = null;
        _requestWindow = null;
    }

    // RX/TX can finish out of order. Never rearrange the retained snapshot:
    // correlation depends on completion order, presentation on observation time.
    private IReadOnlyList<IProtocolFrame> OrderedPackets()
    {
        IReadOnlyList<IProtocolFrame> packets = _displaySource;
        if (_requestFilter is { } key)
        {
            // The scoped view includes both sides of an exchange regardless
            // of the user's ordinary direction/status filter.
            var buffer = _packetBuffer ??= new();
            buffer.AddRange(ModbusRequestActivity.SelectPackets(RequestSource, _requestRefreshAt, key));
            packets = buffer;
        }
        else if (_filter.ActiveCount > 0)
        {
            var buffer = _packetBuffer ??= new();
            foreach (var frame in _displaySource)
                if (_filter.Matches(frame)) buffer.Add(frame);
            packets = buffer;
        }

        for (int i = 1; i < packets.Count; i++)
        {
            if (ComparePackets(packets[i - 1], packets[i]) <= 0) continue;
            var buffer = _packetBuffer ??= new();
            if (!ReferenceEquals(packets, buffer)) buffer.AddRange(packets);
            buffer.Sort(ComparePackets);
            return buffer;
        }
        return packets;
    }

    private static int ComparePackets(IProtocolFrame left, IProtocolFrame right)
    {
        var order = left.Timestamp.CompareTo(right.Timestamp);
        return order != 0 ? order : left.Id.CompareTo(right.Id);
    }

    private bool ProjectPacketRows()
    {
        try
        {
            var packets = OrderedPackets();
            if (packets.Count == 0)
            {
                if (Frames.Count != 0) Frames.Clear();
                return false;
            }

            // The common case is a sliding prefix eviction and an appended tail.
            // Confirm the entire overlap before reusing it, including for filtered lists.
            int removed = 0;
            while (removed < Frames.Count && Frames[removed].Id != packets[0].Id) removed++;
            int retained = Frames.Count - removed;
            bool aligned = retained <= packets.Count;
            for (int i = 0; aligned && i < retained; i++)
                aligned = Frames[removed + i].Id == packets[i].Id;

            if (!aligned || (retained == 0 && Frames.Count > 0))
            {
                var existing = _rowsById ??= new();
                foreach (var row in Frames) existing.Add(row.Id, row);
                Frames.ReplaceAll(packets.Select(packet =>
                    existing.TryGetValue(packet.Id, out var row) ? row : new ProtocolFrameRow(packet)));
                return true;
            }

            int added = packets.Count - retained;
            if (removed + added > 100)
                Frames.RemoveFirstAndAppend(removed, NewRows(packets, retained));
            else
            {
                for (int i = 0; i < removed; i++) Frames.RemoveAt(0);
                for (int i = retained; i < packets.Count; i++) Frames.Add(new ProtocolFrameRow(packets[i]));
            }
            return added > 0;
        }
        finally
        {
            // Retain capacity, never references to evicted packets or rows.
            _packetBuffer?.Clear();
            _rowsById?.Clear();
        }
    }

    private static IEnumerable<ProtocolFrameRow> NewRows(IReadOnlyList<IProtocolFrame> packets, int start)
    {
        for (int i = start; i < packets.Count; i++) yield return new ProtocolFrameRow(packets[i]);
    }
}
