using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

// The preference is shared by this Windows account. Each grant captures a distinct
// persisted revision so a rapid off/on in a second process cannot revive an old ID.
internal sealed class TerminalAccessSettings : IDisposable
{
    private readonly WindowAutomationPolicy _window;
    private readonly string _path;
    private readonly SemaphoreSlim _save = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private volatile string? _revision;
    private int _version;
    internal TerminalPermission? Mode { get; private set; }
    internal bool SaveFailed { get; private set; }
    internal Task Loaded { get; }
    internal Task Pending { get; private set; } = Task.CompletedTask;
    internal event Action? Changed;

    internal TerminalAccessSettings(WindowAutomationPolicy window, string directory)
    {
        _window = window;
        _path = Path.Combine(directory, "terminal-access.txt");
        _window.Restricted += Restrict;
        Loaded = LoadAsync();
        _ = FollowChangesAsync(_stop.Token);
    }

    private string? ReadRevision()
    {
        try
        {
            if (File.Exists(_path + ".off")) return null;
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is 0 or > 80) return null;
            using var reader = new StreamReader(file);
            var line = reader.ReadToEnd();
            return File.Exists(_path + ".off") ? null : line;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // For pipe/writer workers only. The refresh timer is for presentation, never authorization.
    internal Func<bool> CaptureValidation()
    {
        var revision = _revision;
        return () => revision is not null && _revision == revision && ReadRevision() == revision && _revision == revision;
    }

    private void Publish(string? value)
    {
        var fields = value?.Split(':');
        TerminalPermission? next = null;
        // A single name is a preference saved by the original terminal build.
        if (fields is { Length: 1 or 2 } && (fields.Length == 1 || Guid.TryParseExact(fields[1], "N", out _)) &&
            Enum.TryParse<TerminalPermission>(fields[0], out var mode) && fields[0] == Enum.GetName(mode) && Permitted(mode))
            next = mode;
        var revision = next is null ? null : value;
        if (Mode == next && _revision == revision) return;
        _revision = revision;
        Mode = next;
        Changed?.Invoke();
    }

    private async Task LoadAsync()
    {
        await _window.Loaded;
        try
        {
            var saved = await Task.Run(ReadRevision).WaitAsync(TimeSpan.FromSeconds(4));
            if (_version == 0 && !_stop.IsCancellationRequested) Publish(saved);
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Terminal.LoadAccess", ex); }
    }

    private async Task FollowChangesAsync(CancellationToken token)
    {
        try
        {
            await Loaded;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token))
            {
                if (Changed is null || !Pending.IsCompleted || SaveFailed) continue;
                var version = _version;
                var current = await Task.Run(ReadRevision, token);
                if (!token.IsCancellationRequested && _version == version) Publish(current);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Terminal.RefreshAccess", ex); }
    }

    internal bool Permitted(TerminalPermission mode) => Enum.IsDefined(mode) && _window.Permissions.Scope >=
        (mode == TerminalPermission.ReadWrite ? AutomationScope.Full : AutomationScope.ReadOnly);

    private void Restrict() => _ = SetAsync(null);

    internal Task SetAsync(TerminalPermission? mode) => Pending = ApplyAsync(mode);

    private async Task<FileStream> OpenWriterAsync()
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    FileOptions.DeleteOnClose);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && retry < 20)
            {
                await Task.Delay(25).ConfigureAwait(false);
            }
        }
    }

    private async Task SaveAsync(string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Serialize replacement and the fail-closed marker across processes. Never
        // remove the marker on failure: the previous mode may still be writable.
        using var writer = await OpenWriterAsync().ConfigureAwait(false);
        var marker = _path + ".off";
        File.WriteAllText(marker, "Off");
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, value);
            File.Move(temp, _path, true);
            File.Delete(marker);
        }
        finally { File.Delete(temp); }
    }

    private async Task ApplyAsync(TerminalPermission? mode)
    {
        if (_stop.IsCancellationRequested || mode is { } selected && !Permitted(selected)) return;
        var version = ++_version;
        SaveFailed = false;
        _revision = null;
        Mode = null;
        Changed?.Invoke();
        try
        {
            await _save.WaitAsync();
            try
            {
                if (version != _version) return;
                var value = (mode?.ToString() ?? "Off") + ":" + Guid.NewGuid().ToString("N");
                await Task.Run(() => SaveAsync(value));
                if (version == _version && !_stop.IsCancellationRequested) Publish(value);
            }
            finally { _save.Release(); }
        }
        catch (Exception ex)
        {
            if (version != _version || _stop.IsCancellationRequested) return;
            _revision = null;
            Mode = null;
            SaveFailed = true;
            RuntimeDiagnostics.RecordError("Terminal.SaveAccess", ex);
            Changed?.Invoke();
        }
    }

    public void Dispose()
    {
        _window.Restricted -= Restrict;
        _revision = null;
        _stop.Cancel();
        _stop.Dispose();
    }
}
