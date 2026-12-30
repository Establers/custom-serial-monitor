using System.Globalization;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private void HandleHexSelectionRequest(CoreWebView2 sender, JsonElement root)
    {
        // WinRT can project the same native WebView as two different managed wrappers.
        if (!_tabVisible || _backgroundTab || !_isXtermReady || _isWindowMinimized ||
            sender.FrameId != XtermLogWebView.CoreWebView2?.FrameId || !IsTerminalDocument(sender) ||
            !root.TryGetProperty("requestId", out var id) || id.ValueKind != JsonValueKind.Number ||
            !id.TryGetInt64(out var requestId) || requestId is <= 0 or > 9_007_199_254_740_991)
            return;

        var matched = _viewModel.SelectedRxDisplayMode == RxDisplayMode.Hex &&
            !_viewModel.IsTerminalDirectInputEnabled && _displayedDirectInputSessionId == 0 &&
            root.TryGetProperty("lineId", out var line) && line.ValueKind == JsonValueKind.String &&
            line.GetString() is { Length: >= 1 and <= 19 } lineIdText &&
            long.TryParse(lineIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var lineId) &&
            root.TryGetProperty("start", out var offset) && offset.ValueKind == JsonValueKind.Number &&
            offset.TryGetInt32(out var start) &&
            root.TryGetProperty("text", out var selection) && selection.ValueKind == JsonValueKind.String &&
            selection.GetString() is { Length: >= 2 and <= 23 } text &&
            _viewModel.Log.MatchesHexSelection(lineId, start, text);

        sender.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "hexSelectionResult", requestId, matched }));
    }

    // A split pane can become inactive while its WebView is still visible.
    private void CancelHexSelection()
    {
        if (!_isXtermReady || IsClosingOrClosed || _viewModel.SelectedRxDisplayMode != RxDisplayMode.Hex) return;
        try
        {
            var core = XtermLogWebView.CoreWebView2;
            if (IsTerminalDocument(core)) core.PostWebMessageAsJson("""{"type":"cancelHexSelection"}""");
        }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed) _viewModel.RecordXtermLayoutError($"HEX selection cleanup failed: {ex.Message}");
        }
    }
}
