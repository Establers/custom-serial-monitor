using System.Text;

namespace SerialMonitor.Ssh;

internal readonly record struct TransferFile(string Source, string Name, string Directory, long Length,
    bool DestinationExisted = false, DateTime ModifiedUtc = default, int SourceDepth = 0);

// Enumerate each directory just once, even when the user wants an
// overall total. Keep small trees in memory and spill only excess metadata.
internal sealed class TransferPlan : IDisposable
{
    private readonly List<TransferFile> _files = [];
    private BinaryWriter? _overflow;
    private int _characters;
    internal int Count { get; private set; }
    internal long Length { get; private set; }

    internal void Add(TransferFile file)
    {
        Count = checked(Count + 1);
        Length = checked(Length + file.Length);
        if (_overflow is null && _files.Count < 10000 && _characters < 2 * 1024 * 1024)
        {
            _files.Add(file);
            _characters += file.Source.Length + file.Directory.Length;
            return;
        }

        _overflow ??= new BinaryWriter(new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose));
        _overflow.Write(file.Source);
        _overflow.Write(file.Name);
        _overflow.Write(file.Directory);
        _overflow.Write(file.Length);
        _overflow.Write(file.DestinationExisted);
        _overflow.Write(file.ModifiedUtc.ToBinary());
        _overflow.Write(file.SourceDepth);
    }

    internal IEnumerable<TransferFile> Files()
    {
        foreach (var file in _files) yield return file;
        if (_overflow is null) yield break;
        var stream = _overflow.BaseStream;
        stream.Position = 0;
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        for (var i = _files.Count; i < Count; i++)
        {
            yield return new(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadInt64(),
                reader.ReadBoolean(), DateTime.FromBinary(reader.ReadInt64()), reader.ReadInt32());
        }
    }

    public void Dispose() => _overflow?.Dispose();
}
