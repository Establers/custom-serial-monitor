using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SerialMonitor.Ssh;

// Favorites, history and tab snapshots contain connection metadata only.
// Opt-in passwords are protected separately and never become profile fields.
public sealed record SshProfile(string Name, string Host, int Port, string User, string? PrivateKeyPath)
{
    [JsonIgnore] public string Endpoint => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    [JsonIgnore] public string Address => $"{User}@{Endpoint}";
    [JsonIgnore] public string Label => Name.Length == 0 ? Address : Name;

    public bool IsValid() => InvalidField() is null;

    public string? InvalidField()
    {
        if (Host is not { Length: > 0 and <= 253 } || Host.Any(char.IsWhiteSpace) ||
            !(IPAddress.TryParse(Host, out _) && !Host.Contains('[') ||
              !Host.Contains(':') && Uri.CheckHostName(Host) == UriHostNameType.Dns)) return nameof(Host);
        if (Port is <= 0 or > 65535) return nameof(Port);
        if (User is not { Length: > 0 and <= 128 } || User.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return nameof(User);
        if (PrivateKeyPath is not null && (!Path.IsPathFullyQualified(PrivateKeyPath) || PrivateKeyPath.Any(char.IsControl)))
            return nameof(PrivateKeyPath);
        if (Name is not { Length: <= 64 } || Name.Any(char.IsControl)) return nameof(Name);
        return null;
    }
}

public sealed record HostKeyPrompt(string Endpoint, string Fingerprint, string? Previous);

// Separate from exported serial profiles, port histories, and the automation API.
public sealed partial class SshProfileStore(string directory)
{
    private static string Id(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private string FavoritePath(SshProfile profile) =>
        Path.Combine(directory, "favorites", Id(profile.Address + "\n" + profile.Name) + ".json");

    public async Task<IReadOnlyList<SshProfile>> FavoritesAsync(CancellationToken token)
    {
        var folder = Path.Combine(directory, "favorites");
        if (!Directory.Exists(folder)) return [];
        var result = new List<SshProfile>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length > 65536) continue;
                var profile = JsonSerializer.Deserialize<SshProfile>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
                if (profile?.IsValid() == true && path == FavoritePath(profile)) result.Add(profile);
            }
            catch (Exception ex) when (ex is JsonException or FileNotFoundException) { }
        }
        return result.OrderBy(p => p.Label).ToArray();
    }

    public Task SaveFavoriteAsync(SshProfile profile, CancellationToken token)
    {
        if (!profile.IsValid()) throw new ArgumentException(nameof(profile));
        return SaveAsync(FavoritePath(profile), JsonSerializer.Serialize(profile), token);
    }

    public void RemoveFavorite(SshProfile profile) => File.Delete(FavoritePath(profile));

    private string PinPath(SshProfile profile) => Path.Combine(directory, "hosts", Id(profile.Endpoint.ToLowerInvariant()));

    internal Task<string?> PinAsync(SshProfile profile, CancellationToken token) => ReadPinAsync(PinPath(profile), token);

    internal async ValueTask<bool> VerifyAsync(SshProfile profile, string fingerprint,
        Func<HostKeyPrompt, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        var path = PinPath(profile);
        var previous = await ReadPinAsync(path, token).ConfigureAwait(false);
        if (previous == fingerprint) return true;
        if (!await confirm(new(profile.Endpoint, fingerprint, previous), token).ConfigureAwait(false)) return false;

        // Two tabs (or processes) can prompt for the same host simultaneously.
        // Never save an answer to a prompt whose original pin has been replaced.
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var current = await ReadPinAsync(path, token).ConfigureAwait(false);
        if (current != previous) return current == fingerprint;
        await SaveAsync(path, fingerprint, token).ConfigureAwait(false);
        return true;
    }

    private static async Task<string?> ReadPinAsync(string path, CancellationToken token)
    {
        try { return await File.ReadAllTextAsync(path, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static async Task SaveAsync(string path, string text, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(pending, text, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }
}
