namespace SerialMonitor.WinUI.Infrastructure;

// Dispatcher-owned, one per setting and WebView. Keep only the latest task,
// so completion of an older write can never mark a newer value as applied.
internal sealed class TerminalSetting<T> where T : notnull
{
    private T? _value;
    private Task<bool>? _write;

    public Task<bool> ApplyAsync(T value, Func<T, Task<bool>> write)
    {
        if (_write is { } previous && EqualityComparer<T>.Default.Equals(_value, value) &&
            (!previous.IsCompleted || previous.IsCompletedSuccessfully && previous.Result))
            return previous;

        var current = write(value);
        _value = value;
        _write = current;
        return current;
    }

    // Navigation discards the JavaScript state, even if the URL is unchanged.
    public void Reset() => _write = null;
}
