using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal interface IModbusSetupHost
{
    ModbusLineSettings Line { get; }
    bool CanImport { get; }
    bool CanChangeLine { get; }
    void ApplyLine(ModbusLineSettings line);
}

internal readonly record struct ModbusSetupRevision(long Reads, long Commands, string? Selection, ModbusLineSettings? Line);

public sealed partial class ModbusRtuViewModel
{
    public string ImportSetupHelp => UiText.Get("ModbusSetupImportHelp", "Preview a device test JSON file before applying it to this tab.");
    public string ExportSetupHelp => UiText.Get("ModbusSetupExportHelp", "Share read ranges, item definitions and optional write commands in one JSON file.");
    internal IModbusSetupHost? SetupHost { get; init; }
    internal ModbusSetupRevision SetupRevision => new(SettingsRevision, CommandSettingsRevision,
        SelectedCommand?.Id, SetupHost?.Line);

    internal ModbusSetup CreateSetupSnapshot()
    {
        if (!IsSettingsEnabled) throw new InvalidOperationException(T("StopBeforeSettings", "Stop Modbus before loading settings."));
        var template = CreateTabTemplate();
        var setup = new ModbusSetup(ModbusSetup.CurrentFormat, _pollingSettings is null, template.Groups!,
            template.Commands, SetupHost?.Line is { DataBits: 8 } line ? line : null);
        setup.Validate();
        return setup;
    }

    internal void ApplySetup(ModbusSetup setup, ModbusSetupRevision expected, bool includeCommands, bool includeLine)
    {
        if (!IsSettingsEnabled || SetupHost?.CanImport == false || expected != SetupRevision ||
            (includeLine && (setup.Line is null || SetupHost?.CanChangeLine != true)))
            throw new InvalidOperationException(UiText.Get("ModbusSetupChanged",
                "The tab changed or is busy. Stop the current operation and reopen the file."));

        // Validate all sections before changing any part of this tab.
        setup.Validate();
        if (includeLine) SetupHost!.ApplyLine(setup.Line!);
        if (setup.SingleRange) ApplySettings(setup.Reads.Groups[0].Settings);
        else if (setup.Reads.Groups.Count > 0)
        {
            ApplySavedPollingSettings(setup.Reads);
            WriteValuesText = "";
        }
        if (includeCommands && setup.Commands?.Commands.Count > 0)
            ApplySavedCommandSettings(setup.Commands);
        ReportSetupSaved(importing: true);
    }

    internal void ReportSetupSaved(bool importing)
    {
        if (IsBusy) return;
        ReleaseCommandHeader();
        Status = importing ? UiText.Get("ModbusSetupApplied", "Settings applied · not started")
            : UiText.Get("ModbusSetupExported", "Settings exported");
    }
}
