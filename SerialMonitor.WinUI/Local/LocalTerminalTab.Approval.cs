using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class LocalTerminalTab
{
    private TaskCompletionSource<bool>? _approval;
    private Border? _card;
    internal string HeaderCaption => _approval is null ? TabLabel :
        $"{UiText.Get("TerminalPending", "Request pending")} · {TabLabel}";
    internal string HeaderIndicator => _approval is null ? Indicator : "SerialTabWaitingStyle";

    private async Task<bool> AskAsync(DispatcherQueue dispatcher, LocalTerminalSession session,
        TerminalDestination? remote, TerminalApproval request, CancellationToken token)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
        {
            try
            {
                if (_closed || _live != session || token.IsCancellationRequested || Access.Mode != TerminalPermission.Ask ||
                    remote is { Active: false })
                {
                    answer.TrySetCanceled();
                    return;
                }
                if (_approval is not null)
                {
                    answer.TrySetException(new AutomationException("busy", "Another decision is pending on this terminal."));
                    return;
                }
                _approval = answer;
                var content = new StackPanel { Spacing = 8 };
                content.Children.Add(Heading(request.IsInput ? UiText.Get("TerminalConfirmInput", "Allow plugin input?") :
                    UiText.Get("TerminalConfirmRead", "Allow the plugin to read this screen?")));
                var source = remote?.Address ?? UiText.Get("TerminalThisPc", "This PC");
                var expires = UiText.Format("TerminalApprovalTime", "{0} s to respond", (int)TerminalGrant.ApprovalLimit.TotalSeconds);
                content.Children.Add(Note($"{source} · {TabLabel} · {expires}"));
                if (request.IsInput)
                {
                    var command = new TextBlock
                    {
                        Text = request.Key is { } key ? UiText.Format("TerminalKey", "Key · {0}", key) : request.Text,
                        FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                        FontSize = 13, TextWrapping = TextWrapping.Wrap, FlowDirection = FlowDirection.LeftToRight
                    };
                    content.Children.Add(new Border
                    {
                        Style = SshUi.Style("CompactToolbarBorderStyle"),
                        Child = new ScrollViewer { Content = command, MaxHeight = 108,
                            HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
                    });
                    if (request.Enter) content.Children.Add(Note(UiText.Get("TerminalSendsEnter", "Includes Enter")));
                }
                var reject = DecisionButton("TerminalDeny", UiText.Get("TerminalDeny", "Deny"));
                var accept = DecisionButton("TerminalOnce", UiText.Get("TerminalOnce", "Allow once"), true);
                reject.Click += (_, _) => FinishApproval(answer, false);
                accept.Click += (_, _) => FinishApproval(answer, true);
                content.Children.Add(MainWindow.TabFieldPair(reject, accept));
                _card = new Border
                {
                    Name = "TerminalApproval", Style = SshUi.Style("CompactRequestCardStyle"),
                    MaxWidth = 310, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6),
                    Child = new ScrollViewer { Content = content, HorizontalScrollMode = ScrollMode.Disabled,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
                };
                _body.Children.Add(_card);
                UpdateAccess();
                RefreshHeader();
            }
            catch (Exception ex)
            {
                answer.TrySetException(ex);
                FinishApproval(answer, false);
            }
        })) return false;
        try { return await answer.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            if (!answer.Task.IsCompleted) dispatcher.TryEnqueue(() => FinishApproval(answer, false));
        }
    }

    private void CancelApproval()
    {
        if (_approval is { } answer) FinishApproval(answer, false);
    }

    private void FinishApproval(TaskCompletionSource<bool> answer, bool accepted)
    {
        if (_approval != answer) return;
        _approval = null;
        if (_card is not null) _body.Children.Remove(_card);
        _card = null;
        answer.TrySetResult(accepted);
        if (_closed) return;
        UpdateAccess();
        RefreshHeader();
    }
}
