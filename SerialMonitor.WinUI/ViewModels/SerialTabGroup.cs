using System.ComponentModel;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

[Flags]
internal enum LibraryPart { Rules = 1, Commands = 2, Sequences = 4, All = 7 }

// One group per window. Only the dispatcher touches live sessions. Disk writes receive detached snapshots.
internal sealed class SerialTabGroup(ProfileService profiles, AppProfile library)
{
    private bool _publishing;
    private readonly WindowAutomationPolicy _automationPolicy = new(AutomationScopeStore.Default);
    internal WindowAutomationPolicy AutomationPolicy => _automationPolicy;
    private readonly TaskCompletionSource _exitSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _remaining;
    private readonly Queue<string> _failedShutdownRecords = new();
    private AppProfile? _pendingExitSave;
    public string? ExitSaveError { get; private set; }
    public bool CanRetryExitSave => _pendingExitSave is not null;
    public ProfileService Profiles => profiles;
    public AppProfile Library { get; private set; } = library;
    public List<MainViewModel> Tabs { get; } = [];
    public MainViewModel? Active { get; set; }
    public Func<TabLayoutSettings?>? CaptureLayout { get; init; }
    public int Revision { get; private set; }
    public bool LibraryWritePending { get; private set; }
    // A concurrent manual edit cancels a pending rule or quick command write.
    internal CancellationTokenSource? PendingLibraryWrite { get; set; }

    public void SetLibraryWritePending(bool value)
    {
        LibraryWritePending = value;
        foreach (var vm in Tabs) vm.RefreshSharedSequenceEditing();
    }

    public void Attach(MainViewModel vm, SerialTabSettings tab)
    {
        vm.SerialTab = tab;
        vm.TabGroup = this;
        Tabs.Add(vm);
        // Publish the pipe only after the tab has joined this window's live policy.
        vm.StartAutomation(_automationPolicy);
        vm.PropertyChanged += DisplayChanged;
        vm.PropertyChanged += PortChanged;
        if (vm.Sensor is { } sensor)
            sensor.LibraryChanged += () =>
            {
                foreach (var peer in Tabs.Where(t => t != vm && !t.IsShuttingDown))
                    if (peer.Sensor is { CanManage: true } other) _ = other.ReloadLibraryAsync();
            };
    }

    public void Detach(MainViewModel vm)
    {
        vm.PluginControl.Detach();
        vm.PropertyChanged -= DisplayChanged;
        vm.PropertyChanged -= PortChanged;
        Tabs.Remove(vm);
        Rebalance();
    }

    internal void Rebalance()
    {
        if (Tabs.Count == 0) return;
        var share = Library.UiSettings.LogMemoryBudgetMiB * 1024L * 1024 / Tabs.Count;
        foreach (var tab in Tabs) tab.Log.SetRetainedByteLimit(share);
    }

    private void PortChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(MainViewModel.IsConnected) or nameof(MainViewModel.IsAutoReconnectRunning)
            or nameof(MainViewModel.OpeningSerialPort) or nameof(MainViewModel.IsBridgeStarting) or nameof(MainViewModel.IsBridgeActive))) return;
        foreach (var tab in Tabs)
            if (tab != sender) tab.PeerConnectionChanged();
    }

    private void DisplayChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_publishing || sender is not MainViewModel { TabReady: true } vm ||
            vm.IsShuttingDown || args.PropertyName is not (nameof(vm.SelectedAppTheme) or
            nameof(vm.SelectedXtermFontOption) or nameof(vm.XtermFontSize) or nameof(vm.SelectedTimestampDisplayFormatOption)
            or nameof(vm.ShowTimestampInLogView) or nameof(vm.ShowRxTxDirectionPrefixInLogView)
            or nameof(vm.LogMemoryBudgetMiB) or nameof(vm.SelectedBackgroundPreset) or nameof(vm.CuteBackgroundImagePath)
            or nameof(vm.CuteBackgroundOpacity) or nameof(vm.XtermBackgroundOpacity) or nameof(vm.BackgroundPosition))) return;
        SynchronizeDisplay(vm);
    }

    internal void SynchronizeDisplay(MainViewModel vm)
    {
        _publishing = true;
        try
        {
            SerialTabSettings.CopyCommonSettings(vm.DisplayPreferences, Library.UiSettings);
            foreach (var target in Tabs.Where(t => t != vm && t.TabReady && !t.IsShuttingDown))
                target.ApplyCommonDisplay(vm);
            Rebalance();
        }
        finally { _publishing = false; }
    }

    public MainViewModel? PortOwner(MainViewModel? sender, string port)
    {
        var key = ProfileInputHistory.PortKey(port);
        return Tabs.FirstOrDefault(t => t != sender &&
            (((t.OpeningSerialPort is not null || t.IsConnected || t.IsAutoReconnectRunning) && ProfileInputHistory.PortKey(t.TabPort) == key) ||
            ((t.IsBridgeActive || t.IsBridgeStarting) && ProfileInputHistory.PortKey(t.SelectedBridgePort) == key)));
    }

    public SerialTabSettings NewTab()
    {
        var initial = profiles.CreateDefaultProfile();
        initial.LogSettings.SaveDirectory = Active?.LogSaveDirectory ?? Library.LogSettings.SaveDirectory;
        initial.LogRules = Library.LogRules;
        initial.SerialSettings.PortName = "";
        return SerialTabSettings.Capture(initial);
    }

    public void Publish(MainViewModel sender, LibraryPart part)
    {
        // A reset previews only tab settings. The shared library stays live in every tab.
        // Automation may finish a durable library write while the window is closing.
        if (_publishing || !sender.TabReady || !Tabs.Contains(sender)) return;
        PendingLibraryWrite?.Cancel();
        if (part == LibraryPart.Commands)
            Library.SavedCommands = sender.Commands.SavedCommands.Select(MainViewModel.CloneTxCommand).ToList();
        if (part == LibraryPart.Sequences)
        {
            Library.CommandSequences = sender.CommandSequences.Select(MainViewModel.CloneCommandSequence).ToList();
            // Renames and deletes can update references in the same transaction.
            part |= LibraryPart.Rules;
        }
        if (part.HasFlag(LibraryPart.Rules))
        {
            sender.SerialTab!.CaptureRuleOptions(sender.LogRules);
            var known = Library.LogRules.Select(r => r.TabRuleId).ToHashSet();
            foreach (var r in sender.LogRules.Where(r => !r.Enabled && !known.Contains(r.TabRuleId)))
                foreach (var target in Tabs) target.SerialTab!.DisabledRules.Add(r.TabRuleId);
            Library.LogRules = SharedRules(sender.LogRules);
        }
        Apply(sender, part);
    }

    // A new tab starts from the rule's original defaults, regardless of which tab last edited or saved.
    private List<LogRule> SharedRules(IEnumerable<LogRule> rules)
    {
        var defaults = Library.LogRules.ToDictionary(rule => rule.TabRuleId);
        return rules.Select(rule =>
        {
            var copy = rule.Clone();
            if (defaults.TryGetValue(rule.TabRuleId, out var original))
            {
                copy.Enabled = original.Enabled;
                TabRuleOptions.From(original).Apply(copy);
            }
            return copy;
        }).ToList();
    }

    public void Reload(MainViewModel source, AppProfile library)
    {
        Library = library;
        Apply(source, LibraryPart.All);
    }

    private void Apply(MainViewModel source, LibraryPart part)
    {
        _publishing = true;
        Revision++;
        try
        {
            var ruleIds = Library.LogRules.Select(r => r.TabRuleId).ToHashSet();
            foreach (var target in Tabs)
            {
                if (part.HasFlag(LibraryPart.Rules) || part.HasFlag(LibraryPart.Sequences))
                {
                    target.AutoTriggersArmed = false;
                    var tab = target.SerialTab!;
                    tab.DisabledRules.IntersectWith(ruleIds);
                    foreach (var removed in tab.RuleOptions.Keys.Where(id => !ruleIds.Contains(id)).ToArray())
                        tab.RuleOptions.Remove(removed);
                }
                if (target != source && target.TabReady)
                    target.ApplyTabLibrary(Library, part);
            }
        }
        finally { _publishing = false; }
    }

    public AppProfile Compose(MainViewModel source, AppProfile snapshot)
    {
        var tab = source.SerialTab!;
        snapshot.SerialTabs = Tabs.Select(vm => vm.SnapshotTab(vm == source ? snapshot : null)).ToList();
        snapshot.TabLayout = CaptureLayout?.Invoke();
        snapshot.SelectedSerialTabId = Active?.SerialTab?.Id ?? snapshot.TabLayout?.FirstSelection ?? tab.Id;
        snapshot.SharedModbusTemplate = Library.SharedModbusTemplate;
        snapshot.LogRules = SharedRules(snapshot.LogRules);
        // Retain pre-tab histories for migration, never replace them with a different device's TX history.
        snapshot.PortHistories = ProfileInputHistory.SnapshotPorts(Library.PortHistories);
        snapshot.ActiveHistoryPort = ProfileInputHistory.PortKey(snapshot.SerialSettings.PortName);
        ProfileInputHistory.Apply(snapshot);
        return snapshot;
    }

    public void BeginExit() => _remaining = Tabs.Count;

    internal void RecordShutdown(string record, bool failed)
    {
        // The diagnostic writer coalesces pending writes. Each write must stand on its own.
        if (failed)
        {
            _failedShutdownRecords.Enqueue(record);
            if (_failedShutdownRecords.Count > 10) _failedShutdownRecords.Dequeue();
        }
        var records = _failedShutdownRecords.Reverse();
        RuntimeDiagnostics.RecordShutdown(string.Join(Environment.NewLine, failed ? records : records.Prepend(record)));
    }

    private async Task SaveExitSnapshotAsync(CancellationToken token)
    {
        if (_pendingExitSave is null) return;
        await profiles.SaveAsync(profiles.DefaultProfilePath, _pendingExitSave, token);
        _pendingExitSave = null;
        ExitSaveError = null;
    }

    public async Task RetryExitSaveAsync(CancellationToken token)
    {
        try
        {
            await SaveExitSnapshotAsync(token);
            RecordShutdown($"Profile save succeeded on retry at {DateTimeOffset.Now:O}", false);
        }
        catch (Exception ex)
        {
            ExitSaveError = ex.Message;
            RuntimeDiagnostics.RecordError("SerialTabGroup.RetryExitSave", ex);
            RecordShutdown($"Profile save retry failed at {DateTimeOffset.Now:O}: {ex.Message}", true);
        }
    }

    public async Task ShutdownSaveAsync(MainViewModel sender, CancellationToken token)
    {
        if (!Tabs.Contains(sender)) return;
        if (_remaining == 0)
        {
            // The last serial tab can now close while an SSH tab keeps the
            // window alive. No serial VM will be available at window exit.
            if (Tabs.Count == 1 && sender.TabReady && !sender.ResetPending)
                await profiles.SaveAsync(profiles.DefaultProfilePath,
                    Compose(sender, sender.CreateProfileFromCurrentState()), token);
            return;
        }
        // Every automation host has finished its last write before the one application snapshot.
        if (--_remaining == 0)
        {
            try
            {
                var source = Tabs.FirstOrDefault(t => t.TabReady && !t.ResetPending);
                if (source is not null)
                {
                    var snapshot = Compose(source, source.CreateProfileFromCurrentState());
                    // Closing peers stop refreshing their bound collections. Use the last
                    // committed sequence definitions and their matching rule references.
                    snapshot.CommandSequences = Library.CommandSequences.Select(MainViewModel.CloneCommandSequence).ToList();
                    snapshot.SavedCommands = Library.SavedCommands.Select(MainViewModel.CloneTxCommand).ToList();
                    snapshot.LogRules = Library.LogRules.Select(rule => rule.Clone()).ToList();
                    _pendingExitSave = snapshot;
                    await SaveExitSnapshotAsync(token);
                }
                _exitSave.TrySetResult();
            }
            catch (Exception ex)
            {
                ExitSaveError = ex.Message;
                _exitSave.TrySetException(ex);
            }
        }
        await _exitSave.Task.WaitAsync(token);
    }
}
