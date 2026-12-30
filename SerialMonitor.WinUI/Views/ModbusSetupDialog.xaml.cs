using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusSetupDialog : ContentDialog
{
    private static string Text(string key, string fallback) => UiText.Get("ModbusSetup" + key, fallback);
    private static string Format(string key, string fallback, params object[] values) =>
        UiText.Format("ModbusSetup" + key, fallback, values);

    internal bool UseCommands => IncludeCommands.IsChecked == true;
    internal bool UseLine => IncludeLine.IsChecked == true;

    internal ModbusSetupDialog(ModbusRtuViewModel model, ModbusSetup setup, string? fileName)
    {
        InitializeComponent();
        var importing = fileName is not null;
        Title = importing ? Text("ImportTitle", "Import device test settings") : Text("ExportTitle", "Export device test settings");
        PrimaryButtonText = importing ? UiText.Get("SerialTabApply", "Apply") : Text("SaveFile", "Save JSON…");
        CloseButtonText = UiText.Get("DialogCancel", "Cancel");
        Scope.Text = importing
            ? Format("ImportScope", "{0} · Apply to this tab without starting reads or writes.", fileName!)
            : Text("ExportScope", "Share ranges, names, units and value formats. The file excludes the COM port, logs and live values.");

        var groups = setup.Reads.Groups;
        var next = DescribeReads(setup.SingleRange, groups.Count);
        ReadHeading.Text = groups.Count == 0 ? Text("KeepReads", "Keep this tab’s read settings")
            : importing ? Format("Replace", "Replace {0} → {1}",
                DescribeReads(model.PollingGroupsVisibility == Visibility.Collapsed, model.PollingGroups.Count), next) : next;
        AutomationProperties.SetName(ReadTargets, ReadHeading.Text);
        ReadTargets.ItemsSource = groups.Select(group => ReadRow(group, setup.SingleRange)).ToList();
        if (groups.Count == 0) ReadTargets.Visibility = Visibility.Collapsed;

        if (setup.Commands?.Commands is { Count: > 0 } commands)
        {
            IncludeCommands.Content = importing
                ? Format("ImportCommands", "Import write commands ({0} → {1})", model.CommandChoices.Count, commands.Count)
                : Format("ExportCommands", "Include write commands and their values ({0})", commands.Count);
            AutomationProperties.SetName(WriteTargets, (string)IncludeCommands.Content);
            WriteTargets.ItemsSource = commands.SelectMany(CommandRows).ToList();
            IncludeCommands.IsEnabled = groups.Count > 0;
            IncludeCommands.Unchecked += (_, _) => WriteTargets.Visibility = Visibility.Collapsed;
            IncludeCommands.Checked += (_, _) => WriteTargets.Visibility = Visibility.Visible;
        }
        else
        {
            IncludeCommands.IsChecked = false;
            IncludeCommands.Visibility = WriteTargets.Visibility = Visibility.Collapsed;
            NoCommands.Visibility = Visibility.Visible;
            NoCommands.Text = importing ? Text("KeepCommands", "No write commands in this file. Keep this tab’s commands.")
                : Text("NoCommands", "No write commands to export.");
        }

        var local = model.SetupHost?.Line;
        var differs = importing && setup.Line is not null && setup.Line != local;
        LineSummary.Text = setup.Line is null ? Text("NoLine", "No serial settings included. Use 8 data bits for RTU.")
            : differs ? Format("CompareLine", "This tab  {0}   ·   File  {1}", local?.Summary ?? "—", setup.Line.Summary)
            : Format("Line", "Serial settings   {0}", setup.Line.Summary);
        if (differs && model.SetupHost?.CanChangeLine == true)
        {
            IncludeLine.Visibility = Visibility.Visible;
            IncludeLine.Content = Text("ApplyLine", "Also use the file’s baud rate, data bits, parity and stop bits");
        }
        Hint.Text = !importing ? Text("ExportHint", "On the other PC, choose Device test → Read settings → Import settings.")
            : differs && IncludeLine.Visibility == Visibility.Collapsed
                ? Text("Connected", "Serial settings differ. Disconnect and import again to also change them.")
                : Text("ImportHint", "The COM port stays unchanged. Check the device and read once before starting automatic reads.");
    }

    private static string DescribeReads(bool single, int count) => single ? Text("Single", "Single range")
        : Format("Groups", "Read groups ({0})", count);

    private static ModbusSetupRow ReadRow(ModbusPollingGroup group, bool single)
    {
        var s = group.Settings;
        var range = UiText.Format("ModbusMonitorReadRange", "ID {0} · FC{1:00} · Addresses {2}–{3} ({4})",
            s.UnitId, s.Function, s.Address, s.Address + s.Quantity - 1, s.Quantity);
        var name = single || string.IsNullOrWhiteSpace(group.Name) ? "" : group.Name + " · ";
        var interval = group.Enabled ? Format("Interval", "Automatic every {0} ms", s.IntervalMs)
            : Text("Excluded", "Excluded from automatic reads");
        return new(name + range, Format("Details", "{0} · Timeout {1} ms · {2} named items", interval, s.TimeoutMs, s.Items.Count));
    }

    private static IEnumerable<ModbusSetupRow> CommandRows(ModbusCommandDefinition command) =>
        command.Steps.Select((step, i) =>
        {
            var item = step.Item;
            var address = item.RegisterCount == 1 ? $"{item.Address}" : $"{item.Address}–{item.Address + 1}";
            var check = step.Verification;
            var verification = check.Mode switch
            {
                ModbusCommandVerificationMode.ReadBack => UiText.Get("ModbusCommandCheckReadBack", "Read back the written value"),
                ModbusCommandVerificationMode.AcknowledgementOnly => UiText.Get("ModbusCommandCheckAck", "ACK only"),
                _ => $"{UiText.Get("ModbusCommandCheckStatus", "Status")} FC{check.Function:00} · {check.Address}"
            };
            return new ModbusSetupRow($"{command.Name} · {i + 1}/{command.Steps.Count}",
                $"ID {step.UnitId} · FC{step.BuildPacket()[1]:00} · {address} ← {step.Value} {item.Unit}".TrimEnd() + " · " + verification);
        });
}

internal sealed record ModbusSetupRow(string Target, string Details);
