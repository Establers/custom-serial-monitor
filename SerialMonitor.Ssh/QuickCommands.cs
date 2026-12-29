using System.Text.Json;

namespace SerialMonitor.Ssh;

public sealed record SshCommand(string Name, string Text)
{
    // Older command files omit this property. Keep the same identity and conflict check.
    public bool Favorite { get; init; }

    public static bool IsValidText(string text) => text is { Length: > 0 and <= 2048 } &&
        !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl);

    public bool IsValid() => Name is { Length: > 0 and <= 64 } && !string.IsNullOrWhiteSpace(Name) &&
        !Name.Any(char.IsControl) && IsValidText(Text);
}

public sealed partial class SshProfileStore
{
    // Commands are explicit, inspectable snippets. Never derive them from
    // terminal keystrokes or expose them through the shared serial library.
    private string CommandFolder(SshProfile profile) => Path.Combine(directory, "commands", Id(profile.Address));
    private string CommandPath(SshProfile profile, string name) => Path.Combine(CommandFolder(profile), Id(name) + ".json");

    public async Task<IReadOnlyList<SshCommand>> CommandsAsync(SshProfile profile, CancellationToken token)
    {
        var folder = CommandFolder(profile);
        if (!Directory.Exists(folder)) return [];
        var items = new List<SshCommand>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length > 16384) continue;
                var command = JsonSerializer.Deserialize<SshCommand>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
                if (command?.IsValid() == true && path == CommandPath(profile, command.Name)) items.Add(command);
            }
            catch (Exception ex) when (ex is JsonException or FileNotFoundException) { }
        }
        return items.OrderByDescending(c => c.Favorite).ThenBy(c => c.Name).ToArray();
    }

    public Task SaveCommandAsync(SshProfile profile, SshCommand command, CancellationToken token)
    {
        if (!command.IsValid()) throw new ArgumentException(nameof(command));
        return SaveAsync(CommandPath(profile, command.Name), JsonSerializer.Serialize(command), token);
    }

    public void RemoveCommand(SshProfile profile, SshCommand command) => File.Delete(CommandPath(profile, command.Name));

    // A panel can stay open while another tab edits the same login. Only change
    // the entry the user actually saw. A new name always creates a separate copy.
    public async Task<bool> TryChangeCommandAsync(SshProfile profile, SshCommand? expected,
        SshCommand? replacement, CancellationToken token)
    {
        var name = (replacement ?? expected ?? throw new ArgumentNullException(nameof(expected))).Name;
        if (expected is not null && expected.Name != name) throw new ArgumentException(nameof(replacement));
        token.ThrowIfCancellationRequested();
        var path = CommandPath(profile, name);
        Directory.CreateDirectory(CommandFolder(profile));
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        if (expected is null)
        {
            if (File.Exists(path)) return false;
        }
        else
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > 16384 ||
                JsonSerializer.Deserialize<SshCommand>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false)) != expected)
                return false;
        }
        token.ThrowIfCancellationRequested();
        if (replacement is null) RemoveCommand(profile, expected!);
        else await SaveCommandAsync(profile, replacement, token).ConfigureAwait(false);
        return true;
    }
}
