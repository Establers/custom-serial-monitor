using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal interface IModbusSetupHost
{
    ProtocolViewModel Protocol { get; }
    ModbusLineSettings Line { get; }
    string SelectedActualPortName { get; }
    long SetupGeneration { get; }
    bool IsConnected { get; }
    bool CanImport { get; }
    bool CanChangeLine { get; }
    void ApplyLine(ModbusLineSettings line);
    void ShowSetupStatus(string text);
}

internal readonly record struct ModbusSetupRevision(long Reads, long Commands, string? Selection, ModbusLineSettings? Line,
    long Links, int Role, SimulatorRevision? Simulator, string? Port, long? Generation, bool? Connected);

public sealed partial class ModbusRtuViewModel
{
    public string ImportSetupHelp => UiText.Get("ModbusSetupImportHelp", "Choose which Modbus settings to apply to this tab.");
    public string ExportSetupHelp => UiText.Get("ModbusSetupExportHelp", "Share read groups, commands and linked products in one file.");
    internal IModbusSetupHost? SetupHost { get; init; }
    internal ModbusSetupRevision SetupRevision => new(SettingsRevision, CommandSettingsRevision,
        SelectedCommand?.Id, SetupHost?.Line, SetupHost?.Protocol.LinkRevision ?? 0, SetupHost?.Protocol.SelectedViewIndex ?? 0,
        SetupHost?.Protocol.Sensor?.SetupRevision, SetupHost?.SelectedActualPortName,
        SetupHost?.SetupGeneration, SetupHost?.IsConnected);

    internal async Task<ModbusSetup> CaptureSetupAsync(ModbusSetupRevision expected, CancellationToken token)
    {
        CheckSetupRevision(expected, false);
        var omissions = new List<ModbusSetupOmission>();
        var products = SetupHost is null ? Array.Empty<ModbusSetupProduct>() :
            await SetupHost.Protocol.CaptureSetupProductsAsync(token, omissions);
        token.ThrowIfCancellationRequested();
        CheckSetupRevision(expected, false);
        return CreateSetupSnapshot(products, omissions);
    }

    internal ModbusSetup CreateSetupSnapshot(ModbusSetupProduct[]? products = null, List<ModbusSetupOmission>? omissions = null)
    {
        if (!IsSettingsEnabled) throw new InvalidOperationException(T("StopBeforeSettings", "Stop Modbus before loading settings."));
        products ??= [];
        ModbusPollingSettings reads;
        ModbusCommandSettings? commands;
        try
        {
            var template = CreateTabTemplate();
            reads = template.Groups!;
            reads.Validate();
            if (reads.SelectedGroupId is { } id && !reads.Groups.Any(g => g.Id == id))
                throw new ArgumentException(nameof(reads.SelectedGroupId));
            commands = template.Commands;
        }
        catch (ArgumentException) when (omissions is not null)
        {
            reads = OmitInvalidRead(omissions);
            commands = CreatePersistableCommandSettingsSnapshot();
        }
        try
        {
            commands?.Validate();
            if (commands?.SelectedCommandId is { } id && !commands.Commands.Any(c => c.Id == id))
                throw new ArgumentException(nameof(commands.SelectedCommandId));
        }
        catch (ArgumentException) when (omissions is not null)
        {
            commands = null;
            omissions.Add(new("Commands", C("InvalidCommand", "Correct the saved command.")));
        }
        var setup = new ModbusSetup(ModbusSetup.FormatFor(products), _pollingSettings is null && reads.Groups.Count > 0,
            reads, commands, SetupHost?.Line is { DataBits: 8 } line ? line : null)
            { Products = products, Omissions = omissions ?? [] };
        if (setup.Omissions.Count == 0) setup.Validate();
        return setup;
    }

    private ModbusPollingSettings OmitInvalidRead(List<ModbusSetupOmission> omissions)
    {
        // Never offer the last valid wire target in place of an invalid on-screen draft.
        if (ReadInputError is { } issue && SelectedPollingGroup is { Id: { } id } active &&
            _pollingSettings?.Groups is not null)
        {
            var remaining = _pollingSettings.Clone();
            remaining.Groups.RemoveAll(g => g?.Id == id);
            remaining.SelectedGroupId = remaining.Groups.FirstOrDefault()?.Id;
            try
            {
                remaining.Validate();
                omissions.Add(new("Reads", issue, active.Name));
                return remaining;
            }
            catch (ArgumentException) { /* Other saved groups also need correction. */ }
        }
        omissions.Add(new("Reads", ReadInputError ?? P("InvalidGroup", "Correct the saved read group.")));
        return new();
    }

    private void CheckSetupRevision(ModbusSetupRevision expected, bool changeLine)
    {
        if (!IsSettingsEnabled || SetupHost?.CanImport == false || SetupHost?.Protocol.Sensor is { CanManage: false } ||
            expected != SetupRevision ||
            (changeLine && SetupHost?.CanChangeLine != true))
            throw new InvalidOperationException(UiText.Get("ModbusSetupChanged",
                "The tab changed or is busy. Stop the current operation and reopen the file."));
    }

    internal async Task ApplySetupAsync(ModbusSetup setup, ModbusSetupRevision expected, CancellationToken token)
    {
        CheckSetupRevision(expected, setup.Line is not null);
        setup.Validate();
        var reads = setup.Reads.Groups.Count == 0 ? null : setup.Reads.Clone();
        var single = setup.SingleRange && PollingGroups.Count == 0;
        if (reads is not null && !single && _pollingSettings is not null)
        {
            var current = CreateTabTemplate().Groups!;
            reads.Groups = Merge(current.Groups, reads.Groups, g => g.Id);
            if (reads.Groups.Count > ModbusPollingSettings.MaximumGroups)
                throw new InvalidOperationException(P("TooManyGroups", "Up to 32 read groups are allowed."));
            if (reads.Groups.Sum(g => g.Settings.Quantity) > ModbusPollingSettings.MaximumTotalCells)
                throw new InvalidOperationException(P("TooManyCells", "Read up to 8192 bits or registers in total."));
            reads.Validate();
        }
        var commands = setup.Commands?.Commands.Count > 0 ? setup.Commands.Clone() : null;
        if (commands is not null && _commandSettings is not null)
        {
            commands.Commands = Merge(_commandSettings.Clone().Commands, commands.Commands, c => c.Id);
            if (commands.Commands.Count > ModbusCommandSettings.MaximumCommands)
                throw new InvalidOperationException(C("TooManyCommands", "Up to 32 commands are allowed."));
            commands.Validate();
        }

        void Commit()
        {
            token.ThrowIfCancellationRequested();
            CheckSetupRevision(expected, setup.Line is not null);
            if (setup.Line is { } line) SetupHost!.ApplyLine(line);
            if (single) ApplySettings(reads!.Groups[0].Settings);
            else if (reads is not null)
            {
                ApplySavedPollingSettings(reads);
                WriteValuesText = "";
            }
            if (commands is not null) ApplySavedCommandSettings(commands);
        }

        if (setup.Products is { Length: > 0 } products)
        {
            var protocol = SetupHost?.Protocol ?? throw new InvalidOperationException();
            await protocol.ImportSetupProductsAsync(products, Commit, token);
        }
        else Commit();
        ReportSetupSaved(importing: true);
    }

    private static List<TItem> Merge<TItem>(List<TItem> current, List<TItem> incoming, Func<TItem, string> id)
    {
        foreach (var item in incoming)
        {
            var index = current.FindIndex(existing => id(existing) == id(item));
            if (index < 0) current.Add(item);
            else current[index] = item;
        }
        return current;
    }

    internal void ReportSetupSaved(bool importing)
    {
        if (IsBusy) return;
        ReleaseCommandHeader();
        Status = importing ? UiText.Get("ModbusSetupApplied", "Settings applied · not started")
            : UiText.Get("ModbusSetupExported", "Settings exported");
        SetupHost?.ShowSetupStatus(Status);
    }
}
