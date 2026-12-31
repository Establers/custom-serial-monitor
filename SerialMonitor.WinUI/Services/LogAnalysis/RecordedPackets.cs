using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal readonly record struct PacketLocation(long First, long Last, int ByteOffset, int Length, long Segment,
    long RelatedId, long DelayTicks, ModbusReadMatch? Read, ProtocolDirection Direction, ModbusFrameKind Kind,
    ProtocolFrameStatus Status, ProtocolCrcStatus Crc, ProtocolCrcStatus DataCrc, bool Echo, bool Shared);

internal sealed class RecordedPackets : IDisposable
{
    private readonly record struct Link(long Last, long Id);
    private readonly AnalysisIndex<Link> _rx, _tx;
    private readonly AnalysisIndex<PacketLocation> _packets;
    private readonly RecordedProtocolDecoder _decoder;
    internal ProtocolKind Kind { get; }
    internal MatchedRows Errors { get; }
    internal long Count => _packets.Count;
    internal long CrcErrors { get; private set; }
    internal long Incomplete { get; private set; }
    internal long Replies { get; private set; }
    internal long Size => _packets.Size + _rx.Size + _tx.Size + Errors.Size;
    internal PacketLocation At(long id) => _packets[id - 1];

    internal RecordedPackets(ProtocolKind kind, AnalysisStorage storage)
    {
        Kind = kind;
        _rx = new(storage);
        _tx = new(storage);
        _packets = new(storage);
        Errors = new(storage);
        _decoder = new(kind, Append);
    }

    internal void Process(SavedRecord record, CancellationToken token)
    {
        if (!record.IsData || record.Line is not { IsExternalInput: false } line) return;
        if (line.RawBytes is not { Length: > 0 } bytes) { Break(); return; }
        _decoder.Feed(record.Number, line.Direction == LogDirection.Tx ? ProtocolDirection.Tx : ProtocolDirection.Rx,
            bytes, line.Timestamp, token);
    }

    internal void Break() => _decoder.EndSegment();
    internal void Finish() { Break(); Errors.Finish(); }

    private void Append(RecordedFrame frame)
    {
        var p = frame.Packet;
        var modbus = p as ModbusRtuFrame;
        var bacnet = p as BacnetMstpFrame;
        var match = modbus?.ResponseMatch;
        if (match is { } m)
        {
            Replies++;
            _packets[m.RequestId - 1] = At(m.RequestId) with { RelatedId = p.Id };
        }
        if (p.CrcStatus == ProtocolCrcStatus.Invalid) CrcErrors++;
        if (p.Status == ProtocolFrameStatus.Incomplete) Incomplete++;
        if (p.Status != ProtocolFrameStatus.Decoded) Errors.Add(p.Id);
        _packets.Add(new(frame.FirstRow, frame.LastRow, frame.ByteOffset, p.Length, p.Session,
            match?.RequestId ?? 0, match?.ObservedDelay?.Ticks ?? 0, modbus?.ReadMatch, p.Direction,
            modbus?.Kind ?? default, p.Status, bacnet?.HeaderCrc ?? p.CrcStatus, bacnet?.DataCrc ?? default,
            frame.PossibleEcho, match?.SharedReceive ?? false));
        (p.Direction == ProtocolDirection.Rx ? _rx : _tx).Add(new(frame.LastRow, p.Id));
    }

    // Assembly order can differ from source order between RX and TX.
    internal long Find(SavedRecord record)
    {
        if (!record.IsData || record.Line!.IsExternalInput) return 0;
        var links = record.Line.Direction == LogDirection.Rx ? _rx : _tx;
        long position = links.LowerBound(l => l.Last < record.Number);
        if (position == links.Count) return 0;
        long id = links[position].Id;
        return At(id).First <= record.Number ? id : 0;
    }

    internal IProtocolFrame Read(long id, SavedLog.Cursor cursor, CancellationToken token)
        => Read(id, cursor, token, At(id));

    internal IProtocolFrame Read(long id, SavedLog.Cursor cursor, CancellationToken token, PacketLocation entry)
    {
        token.ThrowIfCancellationRequested();
        var data = new byte[entry.Length];
        var direction = entry.Direction == ProtocolDirection.Rx ? LogDirection.Rx : LogDirection.Tx;
        int written = 0;
        var time = cursor.Read(entry.First).Line!.Timestamp;
        for (long row = entry.First; row <= entry.Last && written < data.Length; row++)
        {
            token.ThrowIfCancellationRequested();
            var record = cursor.Read(row);
            if (record.Line is not { RawBytes: { } raw, IsExternalInput: false } l || l.Direction != direction) continue;
            var bytes = raw.AsSpan(row == entry.First ? entry.ByteOffset : 0);
            int take = Math.Min(data.Length - written, bytes.Length);
            bytes[..take].CopyTo(data.AsSpan(written));
            written += take;
        }
        if (written != data.Length) throw new InvalidDataException("Incomplete packet reference.");
        if (Kind == ProtocolKind.BacnetMstp)
            return new BacnetMstpFrame(id, entry.Segment, time, entry.Direction, data, entry.Status, entry.Crc, entry.DataCrc);
        return new ModbusRtuFrame(id, entry.Segment, time, entry.Direction, data, entry.Kind, (ModbusCrcStatus)entry.Crc)
        {
            CaptureSegment = entry.Segment, ReadMatch = entry.Read,
            ResponseMatch = entry.RelatedId > 0 && entry.RelatedId < id
                ? new(entry.RelatedId, entry.DelayTicks > 0 ? TimeSpan.FromTicks(entry.DelayTicks) : null, entry.Shared) : null
        };
    }

    // Match the live request window's bounded working set, anchored at any
    // packet in the file, independently of the complete on-disk packet list.
    internal ModbusRequestActivity[] Recent(long id, SavedLog.Cursor cursor, CancellationToken token)
    {
        var anchor = Read(id, cursor, token);
        if (anchor is not ModbusRtuFrame || anchor.Timestamp < DateTimeOffset.MinValue.AddMinutes(1)) return [];
        var frames = new List<IProtocolFrame>();
        for (long i = id; i > Math.Max(0, id - ModbusRtuAnalyzer.DefaultHistoryCapacity); i--)
        {
            token.ThrowIfCancellationRequested();
            var location = At(i);
            if (location.Segment != anchor.Session) break;
            if (!location.Echo) frames.Add(Read(i, cursor, token, location));
        }
        frames.Reverse();
        return ModbusRequestActivity.Summarize(frames, anchor.Timestamp);
    }

    public void Dispose()
    {
        _packets.Dispose();
        _rx.Dispose();
        _tx.Dispose();
        Errors.Dispose();
    }
}
