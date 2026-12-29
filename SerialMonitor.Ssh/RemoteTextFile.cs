using System.Security.Cryptography;
using System.Text;

namespace SerialMonitor.Ssh;

public sealed class RemoteEditConflictException() : IOException("Remote file changed. Reload it before saving.");

public sealed class RemoteSaveUnconfirmedException(Exception cause) :
    IOException("Could not confirm the remote save. Check the file and permissions on the device.", cause);

public enum RemoteTextError
{
    UnsupportedEncoding, PagedEncoding, Binary, SpecialPermissions, Unrepresentable, TooLarge, BomMismatch
}

public sealed class RemoteTextException(RemoteTextError reason, Exception? cause = null) :
    IOException(reason.ToString(), cause)
{
    public RemoteTextError Reason { get; } = reason;
}

// A bounded LF snapshot, the original encoding, and one EOL for the next save.
public sealed class RemoteTextFile
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public bool IsReadOnly => Entry.Length >= MaxBytes;
    public long PageIndex { get; }
    public long PageCount => RemoteTextPages.Count(Entry.Length);
    private readonly Encoding _encoding;
    public RemoteEntry Entry { get; }
    public string Text { get; }
    public bool Bom => !_encoding.Preamble.IsEmpty;
    public int CodePage => _encoding.CodePage;
    public RemoteTextEncoding Format { get; }
    public string EncodingName => Format == RemoteTextEncoding.Utf8Bom ? "UTF-8" : Format.Name();
    public string EncodingLabel => EncodingName + (Bom ? " BOM" : "");
    internal RemoteTextEncoding RequestedEncoding { get; }

    public string NewLine { get; }
    internal int Owner { get; }
    internal int Group { get; }
    internal byte[] Digest { get; }

    public bool SameVersion(RemoteTextFile other) =>
        !IsReadOnly && !other.IsReadOnly && Entry == other.Entry && Owner == other.Owner &&
        Group == other.Group && Digest.AsSpan().SequenceEqual(other.Digest);

    internal RemoteTextFile(RemoteEntry entry, int owner, int group, ReadOnlySpan<byte> bytes, long pageIndex = 0,
        string? serverVersion = null, RemoteTextEncoding encoding = RemoteTextEncoding.Auto)
    {
        (Entry, Owner, Group) = (entry, owner, group);
        PageIndex = pageIndex;
        Digest = IsReadOnly ? [] : SHA256.HashData(bytes);
        RequestedEncoding = encoding;
        (Format, _encoding) = RemoteTextEncodings.Resolve(bytes, encoding, pageIndex == 0, IsReadOnly);
        string raw;
        try
        {
            raw = _encoding.GetString(bytes[_encoding.Preamble.Length..]);
            // Never accept a legacy mapping that would change untouched bytes on save.
            if (CodePage is not (65001 or 1200 or 1201) && !_encoding.GetBytes(raw).AsSpan().SequenceEqual(bytes))
                throw new RemoteTextException(RemoteTextError.UnsupportedEncoding);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EncoderFallbackException)
        {
            throw new RemoteTextException(IsReadOnly ? RemoteTextError.PagedEncoding : RemoteTextError.UnsupportedEncoding, ex);
        }
        // The SFTP bridge uses LF. Match VS Code's text buffer selection
        // before normalizing: CRLF and bare CR both count towards CRLF.
        var cr = raw.AsSpan().Count('\r');
        Text = cr == 0 ? raw : raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        Validate(Text);
        var breaks = Text.AsSpan().Count('\n');
        var crlf = breaks == 0
            ? serverVersion?.StartsWith("SSH-2.0-OpenSSH_for_Windows", StringComparison.OrdinalIgnoreCase) == true
            : cr * 2 > breaks;
        NewLine = crlf ? "\r\n" : "\n";
    }

    // Saving updates the conflict baseline, but does not reopen the document.
    // An edit may remove every newline or insert a literal leading U+FEFF.
    internal RemoteTextFile(RemoteEntry entry, int owner, int group, RemoteTextFile previous, string text,
        byte[] digest, bool crlf, RemoteTextEncoding? target)
    {
        (Entry, Owner, Group, Digest) = (entry, owner, group, digest);
        Format = target ?? previous.Format;
        RequestedEncoding = target ?? previous.RequestedEncoding;
        _encoding = target?.Codec() ?? previous._encoding;
        (Text, NewLine) = (text, crlf ? "\r\n" : "\n");
    }

    private static void Validate(string text)
    {
        // ESC is data here. Device logs can contain ANSI color sequences.
        foreach (var c in text)
            if (char.IsControl(c) && c is not ('\n' or '\t' or '\u001b'))
                throw new RemoteTextException(RemoteTextError.Binary);
    }

    internal byte[] Encode(string text, bool? crlf = null, RemoteTextEncoding? target = null)
    {
        if (IsReadOnly) throw new InvalidOperationException("The remote file is open read-only.");
        if (text.Length >= MaxBytes) throw new RemoteTextException(RemoteTextError.TooLarge);
        Validate(text);
        var encoding = target?.Codec() ?? _encoding;
        if (encoding.CodePage == 949 && text.Contains('\uF8F7')) // would emit the reserved byte FF
            throw new RemoteTextException(RemoteTextError.Unrepresentable);
        // Encode directly into the upload buffer. Expanding LF and prepending
        // the BOM as strings can otherwise require two extra document copies.
        int length;
        try { length = encoding.GetByteCount(text) + encoding.Preamble.Length; }
        catch (EncoderFallbackException ex) { throw new RemoteTextException(RemoteTextError.Unrepresentable, ex); }
        var useCrlf = crlf ?? (NewLine == "\r\n");
        if (useCrlf) length += text.AsSpan().Count('\n') * encoding.GetByteCount("\r");
        if (length >= MaxBytes) throw new RemoteTextException(RemoteTextError.TooLarge);
        var bytes = new byte[length];
        encoding.Preamble.CopyTo(bytes);
        var offset = encoding.Preamble.Length;
        var remaining = text.AsSpan();
        if (useCrlf)
        {
            var eol = encoding.GetBytes("\r\n");
            int end;
            while ((end = remaining.IndexOf('\n')) >= 0)
            {
                offset += encoding.GetBytes(remaining[..end], bytes.AsSpan(offset));
                eol.CopyTo(bytes.AsSpan(offset));
                offset += eol.Length;
                remaining = remaining[(end + 1)..];
            }
        }
        encoding.GetBytes(remaining, bytes.AsSpan(offset));
        return bytes;
    }
}

public sealed partial class SftpService
{
    // An early warning only. SaveTextAsync always verifies the original bytes
    // as well, including edits with the same length and SFTP timestamp.
    public async Task<bool> HasTextMetadataChangedAsync(RemoteTextFile file, CancellationToken token)
    {
        var current = await ReadRegularFileAsync(file.Entry.Path, token).ConfigureAwait(false);
        return Describe(current) != file.Entry || current.UserId != file.Owner || current.GroupId != file.Group;
    }

    public Task<RemoteTextFile> ReadTextAsync(RemoteEntry entry, CancellationToken token,
        RemoteTextEncoding encoding = RemoteTextEncoding.Auto) =>
        ReadTextCoreAsync(entry.Path, entry, 0, token, encoding);

    public Task<RemoteTextFile> ReloadTextAsync(RemoteTextFile file, CancellationToken token,
        RemoteTextEncoding? encoding = null) =>
        ReadTextCoreAsync(file.Entry.Path, null, file.PageIndex, token, encoding ?? file.RequestedEncoding);

    public async Task<RemoteTextFile> ReadTextPageAsync(RemoteTextFile file, long page, CancellationToken token)
    {
        if (!file.IsReadOnly || page < 0 || page >= file.PageCount) throw new ArgumentOutOfRangeException(nameof(page));
        return await ReadTextCoreAsync(file.Entry.Path, file.Entry, page, token).ConfigureAwait(false);
    }

    private async Task<RemoteTextFile> ReadTextCoreAsync(string path, RemoteEntry? selected, long page,
        CancellationToken token, RemoteTextEncoding encoding = RemoteTextEncoding.Auto)
    {
        token.ThrowIfCancellationRequested();
        var item = await ReadRegularFileAsync(path, token).ConfigureAwait(false);
        if (selected is not null) CheckSelection(selected, item);
        if (item.Length < 0) throw new InvalidDataException("Invalid remote file size.");
        if (!IsPermissionMode(ReadMode(item))) throw new RemoteTextException(RemoteTextError.SpecialPermissions);
        page = Math.Min(page, RemoteTextPages.Count(item.Length) - 1);
        var input = await OpenReadAsync(path, token).ConfigureAwait(false);
        ReadOnlyMemory<byte> data;
        try { data = await RemoteTextPages.ReadAsync(input, item.Length, page, token).ConfigureAwait(false); }
        finally { await CloseReadAsync(input, token).ConfigureAwait(false); }
        var result = new RemoteTextFile(Describe(item), item.UserId, item.GroupId, data.Span, page,
            _client.ConnectionInfo.ServerVersion, encoding);
        if (result.IsReadOnly) await CheckMetadataAsync(item, token).ConfigureAwait(false);
        else await VerifyRemoteAsync(item, result.Digest, IgnoreProgress, token).ConfigureAwait(false);
        return result;
    }

    private static void IgnoreProgress(TransferProgress _) { }

    public async Task<RemoteTextFile> SaveTextAsync(RemoteTextFile file, string text, CancellationToken token,
        bool? crlf = null, RemoteTextEncoding? target = null, bool recheck = false)
    {
        token.ThrowIfCancellationRequested();
        if (target == RemoteTextEncoding.Auto) throw new ArgumentException("Select a save encoding.", nameof(target));
        var wasCrlf = file.NewLine == "\r\n";
        var useCrlf = crlf ?? wasCrlf;
        // Don't expand the original mixed line endings on an unchanged file.
        // The normalized version could even exceed the byte limit.
        var unchanged = target is null && !file.IsReadOnly && text == file.Text &&
            (useCrlf == wasCrlf || !text.Contains('\n'));
        var bytes = unchanged ? null : file.Encode(text, useCrlf, target);
        var path = file.Entry.Path;
        var directory = ParentOf(path);
        var original = await ReadRegularFileAsync(path, token).ConfigureAwait(false);
        var matches = Describe(original) == file.Entry;
        var canConfirm = recheck && bytes is not null && original.Length == bytes.Length;
        if ((!matches && !canConfirm) || original.UserId != file.Owner || original.GroupId != file.Group ||
            ReadMode(original) != file.Entry.Mode)
            throw new RemoteEditConflictException();
        var current = await RemoteDigestAsync(original, TransferStage.CheckingDestination, IgnoreProgress, token)
            .ConfigureAwait(false);
        // An explicit retry after an uncertain rename may already be on disk.
        // Accept identical verified bytes without publishing a second time.
        if (canConfirm && current.AsSpan().SequenceEqual(SHA256.HashData(bytes!)))
        {
            await CheckMetadataAsync(original, token).ConfigureAwait(false);
            return new RemoteTextFile(Describe(original), file.Owner, file.Group, file, text, current, useCrlf, target);
        }
        if (!matches || !current.AsSpan().SequenceEqual(file.Digest))
            throw new RemoteEditConflictException();
        if (bytes is null)
        {
            // A single-line document can change its preferred EOL without a remote write.
            return useCrlf == wasCrlf ? file :
                new RemoteTextFile(file.Entry, file.Owner, file.Group, file, text, file.Digest, useCrlf, target);
        }

        // PublishAsync verifies the original again immediately before POSIX rename.
        using var input = new MemoryStream(bytes, writable: false);
        var digest = SHA256.HashData(bytes);
        await PublishAsync(input, directory, path, original, file.Digest, IgnoreProgress, token, digest).ConfigureAwait(false);

        // The rename is final. Verify independently of cancellation, with
        // separate bounds on idle time and the total wait for a slow link.
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var idle = TimeSpan.FromSeconds(5);
        confirmation.CancelAfter(idle);
        try
        {
            var saved = await ReadRegularFileAsync(path, confirmation.Token).ConfigureAwait(false);
            if (saved.Length != bytes.Length || saved.UserId != file.Owner || saved.GroupId != file.Group ||
                ReadMode(saved) != file.Entry.Mode)
                throw new IOException("File size, owner, group or mode changed after replacement.");
            await VerifyRemoteAsync(saved, digest, progress =>
            {
                if (progress.Bytes > 0) confirmation.CancelAfter(idle);
            }, confirmation.Token).ConfigureAwait(false);
            return new RemoteTextFile(Describe(saved), saved.UserId, saved.GroupId, file, text, digest, useCrlf, target);
        }
        catch (Exception ex) { throw new RemoteSaveUnconfirmedException(ex); }
    }
}
