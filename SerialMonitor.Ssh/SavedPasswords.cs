using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SerialMonitor.Ssh;

public sealed partial class SshProfileStore
{
    private static string PasswordId(SshProfile profile)
    {
        if (profile.PrivateKeyPath is not null || !profile.IsValid())
            throw new ArgumentException(nameof(profile));
        return Id(profile.Endpoint.ToLowerInvariant() + "\n" + profile.User);
    }

    private string PasswordPath(SshProfile profile) => Path.Combine(directory, "passwords", PasswordId(profile));

    public bool HasPassword(SshProfile profile) => File.Exists(PasswordPath(profile));

    public void ForgetPassword(SshProfile profile) => File.Delete(PasswordPath(profile));

    // Bind the protected bytes to both the login and the verified server key.
    // Moving the file to another login or replacing a host pin cannot redirect a password.
    private static byte[] Entropy(SshProfile profile, string pin) =>
        Encoding.UTF8.GetBytes("SerialMonitor.SSH.v1\n" + PasswordId(profile) + "\n" + pin);

    [SupportedOSPlatform("windows")]
    public async Task SavePasswordAsync(SshProfile profile, string password, string fingerprint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (password.Length is 0 or > 4096) throw new ArgumentException(nameof(password));
        if (string.IsNullOrEmpty(fingerprint) || await PinAsync(profile, token).ConfigureAwait(false) != fingerprint)
            throw new InvalidOperationException("SSH host key changed.");
        var bytes = Encoding.UTF8.GetBytes(password);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(bytes, Entropy(profile, fingerprint), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        await SaveAsync(PasswordPath(profile), Convert.ToBase64String(encrypted), token).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    public async Task<(string Password, string Pin)> ReadPasswordAsync(SshProfile profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = PasswordPath(profile);
        var pin = await PinAsync(profile, token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(pin)) throw new InvalidOperationException("Missing SSH host key.");
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException();
        var encrypted = Convert.FromBase64String(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
        var bytes = ProtectedData.Unprotect(encrypted, Entropy(profile, pin), DataProtectionScope.CurrentUser);
        try { return (Encoding.UTF8.GetString(bytes), pin); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
