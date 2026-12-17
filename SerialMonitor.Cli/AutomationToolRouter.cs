using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

public static class AutomationToolRouter
{
    public static async Task<AutomationResponse> CallAsync(string operation, JsonElement args, string? defaultInstance,
        CancellationToken cancellationToken, bool readOnly = false)
    {
        AutomationArguments.Validate(operation, args);
        if (operation == "capabilities")
            return AutomationResponse.Ok(ControlCapabilities.Describe(readOnly,
                summary: args.TryGetProperty("summary", out var summary) && summary.GetBoolean()));
        if (operation is "modbus_build" or "modbus_decode") return AutomationModbus.Offline(operation, args);
        var instances = AutomationDiscovery.List();
        if (operation == "list_instances")
            return await AutomationTabDiscovery.ListAsync(instances, cancellationToken).ConfigureAwait(false);
        var selected = args.String("instanceId", defaultInstance);
        if (operation == "doctor")
            return await AutomationDoctor.InspectAsync(instances, selected, readOnly, cancellationToken).ConfigureAwait(false);
        if (selected is null && instances.Count != 1)
            throw new AutomationException(instances.Count == 0 ? "gui_not_running" : "instance_required",
                instances.Count == 0 ? "Start the updated Serial Monitor GUI first." :
                "Multiple serial tabs or windows are open. Choose an instanceId from instances / serial_list_instances and pass --instance or instanceId.");
        var instance = selected is null ? instances[0] : instances.FirstOrDefault(i => i.InstanceId == selected)
            ?? throw new AutomationException("instance_not_found", "This serial tab is no longer available. List instances again, including after reopening a tab.");
        return await AutomationPipeClient.CallAsync(instance, operation, args, cancellationToken).ConfigureAwait(false);
    }
}
