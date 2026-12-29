using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

internal static class AutomationTabDiscovery
{
    public static async Task<AutomationResponse> ListAsync(IReadOnlyList<AutomationInstance> instances, CancellationToken token,
        SharedSerialSession? share = null)
    {
        // Never use responsiveness or the active tab to choose a target. Even a blocked
        // or closing tab must remain in discovery and count towards ambiguity.
        var rows = new object[instances.Count];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token };
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Length), options, async (index, cancellation) =>
        {
            var instance = instances[index];
            AutomationDeviceState? state = null;
            string? statusError = null;
            if (instance.SupportsTabStatus)
            {
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    var reply = await AutomationPipeClient.CallAsync(instance, "status",
                        share?.StatusArguments ?? new { instance.InstanceId }, deadline.Token).ConfigureAwait(false);
                    if (!reply.Success) statusError = reply.Error?.Code ?? "status_failed";
                    else if (reply.Data.Deserialize<AutomationDeviceState>(AutomationJson.Options) is { } result &&
                        result.InstanceId == instance.InstanceId)
                        state = result;
                    else statusError = "invalid_status";
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { statusError = "gui_timeout"; }
                catch (AutomationException ex) { statusError = ex.Code; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                { statusError = "gui_status_unavailable"; }
            }
            rows[index] = new
            {
                instance.InstanceId, pipeName = share is null ? instance.PipeName : null,
                processId = share is null ? (int?)instance.ProcessId : null, instance.StartedAt,
                controlPipeName = share is null ? instance.ControlPipeName : null,
                tabName = state?.TabName, tabNumber = state?.TabNumber, isActiveTab = state?.IsActiveTab,
                connected = state?.Connected, port = state?.Port, baudRate = state?.BaudRate, mode = state?.Mode, statusError
            };
        }).ConfigureAwait(false);
        return AutomationResponse.Ok(new { instances = rows });
    }
}
