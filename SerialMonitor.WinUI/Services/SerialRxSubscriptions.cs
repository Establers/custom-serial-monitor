using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// A queued read belongs to registrations, not to delegate values. In
// particular, successive sequence runs can subscribe the same instance
// method. Only registration changes allocate a new snapshot.
internal sealed class SerialRxSubscriptions
{
    internal sealed class Entry(Action<long, ReceivedByteChunk> observer)
    {
        private Action<long, ReceivedByteChunk>? _observer = observer;
        internal Action<long, ReceivedByteChunk>? Observer => Volatile.Read(ref _observer);
        internal void Retire() => Volatile.Write(ref _observer, null);
    }

    private Entry[] _entries = [];
    internal Entry[] Snapshot => Volatile.Read(ref _entries);

    internal void Add(Action<long, ReceivedByteChunk>? observers)
    {
        if (observers is null) return;
        lock (this)
        {
            List<Entry> next = [.. _entries];
            foreach (var observer in Delegate.EnumerateInvocationList(observers))
                next.Add(new Entry(observer));
            Volatile.Write(ref _entries, next.ToArray());
        }
    }

    internal void Remove(Action<long, ReceivedByteChunk>? observers)
    {
        if (observers is null) return;
        var remove = observers.GetInvocationList();
        lock (this)
        {
            // Follow Delegate.Remove for duplicates and multicast handlers.
            for (int start = _entries.Length - remove.Length; start >= 0; start--)
            {
                int n = 0;
                while (n < remove.Length && _entries[start + n].Observer!.Equals(remove[n])) n++;
                if (n != remove.Length) continue;
                var next = new Entry[_entries.Length - n];
                Array.Copy(_entries, next, start);
                Array.Copy(_entries, start + n, next, start, next.Length - start);
                for (int i = 0; i < n; i++) _entries[start + i].Retire();
                Volatile.Write(ref _entries, next);
                return;
            }
        }
    }
}
