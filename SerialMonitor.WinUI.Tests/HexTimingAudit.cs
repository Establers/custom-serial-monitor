using System.Diagnostics;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Tests;

internal readonly record struct HexTestWrite(int Group, int Packet, int End, long Started, long Returned);
internal readonly record struct HexTestRead(int Length, bool Idle, long Timestamp,
    HexBoundaryRisk Risk = HexBoundaryRisk.None);

// Compare boundaries by exclusive byte offset. One split must not shift the
// apparent identity of every later group. Write timestamps are host-side
// observations, not proof of a particular electrical inter-byte interval.
internal sealed record HexTimingAudit(
    bool SenderValid, int[] Planned, int[] Native, int[] Displayed, List<string> Report)
{
    internal static HexTimingAudit Compare(IReadOnlyList<byte[]> expected, IReadOnlyList<HexTestWrite> writes,
        IReadOnlyList<HexTestRead> reads, IReadOnlyList<byte[]> actual, int idleMs)
    {
        var planned = Ends(expected);
        var displayed = Ends(actual);
        var native = new List<int>();
        var report = new List<string>();
        int position = 0;
        foreach (var read in reads)
        {
            if (read.Risk != HexBoundaryRisk.None)
                report.Add($"HEX uncertain offset={position} bytes={read.Length} risk={read.Risk}");
            position += read.Length;
            if (read.Idle) native.Add(position);
        }

        var timeout = TimeSpan.FromMilliseconds(idleMs);
        var gaps = new Dictionary<int, TimeSpan>();
        var invalid = new HashSet<int>();
        for (int i = 1; i < writes.Count; i++)
        {
            var prev = writes[i - 1];
            var current = writes[i];
            var gap = Stopwatch.GetElapsedTime(prev.Returned, current.Started);
            gaps.Add(prev.End, gap);
            if ((prev.Group != current.Group) != (gap >= timeout))
            {
                invalid.Add(prev.End);
                report.Add($"HEX sender group={prev.Group} packet={prev.Packet} offset={prev.End} " +
                    $"gap={gap.TotalMilliseconds:F4}ms idle={idleMs}ms nextGroup={current.Group}");
            }
        }

        var driverEdges = native.ToArray();
        foreach (int offset in planned.Concat(driverEdges).Concat(displayed).Concat(invalid).Distinct().Order())
        {
            bool want = Array.BinarySearch(planned, offset) >= 0;
            bool driver = Array.BinarySearch(driverEdges, offset) >= 0;
            bool app = Array.BinarySearch(displayed, offset) >= 0;
            if (want == driver && driver == app && !invalid.Contains(offset)) continue;
            var gap = gaps.TryGetValue(offset, out var measured) ? $"{measured.TotalMilliseconds:F4}ms" : "n/a";
            report.Add($"HEX edge offset={offset} gap={gap} planned={want} nativeIdle={driver} displayed={app}");
        }
        report.Insert(0, $"HEX audit senderViolations={invalid.Count} planned={planned.Length} " +
            $"nativeIdle={driverEdges.Length} displayed={displayed.Length} " +
            $"nativeMatchesPlan={planned.AsSpan().SequenceEqual(driverEdges)} " +
            $"displayMatchesNative={driverEdges.AsSpan().SequenceEqual(displayed)}");
        return new(invalid.Count == 0, planned, driverEdges, displayed, report);
    }

    private static int[] Ends(IReadOnlyList<byte[]> groups)
    {
        var ends = new int[groups.Count];
        int offset = 0;
        for (int i = 0; i < groups.Count; i++) ends[i] = offset += groups[i].Length;
        return ends;
    }
}
