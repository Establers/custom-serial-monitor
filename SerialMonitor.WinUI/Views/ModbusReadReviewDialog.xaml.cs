using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusReadReviewDialog : ContentDialog
{
    private readonly ModbusReadReview _review;
    private CancellationTokenSource? _loading;

    public ModbusReadReviewDialog(ProtocolViewModel model)
    {
        _review = model.CreateReadReview() ?? throw new InvalidOperationException("Select a matched read first.");
        InitializeComponent();
        Heading.Text = _review.Heading;
        SourceText.Text = _review.Source;
        SourceText.Visibility = _review.Source.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(SourceText, _review.Source);
        if (_review.BestExample() is { } example)
        {
            RequestBox.Text = example.RequestHex;
            ResponseBox.Text = example.ResponseHex;
            Compare();
        }
        else
        {
            Feedback.Text = UiText.Get("ModbusReviewNoExample", "No matching example. Enter an example above to compare.");
        }
    }

    private void Example_Changed(TextBox sender, TextBoxTextChangingEventArgs args)
    {
        if (Comparison is null) return;
        Comparison.Visibility = Visibility.Collapsed;
        ComparisonList.ItemsSource = null;
        Feedback.Text = "";
    }

    private void Compare_Click(object sender, RoutedEventArgs args) => Compare();

    private void Compare()
    {
        try
        {
            var (request, rows) = _review.Compare(new ModbusReadExample { RequestHex = RequestBox.Text, ResponseHex = ResponseBox.Text });
            Feedback.Text = UiText.Format("ModbusReviewCompared", "Example ID {0} · FC{1:00} · {2} · {3} shared items",
                request.UnitId, request.Function, ModbusObservedValues.RangeText(request.Address, request.Quantity), rows.Length);
            ComparisonList.ItemsSource = rows;
            Comparison.Visibility = Visibility.Visible;
        }
        catch (ArgumentException ex)
        {
            Comparison.Visibility = Visibility.Collapsed;
            Feedback.Text = ex.Message;
        }
    }

    private async void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        using var loading = _loading = new();
        ChangeHint.Text = UiText.Get("ModbusReviewLoading", "Checking retained responses…");
        try
        {
            var changes = await _review.ChangesAsync(loading.Token);
            if (loading.IsCancellationRequested) return;
            ChangeHint.Text = changes.Count == 0
                ? UiText.Get("ModbusReviewNoChanges", "No observed changes. Two complete samples of a defined bit are required.")
                : UiText.Get("ModbusReviewChangeHelp", "Latest 100 observations through the selected response, newest first.");
            ChangesList.ItemsSource = changes;
            ChangesList.Visibility = changes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (Exception ex) { if (!loading.IsCancellationRequested) ChangeHint.Text = ex.Message; }
        finally { if (ReferenceEquals(_loading, loading)) _loading = null; }
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args) => _loading?.Cancel();
}
