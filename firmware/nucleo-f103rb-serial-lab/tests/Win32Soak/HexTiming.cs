using System.Diagnostics;

internal sealed class HexTiming
{
    // Each sample describes a single chunk. For consecutive reads,
    // consumer gap = read gap + current lag - previous lag.
    internal readonly record struct Sample(long Offset, int Bytes, bool First,
        double ReadMs, double PreviousLagMs, double LagMs, double ConsumerMs);

    private long _lastRead;
    public int Request { get; private set; }
    public Sample? First { get; private set; }
    public Sample? LargestReadGap { get; private set; }
    public Sample? LargestConsumerGap { get; private set; }
    public Sample? LargestLag { get; private set; }

    // Fixed-size observations for the most recent HEX exchange. The first
    // read includes TX and board response time, so keep it out of gap peaks.
    internal void Observe(int request, long offset, int bytes, long previousDelivery, long read, long delivery)
    {
        var first = request != Request;
        long start = first ? previousDelivery : _lastRead;
        if (start > previousDelivery || read < start || delivery < read || delivery < previousDelivery)
            throw new InvalidDataException($"Inconsistent HEX read timestamps at offset {offset}.");
        var sample = new Sample(offset, bytes, first,
            Milliseconds(read - start), Milliseconds(previousDelivery - start),
            Milliseconds(delivery - read), Milliseconds(delivery - previousDelivery));
        _lastRead = read;
        if (first)
        {
            Request = request;
            First = LargestLag = sample;
            LargestReadGap = LargestConsumerGap = null;
            return;
        }
        if (LargestReadGap is not { } r || sample.ReadMs > r.ReadMs) LargestReadGap = sample;
        if (LargestConsumerGap is not { } c || sample.ConsumerMs > c.ConsumerMs) LargestConsumerGap = sample;
        if (LargestLag is not { } l || sample.LagMs > l.LagMs) LargestLag = sample;
    }

    private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;

    internal static void SelfTest()
    {
        // The second read is already waiting when the first reaches the consumer.
        var timing = new HexTiming();
        timing.Observe(1, 0, 10, 100, 120, 150);
        timing.Observe(1, 10, 11, 150, 125, 160);
        timing.Observe(1, 21, 12, 160, 200, 205);
        timing.Observe(1, 33, 13, 205, 210, 400);
        if (timing.First?.ReadMs != Milliseconds(20) || timing.LargestReadGap?.Offset != 21 ||
            timing.LargestConsumerGap is not { Offset: 33 } gap || gap.ReadMs != Milliseconds(10) ||
            gap.PreviousLagMs != Milliseconds(5) || gap.LagMs != Milliseconds(190) ||
            gap.ConsumerMs != Milliseconds(195) || timing.LargestLag?.Offset != 33)
            throw new InvalidDataException("HEX latency attribution failed.");
        timing.Observe(2, 46, 1, 900, 901, 902);
        if (timing.LargestReadGap != null || timing.LargestConsumerGap != null ||
            timing.First?.ReadMs != Milliseconds(1) || timing.LargestLag?.Offset != 46)
            throw new InvalidDataException("Latency crossed the request boundary.");
        try { timing.Observe(2, 47, 1, 902, 900, 903); }
        catch (InvalidDataException)
        {
            Console.WriteLine("PASS first response, read gap, delivery lag and timestamp order.");
            return;
        }
        throw new InvalidDataException("Accepted a timestamp reversal.");
    }
}
