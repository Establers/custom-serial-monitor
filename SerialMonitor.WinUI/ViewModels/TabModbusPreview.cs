using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal static class TabModbusPreview
{
    public static string Describe(ModbusTemplate template, ModbusTemplate? previous, bool importing, int groups, int commands)
    {
        var lines = new List<string>();
        if (!importing)
        {
            groups = previous?.GroupCount ?? 0;
            commands = previous?.CommandCount ?? 0;
        }
        if (importing || groups + commands > 0)
        {
            lines.Add(!importing || template.GroupCount > 0
                ? UiText.Format("TabReplaceGroups", "Replace read groups ({0} → {1})", groups, template.GroupCount)
                : UiText.Get("TabKeepGroups", "Keep current read groups"));
            lines.Add(!importing || template.CommandCount > 0
                ? UiText.Format("TabReplaceCommands", "Replace commands ({0} → {1})", commands, template.CommandCount)
                : UiText.Get("TabKeepCommands", "Keep current commands"));
        }
        else lines.Add(UiText.Format("TabTemplateCount", "Save {0} read groups and {1} commands", template.GroupCount, template.CommandCount));

        if (previous?.IsUsable() == true)
        {
            var replaced = Targets(previous, !importing || template.GroupCount > 0, !importing || template.CommandCount > 0).ToList();
            if (replaced.Count > 0)
            {
                lines.Add(UiText.Get("TabTemplateRemoved", "To be replaced"));
                lines.AddRange(replaced);
            }
        }
        lines.Add(UiText.Get("TabTemplateIncoming", "New settings"));
        lines.AddRange(Targets(template, true, true));
        return string.Join(Environment.NewLine, lines);
    }

    private static IEnumerable<string> Targets(ModbusTemplate template, bool groups, bool commands)
    {
        if (groups)
        {
            foreach (var group in template.Groups?.Groups ?? [])
            {
                var target = group.Settings;
                yield return Target(target.UnitId, target.Address, target.Quantity, group.Name);
            }
        }
        if (!commands) yield break;
        foreach (var command in template.Commands?.Commands ?? [])
            foreach (var step in command.Steps)
                yield return Target(step.UnitId, step.Item.Address, step.Item.RegisterCount, command.Name);
    }

    private static string Target(int id, int start, int count, string name) =>
        UiText.Format("TabTemplateRange", "ID {0} · Addresses {1}–{2} · {3}", id, start, start + count - 1, name);
}
