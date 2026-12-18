using System.Text.Json;

namespace SerialMonitor.Ssh;

public sealed record SshPreferences
{
    public string Font { get; init; } = "Consolas";
    public int Size { get; init; } = 13;
    public bool Highlight { get; init; } = true;
    public string Errors { get; init; } = "ERROR, FAIL, FAILED, PANIC";
    public string Warnings { get; init; } = "WARN, WARNING, TIMEOUT";
    public string Success { get; init; } = "OK, SUCCESS, PASS";
    public string Debug { get; init; } = "DEBUG";
    public bool Reconnect { get; init; }

    public int RetrySeconds { get; init; } = 5;

    internal bool Valid => RetrySeconds is 3 or 5 or 10 or 30 && Font is { Length: > 0 and <= 64 } && Size is >= 10 and <= 32 &&
        new[] { Errors, Warnings, Success, Debug }.All(s => s is { Length: <= 160 } && !s.Any(char.IsControl));
}

public sealed partial class SshProfileStore
{
    private string PreferencesPath => Path.Combine(directory, "terminal.json");

    public async Task<SshPreferences> LoadPreferencesAsync(CancellationToken token)
    {
        try
        {
            if (new FileInfo(PreferencesPath).Length > 16384) throw new InvalidDataException("SSH settings too large.");
            var value = JsonSerializer.Deserialize<SshPreferences>(
                await File.ReadAllTextAsync(PreferencesPath, token).ConfigureAwait(false));
            return value is { Valid: true } ? value : throw new InvalidDataException("Invalid SSH settings.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(); }
    }

    public Task SavePreferencesAsync(SshPreferences settings, CancellationToken token)
    {
        if (!settings.Valid) throw new ArgumentException(nameof(settings));
        return SaveAsync(PreferencesPath, JsonSerializer.Serialize(settings), token);
    }
}
