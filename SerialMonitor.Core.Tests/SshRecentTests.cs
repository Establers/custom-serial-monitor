using System.Text.Json;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Fact]
    public void LoginValidationIdentifiesTheFirstFieldToCorrect()
    {
        Assert.Equal(nameof(SshProfile.Host), (Board with { Host = "", User = "" }).InvalidField());
        Assert.Equal(nameof(SshProfile.Host), (Board with { Host = "ssh://board" }).InvalidField());
        Assert.Equal(nameof(SshProfile.Port), (Board with { Port = 0, User = "" }).InvalidField());
        Assert.Equal(nameof(SshProfile.User), (Board with { User = "two words" }).InvalidField());
        Assert.Equal(nameof(SshProfile.PrivateKeyPath), (Board with { PrivateKeyPath = "" }).InvalidField());
        Assert.Equal(nameof(SshProfile.Name), (Board with { Name = "invalid\nlabel" }).InvalidField());
        Assert.Null((Board with { Host = "::1", Name = "", Port = 65535,
            PrivateKeyPath = Path.Combine(_root.FullName, "id_ed25519") }).InvalidField());
    }

    [Fact]
    public async Task RecentConnectionsKeepLatestSettingsPerLoginAndNeverChangeFavoritesOrTrust()
    {
        await Store.SaveFavoriteAsync(Board, Token);
        Assert.True(await Store.VerifyAsync(Board, "pin", Accept, Token));
        Assert.Empty(await Store.RecentAsync(Token));
        var guest = Board with { User = "Root" };
        var otherPort = Board with { Port = 2222 };
        var updated = Board with { Host = "BOARD.local", Name = "boot", PrivateKeyPath = Path.Combine(_root.FullName, "id_rsa") };
        foreach (var profile in new[] { Board, guest, otherPort, updated })
            await Store.RememberConnectionAsync(profile, Token);

        var recent = await Store.RecentAsync(Token);
        Assert.Equal([updated, otherPort, guest], recent.Select(entry => entry.Profile));
        Assert.True(recent[0].ConnectedAt >= recent[^1].ConnectedAt);
        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_root.FullName, "recent.json"), Token));
        Assert.Equal(["Profile", "ConnectedAt"], data.RootElement[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(["Name", "Host", "Port", "User", "PrivateKeyPath"],
            data.RootElement[0].GetProperty("Profile").EnumerateObject().Select(p => p.Name));

        await Store.ClearRecentAsync(Token);
        Assert.Empty(await Store.RecentAsync(Token));
        Assert.Equal(Board, Assert.Single(await Store.FavoritesAsync(Token)));
        Assert.True(await Store.VerifyAsync(Board, "pin", Deny, Token));
    }

    [Fact]
    public async Task ConcurrentWindowsCanRecordLoginsAndHistoryIsBounded()
    {
        await Task.WhenAll(Enumerable.Range(1, 6).Select(i =>
            Task.Run(() => Store.RememberConnectionAsync(Board with { Port = i }, Token), Token)));
        Assert.Equal(6, (await Store.RecentAsync(Token)).Count);
        for (var port = 7; port <= 17; port++)
            await Store.RememberConnectionAsync(Board with { Port = port }, Token);
        Assert.Equal(Enumerable.Range(8, 10).Reverse(), (await Store.RecentAsync(Token)).Select(i => i.Profile.Port));
        Assert.Empty(_root.GetFiles("*.tmp"));
    }

    [Fact]
    public async Task InvalidHistoryCannotPrefillLoginAndCancelledWritesKeepPreviousEntry()
    {
        var file = Path.Combine(_root.FullName, "recent.json");
        await File.WriteAllTextAsync(file, "[null,{}, { \"Profile\":{} }]", Token);
        Assert.Empty(await Store.RecentAsync(Token));
        await File.WriteAllTextAsync(file, "[broken", Token);
        Assert.Empty(await Store.RecentAsync(Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.RememberConnectionAsync(Board with { Port = 0 }, Token));
        await Store.RememberConnectionAsync(Board, Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store.RememberConnectionAsync(Board with { Port = 2022 }, new CancellationToken(true)));
        Assert.Equal(Board, Assert.Single(await Store.RecentAsync(Token)).Profile);
    }
}
