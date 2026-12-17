using System.Text.Json;

namespace SerialMonitor.Ssh;

public sealed record RecentConnection(SshProfile Profile, DateTimeOffset ConnectedAt);

public sealed partial class SshProfileStore
{
    private const int RecentLimit = 10;
    private string RecentPath => Path.Combine(directory, "recent.json");

    public async Task<IReadOnlyList<RecentConnection>> RecentAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // A reader can finish on the old file while another window publishes a new list.
            await using var input = new FileStream(RecentPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            if (input.Length > 512 * 1024) return [];
            var items = await JsonSerializer.DeserializeAsync<RecentConnection[]>(input, cancellationToken: token)
                .ConfigureAwait(false);
            return Latest((items ?? []).Where(item => item?.Profile?.IsValid() == true));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return [];
        }
    }

    private static RecentConnection[] Latest(IEnumerable<RecentConnection> entries) =>
        entries.OrderByDescending(item => item.ConnectedAt)
            .DistinctBy(item => (item.Profile.Host.ToLowerInvariant(), item.Profile.Port, item.Profile.User))
            .Take(RecentLimit).ToArray();

    public async Task RememberConnectionAsync(SshProfile profile, CancellationToken token)
    {
        if (!profile.IsValid()) throw new ArgumentException(nameof(profile));
        var latest = new RecentConnection(profile, DateTimeOffset.UtcNow);
        using var guard = await LockRecentAsync(token).ConfigureAwait(false);
        var entries = await RecentAsync(token).ConfigureAwait(false);
        var updated = Latest(entries.Prepend(latest));
        await SaveAsync(RecentPath, JsonSerializer.Serialize(updated), token).ConfigureAwait(false);
    }

    public async Task ClearRecentAsync(CancellationToken token)
    {
        using var guard = await LockRecentAsync(token).ConfigureAwait(false);
        File.Delete(RecentPath);
    }

    // Multiple tabs and application processes can complete login at the same time.
    private async Task<FileStream> LockRecentAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(RecentPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException) when (attempt < 25)
            {
                await Task.Delay(20, token).ConfigureAwait(false);
            }
        }
    }
}
