using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    public static bool SupportsPasswordStorage => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires Windows DPAPI", SkipUnless = nameof(SupportsPasswordStorage))]
    [SupportedOSPlatform("windows")]
    public async Task PasswordsAreProtectedPerLoginAndSurviveProfileReload()
    {
        const string secret = "  sample 비밀번호! 🌐 ";
        Assert.True(await Store.VerifyAsync(Board, "first", Accept, Token));
        await Store.SavePasswordAsync(Board, secret, "first", Token);
        var alias = Board with { Name = "new tab", Host = "BOARD.local" };
        Assert.True(Store.HasPassword(alias));
        Assert.False(Store.HasPassword(Board with { User = "Root" }));
        Assert.False(Store.HasPassword(Board with { Host = "other.local" }));
        Assert.False(Store.HasPassword(Board with { Port = 2222 }));
        Assert.Equal((secret, "first"), await Store.ReadPasswordAsync(alias, Token));

        await Store.SaveFavoriteAsync(Board, Token);
        await Store.RememberConnectionAsync(Board, Token);
        var files = _root.GetFiles("*", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            var text = await File.ReadAllTextAsync(file.FullName, Token);
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)), text);
        }
        await Store.SavePasswordAsync(alias, "replacement", "first", Token);
        Assert.Equal(("replacement", "first"), await Store.ReadPasswordAsync(Board, Token));
        Store.ForgetPassword(alias);
        Assert.False(Store.HasPassword(Board));
        Assert.Single(await Store.FavoritesAsync(Token));
        Assert.Single(await Store.RecentAsync(Token));
    }

    [Fact(Skip = "Requires Windows DPAPI", SkipUnless = nameof(SupportsPasswordStorage))]
    [SupportedOSPlatform("windows")]
    public async Task SavedPasswordsCannotBeRedirectedOrUsedAsKeyPassphrases()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.SavePasswordAsync(Board, "draft", "one", Token));
        Assert.True(await Store.VerifyAsync(Board, "one", Accept, Token));
        var key = Board with { PrivateKeyPath = Path.Combine(_root.FullName, "id_ed25519") };
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SavePasswordAsync(key, "passphrase", "one", Token));
        Assert.False(Store.HasPassword(Board));
        await Store.SavePasswordAsync(Board, "example", "one", Token);
        await Assert.ThrowsAsync<ArgumentException>(() => Store.ReadPasswordAsync(key, Token));
        var folder = new DirectoryInfo(Path.Combine(_root.FullName, "passwords"));
        var original = Assert.Single(folder.GetFiles());
        var other = Board with { User = "alice" };
        await Store.SavePasswordAsync(other, "other", "one", Token);
        var copy = Assert.Single(folder.GetFiles(), f => f.Name != original.Name);
        original.CopyTo(copy.FullName, overwrite: true);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => Store.ReadPasswordAsync(other, Token));
        Assert.True(await Store.VerifyAsync(Board, "two", Accept, Token));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => Store.ReadPasswordAsync(Board, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.SavePasswordAsync(Board, "outdated", "one", Token));
        await File.WriteAllTextAsync(original.FullName, "corrupt!", Token);
        await Assert.ThrowsAsync<FormatException>(() => Store.ReadPasswordAsync(Board, Token));
        Store.ForgetPassword(Board);
        Assert.False(Store.HasPassword(Board));
    }
}
