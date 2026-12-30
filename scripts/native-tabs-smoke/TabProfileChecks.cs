using System.Collections;
using System.Text.Json;

public static partial class StartupHook
{
    private static async Task CheckPortSelectionAsync(object window, object model)
    {
        var profile = Call(model, "CreateProfileFromCurrentState")!;
        var serial = Get(profile, "SerialSettings");
        Set(serial, "PortName", "MOCK");
        Set(profile, "LastSuccessfulSerialSettings", Call(serial, "Clone")!);
        Set(serial, "PortName", "");
        Set(Get(profile, "UiSettings"), "ShowMockTestPort", true);
        Call(model, "ApplyProfile", profile);
        await InvokeAsync(model, "RefreshPortsAsync");
        var mock = ((IList)Get(model, "PortNames")).Cast<string>().Single(p => p == "[TEST] MOCK");
        var settings = InvokeAsync(window, "ShowTabSettingsAsync");
        await Task.Delay(450);
        var dialog = Dialog(window);
        var port = Named(dialog, "TabPort");
        await CaptureElementAsync(Named(dialog, "BackgroundElement"), "port-selection.png");
        Check((int)Get(port, "SelectedIndex") == -1 && !(bool)Get(dialog, "IsPrimaryButtonEnabled") &&
            Get(model, "SelectedPort") is null && !(bool)Get(model, "CanConnect"),
            "Refreshing a blank port never selects the last successful connection");
        Set(port, "SelectedItem", mock);
        Check((bool)Get(dialog, "IsPrimaryButtonEnabled"), "Choosing MOCK enables Connect");
        Confirm(dialog);
        await settings;
        await Until(() => (bool)Get(model, "IsConnected"), "Connected to the selected MOCK port");
        var guide = Get(Field(window, "PluginTabViewItem"), "Content");
        Call(guide, "EditorShare_Click", Field(guide, "EditorShare"), null);
        await Task.Delay(450);
        var share = Dialog(window);
        Set(Named(share, "SshHost"), "Text", "lab.example");
        Set(Named(share, "SshUser"), "Text", "tester");
        Check(!(bool)Get(Named(share, "EditorShareTx"), "IsChecked"), "SSH transmission defaults off");
        var option = Named(share, "ShareLibrary");
        var full = Named(share, "ShareFull");
        Check(!(bool)Get(full, "IsChecked"), "Full tab control defaults off");
        Check(!(bool)Get(option, "IsChecked"), "Sharing commands, rules and statistics requires explicit opt-in");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.CheckBoxAutomationPeer"), option)!, "Toggle");
        await Until(() => (bool)Get(option, "IsChecked"), "Library inspection works without TX permission");
        await CaptureElementAsync(Named(share, "BackgroundElement"), "ssh-share.png");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.CheckBoxAutomationPeer"), full)!, "Toggle");
        await Until(() => (bool)Get(full, "IsChecked") && !(bool)Get(option, "IsEnabled") &&
            (bool)Get(Named(share, "EditorShareTx"), "IsChecked"), "Explicit full control supersedes basic permissions");
        await CaptureElementAsync(Named(share, "BackgroundElement"), "ssh-share-full.png");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.CheckBoxAutomationPeer"), full)!, "Toggle");
        await Until(() => !(bool)Get(Named(share, "EditorShareTx"), "IsChecked") && (bool)Get(option, "IsEnabled"),
            "Unchecking full control restores previously selected permissions");
        Press(Named(share, "CloseButton"));
        await Until(() => !(bool)Get(window, "HasDialog"), "Closed the share preview without SSH login");
        await InvokeAsync(model, "DisconnectAsync", CancellationToken.None);

        // Hold the first scan until the user has applied a baud-only edit.
        await InvokeAsync(model, "RefreshPortsAsync");
        Call(Get(model, "PortNames"), "Clear");
        var refresh = model.GetType().GetField("_portRefreshOperation", Members)!;
        var original = refresh.GetValue(model);
        var scan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            refresh.SetValue(model, Activator.CreateInstance(refresh.FieldType, (Func<Task>)(() => scan.Task)));
            settings = InvokeAsync(window, "ShowTabSettingsAsync");
            await Task.Delay(450);
            dialog = Dialog(window);
            Check((int)Get(Named(dialog, "TabPort"), "SelectedIndex") == -1 &&
                !(bool)Get(dialog, "IsPrimaryButtonEnabled"), "No connection while port selection is pending");
            Set(Named(dialog, "TabBaud"), "SelectedItem", 57600);
            Press(Named(dialog, "SecondaryButton"));
            await settings;
        }
        finally
        {
            refresh.SetValue(model, original);
            scan.TrySetResult();
        }

        settings = InvokeAsync(window, "ShowTabSettingsAsync");
        await Task.Delay(450);
        dialog = Dialog(window);
        port = Named(dialog, "TabPort");
        await CaptureElementAsync(Named(dialog, "BackgroundElement"), "port-after-baud-edit.png");
        Check((int)Get(model, "SelectedBaudRate") == 57600 && Equals(Get(model, "SelectedPort"), mock) &&
            !(bool)Get(model, "IsConnected"), "Applying baud before the first scan preserves the configured port");
        await Until(() => (int)Get(port, "SelectedIndex") >= 0 && Equals(Get(port, "SelectedItem"), mock) &&
            (bool)Get(dialog, "IsPrimaryButtonEnabled"), "A configured port is visible after a delayed scan");
        Set(port, "SelectedIndex", -1);
        Check(!(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Clearing the port disables Connect");
        Press(Named(dialog, "SecondaryButton"));
        await settings;
        await InvokeAsync(model, "RefreshPortsAsync");
        Check(Get(model, "SelectedPort") is null && !(bool)Get(model, "CanConnect") &&
            (string)Get(Get(Call(model, "CreateProfileFromCurrentState")!, "SerialSettings"), "PortName") == "",
            "Applying a blank port clears the saved selection even with connection history");
    }

    // A separate run keeps deliberate shutdown failures out of the normal recording smoke test.
    private static async Task CheckTabProfilesAsync(object host, object window, object a, string path)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_TABS_LIFECYCLE_CHECKS") == "1")
        {
            await CheckTabLifecycleAsync(host, window, a, path);
            return;
        }

        await CheckPortSelectionAsync(window, a);
        var group = Get(a, "TabGroup");
        var second = Call(host, "OpenTab", Call(group, "NewTab"))!;
        var b = Field(second, "_viewModel");
        await Until(() => (bool)Field(second, "_isXtermReady") && !(bool)Get(b, "IsBusy"), "Peer ready");
        await CheckRuleAutomationAsync(a, b, path);
        static object FirstRule(object vm) => ((IList)Get(vm, "LogRules"))[0]!;
        var ruleId = (Guid)Get(FirstRule(a), "TabRuleId");
        await InvokeAsync(a, "SaveProfileAsync", true);
        Set(a, "ConfirmProfileResetAsync", (Func<Task<bool>>)(() => Task.FromResult(true)));
        await InvokeAsync(a, "ResetProfileAsync");
        Check((bool)Get(a, "ResetPending"), "Reset preview opened");
        Set(FirstRule(a), "Enabled", false);
        Call(a, "UpdateRuleOptionsInTab", FirstRule(a));
        Check((bool)Call(b, "AddCommandSequence", Sequence(b, "PING"))!, "Peer added sequence");
        var commandType = a.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.TxCommand")!;
        Check((bool)Call(b, "AddSavedCommand", Activator.CreateInstance(commandType, "new command", "status"))!,
            "Peer added quick command");
        Set(b, "XtermFontSize", 15);
        var edit = Call(FirstRule(b), "Clone")!;
        Set(edit, "Name", "Changed by peer");
        Set(b, "SelectedLogRule", FirstRule(b));
        Check((bool)Call(b, "ReplaceSelectedLogRule", edit)!, "Peer renamed rule");

        bool Disabled(JsonElement profile) => profile.GetProperty("SerialTabs")[0].GetProperty("DisabledRules")
            .EnumerateArray().Any(id => id.GetGuid() == ruleId);
        await InvokeAsync(b, "SaveProfileAsync", true);
        using var peer = JsonDocument.Parse(File.ReadAllBytes(path));
        Check(!Disabled(peer.RootElement), "Peer save excludes pending switches");
        await InvokeAsync(a, "SaveProfileAsync", true);
        using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
        var profile = saved.RootElement;
        Check(!(bool)Get(a, "ResetPending") && Disabled(profile), "Explicit save commits the local choice");
        Check(profile.GetProperty("LogRules")[0].GetProperty("Name").GetString() == "Changed by peer" &&
            profile.GetProperty("CommandSequences").GetArrayLength() == 1 &&
            profile.GetProperty("SavedCommands").EnumerateArray().Any(cmd => cmd.GetProperty("Name").GetString() == "new command") &&
            profile.GetProperty("UiSettings").GetProperty("XtermFontSize").GetInt32() == 15,
            "Explicit save retains shared changes from the peer");

        await InvokeAsync(a, "ResetProfileAsync");
        Check((bool)Get(FirstRule(a), "Enabled"), "Preview uses shared default switches");
        Set(b, "XtermFontSize", 14);
        await InvokeAsync(a, "LoadProfileAsync");
        Check(!(bool)Get(a, "ResetPending") && !(bool)Get(FirstRule(a), "Enabled") &&
            (int)Get(a, "XtermFontSize") == 14 && (int)Get(b, "XtermFontSize") == 14,
            "Discard restores local choices without reverting unsaved shared changes");

        await InvokeAsync(host, "CloseTabAsync", window);
        var trigger = Activator.CreateInstance(a.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.LogRule")!)!;
        Set(trigger, "Name", "Disabled trigger");
        Set(trigger, "Keyword", "ready");
        Set(trigger, "Enabled", false);
        Set(trigger, "TriggerSequenceName", "UART test");
        Check((bool)Call(b, "AddLogRule", trigger)!, "Peer added disabled trigger while tab closed");
        Call(host, "Reopen");
        var reopened = Field(host, "_active");
        var c = Field(reopened, "_viewModel");
        await Until(() => (bool)Field(reopened, "_isXtermReady") && !(bool)Get(c, "IsBusy") && !(bool)Get(host, "Blocked"), "Reopened");
        var restored = ((IList)Get(c, "LogRules")).Cast<object>().Single(r => (string)Get(r, "Name") == "Disabled trigger");
        Check(!(bool)Get(restored, "Enabled"), "Reopening does not enable a new trigger");

        // Hold the same pre-save barrier as the automation host without changing Plugin permissions.
        var gate = Field(c, "_automationControl");
        Check((bool)Call(gate, "TryReserveAutomation")!, "Reserved test automation");
        var deletion = InvokeAsync(c, "InvokeSequenceAutomationOnUiAsync", "sequence_delete",
            JsonSerializer.SerializeToElement(new { name = "UART test" }), CancellationToken.None);
        Call(gate, "ReleaseAutomation");
        Check((bool)Get(group, "LibraryWritePending"), "Deletion underway when exit starts");
        Set(Get(c, "SerialTab"), "Alias", "shutdown-test");
        var prerequisite = c.GetType().GetField("_backgroundImageImportTask", Members)!;
        prerequisite.SetValue(c, deletion);
        prerequisite.SetValue(b, Task.FromException(new IOException("Simulated import failure")));
        await InvokeAsync(host, "ShutdownWindowAsync");
        await deletion;
        Check((bool)Field(host, "_allowClose") && ((string)Get(b, "ShutdownProfileSaveError")).Contains("Simulated") &&
            string.IsNullOrEmpty((string)Get(c, "ShutdownProfileSaveError")), "Only the failed tab reports an error");
        using var closed = JsonDocument.Parse(File.ReadAllBytes(path));
        Check(closed.RootElement.GetProperty("SerialTabs").EnumerateArray()
            .Any(t => t.GetProperty("Alias").GetString() == "shutdown-test"), "Exit saved the other tab");
        Check(closed.RootElement.GetProperty("CommandSequences").GetArrayLength() == 0,
            "Exit did not resurrect the sequence deleted by the second tab");
    }
}
