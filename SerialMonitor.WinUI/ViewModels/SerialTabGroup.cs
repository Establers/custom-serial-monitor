using System.ComponentModel;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

[Flags]
internal enum LibraryPart { Rules = 1, Commands = 2, Sequences = 4, All = 7 }

// One group per window. Only the dispatcher touches live sessions. Disk writes receive detached snapshots.
internal sealed class SerialTabGroup(ProfileService profiles, AppProfile library)
{
    private bool _publishing;
    private readonly TaskCompletionSource _exitSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _remaining;
    public ProfileService Profiles => profiles;
    public AppProfile Library { get; private set; } = library;
    public List<MainViewModel> Tabs { get; } = [];
    public MainViewModel? Active { get; set; }
    public int Revision { get; private set; }
    public bool SequenceWritePending { get; private set; }

    public void SetSequenceWritePending(bool value)
    {
        SequenceWritePending = value;
        foreach (var vm in Tabs) vm.RefreshSharedSequenceEditing();
    }

    public void Attach(MainViewModel vm, SerialTabSettings tab)
    {
        vm.SerialTab = tab;
        vm.TabGroup = this;
        if (Active?.PluginControl is { Ready: true } control) vm.PluginControl.ApplyWindowScope(control.Access.Scope);
        vm.PluginControl.OnScopeChanged = scope =>
        {
            foreach (var peer in Tabs.Where(t => t != vm)) peer.PluginControl.ApplyWindowScope(scope);
        };
        Tabs.Add(vm);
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
        vm.PluginControl.OnScopeChanged = null;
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
        if (_publishing || sender is not MainViewModel { TabReady: true, ResetPending: false } vm ||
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
            foreach (var target in Tabs.Where(t => t != vm && t.TabReady && !t.IsShuttingDown && !t.ResetPending))
                target.ApplyCommonDisplay(vm);
            Rebalance();
        }
        finally { _publishing = false; }
    }

    public MainViewModel? PortOwner(MainViewModel sender, string port)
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
        if (_publishing || !sender.TabReady || sender.IsShuttingDown || sender.ResetPending) return;
        var tab = sender.SerialTab!;
        if (part == LibraryPart.Commands)
            Library.SavedCommands = Merge(sender.Commands.SavedCommands, Library.SavedCommands,
                tab.HiddenCommands, c => c.LibraryId, MainViewModel.CloneTxCommand);
        if (part == LibraryPart.Sequences)
        {
            Library.CommandSequences = Merge(sender.CommandSequences, Library.CommandSequences,
                tab.HiddenSequences, s => s.Name, MainViewModel.CloneCommandSequence);
            // Renames and deletes can update references in the same transaction.
            part |= LibraryPart.Rules;
        }
        if (part.HasFlag(LibraryPart.Rules))
        {
            tab.DisabledRules = sender.LogRules.Where(r => !r.Enabled).Select(r => r.TabRuleId).ToHashSet();
            var known = Library.LogRules.Select(r => r.TabRuleId).ToHashSet();
            foreach (var r in sender.LogRules.Where(r => !r.Enabled && !known.Contains(r.TabRuleId)))
                foreach (var target in Tabs) target.SerialTab!.DisabledRules.Add(r.TabRuleId);
            Library.LogRules = sender.LogRules.Select(rule => rule.Clone()).ToList();
        }
        Apply(sender, part);
    }

    public void RenameSequence(string previous, string current)
    {
        var entry = Library.CommandSequences.FirstOrDefault(s => s.Name == previous);
        if (entry is not null) entry.Name = current;
        foreach (var tab in Tabs)
            if (tab.SerialTab!.HiddenSequences.Remove(previous)) tab.SerialTab.HiddenSequences.Add(current);
    }

    private static List<T> Merge<T, TKey>(IEnumerable<T> visible, IEnumerable<T> all, HashSet<TKey> hidden,
        Func<T, TKey> key, Func<T, T> clone) where TKey : notnull
    {
        if (hidden.Count == 0) return visible.Select(clone).ToList();
        // Restore hidden entries at their library positions. New entries follow existing ones.
        var positions = new Dictionary<TKey, int>(hidden.Comparer);
        foreach (var item in all) positions.TryAdd(key(item), positions.Count);
        return visible.Concat(all.Where(item => hidden.Contains(key(item))))
            .OrderBy(item => positions.GetValueOrDefault(key(item), int.MaxValue))
            .Select(clone).ToList();
    }

    public void Reload(MainViewModel source, AppProfile library)
    {
        Library = library;
        Apply(source, LibraryPart.All);
    }

    public void SelectItems(MainViewModel sender)
    {
        _publishing = true;
        try { sender.ApplyTabLibrary(Library, LibraryPart.All); }
        finally { _publishing = false; }
    }

    private void Apply(MainViewModel source, LibraryPart part)
    {
        _publishing = true;
        Revision++;
        try
        {
            foreach (var target in Tabs)
            {
                if (part.HasFlag(LibraryPart.Rules) || part.HasFlag(LibraryPart.Sequences))
                    target.AutoTriggersArmed = false;
                var tab = target.SerialTab!;
                tab.HiddenCommands.IntersectWith(Library.SavedCommands.Select(c => c.LibraryId));
                tab.HiddenSequences.IntersectWith(Library.CommandSequences.Select(s => s.Name));
                tab.DisabledRules.IntersectWith(Library.LogRules.Select(r => r.TabRuleId));
                if (target != source && target.TabReady && !target.ResetPending)
                    target.ApplyTabLibrary(Library, part);
            }
        }
        finally { _publishing = false; }
    }

    public AppProfile Compose(MainViewModel source, AppProfile snapshot)
    {
        var tab = source.SerialTab!;
        snapshot.SerialTabs = Tabs.Select(vm => vm.SnapshotTab(vm == source ? snapshot : null)).ToList();
        snapshot.SelectedSerialTabId = Active?.SerialTab?.Id ?? tab.Id;
        snapshot.SharedModbusTemplate = Library.SharedModbusTemplate;
        snapshot.CommandSequences = Merge(snapshot.CommandSequences, Library.CommandSequences,
            tab.HiddenSequences, s => s.Name, MainViewModel.CloneCommandSequence);
        snapshot.SavedCommands = Merge(snapshot.SavedCommands, Library.SavedCommands,
            tab.HiddenCommands, c => c.LibraryId, MainViewModel.CloneTxCommand);
        // Retain pre-tab histories for migration, never replace them with a different device's TX history.
        snapshot.PortHistories = ProfileInputHistory.SnapshotPorts(Library.PortHistories);
        snapshot.ActiveHistoryPort = ProfileInputHistory.PortKey(snapshot.SerialSettings.PortName);
        ProfileInputHistory.Apply(snapshot);
        return snapshot;
    }

    public void BeginExit() => _remaining = Tabs.Count;

    public async Task ShutdownSaveAsync(MainViewModel sender, CancellationToken token)
    {
        if (_remaining == 0 || !Tabs.Contains(sender)) return; // Closing an individual tab.
        // Every automation host has finished its last write before the one application snapshot.
        if (--_remaining == 0)
        {
            try
            {
                var source = Tabs.FirstOrDefault(t => !t.ResetPending);
                if (source is not null)
                    await profiles.SaveAsync(profiles.DefaultProfilePath, Compose(source, source.CreateProfileFromCurrentState()), token);
                _exitSave.TrySetResult();
            }
            catch (Exception ex) { _exitSave.TrySetException(ex); }
        }
        await _exitSave.Task.WaitAsync(token);
    }
}
