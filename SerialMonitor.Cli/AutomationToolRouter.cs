using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

public static class AutomationToolRouter
{
    public static async Task<AutomationResponse> CallAsync(string operation, JsonElement args, string? defaultInstance,
        CancellationToken cancellationToken, bool readOnly = false, SharedSerialSession? share = null)
    {
        AutomationArguments.Validate(operation, args, allowReadScope: share?.RequiresTarget(operation) == true);
        if (share is not null)
        {
            args = share.Bind(operation, args);
            defaultInstance = share.InstanceId;
        }
        if (operation == "capabilities")
            return AutomationResponse.Ok(ControlCapabilities.Describe(readOnly,
                summary: args.TryGetProperty("summary", out var summary) && summary.GetBoolean(), share: share));
        if (operation is "modbus_build" or "modbus_decode") return AutomationModbus.Offline(operation, args);
        var selected = args.String("instanceId", defaultInstance);
        // Local discovery and doctor report all tabs even with a CLI default.
        var lookup = share?.InstanceId ?? (operation is "list_instances" or "doctor" ? null : selected);
        // An isolated GUI deliberately has no registration in the user's live
        // directory. Keep test workers on its own registry, with no fallback.
        var directory = AppContext.TryGetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", out var temporary) && temporary
            ? Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests", "automation", "instances")
            : null;
        var instances = AutomationDiscovery.List(directory, lookup);
        if (operation == "list_instances")
            return await AutomationTabDiscovery.ListAsync(instances, cancellationToken, share).ConfigureAwait(false);
        if (operation == "doctor")
            return await AutomationDoctor.InspectAsync(instances, selected, readOnly, cancellationToken, share).ConfigureAwait(false);
        if (selected is null && instances.Count != 1)
            throw new AutomationException(instances.Count == 0 ? "gui_not_running" : "instance_required",
                instances.Count == 0 ? "Start the updated Serial Monitor GUI first." :
                "Multiple serial tabs or windows are open. Choose an instanceId from instances / serial_list_instances and pass --instance or instanceId.");
        var instance = selected is null ? instances[0] : instances.FirstOrDefault(i => i.InstanceId == selected)
            ?? throw new AutomationException("instance_not_found", "This serial tab is no longer available. List instances again, including after reopening a tab.");
        return await AutomationPipeClient.CallAsync(instance, operation, args, cancellationToken).ConfigureAwait(false);
    }
}
