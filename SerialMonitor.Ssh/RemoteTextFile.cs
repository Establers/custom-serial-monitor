using System.Security.Cryptography;
using System.Text;

namespace SerialMonitor.Ssh;

public sealed class RemoteEditConflictException() : IOException("Remote file changed. Reload it before saving.");

public sealed class RemoteSaveUnconfirmedException(Exception cause) :
    IOException("Could not confirm the remote save. Check the file and permissions on the device.", cause);

// Only one bounded UTF-8 snapshot is retained. The editor uses LF internally.
public sealed class RemoteTextFile
{
    public const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public RemoteEntry Entry { get; }
    public string Text { get; }
    public bool Bom { get; }
    public string NewLine { get; }
    internal int Owner { get; }
    internal int Group { get; }
    internal byte[] Digest { get; }

    internal RemoteTextFile(RemoteEntry entry, int owner, int group, byte[] bytes)
    {
        (Entry, Owner, Group) = (entry, owner, group);
        Digest = SHA256.HashData(bytes);
        Bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string raw;
        try { raw = Utf8.GetString(bytes.AsSpan(Bom ? 3 : 0)); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Not UTF-8 text.", ex); }
        NewLine = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        Text = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (NewLine == "\r\n" && raw.Count(c => c == '\r') != raw.Count(c => c == '\n'))
            throw new InvalidDataException("Mixed line endings.");
        Validate(Text);
    }

    // Saving updates the conflict baseline, but does not reopen the document.
    // An edit may remove every newline or insert a literal leading U+FEFF.
    internal RemoteTextFile(RemoteEntry entry, int owner, int group, RemoteTextFile previous, string text, byte[] digest)
    {
        (Entry, Owner, Group, Digest) = (entry, owner, group, digest);
        (Text, Bom, NewLine) = (text, previous.Bom, previous.NewLine);
    }

    private static void Validate(string text)
    {
        // ESC is data here. Device logs can contain ANSI color sequences.
        if (text.Length > MaxBytes || text.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\u001b')))
            throw new InvalidDataException("Expected UTF-8 text with LF or CRLF line endings.");
    }

    internal byte[] Encode(string text)
    {
        Validate(text);
        var raw = (Bom ? "\uFEFF" : "") + text.Replace("\n", NewLine, StringComparison.Ordinal);
        if (Utf8.GetByteCount(raw) > MaxBytes) throw new InvalidDataException("Text exceeds 1 MiB.");
        return Utf8.GetBytes(raw);
    }
}

public sealed partial class SftpService
{
    public Task<RemoteTextFile> ReadTextAsync(RemoteEntry entry, CancellationToken token) =>
        ReadTextCoreAsync(entry.Path, entry, token);

    public Task<RemoteTextFile> ReloadTextAsync(RemoteTextFile file, CancellationToken token) =>
        ReadTextCoreAsync(file.Entry.Path, null, token);

    private async Task<RemoteTextFile> ReadTextCoreAsync(string path, RemoteEntry? selected, CancellationToken token)
    {
        var item = await ReadRegularFileAsync(path, token).ConfigureAwait(false);
        if (selected is not null) CheckSelection(selected, item);
        if (item.Length is < 0 or > RemoteTextFile.MaxBytes || !IsPermissionMode(ReadMode(item)))
            throw new InvalidDataException("Unsupported file size or special permissions.");
        using var data = new MemoryStream((int)item.Length);
        var input = await OpenReadAsync(path, token).ConfigureAwait(false);
        try { await TransferStream.CopyAsync(input, data, item.Length, IgnoreProgress, token).ConfigureAwait(false); }
        finally { await CloseReadAsync(input, token).ConfigureAwait(false); }
        var result = new RemoteTextFile(Describe(item), item.UserId, item.GroupId, data.ToArray());
        await VerifyRemoteAsync(item, result.Digest, IgnoreProgress, token).ConfigureAwait(false);
        return result;
    }

    private static void IgnoreProgress(TransferProgress _) { }

    public async Task<RemoteTextFile> SaveTextAsync(RemoteTextFile file, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = file.Encode(text);
        var path = file.Entry.Path;
        var directory = ParentOf(path);
        var original = await ReadRegularFileAsync(path, token).ConfigureAwait(false);
        if (Describe(original) != file.Entry || original.UserId != file.Owner || original.GroupId != file.Group ||
            !(await RemoteDigestAsync(original, TransferStage.CheckingDestination, IgnoreProgress, token)
                .ConfigureAwait(false)).AsSpan().SequenceEqual(file.Digest))
            throw new RemoteEditConflictException();
        if (text == file.Text) return file;

        // PublishAsync verifies the original again immediately before POSIX rename.
        using var input = new MemoryStream(bytes, writable: false);
        var digest = SHA256.HashData(bytes);
        await PublishAsync(input, directory, path, original, file.Digest, IgnoreProgress, token, digest).ConfigureAwait(false);

        // The server acknowledged the rename. A subsequent cancellation cannot
        // undo it. Bound verification independently of the original request.
        using var confirmation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var saved = await ReadRegularFileAsync(path, confirmation.Token).ConfigureAwait(false);
            if (saved.Length != bytes.Length || saved.UserId != file.Owner || saved.GroupId != file.Group ||
                ReadMode(saved) != file.Entry.Mode)
                throw new IOException("File size, owner, group or mode changed after replacement.");
            await VerifyRemoteAsync(saved, digest, IgnoreProgress, confirmation.Token).ConfigureAwait(false);
            return new RemoteTextFile(Describe(saved), saved.UserId, saved.GroupId, file, text, digest);
        }
        catch (Exception ex) { throw new RemoteSaveUnconfirmedException(ex); }
    }
}
