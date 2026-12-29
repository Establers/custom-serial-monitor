namespace SerialMonitor.WinUI.Infrastructure;

// The synchronous consumer formats each item before requesting the next one.
// A deferred record never leaves the queue or its retained-byte accounting.
internal sealed class UiBatchSlice<T>(MemoryBoundedQueue<T> queue, TimeSpan duration,
    long maxCost, Func<T, long> cost, TimeProvider clock)
{
    public int Count { get; private set; }

    public IEnumerable<T> Read(int limit, bool underPressure = false)
    {
        Count = 0;
        var budget = new UiBatchCostBudget(maxCost);
        var start = clock.GetTimestamp();
        var timeBudget = underPressure ? duration / 2 : duration;
        while (Count < limit && budget.HasRoom && queue.TryDequeue(out var item))
        {
            Count++;
            budget.Add(cost(item));
            yield return item;
            // Include the consumer's formatting work. Always finish at least
            // one record, including an expensive rule or an oversized packet.
            if (clock.GetElapsedTime(start) >= timeBudget) yield break;
        }
    }
}
