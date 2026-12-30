using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using SerialMonitor.Tools;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class Com0ComNativeIdleStressTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Com4Com5_RandomThreeToFiveMillisecondPackets_PreserveBytesAndIdleGroups()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("SERIAL_COM0COM_STRESS_TEST"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        const int baudRate = 460_800;
        const int idleTimeoutMs = 15;
        const int groupCount = 80;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var receiver = new SerialService();
        await receiver.ConnectAsync(
            new SerialSettings
            {
                PortName = "COM4",
                BaudRate = baudRate,
                DataBits = 8,
                Parity = SerialParityMode.None,
                StopBits = SerialStopBitsMode.One,
                Handshake = SerialHandshakeMode.None,
                Encoding = RxEncodingMode.Hex
            },
            new SerialReceiveOptions
            {
                UseNativeIdleTimeout = true,
                IdleTimeoutMs = idleTimeoutMs
            },
            timeout.Token);

        using var sender = new Win32Peer("COM5", baudRate);
        sender.Open();
        sender.DiscardOutBuffer();

        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, idleTimeoutMs);
        await pipeline.StartAsync(receiver.ReceivedBytes, new() { Encoding = RxEncodingMode.Hex }, timeout.Token);
        var reads = new List<HexTestRead>(groupCount * 2);
        receiver.BorrowedBytesReceived += (_, chunk) =>
            reads.Add(new(chunk.Length, chunk.EndsAtNativeIdleBoundary, chunk.ReceivedTimestamp, chunk.BoundaryRisk));
        var timing = new GroupTiming[groupCount];
        var writes = new List<HexTestWrite>(groupCount * 8);
        var expectedGroups = SendDeterministicGroups(sender, timing, writes, timeout.Token);
        var expectedBytes = expectedGroups.SelectMany(group => group).ToArray();
        Assert.True(receiver.UsesNativeReceiveIdleTimeout);
        Assert.Equal(idleTimeoutMs, receiver.AppliedReceiveIdleTimeoutMs);
        // Wait for all bytes, not a specific number of ReadFile completions.
        // The bounded trace fits in the log channel even if every read splits.
        while (pipeline.HexEmittedByteCount < expectedBytes.Length)
            await Task.Delay(1, timeout.Token);
        await receiver.DisconnectAsync(timeout.Token);
        await pipeline.DrainAsync(timeout.Token);
        var actualGroups = new List<byte[]>(groupCount);
        var pending = new List<byte>();
        await foreach (var line in pipeline.Logs.ReadAllAsync(timeout.Token))
        {
            Assert.False(line.IsRxStreamBoundary);
            if (line.IsPartialRxTerminator)
            {
                Assert.NotEmpty(pending);
                actualGroups.Add(pending.ToArray());
                pending.Clear();
            }
            else pending.AddRange(Assert.IsType<byte[]>(line.RawBytes));
        }
        Assert.Empty(pending);
        var actualBytes = actualGroups.SelectMany(group => group).ToArray();
        var audit = HexTimingAudit.Compare(expectedGroups, writes, reads, actualGroups, idleTimeoutMs);
        output.WriteLine($"HEX bytes expected={expectedBytes.Length} actual={actualBytes.Length} " +
            $"ordered={expectedBytes.AsSpan().SequenceEqual(actualBytes)}");
        foreach (var line in audit.Report) output.WriteLine(line);
        Assert.Equal(expectedBytes, actualBytes);
        output.WriteLine($"All {expectedBytes.Length} bytes matched in order. {reads.Count} reads, {actualGroups.Count} HEX groups.");
        var limit = Win32SerialTransport.ReadLimit(idleTimeoutMs, baudRate, 65536);
        Assert.All(reads, read => Assert.Equal(read.Length < limit, read.Idle));
        ReportTiming(timing, expectedGroups, actualGroups, reads);
        for (var index = 0; index < Math.Min(groupCount, actualGroups.Count); index++)
        {
            if (expectedGroups[index].Length == actualGroups[index].Length) continue;
            output.WriteLine($"First differing boundary at group {index}: expected {expectedGroups[index].Length} bytes, received {actualGroups[index].Length}.");
            break;
        }
        Assert.Equal(groupCount, actualGroups.Count);
        for (var index = 0; index < expectedGroups.Count; index++)
        {
            Assert.Equal(expectedGroups[index], actualGroups[index]);
        }

        Assert.Equal(expectedBytes.Length, receiver.ReceivedByteCount);
        Assert.Equal(reads.Count, receiver.ReceivedChunkCount);
        Assert.Equal(groupCount, pipeline.HexGroupFlushCount);
        Assert.Equal(expectedBytes.Length, pipeline.HexEmittedByteCount);
        Assert.Equal(0, receiver.ConnectionErrorCount);
        Assert.Equal(0, receiver.SerialFrameErrorCount);
        Assert.Equal(0, receiver.SerialParityErrorCount);
        Assert.Equal(0, receiver.SerialOverrunErrorCount);
        Assert.Equal(0, receiver.SerialRxOverErrorCount);
        // Timing violations remain failures, even when the bytes happened
        // to form 80 groups. Never substitute observed boundaries for the plan.
        Assert.True(audit.SenderValid, "The sender crossed the configured idle threshold. See HEX diagnostics.");
        Assert.Equal(audit.Planned, audit.Native);
        Assert.Equal(audit.Native, audit.Displayed);
        Assert.DoesNotContain(reads, read => read.Risk != HexBoundaryRisk.None);
    }

    [Fact]
    public async Task Com4Com5_LongRunningSoak_PreservesBoundedSequence()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("SERIAL_COM0COM_SOAK_TEST"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        var duration = ReadSoakDuration();
        const int baudRate = 460_800;
        const int idleTimeoutMs = 15;
        using var timeout = new CancellationTokenSource(duration + TimeSpan.FromMinutes(1));
        await using var receiver = new SerialService();
        await receiver.ConnectAsync(
            new SerialSettings
            {
                PortName = "COM4",
                BaudRate = baudRate,
                DataBits = 8,
                Parity = SerialParityMode.None,
                StopBits = SerialStopBitsMode.One,
                Handshake = SerialHandshakeMode.None,
                Encoding = RxEncodingMode.Hex
            },
            new SerialReceiveOptions
            {
                UseNativeIdleTimeout = true,
                IdleTimeoutMs = idleTimeoutMs
            },
            timeout.Token);

        using var sender = new Win32Peer("COM5", baudRate);
        sender.Open();
        sender.DiscardOutBuffer();

        var expectedGroups = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
        var producer = Task.Run(
            () => ProduceSoakGroupsAsync(sender, expectedGroups.Writer, duration, timeout.Token),
            CancellationToken.None);
        var receivedGroups = 0L;
        var heartbeat = Stopwatch.StartNew();
        var pendingActual = Array.Empty<byte>();
        var pendingActualOffset = 0;

        try
        {
            while (await expectedGroups.Reader.WaitToReadAsync(timeout.Token))
            {
                while (expectedGroups.Reader.TryRead(out var expected))
                {
                    var expectedOffset = 0;
                    while (expectedOffset < expected.Length)
                    {
                        if (pendingActualOffset == pendingActual.Length)
                        {
                            using var actual = await receiver.ReceivedBytes.ReadAsync(timeout.Token);
                            pendingActual = actual.Bytes;
                            pendingActualOffset = 0;
                        }

                        var expectedRemaining = expected.Length - expectedOffset;
                        var actualRemaining = pendingActual.Length - pendingActualOffset;
                        var compareLength = Math.Min(expectedRemaining, actualRemaining);
                        Assert.Equal(
                            expected.AsSpan(expectedOffset, compareLength).ToArray(),
                            pendingActual.AsSpan(pendingActualOffset, compareLength).ToArray());
                        expectedOffset += compareLength;
                        pendingActualOffset += compareLength;
                    }

                    receivedGroups++;

                    if (heartbeat.Elapsed >= TimeSpan.FromSeconds(30))
                    {
                        Console.WriteLine(
                            $"soak heartbeat groups={receivedGroups:N0} bytes={receiver.ReceivedByteCount:N0} " +
                            $"chunks={receiver.ReceivedChunkCount:N0} errors={receiver.ConnectionErrorCount:N0}");
                        heartbeat.Restart();
                    }
                }
            }

            await producer;
        }
        finally
        {
            timeout.Cancel();
            expectedGroups.Writer.TryComplete();
            try
            {
                await producer.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
            }

            await receiver.DisconnectAsync(CancellationToken.None);
        }

        Assert.True(receivedGroups > 0);
        Assert.Equal(0, receiver.ConnectionErrorCount);
        Assert.Equal(0, receiver.SerialFrameErrorCount);
        Assert.Equal(0, receiver.SerialParityErrorCount);
        Assert.Equal(0, receiver.SerialOverrunErrorCount);
        Assert.Equal(0, receiver.SerialRxOverErrorCount);
    }

    private static async Task ProduceSoakGroupsAsync(
        Win32Peer sender,
        ChannelWriter<byte[]> expectedWriter,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        var random = new Random(384_009_600);
        var sequence = 0;
        var group = 0;
        var deadline = DateTimeOffset.UtcNow + duration;
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                var expected = SendSoakGroup(sender, ref sequence, group++, random, cancellationToken);
                await expectedWriter.WriteAsync(expected, cancellationToken);
                PreciseDelay(TimeSpan.FromMilliseconds(32 + random.NextDouble() * 8), cancellationToken);
            }
        }
        finally
        {
            expectedWriter.TryComplete();
        }
    }

    private static byte[] SendSoakGroup(
        Win32Peer sender,
        ref int sequence,
        int group,
        Random random,
        CancellationToken cancellationToken)
    {
        using var expectedGroup = new MemoryStream();
        var packetCount = random.Next(2, 9);
        for (var packetIndex = 0; packetIndex < packetCount; packetIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var packet = CreatePacket(random.Next(24, 97), sequence++, group, random);
            sender.Write(packet, cancellationToken);
            expectedGroup.Write(packet);

            if (packetIndex + 1 < packetCount)
            {
                PreciseDelay(TimeSpan.FromMilliseconds(3 + random.NextDouble() * 2), cancellationToken);
            }
        }

        return expectedGroup.ToArray();
    }

    private static TimeSpan ReadSoakDuration()
    {
        var value = Environment.GetEnvironmentVariable("SERIAL_COM0COM_SOAK_HOURS");
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) || hours <= 0)
        {
            throw new InvalidOperationException(
                "SERIAL_COM0COM_SOAK_HOURS must be a positive invariant-culture number.");
        }

        return TimeSpan.FromHours(hours);
    }

    private readonly record struct GroupTiming(long Start, long LastWrite, double MaxInnerMs, int Queued);

    private void ReportTiming(GroupTiming[] timing, IReadOnlyList<byte[]> expected, List<byte[]> actual,
        List<HexTestRead> reads)
    {
        // Compare cumulative offsets so a single merge does not shift every
        // later match. Write returns after admission, not necessarily delivery.
        var boundaries = new Dictionary<int, long>();
        var completions = new Dictionary<int, long>();
        var bytes = 0;
        foreach (var read in reads)
            completions[bytes += read.Length] = read.Timestamp;
        bytes = 0;
        foreach (var group in actual)
            boundaries[bytes += group.Length] = completions.GetValueOrDefault(bytes);
        bytes = 0;
        var shortest = double.MaxValue;
        for (int i = 0; i < timing.Length; i++)
        {
            var group = timing[i];
            var start = bytes;
            bytes += expected[i].Length;
            var split = boundaries.Keys.Any(offset => offset > start && offset < bytes);
            var gap = i + 1 < timing.Length
                ? Stopwatch.GetElapsedTime(group.LastWrite, timing[i + 1].Start).TotalMilliseconds
                : double.PositiveInfinity;
            shortest = Math.Min(shortest, gap);
            var completion = boundaries.TryGetValue(bytes, out var at)
                ? $"{Stopwatch.GetElapsedTime(group.LastWrite, at).TotalMilliseconds:F2}ms" : "merged";
            if (i == 0 || split || at == 0 || group.MaxInnerMs >= 15)
                output.WriteLine($"timing group={i} split={split} innerMax={group.MaxInnerMs:F2}ms afterWrite={group.Queued}B nextWrite={gap:F2}ms completion={completion}");
        }
        output.WriteLine($"timing maxInner={timing.Max(t => t.MaxInnerMs):F2}ms minBetween={shortest:F2}ms");
    }

    private static IReadOnlyList<byte[]> SendDeterministicGroups(
        Win32Peer sender,
        GroupTiming[] timing,
        List<HexTestWrite> writes,
        CancellationToken cancellationToken)
    {
        var groupCount = timing.Length;
        var random = new Random(384_009_600);
        var groups = new List<byte[]>(groupCount);
        var sequence = 0;
        var offset = 0;

        for (var group = 0; group < groupCount; group++)
        {
            using var expectedGroup = new MemoryStream();
            var packetCount = random.Next(2, 9);
            long first = 0, last = 0;
            double maxInner = 0;
            for (var packetIndex = 0; packetIndex < packetCount; packetIndex++)
            {
                var packet = CreatePacket(random.Next(24, 97), sequence++, group, random);
                var now = Stopwatch.GetTimestamp();
                if (packetIndex == 0) first = now;
                else maxInner = Math.Max(maxInner, Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
                sender.Write(packet, cancellationToken);
                last = Stopwatch.GetTimestamp();
                offset += packet.Length;
                writes.Add(new(group, packetIndex, offset, now, last));
                expectedGroup.Write(packet);

                if (packetIndex + 1 < packetCount)
                {
                    PreciseDelay(TimeSpan.FromMilliseconds(3 + (random.NextDouble() * 2)), cancellationToken);
                }
            }

            timing[group] = new(first, last, maxInner, sender.BytesToWrite);
            groups.Add(expectedGroup.ToArray());
            // More than twice the configured 15 ms timeout gives the scheduler
            // enough guard band while still exercising a dense packet stream.
            PreciseDelay(TimeSpan.FromMilliseconds(32 + (random.NextDouble() * 8)), cancellationToken);
        }

        sender.Flush(cancellationToken);
        return groups;
    }

    private static byte[] CreatePacket(int length, int sequence, int group, Random random)
    {
        var packet = new byte[length];
        packet[0] = (byte)'S';
        packet[1] = (byte)'M';
        packet[2] = (byte)'S';
        packet[3] = (byte)'T';
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), sequence);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8, 4), group);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12, 4), length);
        random.NextBytes(packet.AsSpan(16));
        return packet;
    }

    private static void PreciseDelay(TimeSpan delay, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)Math.Round(delay.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            // Sleep(1) can take a full Windows timer tick (~15 ms), which
            // itself ends the group. Sleep only for the long inter-group gap.
            if (remaining > TimeSpan.FromMilliseconds(5))
            {
                Thread.Sleep(Math.Max(1, (int)remaining.TotalMilliseconds - 2));
            }
            else
            {
                Thread.SpinWait(64);
            }
        }
    }
}
