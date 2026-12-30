namespace SerialMonitor.WinUI.Infrastructure;

// Every pattern consumes the same RX bytes. Only the length of the still
// eligible suffix varies (non-overlap for events, restored history for views).
internal sealed class HexMatchWindow<TRule> where TRule : class
{
    internal readonly Dictionary<TRule, int> Lengths = new();
    private byte[] _history = [];
    private byte[] _tail = [];
    private int _bytes;
    internal int RetainedBytes => _tail.Length;

    internal void Clear()
    {
        Lengths.Clear();
        _history = _tail = [];
    }

    internal void Begin(ReadOnlySpan<byte> bytes, int limit, byte[]? restored = null)
    {
        _bytes = bytes.Length;
        _history = restored is { Length: > 0 } && restored.Length > _tail.Length ? restored : _tail;
        _tail = limit > 0 ? HexRuleTail.Keep(_history, bytes, limit) : [];
    }

    internal void Restore(TRule rule, int length, HexMatchWindow<TRule> source)
    {
        Lengths[rule] = length;
        if (length > _tail.Length) _tail = source._tail;
    }

    internal ReadOnlySpan<byte> Previous(int length) => _history.AsSpan(_history.Length - length);

    internal int Advance(TRule rule, int previousLength, int limit)
    {
        var length = Math.Min(Math.Min(limit, _tail.Length), previousLength + _bytes);
        if (length > 0) Lengths[rule] = length;
        else Lengths.Remove(rule);
        return length;
    }

    internal byte[] Capture(int length) => length == 0 ? [] :
        length == _history.Length ? _history : Previous(length).ToArray();
}
