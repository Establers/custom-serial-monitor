using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

// On a cold HDD, even a tiny read per visible row can require dozens of
// mechanical seeks. Pack the previews of unusually wide records together.
// The index is delete-on-close and the per-analysis key stays in memory.
internal sealed class WidePreviews(AnalysisStorage storage) : IDisposable
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Payload = NonceSize + TagSize;
    internal const int BlockSize = 2048;

    [InlineArray(Payload + BlockSize)]
    private struct Entry { private byte _first; }

    private AnalysisIndex<Entry>? _entries;
    private bool _full;
    private readonly AesGcm _cipher = CreateCipher();
    private readonly Lock _gate = new();
    internal long Size => _entries?.Size ?? 0;

    private static AesGcm CreateCipher()
    {
        Span<byte> key = stackalloc byte[32];
        RandomNumberGenerator.Fill(key);
        try { return new AesGcm(key, TagSize); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal long Add(long row, ReadOnlySpan<byte> block)
    {
        if (_full) return 0;
        // The exporter may put a short TX or an empty RX terminator after
        // the long line in the same checkpoint. Preserve its original bytes
        // and all newline boundaries without changing the full-data index.
        int firstEnd = block.IndexOf((byte)10);
        if (firstEnd < SavedRecord.PreviewBytes || block.Length - firstEnd > BlockSize - SavedRecord.PreviewBytes)
            return 0;
        Span<byte> prefix = stackalloc byte[BlockSize];
        prefix.Clear();
        block[..SavedRecord.PreviewBytes].CopyTo(prefix);
        block[firstEnd..].CopyTo(prefix[SavedRecord.PreviewBytes..]);
        Entry entry = default;
        Span<byte> data = entry;
        Span<byte> id = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(id, row);
        RandomNumberGenerator.Fill(data[..NonceSize]);
        lock (_gate)
            _cipher.Encrypt(data[..NonceSize], prefix, data[Payload..], data[NonceSize..Payload], id);
        _entries ??= new(storage);
        try { _entries.Add(entry); }
        catch (AnalysisSpaceException)
        {
            // Optional acceleration must not displace the analysis itself.
            // Previously committed slots are still readable.
            _full = true;
            return 0;
        }
        return _entries.Count; // one-based, zero denotes a regular block
    }

    internal void Read(long slot, long row, Span<byte> prefix)
    {
        var entry = _entries![slot - 1];
        ReadOnlySpan<byte> data = entry;
        Span<byte> id = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(id, row);
        try
        {
            lock (_gate)
                _cipher.Decrypt(data[..NonceSize], data[Payload..], data[NonceSize..Payload], prefix, id);
        }
        catch (CryptographicException error)
        {
            throw new IOException("Invalid preview index. Reload the file.", error);
        }
    }

    public void Dispose()
    {
        _cipher.Dispose();
        _entries?.Dispose();
    }
}
