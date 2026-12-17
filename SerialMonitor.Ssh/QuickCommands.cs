using System.Text.Json;

namespace SerialMonitor.Ssh;

public sealed record SshCommand(string Name, string Text)
{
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
        return items.OrderBy(c => c.Name).ToArray();
    }

    public Task SaveCommandAsync(SshProfile profile, SshCommand command, CancellationToken token)
    {
        if (!command.IsValid()) throw new ArgumentException(nameof(command));
        return SaveAsync(CommandPath(profile, command.Name), JsonSerializer.Serialize(command), token);
    }

    public void RemoveCommand(SshProfile profile, SshCommand command) => File.Delete(CommandPath(profile, command.Name));
}
