using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SerialMonitor.WinUI.Services;

internal static class WindowsPortDiscovery
{
    // Reading the inventory never opens a port or changes DTR/RTS. SERIALCOMM
    // additionally contains driver-specific names such as CNCA0 and CNCB0.
    internal static IReadOnlyList<string> Scan(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            uint[] numbers = new uint[32];
            for (int retry = 0; retry < 4; retry++)
            {
                token.ThrowIfCancellationRequested();
                uint status = GetCommPorts(numbers, (uint)numbers.Length, out uint count);
                if (status == 234 && count > numbers.Length && count <= 65536)
                {
                    numbers = new uint[count];
                    continue;
                }
                if (status == 0)
                    for (int i = 0; i < count; i++) names.Add($"COM{numbers[i]}");
                break;
            }
        }
        catch (EntryPointNotFoundException) { }
        try
        {
            using var ports = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (ports is not null)
                foreach (var key in ports.GetValueNames())
                {
                    token.ThrowIfCancellationRequested();
                    if (ports.GetValue(key) is string name && Win32SerialIo.SafeName(name)) names.Add(name);
                }
        }
        catch (Exception ex) when (names.Count != 0 && ex is UnauthorizedAccessException or IOException) { }
        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    [DllImport("kernelbase.dll")]
    private static extern uint GetCommPorts([Out] uint[] ports, uint capacity, out uint count);
}
