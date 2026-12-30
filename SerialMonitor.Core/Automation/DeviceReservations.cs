using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SerialMonitor.Core.Automation;

// The GUI owns reservations. CLI processes and SSH workers can come and go
// between calls. The same per-user directory is shared by all windows.
public sealed class DeviceReservations(string directory, string instanceId, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string _path = Path.Combine(directory, "leases.json");
    private sealed record Lease(string Tab, string[] Ports, string TokenHash, DateTimeOffset ExpiresAt);

    public static bool Protects(string op) => op is
        "connect" or "disconnect" or "configure" or "set_mode" or "set_control_line" or
        "send" or "send_and_capture" or "capture_rx" or "cancel_capture" or "command_run" or
        "modbus_read" or "modbus_write" or "sequence_start" or "sequence_cancel" or
        "sequence_save" or "sequence_delete" or "command_apply" or "rule_apply";

    public static bool Manages(string op) => op is "reserve_device" or "release_device" or "reservation_status";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string PortKey(string port, string tab)
    {
        var value = port.Trim().ToUpperInvariant();
        if (value.StartsWith(@"\\.\", StringComparison.Ordinal)) value = value[4..];
        if (value.Length is 0 or > 128 || value.Any(char.IsControl))
            throw new AutomationException("invalid_argument", "Use the exact port name from ports.");
        return value == "MOCK" ? "MOCK:" + tab : value;
    }

    private static AutomationException Conflict() => new("device_reserved", "This tab or port is reserved. Wait or use the reservation ID.");
    private static AutomationException Stale() => new("reservation_mismatch", "Reservation expired or does not cover this target. Recheck the device.");
    private static AutomationException Busy() => new("busy", "An operation is still using the requested tab or port.");

    // Keep the metadata transaction short. Never hold this lock over UI work,
    // serial I/O, a wait for another lease or a background sequence.
    private async Task<FileStream> LockAsync(CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (attempt < 80 && (ex.HResult & 65535) is 11 or 32 or 33)
            { await Task.Delay(10, token).ConfigureAwait(false); }
        }
    }

    private List<Lease> Load(DateTimeOffset now)
    {
        List<Lease> leases;
        try
        {
            using var input = File.OpenRead(_path);
            if (input.Length > 512 * 1024) throw new IOException("Reservation data is too large.");
            leases = JsonSerializer.Deserialize<List<Lease>>(input) ?? throw new IOException("Invalid reservation data.");
        }
        catch (FileNotFoundException) { return []; }
        // Expiration never hands a port to another agent in the middle of TX.
        leases.RemoveAll(l => l.ExpiresAt <= now && !InUse(l));
        return leases;
    }

    private void Save(List<Lease> leases)
    {
        var next = _path + ".tmp";
        var data = JsonSerializer.SerializeToUtf8Bytes(leases);
        if (leases.Count > 128 || data.Length > 512 * 1024)
            throw new AutomationException("busy", "Too many active reservations.");
        File.WriteAllBytes(next, data);
        File.Move(next, _path, true);
    }

    private string Marker(string key) => Path.Combine(directory, Hash(key) + ".active");
    private bool InUse(Lease lease) => MarkerInUse("tab:" + lease.Tab) ||
        lease.Ports.Any(port => MarkerInUse("port:" + port));

    // Called under the registry lock. After an interrupted shutdown an empty
    // marker can outlive its handle. Reuse it only if we can open it exclusively.
    private bool MarkerInUse(string key)
    {
        var path = Marker(key);
        if (!File.Exists(path)) return false;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true;
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return probe.Length != 0;
        }
        catch (FileNotFoundException) { return false; } // Owner just completed.
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public async Task<object> ManageAsync(string operation, JsonElement args, AutomationDeviceState state,
        CancellationToken token)
    {
        AutomationArguments.CheckSession(args, state.SessionGeneration);
        var primary = PortKey(args.String("port")!, instanceId);
        if (args.String("instanceId", instanceId) != instanceId) throw Stale();
        var id = args.String("reservationId");
        if (operation == "reserve_device" && id is null && state.Connected && PortKey(state.Port, instanceId) != primary)
            throw new AutomationException("port_mismatch", "Reserve the connected port as the primary port.");
        using var guard = await LockAsync(token).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        var leases = Load(now);
        var current = leases.Find(l => l.Tab == instanceId || l.Ports.Contains(primary));
        if (operation == "reservation_status")
            return new
            {
                reserved = current is not null, expiresAt = current?.ExpiresAt,
                tabReserved = leases.Any(l => l.Tab == instanceId),
                portReserved = leases.Any(l => l.Ports.Contains(primary)),
                inUse = current is not null ? InUse(current) :
                    MarkerInUse("tab:" + instanceId) || MarkerInUse("port:" + primary)
            };

        var expiresAt = now.AddSeconds(args.Integer("ttlSeconds", 120));
        token.ThrowIfCancellationRequested();
        if (id is not null)
        {
            if (current is null || current.Tab != instanceId || current.TokenHash != Hash(id) ||
                current.Ports[0] != primary || current.ExpiresAt <= now) throw Stale();
            if (operation == "release_device")
            {
                if (InUse(current)) throw Busy();
                leases.Remove(current);
                Save(leases);
                return new { released = true };
            }
            leases[leases.IndexOf(current)] = current with { ExpiresAt = expiresAt };
        }
        else
        {
            if (operation != "reserve_device") throw Stale();
            var ports = new List<string> { primary };
            if (args.TryGetProperty("additionalPorts", out var more))
                foreach (var p in more.EnumerateArray()) ports.Add(PortKey(p.GetString()!, instanceId));
            if (ports.Distinct().Count() != ports.Count)
                throw new AutomationException("invalid_argument", "Each reserved port must be distinct.");
            if (current is not null || leases.Any(l => l.Ports.Intersect(ports).Any())) throw Conflict();
            id = Guid.NewGuid().ToString("N");
            var lease = new Lease(instanceId, ports.ToArray(), Hash(id), expiresAt);
            if (state.Busy || InUse(lease)) throw Busy();
            leases.Add(lease);
        }
        Save(leases);
        return new { reserved = true, reservationId = id, expiresAt, renewed = current is not null };
    }

    // The short-lived handle bridges the authorization check and actual
    // completion, including background work. Windows closes it on process exit.
    public async Task<IDisposable?> EnterAsync(string operation, JsonElement args, AutomationDeviceState state,
        CancellationToken token)
    {
        var guard = await LockAsync(token).ConfigureAwait(false);
        try
        {
            var admission = Admit(operation, args, state);
            // Cancellation has no UI work left. Keep admission serialized until
            // the synchronous request/run ID check and cancellation are done.
            if (admission is null) return guard;
            guard.Dispose();
            return admission;
        }
        catch { guard.Dispose(); throw; }
    }

    private IDisposable? Admit(string operation, JsonElement args, AutomationDeviceState state)
    {
        var port = PortKey(operation == "connect" ? args.String("port")! :
            string.IsNullOrWhiteSpace(state.Port) ? "MOCK" : state.Port, instanceId);
        var id = args.String("reservationId");
        var now = _clock.GetUtcNow();
        var leases = Load(now);
        var lease = leases.Find(l => l.Tab == instanceId || l.Ports.Contains(port));
        var cancel = operation is "cancel_capture" or "sequence_cancel";
        if (id is null)
        {
            if (lease is not null) throw Conflict();
        }
        else if (lease is null || lease.TokenHash != Hash(id) || !lease.Ports.Contains(port) ||
                 lease.ExpiresAt <= now && !cancel ||
                 leases.Any(l => l != lease && (l.Tab == instanceId || l.Ports.Contains(port))))
            throw Stale();
        if (cancel) return null;
        FileStream Open(string key) => new(Marker(key), FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        if (MarkerInUse("tab:" + instanceId) || MarkerInUse("port:" + port)) throw Busy();
        var tab = Open("tab:" + instanceId);
        try { return new Active(tab, Open("port:" + port)); }
        catch { tab.Dispose(); throw; }
    }

    private sealed class Active(FileStream tab, FileStream port) : IDisposable
    {
        public void Dispose()
        {
            try { port.Dispose(); }
            finally { tab.Dispose(); }
        }
    }
}
