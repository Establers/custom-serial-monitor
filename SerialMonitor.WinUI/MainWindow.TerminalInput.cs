using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private static readonly TimeSpan ConsoleWriteTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConsoleExitTimeout = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan ConsoleDispatchGrace = TimeSpan.FromMilliseconds(100);
    private (long Session, TaskCompletionSource<bool> Reply)? _pendingConsoleWrite;
    private DispatcherQueueTimer? _terminalOutputTimer;
    private bool _terminalOutputPumpRunning;
    private long _displayedDirectInputSessionId;
    private bool _terminalInputMenuOpen;

    private async Task SyncXtermDirectInputAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed) return;
        var sessionId = _viewModel.TerminalDirectInputSessionId;
        var enabled = _viewModel.IsTerminalDirectInputEnabled;
        if (!enabled)
        {
            // The outstanding write owns the gate. Retire only this console's
            // wait before taking it. A late reply still has the old request ID.
            lock (_xtermAppendAckGate)
            {
                if (_pendingConsoleWrite is { } write && write.Session == sessionId)
                    write.Reply.TrySetResult(false);
            }
        }
        bool Current() => !IsClosingOrClosed && _isXtermReady &&
            enabled == _viewModel.IsTerminalDirectInputEnabled && sessionId == _viewModel.TerminalDirectInputSessionId;
        long retiring = 0;
        await _xtermAppendGate.WaitAsync();
        try
        {
            if (!Current()) return;
            var remaining = ConsoleExitTimeout;
            // A newer ON may supersede OFF while an old write owns the gate.
            // Always retire the session actually on screen before replacing it.
            if (!enabled || sessionId != _displayedDirectInputSessionId)
                retiring = _displayedDirectInputSessionId;
            if (retiring != 0)
            {
                remaining = await RetireConsoleAsync(retiring);
            }
            else if (!IsXtermVisualAppendSuspended() &&
                !await WaitForXtermAppendQueueIdleAsync(TimeSpan.FromSeconds(5), allowHidden: true))
            {
                if (Current() && enabled) _viewModel.IsTerminalDirectInputEnabled = false;
                return;
            }
            if (!Current()) return;
            if (enabled && !_viewModel.CheckTerminalOutput(sessionId)) return;
            var target = !enabled && retiring != 0 ? retiring : sessionId;
            var script = $"window.serialMonitorSetDirectInput && window.serialMonitorSetDirectInput({(enabled ? "true" : "false")}, {target}, {(_viewModel.TerminalDirectInputLocalEcho ? "true" : "false")}, {(_viewModel.IsTerminalDirectInputLocked ? "true" : "false")}, {GetTerminalConsoleSettingsJson()});";
            var accepted = retiring != 0
                ? await ExecuteConsoleProbeAsync(script, remaining)
                : TryParseScriptBoolean(await ExecuteXtermScriptAsync(script)) == true;
            if (IsClosingOrClosed) return;
            if (!accepted)
                throw new InvalidOperationException("xterm rejected the direct input state.");
            _displayedDirectInputSessionId = enabled ? sessionId : 0;
            if (enabled)
            {
                if (_terminalOutputTimer is null)
                {
                    _terminalOutputTimer = DispatcherQueue.CreateTimer();
                    _terminalOutputTimer.Interval = TimeSpan.FromMilliseconds(16);
                    _terminalOutputTimer.Tick += OnTerminalOutputTick;
                }
                _terminalOutputTimer.Start();
            }
            else _terminalOutputTimer?.Stop();
            if (enabled && _viewModel.IsTerminalDirectInputEnabled &&
                sessionId == _viewModel.TerminalDirectInputSessionId && !_terminalInputMenuOpen)
                await FocusXtermDirectInputAsync();
        }
        catch (Exception ex)
        {
            if (IsClosingOrClosed || !_isXtermReady) return;
            if (retiring != 0 && _displayedDirectInputSessionId == retiring) ReloadStalledConsole();
            else if (!Current()) return;
            else if (enabled) _viewModel.IsTerminalDirectInputEnabled = false;
            _viewModel.RecordXtermLayoutError(retiring != 0 && ex is TimeoutException
                ? "Console exit timed out. Restoring the terminal."
                : $"xterm direct input update failed: {ex.Message}");
            return;
        }
        finally { _xtermAppendGate.Release(); }
        if (retiring != 0 && !enabled) QueueFullXtermRerender("Direct input ended", debounce: false);
    }

    private async Task<TimeSpan> RetireConsoleAsync(long sessionId)
    {
        var through = Interlocked.Read(ref _nextXtermAppendRequestId);
        var script = $$"""
            (() => {
                window.serialMonitorRetireDirectWrite({{sessionId}}, {{through}});
                const queue = window.serialMonitorGetAppendQueueState();
                return !queue.writing && !queue.queueLength;
            })()
            """;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var remaining = ConsoleExitTimeout - Stopwatch.GetElapsedTime(started);
            // If WinUI resumed late, sample the browser again before acting
            // on a busy result captured before the dispatcher pause.
            var lastCheck = remaining <= TimeSpan.Zero;
            if (await ExecuteConsoleProbeAsync(script, lastCheck ? ConsoleDispatchGrace : remaining))
            {
                var left = ConsoleExitTimeout - Stopwatch.GetElapsedTime(started);
                return left > TimeSpan.Zero ? left : ConsoleDispatchGrace;
            }
            if (lastCheck) throw new TimeoutException();
            if (Stopwatch.GetElapsedTime(started) < ConsoleExitTimeout)
                await Task.Delay(25, _xtermSearchCancellation.Token);
        }
    }

    private async Task<bool> ExecuteConsoleProbeAsync(string script, TimeSpan timeout, Task<bool>? reply = null)
    {
        var lifetime = _xtermSearchCancellation.Token;
        lifetime.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var operation = XtermLogWebView.ExecuteScriptAsync(script).AsTask(stop.Token);
        Task completed = reply is null ? operation : Task.WhenAny(reply, operation);
        try
        {
            try { await completed.WaitAsync(timeout, lifetime); }
            catch (TimeoutException)
            {
                // WebView completion is delivered on the UI thread. Give the
                // original operation one dispatch turn, never issue it twice.
                await completed.WaitAsync(ConsoleDispatchGrace, lifetime);
            }
            // An actual acknowledgement (or OFF) takes priority over a probe.
            if (reply is { IsCompleted: true }) return await reply;
            return TryParseScriptBoolean(await operation) == true;
        }
        finally
        {
            if (!operation.IsCompleted) stop.Cancel();
            if (!operation.IsCompletedSuccessfully)
                _ = operation.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
        }
    }

    private async Task<bool> ConfirmConsoleWriteAsync(long sessionId, long requestId, Task<bool> parsed)
    {
        if (parsed.IsCompleted) return await parsed;
        if (IsClosingOrClosed || !_isXtermReady || sessionId != _displayedDirectInputSessionId ||
            !_viewModel.CheckTerminalOutput(sessionId)) return false;
        try
        {
            return await ExecuteConsoleProbeAsync(
                $"window.serialMonitorDirectWriteCompleted({sessionId}, {requestId});", ConsoleExitTimeout, parsed)
                && sessionId == _displayedDirectInputSessionId && _viewModel.CheckTerminalOutput(sessionId);
        }
        catch (Exception) when (parsed.IsCompleted) { return await parsed; }
    }

    private void ReloadStalledConsole()
    {
        // A failed OFF blocks both live and full log rendering. Retire the
        // old parser once. Navigation restores retained logs without replaying
        // an unacknowledged console write.
        _terminalOutputTimer?.Stop();
        _displayedDirectInputSessionId = 0;
        MarkXtermFullRerenderNeeded("Direct input recovery");
        try
        {
            XtermLogWebView.CoreWebView2.Reload();
            _isXtermReady = false;
            _viewModel.BeginTerminalDisplayReload();
        }
        catch (Exception ex)
        {
            _viewModel.IsTerminalDirectInputEnabled = false;
            _viewModel.RecordXtermLayoutError($"Terminal reload failed: {ex.Message}");
            QueueFullXtermRerender("Direct input recovery", debounce: false);
        }
    }

    private async Task SyncXtermDirectInputLockAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed || !_viewModel.IsTerminalDirectInputEnabled) return;
        try
        {
            await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetDirectInputLocked && window.serialMonitorSetDirectInputLocked({_viewModel.TerminalDirectInputSessionId}, {(_viewModel.IsTerminalDirectInputLocked ? "true" : "false")});");
        }
        catch (Exception ex) { ReportXtermLayoutError($"Direct input lock failed: {ex.Message}"); }
    }

    private async Task FocusXtermDirectInputAsync()
    {
        if (IsClosingOrClosed || _backgroundTab || !_isXtermReady || _terminalInputMenuOpen ||
            !_viewModel.IsTerminalDirectInputEnabled ||
            _displayedDirectInputSessionId != _viewModel.TerminalDirectInputSessionId) return;
        try
        {
            // Native focus comes first. Giving focus to WebView2 can replace
            // the DOM focus established before the flyout finished closing.
            if (!XtermLogWebView.Focus(FocusState.Programmatic))
                throw new InvalidOperationException("The terminal could not receive keyboard focus.");
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorFocusDirectInput && window.serialMonitorFocusDirectInput({_displayedDirectInputSessionId});");
            if (TryParseScriptBoolean(result) != true)
                throw new InvalidOperationException("The terminal input cursor could not be focused.");
        }
        catch (Exception ex) { ReportXtermLayoutError($"Direct input focus failed: {ex.Message}"); }
    }

    private async Task SyncXtermDirectInputLocalEchoAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed) return;
        try
        {
            await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetDirectInputLocalEcho && window.serialMonitorSetDirectInputLocalEcho({(_viewModel.TerminalDirectInputLocalEcho ? "true" : "false")});");
        }
        catch (Exception ex) { ReportXtermLayoutError($"Direct input echo update failed: {ex.Message}"); }
    }

    private void TerminalDirectInputMenu_Opening(object sender, object args)
    {
        _terminalInputMenuOpen = true;
        TerminalDirectInputOnMenuItem.IsChecked = _viewModel.IsTerminalDirectInputEnabled;
        TerminalDirectInputOffMenuItem.IsChecked = !_viewModel.IsTerminalDirectInputEnabled;
        UpdateTerminalConsoleMenuChecks();
    }

    private string GetTerminalConsoleSettingsJson() => JsonSerializer.Serialize(new
    {
        enter = _viewModel.TerminalEnter.ToString(),
        backspace = _viewModel.TerminalBackspace.ToString(),
        receiveNewline = _viewModel.TerminalReceiveNewline.ToString()
    });

    private async Task SyncXtermConsoleSettingsAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed) return;
        try
        {
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetConsoleSettings && window.serialMonitorSetConsoleSettings({GetTerminalConsoleSettingsJson()});");
            if (TryParseScriptBoolean(result) != true)
                throw new InvalidOperationException("xterm rejected the console settings.");
        }
        catch (Exception ex)
        {
            if (IsClosingOrClosed) return;
            _viewModel.IsTerminalDirectInputEnabled = false;
            _viewModel.RecordXtermLayoutError($"Console settings update failed: {ex.Message}");
        }
    }

    private void UpdateTerminalConsoleMenuChecks()
    {
        CheckChoice(TerminalEnterMenu, _viewModel.TerminalEnter.ToString());
        CheckChoice(TerminalBackspaceMenu, _viewModel.TerminalBackspace.ToString());
        CheckChoice(TerminalReceiveNewlineMenu, _viewModel.TerminalReceiveNewline.ToString());
        static void CheckChoice(MenuFlyoutSubItem menu, string value)
        {
            foreach (var item in menu.Items.OfType<RadioMenuFlyoutItem>())
                item.IsChecked = Equals(item.Tag, value);
        }
    }

    private void TerminalEnter_Click(object sender, RoutedEventArgs args)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } && Enum.TryParse<TerminalEnterMode>(tag, out var value))
            _viewModel.TerminalEnter = value;
        UpdateTerminalConsoleMenuChecks();
    }

    private void TerminalBackspace_Click(object sender, RoutedEventArgs args)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } && Enum.TryParse<TerminalBackspaceMode>(tag, out var value))
            _viewModel.TerminalBackspace = value;
        UpdateTerminalConsoleMenuChecks();
    }

    private void TerminalReceiveNewline_Click(object sender, RoutedEventArgs args)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } && Enum.TryParse<TerminalReceiveNewlineMode>(tag, out var value))
            _viewModel.TerminalReceiveNewline = value;
        UpdateTerminalConsoleMenuChecks();
    }

    private void TerminalDirectInputMenu_Closed(object sender, object args)
    {
        _terminalInputMenuOpen = false;
        DispatcherQueue.TryEnqueue(() => _ = FocusXtermDirectInputAsync());
    }

    private void TerminalDirectInputOn_Click(object sender, RoutedEventArgs args) =>
        _viewModel.IsTerminalDirectInputEnabled = true;

    private void TerminalDirectInputOff_Click(object sender, RoutedEventArgs args) =>
        _viewModel.IsTerminalDirectInputEnabled = false;

    private void UpdateTerminalDirectInputIcon()
    {
        if (_viewModel.IsTerminalDirectInputEnabled &&
            Application.Current.Resources.TryGetValue("FileLoggingEnabledTextBrush", out var brush) && brush is Brush foreground)
            TerminalDirectInputMenuIcon.Foreground = foreground;
        else TerminalDirectInputMenuIcon.ClearValue(Microsoft.UI.Xaml.Controls.FontIcon.ForegroundProperty);
    }

    private async void OnTerminalOutputTick(DispatcherQueueTimer sender, object args)
    {
        if (IsClosingOrClosed || _displayedDirectInputSessionId == 0) return;
        var sessionId = _displayedDirectInputSessionId;
        var ownsPump = false;
        try
        {
            if (!_viewModel.CheckTerminalOutput(sessionId) || _terminalOutputPumpRunning || !HasTerminalBatch()) return;
            _terminalOutputPumpRunning = ownsPump = true;
            await _xtermAppendGate.WaitAsync();
            try
            {
                // Visibility and the queued byte count can change while search owns the gate.
                if (IsClosingOrClosed || !HasTerminalBatch() || !_viewModel.IsTerminalDirectInputEnabled ||
                    sessionId != _viewModel.TerminalDirectInputSessionId || sessionId != _displayedDirectInputSessionId) return;
                var text = await _viewModel.DrainTerminalOutputAsync(sessionId);
                if (text.Length != 0) await AppendDirectOutputAsync(sessionId, text);
            }
            finally { _xtermAppendGate.Release(); }
        }
        catch (Exception ex) { StopFailedTerminalOutput(sessionId, ex.Message); }
        finally { if (ownsPump) _terminalOutputPumpRunning = false; }
    }

    // The pump and search both consume bytes from the ring. A failed write
    // cannot be replayed safely, even if no further RX wakes the pump.
    private async Task<bool> AppendDirectOutputAsync(long sessionId, string text)
    {
        try
        {
            if (await ExecuteXtermAppendChunksAsync(new[] { new XtermAppendChunk(text, 0) },
                _viewModel.IsEffectiveXtermAutoScrollEnabled, directInputSessionId: sessionId)) return true;
            StopFailedTerminalOutput(sessionId, "The terminal did not acknowledge received text.");
        }
        catch (Exception ex) { StopFailedTerminalOutput(sessionId, ex.Message); }
        return false;
    }

    private void StopFailedTerminalOutput(long sessionId, string message)
    {
        if (IsClosingOrClosed || !_viewModel.CheckTerminalOutput(sessionId)) return;
        _viewModel.IsTerminalDirectInputEnabled = false;
        _viewModel.RecordXtermAppendError($"Direct RX display stopped: {message}");
    }

    // Hidden WebViews acknowledge parser writes without an animation frame.
    // Coalesce small bursts until the tab returns or one full batch is ready.
    private bool HasTerminalBatch() => _viewModel.PendingTerminalOutputBytes >=
        (IsXtermVisualAppendSuspended() ? TerminalOutputBuffer.MaxBatchBytes : 1);

    private async Task<TerminalSearchContent> CaptureXtermDirectSearchAsync(long sessionId, CancellationToken token)
    {
        if (!_isXtermReady || IsClosingOrClosed || IsXtermVisualAppendSuspended())
            throw new InvalidOperationException("The terminal display is unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(XtermSearchTimeout);
        await _xtermAppendGate.WaitAsync(timeout.Token);
        try
        {
            if (IsClosingOrClosed || !_viewModel.IsTerminalDirectInputEnabled || sessionId != _displayedDirectInputSessionId)
                throw new InvalidOperationException("The terminal input session changed before search.");
            // Drain only the bytes already accepted when search acquired the
            // gate. Later arrivals cannot keep this snapshot waiting forever.
            var remaining = _viewModel.PendingTerminalOutputBytes;
            do
            {
                timeout.Token.ThrowIfCancellationRequested();
                var count = Math.Min(remaining, TerminalOutputBuffer.MaxBatchBytes);
                var pending = await _viewModel.DrainTerminalOutputAsync(sessionId, count);
                if (!_viewModel.IsTerminalDirectInputEnabled || sessionId != _viewModel.TerminalDirectInputSessionId ||
                    sessionId != _displayedDirectInputSessionId || IsClosingOrClosed)
                    throw new InvalidOperationException("The terminal input session changed during search.");
                if (pending.Length > 0 && !await AppendDirectOutputAsync(sessionId, pending))
                    throw new InvalidOperationException("The terminal did not finish its received text before search.");
                remaining -= count;
            } while (remaining > 0);
            if (!await WaitForXtermAppendQueueIdleAsync(TimeSpan.FromSeconds(5)).WaitAsync(timeout.Token))
                throw new InvalidOperationException("The terminal is still rendering. Retry search.");
            var json = await XtermLogWebView.ExecuteScriptAsync(
                $"window.serialMonitorCaptureDirectSearch({sessionId});").AsTask(timeout.Token);
            return await Task.Run(() => TerminalSearchContent.Parse(json, sessionId), timeout.Token);
        }
        finally { _xtermAppendGate.Release(); }
    }

    private void HandleXtermDirectInput(JsonElement root)
    {
        if (_backgroundTab || IsXtermVisualAppendSuspended()) return;
        if (!root.TryGetProperty("sessionId", out var session) || !session.TryGetInt64(out var sessionId) ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String) return;
        if (_isXtermReady && sessionId == _displayedDirectInputSessionId)
            _viewModel.QueueTerminalDirectInput(sessionId, data.GetString()!);
    }

    private void HandleXtermDirectEchoError(JsonElement root)
    {
        if (!root.TryGetProperty("sessionId", out var session) || !session.TryGetInt64(out var sessionId) ||
            !_viewModel.IsTerminalDirectInputEnabled || sessionId != _viewModel.TerminalDirectInputSessionId) return;
        var error = root.TryGetProperty("error", out var detail) && detail.ValueKind == JsonValueKind.String
            ? detail.GetString() : "unknown display error";
        _viewModel.IsTerminalDirectInputEnabled = false;
        _viewModel.RecordXtermLayoutError($"Direct input local echo stopped: {error}");
    }
}
