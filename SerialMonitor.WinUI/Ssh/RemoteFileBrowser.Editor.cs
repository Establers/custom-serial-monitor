using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    internal SshTab SourceTab => _tab;
    internal bool CanReveal => !_closed && !Busy && _drag is null && _tab.CanBrowseFiles;

    internal Task RevealAsync(string path)
    {
        if (!CanReveal || !_tab.ShowEditorFolder(this)) return Task.CompletedTask;
        return RunAsync(token => ListAsync(ParentPath(path), false, token, path));
    }

    private Task OpenItemAsync(RemoteEntry entry) =>
        entry.Directory ? Navigate(entry.Path) : OpenTextAsync(entry, plain: false);

    private async Task OpenTextAsync(RemoteEntry entry, bool plain)
    {
        if (!entry.File || _host.SelectOpenEditor(this, entry.Path)) return;
        // Start WebView initialization alongside the SFTP read. A failed read,
        // disconnect or intervening navigation must not leave an idle browser.
        var surface = _host.PrepareEditor(this);
        try
        {
            var file = await EditAsync((service, token) => service.ReadTextAsync(entry, token), false);
            if (!_closed)
                _host.OpenEditor(_tab, this, file, plain, surface);
        }
        catch (RemoteTextException ex) { Message(RemoteEditorTab.TextError(ex.Reason)); }
        catch (InvalidDataException) { Message(RemoteEditorTab.FormatError); }
        finally { surface.DisposeIfUnused(); }
    }

    // Use the browser's existing pinned SFTP session and single-operation gate.
    // A detached editor never acquires credentials from a subsequent login.
    internal async Task<RemoteTextFile> EditAsync(
        Func<SftpService, CancellationToken, Task<RemoteTextFile>> action, bool saving, CancellationToken cancel = default)
    {
        if (_closed) throw new OperationCanceledException();
        if (Busy || _drag is not null)
            throw new IOException(UiText.Get("SftpEditorBusy", "Wait for the current SFTP operation to finish."));

        RemoteTextFile? result = null;
        Exception? failure = null;
        await StartOperationAsync(async sessionToken =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, cancel);
            var token = linked.Token;
            try { result = await Task.Run(() => action(_files!, token), token); }
            finally
            {
                if (saving && !_closed)
                {
                    // A failed refresh must not turn a successful write into a retry.
                    try { await RefreshAfterChangeAsync(token); }
                    catch (Exception ex) { Message(ex.Message); }
                }
            }
        }, false, ex => failure = ex);
        if (failure is not null) throw failure;
        return result ?? throw new OperationCanceledException();
    }
}
