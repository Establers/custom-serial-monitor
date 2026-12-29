using System.Security.Cryptography;
using System.Text;

namespace SerialMonitor.Ssh;

public sealed class RemoteEditConflictException() : IOException("Remote file changed. Reload it before saving.");

public sealed class RemoteSaveUnconfirmedException(Exception cause) :
    IOException("Could not confirm the remote save. Check the file and permissions on the device.", cause);

public enum RemoteTextError
{
    UnsupportedEncoding, PagedEncoding, Binary, LineEndings, SpecialPermissions, Unrepresentable, TooLarge
}

public sealed class RemoteTextException(RemoteTextError reason, Exception? cause = null) :
    IOException(reason.ToString(), cause)
{
    public RemoteTextError Reason { get; } = reason;
}

// Keep one bounded snapshot with LF internally, and the exact format used on disk.
public sealed class RemoteTextFile
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public bool IsReadOnly => Entry.Length >= MaxBytes;
    public long PageIndex { get; }
    public long PageCount => RemoteTextPages.Count(Entry.Length);
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly Encoding _encoding;
    public RemoteEntry Entry { get; }
    public string Text { get; }
    public bool Bom => !_encoding.Preamble.IsEmpty;
    public int CodePage => _encoding.CodePage;
    public string EncodingName => CodePage switch
    {
        949 => "EUC-KR (CP949)",
        1200 => "UTF-16 LE",
        1201 => "UTF-16 BE",
        _ => "UTF-8"
    };
    public string NewLine { get; }
    // Monaco has a single EOL per model. Only a mixed file needs a marker
    // for each line break (C = CRLF, L = LF). New lines use NewLine.
    public string? MixedEndings { get; }
    public string LineEndingName { get; }
    internal int Owner { get; }
    internal int Group { get; }
    internal byte[] Digest { get; }

    internal RemoteTextFile(RemoteEntry entry, int owner, int group, ReadOnlySpan<byte> bytes, long pageIndex = 0)
    {
        (Entry, Owner, Group) = (entry, owner, group);
        PageIndex = pageIndex;
        Digest = IsReadOnly ? [] : SHA256.HashData(bytes);
        _encoding = DetectEncoding(bytes, pageIndex == 0, IsReadOnly);
        string raw;
        try
        {
            raw = _encoding.GetString(bytes[_encoding.Preamble.Length..]);
            // Never accept a legacy mapping that would change untouched bytes on save.
            if (CodePage == 949 && !_encoding.GetBytes(raw).AsSpan().SequenceEqual(bytes))
                throw new RemoteTextException(RemoteTextError.UnsupportedEncoding);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EncoderFallbackException)
        {
            throw new RemoteTextException(IsReadOnly ? RemoteTextError.PagedEncoding : RemoteTextError.UnsupportedEncoding, ex);
        }
        Text = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        Validate(Text);
        var crlf = raw.Length - Text.Length;
        var breaks = crlf == 0 ? 0 : Text.AsSpan().Count('\n');
        NewLine = crlf * 2 > breaks ? "\r\n" : "\n";
        LineEndingName = DescribeEndings(breaks, crlf);
        if (!IsReadOnly && crlf > 0 && crlf < breaks)
        {
            MixedEndings = string.Create(breaks, raw, static (markers, source) =>
            {
                var index = 0;
                for (int i = 0; i < source.Length; i++)
                    if (source[i] == '\n')
                        markers[index++] = i > 0 && source[i - 1] == '\r' ? 'C' : 'L';
            });
        }
    }

    private static Encoding DetectEncoding(ReadOnlySpan<byte> bytes, bool firstPage, bool paged)
    {
        if (firstPage && bytes.StartsWith(Encoding.UTF8.Preamble)) return new UTF8Encoding(true, true);
        // Independent pages only have UTF-8 character boundaries. Never guess
        // a different encoding on a later page or strip a literal leading U+FEFF.
        if (paged) return Utf8;
        if (bytes.StartsWith(Encoding.UTF32.Preamble))
            throw new RemoteTextException(RemoteTextError.UnsupportedEncoding);
        if (bytes.StartsWith(Encoding.Unicode.Preamble)) return new UnicodeEncoding(false, true, true);
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return new UnicodeEncoding(true, true, true);
        if (System.Text.Unicode.Utf8.IsValid(bytes)) return Utf8;

        // Windows CP949 also maps standalone 80 and FF to a control and a
        // private-use character. Neither is a valid EUC-KR/CP949 text byte.
        if (bytes.ContainsAny((byte)0x80, (byte)0xff))
            throw new RemoteTextException(RemoteTextError.UnsupportedEncoding);
        return CodePagesEncodingProvider.Instance.GetEncoding(949,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    }

    // Saving updates the conflict baseline, but does not reopen the document.
    // An edit may remove every newline or insert a literal leading U+FEFF.
    internal RemoteTextFile(RemoteEntry entry, int owner, int group, RemoteTextFile previous, string text,
        byte[] digest, string? mixedEndings)
    {
        (Entry, Owner, Group, Digest) = (entry, owner, group, digest);
        (Text, _encoding, NewLine) = (text, previous._encoding, previous.NewLine);
        MixedEndings = mixedEndings;
        LineEndingName = mixedEndings is { Length: > 0 }
            ? DescribeEndings(mixedEndings.Length, mixedEndings.AsSpan().Count('C'))
            : NewLine == "\r\n" ? "CRLF" : "LF";
    }

    private static string DescribeEndings(int breaks, int crlf) =>
        crlf == 0 ? "LF" : crlf == breaks ? "CRLF" : "LF + CRLF";

    private static void Validate(string text)
    {
        // ESC is data here. Device logs can contain ANSI color sequences.
        foreach (var c in text)
            if (char.IsControl(c) && c is not ('\n' or '\t' or '\u001b'))
                throw new RemoteTextException(c == '\r' ? RemoteTextError.LineEndings : RemoteTextError.Binary);
    }

    internal byte[] Encode(string text, string? mixedEndings = null)
    {
        if (IsReadOnly) throw new InvalidOperationException("The remote file is open read-only.");
        if (text.Length >= MaxBytes) throw new RemoteTextException(RemoteTextError.TooLarge);
        Validate(text);
        if (CodePage == 949 && text.Contains('\uF8F7')) // would emit the reserved byte FF
            throw new RemoteTextException(RemoteTextError.Unrepresentable);
        // Encode directly into the upload buffer. Expanding LF and prepending
        // the BOM as strings can otherwise require two extra document copies.
        int length;
        try { length = _encoding.GetByteCount(text) + _encoding.Preamble.Length; }
        catch (EncoderFallbackException ex) { throw new RemoteTextException(RemoteTextError.Unrepresentable, ex); }
        mixedEndings ??= MixedEndings;
        if (mixedEndings is not null && (MixedEndings is null ||
            mixedEndings.Length != text.AsSpan().Count('\n') || mixedEndings.AsSpan().ContainsAnyExcept('C', 'L')))
            throw new InvalidDataException("The line endings do not match the edited text.");
        var crlfCount = mixedEndings is null
            ? (NewLine == "\r\n" ? text.AsSpan().Count('\n') : 0)
            : mixedEndings.AsSpan().Count('C');
        length += crlfCount * _encoding.GetByteCount("\r");
        if (length >= MaxBytes) throw new RemoteTextException(RemoteTextError.TooLarge);
        var bytes = new byte[length];
        _encoding.Preamble.CopyTo(bytes);
        var offset = _encoding.Preamble.Length;
        var remaining = text.AsSpan();
        if (crlfCount != 0)
        {
            var crlf = _encoding.GetBytes("\r\n");
            var lf = _encoding.GetBytes("\n");
            var line = 0;
            int end;
            while ((end = remaining.IndexOf('\n')) >= 0)
            {
                offset += _encoding.GetBytes(remaining[..end], bytes.AsSpan(offset));
                var eol = mixedEndings is null || mixedEndings[line++] == 'C' ? crlf : lf;
                eol.CopyTo(bytes.AsSpan(offset));
                offset += eol.Length;
                remaining = remaining[(end + 1)..];
            }
        }
        _encoding.GetBytes(remaining, bytes.AsSpan(offset));
        return bytes;
    }
}

public sealed partial class SftpService
{
    public Task<RemoteTextFile> ReadTextAsync(RemoteEntry entry, CancellationToken token) =>
        ReadTextCoreAsync(entry.Path, entry, 0, token);

    public Task<RemoteTextFile> ReloadTextAsync(RemoteTextFile file, CancellationToken token) =>
        ReadTextCoreAsync(file.Entry.Path, null, file.PageIndex, token);

    public async Task<RemoteTextFile> ReadTextPageAsync(RemoteTextFile file, long page, CancellationToken token)
    {
        if (!file.IsReadOnly || page < 0 || page >= file.PageCount) throw new ArgumentOutOfRangeException(nameof(page));
        return await ReadTextCoreAsync(file.Entry.Path, file.Entry, page, token).ConfigureAwait(false);
    }

    private async Task<RemoteTextFile> ReadTextCoreAsync(string path, RemoteEntry? selected, long page, CancellationToken token)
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
        var result = new RemoteTextFile(Describe(item), item.UserId, item.GroupId, data.Span, page);
        if (result.IsReadOnly) await CheckMetadataAsync(item, token).ConfigureAwait(false);
        else await VerifyRemoteAsync(item, result.Digest, IgnoreProgress, token).ConfigureAwait(false);
        return result;
    }

    private static void IgnoreProgress(TransferProgress _) { }

    public async Task<RemoteTextFile> SaveTextAsync(RemoteTextFile file, string text, CancellationToken token,
        string? mixedEndings = null)
    {
        token.ThrowIfCancellationRequested();
        mixedEndings ??= file.MixedEndings;
        var bytes = file.Encode(text, mixedEndings);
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
            return new RemoteTextFile(Describe(saved), saved.UserId, saved.GroupId, file, text, digest, mixedEndings);
        }
        catch (Exception ex) { throw new RemoteSaveUnconfirmedException(ex); }
    }
}
