using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

public static class AutomationToolRouter
{
    // Shared by one-shot CLI calls, MCP discovery and MCP calls. New operations
    // are unavailable to inspection clients unless explicitly listed here.
    internal static bool IsReadOnly(string operation) => operation is "capabilities" or "doctor" or
        "terminal_list" or "terminal_read" or
        "reservation_status" or "list_instances" or "status" or "ports" or "list_commands" or "get_control_lines" or
        "sequence_list" or "sequence_get" or "sequence_status" or "read_capture" or "read_live" or
        "list_captures" or "report" or "modbus_build" or "modbus_decode" or "rule_list" or "event_stats";

    public static async Task<AutomationResponse> CallAsync(string operation, JsonElement args, string? defaultInstance,
        CancellationToken cancellationToken, bool readOnly = false, SharedSerialSession? share = null)
    {
        if (readOnly && !IsReadOnly(operation))
            throw new AutomationException("read_only", "Only inspection and offline decoding are permitted.");
        AutomationArguments.Validate(operation, args, allowReadScope: share?.RequiresTarget(operation) == true);
        if (TerminalProtocol.IsTerminal(operation))
        {
            if (share is { TerminalOnly: false })
                throw new AutomationException("permission_denied", "A serial share cannot access Windows terminals.");
        }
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
        if (TerminalProtocol.IsTerminal(operation))
            return await CliTerminal.CallAsync(operation, args, directory, readOnly, share?.InstanceId, cancellationToken).ConfigureAwait(false);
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
        // Wait outside the GUI request slots so the owner can still finish
        // and release. Retry only an explicitly rejected acquisition, never TX.
        var wait = operation == "reserve_device" ? args.Integer("waitMs", 0) : 0;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            var result = await AutomationPipeClient.CallAsync(instance, operation, args, cancellationToken).ConfigureAwait(false);
            if (wait == 0 || result.Error?.Code is not ("device_reserved" or "busy")) return result;
            var left = wait - (int)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (left <= 0) return result;
            await Task.Delay(Math.Clamp(left / 2, 10, 200), cancellationToken).ConfigureAwait(false);
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= wait) return result;
        }
    }
}
