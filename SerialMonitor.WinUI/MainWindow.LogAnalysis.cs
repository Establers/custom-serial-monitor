using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services.LogAnalysis;
using Microsoft.Windows.Storage.Pickers;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private async void ReviewOpen_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed || _backgroundTab || HasDialog) return;
        ReviewOpen.IsEnabled = false;
        try
        {
            var picker = new FileOpenPicker(_host.AppWindow.Id)
            {
                Title = ReviewText.Get("Title"),
                SettingsIdentifier = "SerialLogAnalysis",
                SuggestedStartFolder = _viewModel.LogSaveDirectory
            };
            picker.FileTypeFilter.Add("*");
            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0 || IsClosingOrClosed || _backgroundTab) return;
            var paths = files.Select(f => f.Path).ToArray();
            var sources = await Task.Run(() => SavedLogSource.Inspect(paths, _xtermSearchCancellation.Token));
            if (IsClosingOrClosed || _backgroundTab) return;
            var setup = new LogAnalysisSetup(sources, _viewModel.Protocol.SelectedProtocolIndex, _viewModel.LogRules.Count);
            setup.Dialog.XamlRoot = Root.XamlRoot;
            if (await ShowWindowDialogAsync(setup.Dialog) == ContentDialogResult.Primary &&
                !IsClosingOrClosed && !_backgroundTab)
                _host.OpenLogAnalysis(this, sources, setup.Mode, setup.Protocol);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed)
                _viewModel.ReportDialogError(ex is InvalidDataException
                    ? ReviewText.Get("Unsupported") + " " + ex.Message : ex.Message);
        }
        finally { if (!IsClosingOrClosed) ReviewOpen.IsEnabled = true; }
    }
}
