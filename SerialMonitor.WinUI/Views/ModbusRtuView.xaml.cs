using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusRtuView : UserControl
{
    private bool _itemDialogOpen;
    private bool _groupDialogOpen;
    private bool _commandDialogOpen;
    private CancellationTokenSource? _setupTransfer;
    internal Func<nint, bool, Task<string?>> PickSetupFileAsync { get; set; } = ModbusProductFilePicker.PickSetupAsync;
    private ModbusRtuViewModel? Model => DataContext as ModbusRtuViewModel;
    public ModbusRtuView() => InitializeComponent();
    private void View_Loaded(object sender, RoutedEventArgs args)
    {
        FitToolbar(ActualWidth);
        Model?.Refresh();
    }
    private void View_SizeChanged(object sender, SizeChangedEventArgs args) => FitToolbar(args.NewSize.Width);
    // The horizontal scroller measures its child with unbounded width. Give
    // header and virtualized rows the same finite width even for long names.
    private void TableScroll_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        RegisterTable.Width = Math.Max(RegisterTable.MinWidth, args.NewSize.Width);
    }

    private void FitToolbar(double width)
    {
        if (width <= 0) return;
        PollingGroupSelector.Width = Math.Clamp(width * 0.25, 110, 240);
        var overflow = width < 760;
        WriteButton.Visibility = GuideButton.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
        MonitorMoreButton.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void History_Click(object sender, RoutedEventArgs args)
    {
        if (Model is not { } model) return;
        SummaryFlyout.Hide();
        try { await new ModbusHistoryDialog(model) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme }.ShowAsync(); }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Modbus.History", ex);
            model.ReportHistoryError(ex.Message);
        }
    }

    private void SummaryFlyout_Opening(object sender, object args)
    {
        SummaryPanel.DataContext = Model;
        FitEditor(SummaryScroll, SummaryPanel, 420, 460);
    }
    private void SettingsFlyout_Opening(object sender, object args)
    {
        SettingsEditorRoot.DataContext = Model;
        FitEditor(SettingsScroll, SettingsPanel, 360, 460);
        // Reserve the available viewport before opening. Growing an Expander
        // must scroll inside the flyout instead of triggering popup relocation.
        SettingsScroll.Height = SettingsScroll.MaxHeight;
    }
    private void ReadFromSettings_Click(object sender, RoutedEventArgs args) => SettingsFlyout.Hide();
    private async void ImportSetup_Click(object sender, RoutedEventArgs args) => await TransferSetupAsync(importing: true);
    private async void ExportSetup_Click(object sender, RoutedEventArgs args) => await TransferSetupAsync(importing: false);

    internal async Task TransferSetupAsync(bool importing)
    {
        if (_setupTransfer is not null || _itemDialogOpen || _groupDialogOpen || _commandDialogOpen ||
            Model is not { IsSettingsEnabled: true } model || XamlRoot is not { } root) return;
        using var transfer = new CancellationTokenSource();
        _setupTransfer = transfer;
        void Cancel(object sender, RoutedEventArgs args) => transfer.Cancel();
        bool Current() => !transfer.IsCancellationRequested && IsLoaded && Model == model && XamlRoot == root;
        Unloaded += Cancel;
        try
        {
            SettingsFlyout.Hide();
            var handle = Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
            var revision = model.SetupRevision;
            var path = importing ? await PickSetupFileAsync(handle, true) : null;
            if (!Current() || (importing && path is null)) return;
            var setup = importing ? await ModbusSetupTransfer.ReadAsync(path!, transfer.Token)
                : await model.CaptureSetupAsync(revision, transfer.Token);
            if (!Current()) return;
            var dialog = new ModbusSetupDialog(model, setup, Path.GetFileName(path))
                { XamlRoot = root, RequestedTheme = ActualTheme };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            if (importing)
            {
                await model.ApplySetupAsync(dialog.Result, revision, transfer.Token);
                return;
            }
            setup = dialog.Result;
            path = await PickSetupFileAsync(handle, false);
            if (path is null || !Current()) return;
            await ModbusSetupTransfer.WriteAsync(path, setup, transfer.Token);
            if (Current()) model.ReportSetupSaved(importing: false);
        }
        catch (OperationCanceledException) when (transfer.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            var reason = ex is ArgumentException
                ? model.ReadInputError ?? UiText.Get("TabTemplateInvalid", "Check the read settings and commands before copying.")
                : ex.Message;
            var title = importing ? UiText.Get("ModbusSetupImportFailed", "Import failed")
                : UiText.Get("ModbusSetupExportFailed", "Export failed");
            try
            {
                await new ContentDialog
                {
                    XamlRoot = root, RequestedTheme = ActualTheme, Title = title, Content = reason,
                    CloseButtonText = UiText.Get("DialogClose", "Close"),
                    Style = (Style)Application.Current.Resources["CompactContentDialogStyle"]
                }.ShowAsync();
            }
            catch (Exception displayError)
            {
                RuntimeDiagnostics.RecordError("Modbus.SetupError", displayError);
                model.ReportItemEditorError($"{title} · {reason}");
            }
        }
        finally
        {
            Unloaded -= Cancel;
            _setupTransfer = null;
        }
    }
    private void WriteFlyout_Opening(object sender, object args)
    {
        WriteEditorRoot.DataContext = Model;
        FitEditor(WriteScroll, WritePanel, 340, 360);
    }
    private void WriteHelpFlyout_Opening(object sender, object args) => FitHelp(WriteHelpText);
    private void CommandHelpFlyout_Opening(object sender, object args) => FitHelp(CommandHelpText);
    private void FitHelp(TextBlock text)
    {
        text.DataContext = Model;
        text.Width = Math.Min(340, Math.Max(160, (XamlRoot?.Size.Width ?? 400) - 64));
    }
    private void GuideFlyout_Opening(object sender, object args)
    {
        GuidePanel.DataContext = Model;
        FitEditor(GuideScroll, GuidePanel, 420, 460);
    }
    private void ShowSettings_Click(object sender, RoutedEventArgs args)
    {
        if (Model?.NeedsPollingGroup == true) Groups_Click(sender, args);
        else SettingsFlyout.ShowAt(SettingsButton);
    }
    private void MoreFlyout_Opening(object sender, object args) => MorePanel.DataContext = Model;
    private void ShowWriteFromOverflow_Click(object sender, RoutedEventArgs args)
    {
        MonitorMoreFlyout.Hide();
        WriteFlyout.ShowAt(MonitorMoreButton);
    }
    private void ShowGuideFromOverflow_Click(object sender, RoutedEventArgs args)
    {
        MonitorMoreFlyout.Hide();
        GuideFlyout.ShowAt(MonitorMoreButton);
    }
    private async void Items_Click(object sender, RoutedEventArgs args)
    {
        if (_itemDialogOpen || _groupDialogOpen || _commandDialogOpen || Model is not { IsSettingsEnabled: true } model) return;
        _itemDialogOpen = true;
        SettingsFlyout.Hide();
        try
        {
            var settingsRevision = model.SettingsRevision;
            var dialog = new ModbusItemEditorDialog(model.CreateItemEditorSettings(), model.SelectedRow?.Address)
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                model.ApplyItemDefinitions(dialog.ResultItems, settingsRevision);
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Modbus.ItemEditor", ex);
            model.ReportItemEditorError(ex.Message);
        }
        finally { _itemDialogOpen = false; }
    }
    private async void Groups_Click(object sender, RoutedEventArgs args)
    {
        if (_itemDialogOpen || _groupDialogOpen || _commandDialogOpen || Model is not { IsSettingsEnabled: true } model) return;
        _groupDialogOpen = true;
        SettingsFlyout.Hide();
        try
        {
            var settingsRevision = model.SettingsRevision;
            var dialog = new ModbusPollingEditorDialog(model.CreatePollingEditorSettings())
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme
            };
            while (true)
            {
                var result = await dialog.ShowAsync();
                if (dialog.ItemEditorSettings is { } itemSettings)
                {
                    dialog.ClearItemEditorRequest();
                    var items = new ModbusItemEditorDialog(itemSettings) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
                    if (await items.ShowAsync() == ContentDialogResult.Primary)
                        dialog.Model.ApplyItemDefinitions(items.ResultItems);
                    continue;
                }
                if (result == ContentDialogResult.Primary)
                    model.ApplyPollingSettings(dialog.ResultSettings, settingsRevision);
                break;
            }
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Modbus.PollingEditor", ex);
            model.ReportItemEditorError(ex.Message);
        }
        finally { _groupDialogOpen = false; }
    }
    private void CommandsFlyout_Opening(object sender, object args)
    {
        CommandsPanel.DataContext = Model;
        FitEditor(CommandsScroll, CommandsPanel, 400, 460);
        Model?.Refresh();
    }
    private async void Commands_Click(object sender, RoutedEventArgs args)
    {
        if (_itemDialogOpen || _groupDialogOpen || _commandDialogOpen || Model is not { IsSettingsEnabled: true } model) return;
        _commandDialogOpen = true;
        CommandsFlyout.Hide();
        try
        {
            var revision = model.CommandSettingsRevision;
            var dialog = new ModbusCommandEditorDialog(model.CreateCommandEditorSettings())
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                model.ApplyCommandSettings(dialog.ResultSettings, revision);
                if (IsLoaded && XamlRoot is not null) CommandsFlyout.ShowAt(CommandsButton);
            }
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Modbus.CommandEditor", ex);
            model.ReportItemEditorError(ex.Message);
        }
        finally { _commandDialogOpen = false; }
    }
    private void FitEditor(ScrollViewer scroll, FrameworkElement panel, double width, double height)
    {
        if (XamlRoot is not { } root) return;
        // Leave room for popup padding and the overlay scrollbar on small windows.
        panel.Width = Math.Min(width, Math.Max(160, root.Size.Width - 64));
        scroll.MaxHeight = Math.Min(height, Math.Max(96, root.Size.Height - 96));
    }
}
