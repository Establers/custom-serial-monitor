using System.Text.Json;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ProtocolViewModel
{
    private IProtocolFrame? _reference;
    public string ReferenceLabel => _reference is null ? UiText.Get("ProtocolPin", "Pin HEX")
        : UiText.Format("ProtocolUnpin", "Unpin #{0}", _reference.Id);

    internal void ReportInspectionError(string message) => Status = message;

    public void ToggleReference()
    {
        if (_reference is not null) ClearReference();
        else
        {
            _reference = SelectedFrame?.Frame;
            OnPropertyChanged(nameof(ReferenceLabel));
        }
    }

    private void ClearReference()
    {
        _reference = null;
        OnPropertyChanged(nameof(ReferenceLabel));
    }

    public void FilterCrcErrors()
    {
        FilterStatusIndex = (int)ProtocolStatusFilter.CrcError;
        TryApplyFilters();
    }

    internal PacketInsights? Inspect()
    {
        if (SelectedFrame is not { } row) return null;
        var frame = row.Frame;
        // Resolve peers and count exact matches only on demand, even when the list is filtered or frozen.
        var repeats = 0;
        IProtocolFrame? peer = null;
        foreach (var other in _displaySource)
        {
            if (other.Bytes.Span.SequenceEqual(frame.Bytes.Span)) repeats++;
            if (frame is ModbusRtuFrame packet && other is ModbusRtuFrame candidate &&
                packet.Session == candidate.Session && packet.CaptureSegment == candidate.CaptureSegment &&
                (packet.ResponseMatch?.RequestId == candidate.Id || candidate.ResponseMatch?.RequestId == packet.Id))
                peer = candidate;
        }
        return new(row, _reference, peer, repeats, (Analyzer as IObservedResponseTimes)?.GetResponseTimes() ?? default);
    }
}

internal sealed record PacketInsights(ProtocolFrameRow Row, IProtocolFrame? Reference, IProtocolFrame? Peer,
    int Occurrences, ResponseTimes Timing)
{
    public IProtocolFrame Frame => Row.Frame;
    public int[] Differences { get; } = Reference is null ? [] :
        Enumerable.Range(0, Math.Max(Reference.Length, Row.Frame.Length))
            .Where(i => i >= Reference.Length || i >= Row.Frame.Length ||
                        Reference.Bytes.Span[i] != Row.Frame.Bytes.Span[i]).ToArray();

    private static object Describe(IProtocolFrame frame) => new
    {
        frame.Id, frame.Session, frame.Timestamp, Direction = frame.Direction.ToString(), frame.Address, frame.Code,
        frame.Length, Hex = Convert.ToHexString(frame.Bytes.Span), Status = frame.Status.ToString(),
        Crc = frame.CrcStatus.ToString(), Match = (frame as ModbusRtuFrame)?.ResponseMatch,
        Summary = ProtocolPacketPresentation.Summary(new(frame)), Diagnostics = ProtocolPacketPresentation.Diagnostics(frame)
    };

    public string ExportJson() => JsonSerializer.Serialize(new
    {
        Protocol = Frame is ModbusRtuFrame ? "Modbus RTU" : "BACnet MS/TP",
        Packet = Describe(Frame), Occurrences, Peer = Peer is null ? null : Describe(Peer),
        Reference = Reference is null ? null : Describe(Reference),
        ChangedOffsets = Differences, LengthDelta = Frame.Length - Reference?.Length,
        ObservedMilliseconds = Timing.Count == 0 ? (ResponseTimes?)null : Timing
    }, new JsonSerializerOptions { WriteIndented = true });
}

internal static class TimingPresentation
{
    public static string Format(ResponseTimes times) => times.Count == 0 ? UiText.Get("TimingEmpty", "No measurable responses")
        : UiText.Format("TimingSummary", "{0} samples · min {1:0.###} / avg {2:0.###} / max {3:0.###} / P95 {4:0.###} ms",
            times.Count, times.Minimum, times.Average, times.Maximum, times.P95);
}
