using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

// Only the local preference survives. SSH destinations, pipe IDs and pending approvals never do.
internal sealed class TerminalAccessSettings
{
    private readonly WindowAutomationPolicy _window;
    private readonly string _path;
    private readonly SemaphoreSlim _save = new(1, 1);
    private int _version;
    internal TerminalPermission? Mode { get; private set; }
    internal Task Loaded { get; }
    internal Task Pending { get; private set; } = Task.CompletedTask;
    internal event Action? Changed;
    internal event Action<Exception>? Failed;

    internal TerminalAccessSettings(WindowAutomationPolicy window, string directory)
    {
        _window = window;
        _path = Path.Combine(directory, "terminal-access.txt");
        _window.Restricted += Restrict;
        Loaded = LoadAsync();
    }

    private async Task LoadAsync()
    {
        await _window.Loaded;
        try
        {
            var saved = await Task.Run(() =>
            {
                using var file = File.OpenRead(_path);
                if (file.Length > 32) return null;
                using var reader = new StreamReader(file);
                return reader.ReadToEnd();
            }).WaitAsync(TimeSpan.FromSeconds(4));
            if (_version == 0 && Enum.TryParse<TerminalPermission>(saved, out var mode) &&
                saved == Enum.GetName(mode) && Permitted(mode))
            {
                Mode = mode;
                Changed?.Invoke();
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Terminal.LoadAccess", ex); }
    }

    internal bool Permitted(TerminalPermission mode) => Enum.IsDefined(mode) && _window.Permissions.Scope >=
        (mode == TerminalPermission.ReadWrite ? AutomationScope.Full : AutomationScope.ReadOnly);

    private void Restrict() => _ = SetAsync(null);

    internal Task SetAsync(TerminalPermission? mode) => Pending = ApplyAsync(mode);

    private async Task ApplyAsync(TerminalPermission? mode)
    {
        if (mode is { } selected && !Permitted(selected)) return;
        var version = ++_version;
        Mode = null;
        Changed?.Invoke();
        try
        {
            await _save.WaitAsync();
            try
            {
                if (version != _version) return;
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, mode?.ToString() ?? "Off");
                        File.Move(temp, _path, true);
                    }
                    finally { File.Delete(temp); }
                });
            }
            finally { _save.Release(); }
            if (version == _version && mode is { } next && Permitted(next))
            {
                Mode = next;
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Terminal.SaveAccess", ex);
            Failed?.Invoke(ex);
        }
    }
}
