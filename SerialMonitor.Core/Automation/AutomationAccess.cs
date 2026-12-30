namespace SerialMonitor.Core.Automation;

public enum AutomationScope { Blocked, ReadOnly, Receive, Full }

public sealed record AutomationActivity(DateTimeOffset Time, string Operation, string? Failure);

// One live permission per window. Activity and cancellation still belong to each tab.
public sealed class AutomationScopeState
{
    private volatile AutomationScope _scope = AutomationScope.Full;

    public AutomationScope Scope
    {
        get => _scope;
        set => _scope = Enum.IsDefined(value) ? value : AutomationScope.Blocked;
    }
}

public sealed class AutomationAccess(AutomationScopeState permissions)
{
    public AutomationAccess() : this(new AutomationScopeState()) { }

    private readonly Queue<AutomationActivity> _recent = new();
    private int _active;

    public AutomationScope Scope
    {
        get => permissions.Scope;
        set => permissions.Scope = value;
    }

    public int ActiveRequests => Volatile.Read(ref _active);

    public AutomationActivity[] Recent()
    {
        lock (_recent) return _recent.Reverse().ToArray();
    }

    // Match the read-only MCP surface. Even a Modbus read transmits a frame.
    private static AutomationScope? Required(string operation) => operation switch
    {
        "reservation_status" or "status" or "ports" or "get_control_lines" or "list_commands" or "event_stats" or "sequence_list" or "sequence_get" or
        "sequence_status" or "list_captures" or "read_capture" or "read_live" or "report" or "rule_list" => AutomationScope.ReadOnly,
        "capture_rx" or "cancel_capture" => AutomationScope.Receive,
        "reserve_device" or "release_device" or "connect" or "disconnect" or "configure" or "set_mode" or "set_control_line" or "sequence_save" or
        "sequence_delete" or "sequence_start" or "sequence_cancel" or "send" or "send_and_capture" or
        "modbus_read" or "modbus_write" or "rule_apply" or "command_apply" or "command_run" => AutomationScope.Full,
        _ => null
    };

    public void Demand(string operation)
    {
        var required = Required(operation) ?? throw new AutomationException("unknown_operation", "Unknown operation.");
        if (Scope < required)
            throw new AutomationException("permission_denied", "External control is restricted in this GUI's Plugin tab.");
    }

    internal void Begin() => Interlocked.Increment(ref _active);

    internal void Complete(string operation, AutomationResponse response)
    {
        Interlocked.Decrement(ref _active);
        // Both the operation and an adapter's error code may be untrusted.
        var failure = response.Success ? null : response.Error?.Code switch
        {
            "device_reserved" or "reservation_mismatch" or "permission_denied" or "busy" or "port_in_use" or "disconnected" or "invalid_argument" or "unknown_operation" or
            "canceled" or "timeout" or "gui_timeout" or "port_mismatch" or "port_not_found" or "session_changed" or
            "sequence_not_found" or "sequence_exists" or "profile_conflict" or "persistence_failed" or
            "rule_not_found" or "rule_ambiguous" or "rule_conflict" or "rule_limit" or
            "command_not_found" or "command_ambiguous" or "command_conflict" or "command_limit" or "snapshot_expired" or
            "session_mismatch" or "configure_error" or "connect_failed" or "run_not_found" or
            "write_error" or "bus_busy" or "capture_unavailable" or "sequence_limit" or "definition_too_large" or
            "capture_not_found" or "send_error" or "shutting_down" or "unsupported_sequence_feature" or
            "modbus_exception" or "modbus_timeout" or "rx_gap" => response.Error.Code,
            _ => "operation_failed"
        };
        Append(Required(operation) is null ? "unknown" : operation, failure);
    }

    internal void SequenceEnded(string state) =>
        Append("sequence_run", state switch { "completed" => null, "canceled" => "canceled", _ => "sequence_failed" });

    private void Append(string operation, string? failure)
    {
        lock (_recent)
        {
            if (_recent.Count == 30) _recent.Dequeue();
            _recent.Enqueue(new(DateTimeOffset.Now, operation, failure));
        }
    }
}
