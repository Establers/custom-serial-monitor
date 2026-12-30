using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI;

internal static class SshUi
{
    // WebView2 notices a change to an ancestor's visibility on a later frame.
    // A Focus() in the meantime can focus the XAML control but leave the
    // browser controller hidden, even with Monaco's caret already showing.
    // Reveal the browser itself last, synchronously, before the caller focuses it.
    internal static void SetTabVisibility(UserControl page, bool visible, WebView2? currentView)
    {
        var next = visible ? Visibility.Visible : Visibility.Collapsed;
        if (page.Visibility == next) return;

        // Never reveal a view hidden for loading, or disturb a visible split pane.
        if (visible && currentView is { IsLoaded: true, Visibility: Visibility.Visible })
        {
            currentView.Visibility = Visibility.Collapsed;
            page.Visibility = next;
            currentView.Visibility = Visibility.Visible;
        }
        else page.Visibility = next;
    }

    // WebView2 can recover from GPU/utility exits and temporary hangs.
    // Only loss of the browser or main renderer invalidates the document.
    internal static bool LostWebViewDocument(CoreWebView2ProcessFailedKind kind) =>
        kind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited;

    internal static Style Style(string key) => (Style)Application.Current.Resources[key];

    internal static string ShareScope(CheckBox tx, CheckBox library)
    {
        if (library.IsChecked == true)
            return tx.IsChecked == true
                ? UiText.Get("SshAgentLibraryWrite", "This account can edit rules and quick commands across all tabs in this window, run commands and read this connection’s event statistics.")
                : UiText.Get("SshAgentLibraryRead", "This account can read this window’s rules and quick commands and this connection’s event statistics. Enabling TX also allows editing and running commands.");
        return tx.IsEnabled
            ? UiText.Get("SshAgentScope", "This Linux account can read the current connection’s status and captures.")
            : UiText.Get("SshAgentLimited", "Sending requires Full control in Plugin.");
    }

    internal static string ShareAccess(SerialAgentTarget target)
    {
        if (target.FullControl) return UiText.Get("SshAgentFullAccess", "Full tab control");
        var access = target.ReadOnly ? UiText.Get("SshAgentRead", "Read-only") : UiText.Get("SshAgentWrite", "Send and receive");
        return target.IncludeLibrary ? access + " · " + (target.ReadOnly
            ? UiText.Get("SshAgentLibraryView", "Library read")
            : UiText.Get("SshAgentLibraryEdit", "Library edit")) : access;
    }

    internal static string AgentError(Exception error) => error switch
    {
        FileNotFoundException => UiText.Get("SshAgentMissing", "Check tools/serialctl.exe in the installation folder."),
        SerialAgentException { Error: SerialAgentError.Busy } => UiText.Get("SshAgentBusy", "This Linux account already has an active share."),
        SerialAgentException { Error: SerialAgentError.UnsafeDirectory } => UiText.Get("SshAgentDirectory", "Check ~/.cache/serial-monitor-ssh permissions and files."),
        SerialAgentException { Error: SerialAgentError.PythonUnavailable } => UiText.Get("SshAgentPython", "Check Linux Python 3 and SSH command access."),
        _ => UiText.Get("SshAgentFailed", "Sharing failed. Check SSH and the serialctl version.")
    };

    internal static Button Button(string label, string? name = null) =>
        new() { Content = label, Name = name ?? "", Style = Style("CompactActionButtonStyle") };

    internal static Button IconButton(string key, string fallback, string glyph)
    {
        var button = Button("", key);
        button.Content = new FontIcon { Glyph = glyph, FontSize = 14 };
        LabelIcon(button, UiText.Get(key, fallback));
        return button;
    }

    internal static void LabelIcon(Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        AppToolTipService.SetToolTip(button, label);
    }

    internal static void LabelField(TextBox input, TextBlock label, string meaning)
    {
        // Keep the visible abbreviation in the accessible name for voice input.
        var name = label.Text == meaning ? meaning : $"{label.Text} · {meaning}";
        AppToolTipService.SetToolTip(label, meaning);
        AutomationProperties.SetName(label, name);
        AutomationProperties.SetLabeledBy(input, label);
        AutomationProperties.SetName(input, name);
    }

    internal static TextBox Input(string name, string value = "", int max = 256) => new()
    {
        Name = name, Text = value, MaxLength = max, MinWidth = 0,
        Style = Style("CompactFormTextBoxStyle"), IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    };

    internal static PasswordBox PasswordInput(string name)
    {
        var input = new PasswordBox { Name = name, MaxLength = 4096 };
        // The native template gives its inner border a separate minimum of
        // 32 DIPs. Override that resource only inside this compact control.
        input.Resources["TextControlThemeMinHeight"] = Application.Current.Resources["CompactFormFieldHeight"];
        input.Style = Style("CompactFormPasswordBoxStyle");
        return input;
    }

    internal static Grid WithActions(FrameworkElement main, params FrameworkElement[] actions)
    {
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(main);
        foreach (var action in actions)
        {
            Grid.SetColumn(action, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(action);
        }
        return row;
    }

    internal static FileOpenPicker OpenPicker(Window window)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        return picker;
    }

    internal static ContentDialog Dialog(FrameworkElement owner, string title, object content, string accept) => new()
    {
        XamlRoot = owner.XamlRoot, RequestedTheme = owner.ActualTheme,
        Title = title, Content = content, PrimaryButtonText = accept,
        CloseButtonText = UiText.Get("DialogCancel", "Cancel"), DefaultButton = ContentDialogButton.Close
    };

    internal static Task<bool> ConfirmHostAsync(Microsoft.UI.Dispatching.DispatcherQueue queue,
        IConnectionTab tab, HostKeyPrompt prompt, CancellationToken token, Func<bool> available)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(async () =>
        {
            try
            {
                if (token.IsCancellationRequested || !available()) { answer.TrySetResult(false); return; }
                var changed = prompt.Previous is not null;
                var message = prompt.Endpoint + "\n\n" + (changed ?
                    UiText.Get("SshChangedWarning", "Possible impersonation. Verify both fingerprints with the device owner before replacing the key.") +
                    "\n\n" + UiText.Get("SshPrevious", "Previous key") + "\n" + prompt.Previous + "\n\n" :
                    UiText.Get("SshFirstWarning", "Compare this fingerprint with the device before trusting it.") + "\n\n") +
                    UiText.Get("SshOffered", "Presented key") + "\n" + prompt.Fingerprint;
                var dialog = Dialog(tab.Page, changed ? UiText.Get("SshChanged", "SSH host key changed") :
                    UiText.Get("SshVerify", "Verify SSH host key"),
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                    changed ? UiText.Get("SshReplace", "Replace verified key") : UiText.Get("SshTrust", "Trust and connect"));
                var shown = tab.ShowDialogAsync(dialog);
                // Cancelling WaitAsync alone would leave the modal dialog
                // holding the entire window's tab/close gate.
                using var registration = token.Register(() => queue.TryEnqueue(() =>
                {
                    if (shown.IsCompleted) return;
                    try { dialog.Hide(); }
                    catch (Exception ex) { RuntimeDiagnostics.RecordError("SSH.DismissHostPrompt", ex); }
                }));
                var result = await shown;
                answer.TrySetResult(!token.IsCancellationRequested && available() && result == ContentDialogResult.Primary);
            }
            catch (Exception ex) { answer.TrySetException(ex); }
        })) answer.TrySetResult(false);
        return answer.Task.WaitAsync(token);
    }

    internal static ScrollViewer Scroll(FrameworkElement owner, FrameworkElement content) => new()
    {
        Content = content, MaxHeight = Math.Clamp(owner.XamlRoot.Size.Height - 220, 120, 560),
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
}
