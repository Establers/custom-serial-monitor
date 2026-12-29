using System.Text;

namespace SerialMonitor.Ssh;

// Enumerate each remote directory just once, even when the user wants an
// overall total. Keep small trees in memory and spill only excess metadata.
internal sealed class DownloadPlan : IDisposable
{
    private readonly List<(RemoteEntry Entry, string Directory)> _files = [];
    private BinaryWriter? _overflow;
    private int _characters;
    internal int Count { get; private set; }
    internal long Length { get; private set; }

    internal void Add(RemoteEntry entry, string directory)
    {
        Count = checked(Count + 1);
        Length = checked(Length + entry.Length);
        if (_overflow is null && _files.Count < 10000 && _characters < 2 * 1024 * 1024)
        {
            _files.Add((entry, directory));
            _characters += entry.Path.Length + directory.Length;
            return;
        }

        _overflow ??= new BinaryWriter(new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose));
        _overflow.Write(directory);
        _overflow.Write(entry.Name);
        _overflow.Write(entry.Path);
        _overflow.Write(entry.Length);
    }

    internal IEnumerable<(RemoteEntry Entry, string Directory)> Files()
    {
        foreach (var file in _files) yield return file;
        if (_overflow is null) yield break;
        var stream = _overflow.BaseStream;
        stream.Position = 0;
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        for (var i = _files.Count; i < Count; i++)
        {
            var directory = reader.ReadString();
            yield return (new RemoteEntry(reader.ReadString(), reader.ReadString(), false, true, reader.ReadInt64()), directory);
        }
    }

    public void Dispose() => _overflow?.Dispose();
}
