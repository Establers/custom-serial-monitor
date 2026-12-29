using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// No user-supplied device names. Never transmit before the receiver also
// owns its end of the verified virtual pair.
internal sealed class SourcePort : IDisposable
{
    private readonly SafeFileHandle _port;
    private readonly PrecisionTimer _timer = new();

    internal static void CheckPair()
    {
        using var map = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        foreach (var (name, device) in new[] { ("CNCA0", @"\Device\com0com10"), ("CNCB0", @"\Device\com0com20") })
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\com0com\port\" + name);
            using var parameters = key?.OpenSubKey("Device Parameters");
            if (key?.GetValue("Service") is not "com0com" ||
                !name.Equals(parameters?.GetValue("PortName")) || !name.Equals(map?.GetValue(device)))
                throw new InvalidOperationException("Missing or unverified com0com pair 0.");
        }
    }

    internal SourcePort(int baud)
    {
        _port = CreateFileW(@"\\.\CNCB0", 0xc0000000, 0, 0, 3, 0, 0);
        if (_port.IsInvalid) throw new Win32Exception();
        var dcb = new Dcb { Length = (uint)Marshal.SizeOf<Dcb>() };
        if (!GetCommState(_port, ref dcb)) throw new Win32Exception();
        dcb.Baud = (uint)baud;
        dcb.Flags = 1; // binary, no flow control, DTR and RTS off
        dcb.DataBits = 8;
        dcb.Parity = dcb.StopBits = 0;
        dcb.Xon = 0x11;
        dcb.Xoff = 0x13;
        var timeouts = new Timeouts { WriteConstant = 5000 };
        if (!SetCommState(_port, ref dcb) || !SetCommTimeouts(_port, ref timeouts)) throw new Win32Exception();
    }

    internal int Send(byte[] frame, int rate, long[] sent, long[] returned, CancellationToken token)
    {
        long origin = Stopwatch.GetTimestamp();
        for (int i = 0; i < sent.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt32LittleEndian(frame, i);
            if (rate > 0) _timer.WaitUntil(origin + i * Stopwatch.Frequency / rate);
            bool last = rate == 0 && (Stopwatch.GetElapsedTime(origin).TotalSeconds >= Workload.SaturationSeconds ||
                i == sent.Length - 1);
            if (rate == 0) frame[^1] = last ? (byte)1 : (byte)0;
            sent[i] = Stopwatch.GetTimestamp();
            bool ok = WriteFile(_port, frame, frame.Length, out int written, 0);
            returned[i] = Stopwatch.GetTimestamp();
            if (!ok) throw new Win32Exception();
            // Do not retry a prefix. Keep the actual source count so the
            // report can distinguish a short write from receiver data loss.
            if (written != frame.Length || last) return checked(i * frame.Length + written);
        }
        return checked(frame.Length * sent.Length);
    }

    public void Dispose()
    {
        _port.Dispose();
        _timer.Dispose();
    }

    private sealed class PrecisionTimer : WaitHandle
    {
        public PrecisionTimer()
        {
            SafeWaitHandle = CreateWaitableTimerExW(0, 0, 2, 0x00100002);
            if (SafeWaitHandle.IsInvalid) throw new Win32Exception();
        }

        internal void WaitUntil(long target)
        {
            long remaining = target - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            long due = -Math.Max(1, remaining * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
            if (!SetWaitableTimer(SafeWaitHandle, ref due, 0, 0, 0, false)) throw new Win32Exception();
            WaitOne();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint Length, Baud, Flags;
        public ushort Reserved, XonLimit, XoffLimit;
        public byte DataBits, Parity, StopBits, Xon, Xoff, Error, Eof, Event;
        public ushort Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timeouts
    {
        public uint ReadInterval, ReadMultiplier, ReadConstant, WriteMultiplier, WriteConstant;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle port, ref Dcb dcb);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle port, ref Dcb dcb);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle port, ref Timeouts timeouts);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle port, byte[] bytes, int count, out int written, nint request);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint state, bool resume);
}
