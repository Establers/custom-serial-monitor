using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal sealed record TabModbusPreview(string Title, string Unchanged, string NameLabel, List<TabModbusTarget> Rows)
{
    public static IEnumerable<TabModbusPreview> Build(ModbusTemplate template, ModbusTemplate? previous,
        bool importing, int groups, int commands)
    {
        if (!importing)
        {
            groups = previous?.GroupCount ?? 0;
            commands = previous?.CommandCount ?? 0;
        }

        var showGroups = template.GroupCount > 0 || (!importing && groups > 0);
        var showCommands = template.CommandCount > 0 || (!importing && commands > 0);
        var current = previous?.IsUsable() == true ? previous : null;
        var before = UiText.Get("TabTemplateCurrent", "Current");
        var after = importing ? UiText.Get("TabTemplateApplied", "After") : UiText.Get("TabTemplateSaved", "Saved");
        if (showGroups)
        {
            var rows = new List<TabModbusTarget>();
            void AddGroups(ModbusTemplate? source, bool incoming)
            {
                foreach (var group in source?.Groups?.Groups ?? [])
                {
                    var target = group.Settings;
                    rows.Add(new(incoming ? after : before, incoming, group.Name, target.UnitId, target.Address, target.Quantity));
                }
            }
            AddGroups(current, false);
            AddGroups(template, true);
            yield return new(Heading(true, groups, template.GroupCount),
                !showCommands && commands > 0 ? UiText.Get("TabKeepCommands", "Keep commands") : "",
                UiText.Get("ModbusPollingName", "Group name"), rows);
        }

        if (showCommands)
        {
            var rows = new List<TabModbusTarget>();
            void AddCommands(ModbusTemplate? source, bool incoming)
            {
                foreach (var command in source?.Commands?.Commands ?? [])
                    foreach (var step in command.Steps)
                        rows.Add(new(incoming ? after : before, incoming, command.Name, step.UnitId, step.Item.Address, step.Item.RegisterCount));
            }
            AddCommands(current, false);
            AddCommands(template, true);
            yield return new(Heading(false, commands, template.CommandCount),
                !showGroups && groups > 0 ? UiText.Get("TabKeepGroups", "Keep read groups") : "",
                UiText.Get("ModbusCommandName", "Command name"), rows);
        }
    }

    private static string Heading(bool groups, int previous, int next)
    {
        if (previous == 0)
            return groups ? UiText.Format("TabAddGroups", "Add read groups ({0})", next)
                : UiText.Format("TabAddCommands", "Add commands ({0})", next);
        if (next == 0)
            return groups ? UiText.Format("TabRemoveGroups", "Remove read groups ({0})", previous)
                : UiText.Format("TabRemoveCommands", "Remove commands ({0})", previous);
        if (previous == next)
            return groups ? UiText.Format("TabReplaceGroups", "Replace read groups ({0})", next)
                : UiText.Format("TabReplaceCommands", "Replace commands ({0})", next);
        return groups ? UiText.Format("TabChangeGroupCount", "Replace read groups ({0} → {1})", previous, next)
            : UiText.Format("TabChangeCommandCount", "Replace commands ({0} → {1})", previous, next);
    }
}

internal sealed class TabModbusTarget(string stage, bool incoming, string name, int id, int start, int count)
{
    public string Current => incoming ? "" : stage;
    public string Incoming => incoming ? stage : "";
    public string Name => string.IsNullOrWhiteSpace(name) ? "—" : name;
    public string Unit => id.ToString();
    public string Range => count == 1 ? start.ToString() : $"{start}–{start + count - 1}";
    public string Details => stage + " · " +
        UiText.Format("TabTemplateRange", "ID {0} · Addresses {1}–{2} · {3}", id, start, start + count - 1, Name);
}
