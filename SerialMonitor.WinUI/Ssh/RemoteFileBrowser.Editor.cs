using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private Task _metadataRead = Task.CompletedTask;
    private CancellationTokenSource? _metadataCancel;

    // Background checks only borrow an already connected, idle channel.
    // A foreground operation can cancel the check and wait for it to drain.
    internal async Task<bool?> CheckEditorAsync(RemoteTextFile file, CancellationToken token)
    {
        if (!CanReveal || _metadataCancel is not null) return null;
        if (_files is not { Connected: true } files) throw new IOException("SFTP channel unavailable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        _metadataCancel = cancel;
        bool? changed = null;
        Exception? failure = null;
        async Task CheckAsync()
        {
            try { changed = await Task.Run(() => files.HasTextMetadataChangedAsync(file, cancel.Token), cancel.Token); }
            catch (FileNotFoundException) { changed = true; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex) { failure = ex; }
        }
        try
        {
            await (_metadataRead = CheckAsync());
            // Skipping a busy session is normal. A device that does not
            // answer must surface as an unknown state, never as unchanged.
            if (deadline.IsCancellationRequested) throw new TimeoutException("SFTP metadata check timed out.");
            if (failure is not null) throw failure;
            return changed;
        }
        finally { _metadataCancel = null; }
    }

    internal SshTab SourceTab => _tab;
    internal bool CanReveal => !_closed && !Busy && _drag is null && _tab.CanBrowseFiles;

    internal Task RevealAsync(string path)
    {
        if (!CanReveal || !_tab.ShowEditorFolder(this)) return Task.CompletedTask;
        return RunAsync(token => ListAsync(ParentPath(path), false, token, path));
    }

    private Task OpenItemAsync(RemoteEntry entry) =>
        entry.Directory ? Navigate(entry.Path) : OpenTextAsync(entry, plain: false);

    private Task OpenTextAsync(RemoteEntry entry, bool plain) => OpenEditorAsync(entry, plain, false);

    private async Task OpenEditorAsync(RemoteEntry entry, bool plain, bool chooseEncoding)
    {
        if (!entry.File || _host.SelectOpenEditor(this, entry.Path)) return;
        var encoding = RemoteTextEncoding.Auto;
        if (chooseEncoding)
        {
            var folder = _folder;
            if (await SftpEncodingDialog.ChooseAsync(_tab, entry) is not { } choice || !Current(folder)) return;
            encoding = choice.Encoding;
        }
        // Start WebView initialization alongside the SFTP read. A failed read,
        // disconnect or intervening navigation must not leave an idle browser.
        var surface = _host.PrepareEditor(this);
        try
        {
            var file = await EditAsync((service, token) => service.ReadTextAsync(entry, token, encoding), false);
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
