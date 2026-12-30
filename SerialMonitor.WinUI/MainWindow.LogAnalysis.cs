using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services.LogAnalysis;
using Microsoft.Windows.Storage.Pickers;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _reviewInspection;
    private static readonly SemaphoreSlim InspectionSlots = new(2, 2);

    private static async Task<SavedLogSource[]> InspectFilesAsync(string[] paths, CancellationToken token)
    {
        await InspectionSlots.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => SavedLogSource.Inspect(paths, token), token).ConfigureAwait(false); }
        finally { InspectionSlots.Release(); }
    }

    private async void ReviewOpen_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed || _backgroundTab || HasDialog) return;
        if (_reviewInspection != null)
        {
            ReviewOpen.IsEnabled = false;
            try { await _reviewInspection.CancelAsync(); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Analysis.CancelInspection", ex); }
            return;
        }
        var label = ReviewOpen.Content;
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
            SavedLogSource[] sources;
            using (var inspection = CancellationTokenSource.CreateLinkedTokenSource(_xtermSearchCancellation.Token))
            {
                _reviewInspection = inspection;
                var inspect = InspectFilesAsync(paths, inspection.Token);
                try
                {
                    if (await Task.WhenAny(inspect, Task.Delay(250, inspection.Token)) != inspect &&
                        !IsClosingOrClosed && !inspection.IsCancellationRequested)
                    {
                        ReviewOpen.Content = ReviewText.Get("CancelInspection");
                        ReviewOpen.IsEnabled = true;
                    }
                    sources = await inspect.WaitAsync(inspection.Token);
                    inspection.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (inspection.IsCancellationRequested)
                {
                    // A synchronous file open can return after the tab is gone.
                    // Observe it without keeping the tab or the picker alive.
                    _ = ObserveCanceledInspectionAsync(inspect);
                    return;
                }
                finally
                {
                    _reviewInspection = null;
                    if (!IsClosingOrClosed) { ReviewOpen.Content = label; ReviewOpen.IsEnabled = false; }
                }
            }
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

    private static async Task ObserveCanceledInspectionAsync(Task inspection)
    {
        try { await inspection.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Analysis.LateInspection", ex); }
    }
}
