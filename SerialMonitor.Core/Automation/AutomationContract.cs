namespace SerialMonitor.Core.Automation;

// Advertise the running endpoint's own contract. Never infer GUI support
// from a possibly different CLI installation or plugin package.
public static class AutomationContract
{
    public const string Version = "1.0";
    public static IReadOnlyList<string> Features { get; } = Array.AsReadOnly(new[]
    {
        "terminal-and-hex", "live-serial-configuration", "bounded-rx-capture",
        "saved-sequences", "background-sequence-runs", "serial-control-lines", "live-serial-framing",
        "capture-recovery", "scoped-capture-cancel", "session-guard", "live-capture-pages",
        "modbus-rtu", "sequence-rx-check", "automation-reports", "busy-reason",
        "serial-tabs", "sequence-inheritance-guard", "log-rules", "quick-commands", "event-stats", "ssh-library", "ssh-tab-control", "device-reservations"
    });
}
