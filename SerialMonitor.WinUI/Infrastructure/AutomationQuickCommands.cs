using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Infrastructure;

// Detached commands and the target tab's defaults form one reviewed snapshot.
internal sealed class AutomationQuickCommands(TxCommand[] commands, TxSendMode mode, TxLineEndingMode ending)
{
    internal sealed record Change(string Op, Guid Id, string Name, string TxMode, string LineEnding,
        string? Group, string? Shortcut, bool Changed)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool RequiresInput { get; init; }
    }
    internal sealed record Plan(List<TxCommand> Commands, List<Change> Results, string Revision, bool DryRun)
    {
        internal bool Save => !DryRun && Results.Any(r => r.Changed);
        internal object Reply() => new
        {
            dryRun = DryRun, persisted = Save, revision = Revision, results = Results,
            added = Count("add"), updated = Count("update"), deleted = Count("delete"),
            unchanged = Results.Count(r => !r.Changed)
        };
        private int Count(string op) => Results.Count(r => r.Op == op && r.Changed);
    }

    internal AutomationCommandPage Page(JsonElement args, CancellationToken token)
    {
        var revision = Review(args, token);
        Guid? id = args.String("id") is { } key ? Guid.Parse(key) : null;
        var name = args.String("name")?.Trim();
        var group = args.String("group")?.Trim();
        var filter = args.String("mode");
        var selected = commands.Where(c =>
            (id is null || c.LibraryId == id) &&
            (name is null || Matches(c.Name, name)) &&
            (group is null || Matches(c.Group, group)) &&
            (filter is null || (filter == "hex") == ((c.TxMode ?? mode) == TxSendMode.Hex))).ToArray();
        return AutomationCommandPaging.Create(selected.Length, i => Describe(selected[i]), args) with { Revision = revision };
    }

    internal AutomationSavedCommand Resolve(JsonElement args, CancellationToken token)
    {
        Review(args, token);
        var command = Describe(Find(args));
        command.EnsureReadyToSend();
        if (string.IsNullOrWhiteSpace(command.Command) || command.Command.Length > 16384)
            throw Invalid("The saved payload must contain 1..16384 characters.");
        if (command.TxMode == "hex" && !HexPayloadParser.TryParse(command.Command, out _, out var error)) throw Invalid(error);
        return command;
    }

    private AutomationSavedCommand Describe(TxCommand command)
    {
        var txMode = (command.TxMode ?? mode) switch
        {
            TxSendMode.Hex => "hex", TxSendMode.Terminal => "text",
            _ => throw Invalid("Unsupported quick command mode. Edit the command first.")
        };
        return new AutomationSavedCommand(command.Name, command.CommandText, txMode,
            txMode == "hex" ? "none" : (command.LineEndingMode ?? ending).ToString().ToLowerInvariant(),
            Id: command.LibraryId, StoredTxMode: command.TxMode is null ? "global" : txMode,
            StoredLineEnding: command.LineEndingMode?.ToString().ToLowerInvariant() ?? "global",
            Shortcut: command.OptionalShortcut, Group: command.Group) { RequiresInput = command.UseVariables };
    }

    internal Plan Prepare(JsonElement args, CancellationToken token)
    {
        var revision = Review(args, token);
        var result = commands.ToList();
        var targets = new HashSet<Guid>();
        var changes = new List<Change>();
        foreach (var patch in args.GetProperty("changes").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var op = patch.String("op")!;
                var original = op == "add" ? null : Find(patch);
                if (original is not null && !targets.Add(original.LibraryId))
                    throw Invalid("Change each existing command only once per batch.");
                var command = original ?? new TxCommand();
                var changed = true;
                if (op == "delete") result.Remove(command);
                else
                {
                    command = Patch(command, patch);
                    if (original is null)
                    {
                        var duplicate = result.FirstOrDefault(c => Same(c, command));
                        if (duplicate is null)
                        {
                            result.Add(command);
                            targets.Add(command.LibraryId);
                        }
                        else { command = duplicate; changed = false; }
                    }
                    else
                    {
                        changed = !Same(original, command);
                        result[result.IndexOf(original)] = command;
                    }
                }
                var effective = Describe(command);
                changes.Add(new(op, command.LibraryId, command.Name, effective.TxMode, effective.LineEnding,
                    command.Group, command.OptionalShortcut, changed) { RequiresInput = effective.RequiresInput });
            }
            catch (AutomationException ex) { throw new AutomationException(ex.Code, $"Change {changes.Count + 1}: {ex.Message}"); }
        }

        if (result.Count > Math.Max(1000, commands.Length))
            throw new AutomationException("command_limit", "Automation can register up to 1000 quick commands.");
        // Validate the final assignments so two commands can exchange shortcuts atomically.
        var shortcuts = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var command in result)
        {
            if (!MainViewModel.TryNormalizeSavedCommandShortcut(command.OptionalShortcut, out var key, out _) || key is null) continue;
            if (!shortcuts.TryAdd(key, command.LibraryId) && (targets.Contains(command.LibraryId) || targets.Contains(shortcuts[key])))
                throw Invalid($"Shortcut {key} is already in use. Choose a different shortcut.");
        }
        var dryRun = args.TryGetProperty("dryRun", out var flag) && flag.GetBoolean();
        return new(result, changes, dryRun ? revision : Revision(result, token), dryRun);
    }

    private static TxCommand Patch(TxCommand original, JsonElement patch)
    {
        var item = MainViewModel.CloneTxCommand(original);
        item.Name = patch.String(patch.String("op") == "add" ? "name" : "rename", item.Name)!;
        item.Group = patch.String("group", item.Group);
        item.OptionalShortcut = patch.String("shortcut", item.OptionalShortcut);
        if (patch.String("command") is { } text)
        {
            item.CommandText = text;
            item.TxMode = patch.String("txMode") == "hex" ? TxSendMode.Hex : TxSendMode.Terminal;
        }
        if (patch.String("lineEnding") is { } requested)
        {
            if (item.TxMode == TxSendMode.Hex && requested != "none") throw Invalid("HEX does not append a line ending.");
            item.LineEndingMode = requested == "global" ? null : Enum.Parse<TxLineEndingMode>(requested, true);
        }
        if (!MainViewModel.TryNormalizeSavedCommand(item, out var normalized, out var error)) throw Invalid(error);
        return normalized;
    }

    private TxCommand Find(JsonElement args)
    {
        var name = args.String("name")?.Trim();
        Guid? id = args.String("id") is { } key ? Guid.Parse(key) : null;
        var found = commands.Where(c => id.HasValue ? c.LibraryId == id : Matches(c.Name, name)).Take(2).ToArray();
        return found.Length switch
        {
            1 => found[0],
            0 => throw new AutomationException("command_not_found", "Quick command not found. Check quick list."),
            _ => throw new AutomationException("command_ambiguous", "Multiple commands match. Choose an id from quick list.")
        };
    }

    internal static bool Same(TxCommand a, TxCommand b) =>
        a.Name == b.Name && a.CommandText == b.CommandText && a.UseVariables == b.UseVariables && a.TxMode == b.TxMode &&
        a.LineEndingMode == b.LineEndingMode && a.OptionalShortcut == b.OptionalShortcut && a.Group == b.Group;

    private static bool Matches(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private string Review(JsonElement args, CancellationToken token)
    {
        var revision = Revision(commands, token);
        if (args.String("revision") is { } expected && !Matches(expected, revision))
            throw new AutomationException("command_conflict", "Quick commands or inherited settings changed. Review quick list again.");
        return revision;
    }

    private string Revision(IEnumerable<TxCommand> source, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var command in source)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(Describe(command), AutomationJson.Options));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static AutomationException Invalid(string message) => new("invalid_argument", message);
}
