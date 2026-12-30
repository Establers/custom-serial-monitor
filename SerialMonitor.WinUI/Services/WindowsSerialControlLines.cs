using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal interface ISerialControlLinePort
{
    (SerialControlLineMode Dtr, SerialControlLineMode Rts) ReadModes();
    (bool Cts, bool Dsr, bool Dcd, bool Ri) ReadInputs();
    void WriteMode(SerialControlLine line, SerialControlLineMode mode);
    void WriteMode(SerialControlLine line, SerialControlLineMode mode, SerialChangeGuard change)
    {
        change.BeginWrite();
        WriteMode(line, mode);
    }
    SerialPortConfiguration Configure(SerialPortConfiguration configuration) =>
        throw new NotSupportedException("Live serial configuration is unavailable for this transport.");
    SerialPortConfiguration Configure(SerialPortConfiguration configuration, SerialChangeGuard change)
    {
        change.BeginWrite();
        return Configure(configuration);
    }
}

// The transport owns this handle through all in-flight control operations.
internal sealed class WindowsSerialControlLines(SafeFileHandle handle) : ISerialControlLinePort
{
    private SafeFileHandle Handle { get; } = handle;
    private volatile int _appliedBaudRate;
    internal int AppliedBaudRate { get => _appliedBaudRate; private set => _appliedBaudRate = value; }
    internal SerialHandshakeMode AppliedHandshake { get; private set; }

    internal int ReadBaudRate() => checked((int)ReadState(Handle).BaudRate);

    internal SerialPortConfiguration ReadConfiguration()
    {
        var state = ReadState(Handle);
        var (dtr, rts) = DecodeModes(state.Flags);
        var flow = (state.Flags & (3u << 8)) != 0;
        var handshake = ((state.Flags & 4) != 0, (state.Flags & 8) != 0, flow) switch
        {
            (true, true, true) => SerialHandshakeMode.DtrRtsXOn,
            (true, true, false) => SerialHandshakeMode.DtrRts,
            (true, false, true) => SerialHandshakeMode.RtsXOn,
            (true, false, false) => SerialHandshakeMode.Rts,
            (false, true, true) => SerialHandshakeMode.DtrXOn,
            (false, true, false) => SerialHandshakeMode.Dtr,
            (false, false, true) => SerialHandshakeMode.XOn,
            _ => SerialHandshakeMode.None
        };
        return new((int)state.BaudRate, state.ByteSize, (SerialParityMode)state.Parity,
            (SerialStopBitsMode)state.StopBits, handshake, dtr == SerialControlLineMode.On,
            rts == SerialControlLineMode.On, rts == SerialControlLineMode.Toggle);
    }

    public (SerialControlLineMode Dtr, SerialControlLineMode Rts) ReadModes()
    {
        var state = ReadState(Handle);
        return DecodeModes(state.Flags);
    }

    internal void WriteBaudRate(int baudRate, SerialChangeGuard? change = null)
    {
        var handle = Handle;
        var state = ReadState(handle);
        state.BaudRate = checked((uint)baudRate);
        change?.BeginWrite();
        if (!SetCommState(handle, ref state)) ThrowDriverError("SetCommState (baud)");
        AppliedBaudRate = baudRate;
    }

    public (bool Cts, bool Dsr, bool Dcd, bool Ri) ReadInputs()
    {
        if (!GetCommModemStatus(Handle, out var flags)) ThrowDriverError("GetCommModemStatus");
        return ((flags & 0x10) != 0, (flags & 0x20) != 0, (flags & 0x80) != 0, (flags & 0x40) != 0);
    }

    public void WriteMode(SerialControlLine line, SerialControlLineMode mode) => WriteMode(line, mode, null);

    public void WriteMode(SerialControlLine line, SerialControlLineMode mode, SerialChangeGuard? change)
    {
        if (!Enum.IsDefined(line) || mode is < SerialControlLineMode.Off or > SerialControlLineMode.Toggle ||
            (line == SerialControlLine.Dtr && mode == SerialControlLineMode.Toggle))
            throw new ArgumentOutOfRangeException(nameof(mode));
        var handle = Handle;
        var state = ReadState(handle);
        state.Flags = WithMode(state.Flags, line, mode);
        // Preserve every unrelated DCB field, timeouts, queues and the RX monitor.
        change?.BeginWrite();
        if (!SetCommState(handle, ref state)) ThrowDriverError("SetCommState");
        if (SerialControlLinePolicy.IsManual(mode))
        {
            var function = line == SerialControlLine.Dtr
                ? mode == SerialControlLineMode.On ? 5u : 6u
                : mode == SerialControlLineMode.On ? 3u : 4u;
            if (!EscapeCommFunction(handle, function)) ThrowDriverError("EscapeCommFunction");
        }
    }

    public SerialPortConfiguration Configure(SerialPortConfiguration configuration) => Configure(configuration, false);
    public SerialPortConfiguration Configure(SerialPortConfiguration configuration, SerialChangeGuard change) =>
        Configure(configuration, false, change);

    internal SerialPortConfiguration Configure(SerialPortConfiguration configuration, bool initialize, SerialChangeGuard? change = null)
    {
        configuration.Validate();
        var handle = Handle;
        var before = ReadState(handle);
        var requested = before;
        if (initialize)
        {
            // A previous COM owner may have enabled null stripping, error
            // substitution, DSR sensitivity or abort-on-error. Preserve all bytes.
            // Parity selects framing. Keep the driver's independent fParity
            // reporting policy, which some drivers do not allow us to change.
            requested.Flags = 1u | (before.Flags & 2u); // fBinary | fParity
            requested.XonChar = 0x11;
            requested.XoffChar = 0x13;
        }
        requested.BaudRate = (uint)configuration.BaudRate;
        requested.ByteSize = (byte)configuration.DataBits;
        requested.Parity = (byte)configuration.Parity;
        requested.StopBits = (byte)configuration.StopBits;
        const uint changedFlags = (1u << 2) | (1u << 3) | (3u << 4) |
            (1u << 8) | (1u << 9) | (3u << 12);
        requested.Flags &= ~changedFlags;
        if (SerialControlLinePolicy.UsesRtsHandshake(configuration.Handshake)) requested.Flags |= 1u << 2;
        if (SerialControlLinePolicy.UsesDtrHandshake(configuration.Handshake)) requested.Flags |= 1u << 3;
        if (configuration.Handshake is SerialHandshakeMode.XOn or SerialHandshakeMode.RtsXOn or
            SerialHandshakeMode.DtrXOn or SerialHandshakeMode.DtrRtsXOn)
        {
            requested.Flags |= SoftwareFlow;
            requested.XonChar = 0x11;
            requested.XoffChar = 0x13;
        }
        requested.Flags = WithMode(WithMode(requested.Flags, SerialControlLine.Dtr, configuration.DtrMode),
            SerialControlLine.Rts, configuration.RtsMode);

        void Write(Dcb state)
        {
            if (!SetCommState(handle, ref state)) ThrowDriverError("SetCommState (configuration)");
        }
        change?.BeginWrite();
        try
        {
            Write(requested);
            var actual = ReadState(handle);
            if (!Matches(actual, requested))
                throw new IOException($"The serial driver did not confirm the requested configuration. " +
                    $"Requested {Describe(requested)}; reported {Describe(actual)}.");
            AppliedBaudRate = configuration.BaudRate;
            AppliedHandshake = configuration.Handshake;
            return configuration;
        }
        catch (Exception error)
        {
            try
            {
                Write(before);
                if (!Matches(ReadState(handle), before)) throw new IOException("Previous serial configuration could not be verified.");
            }
            catch (Exception restoreError)
            {
                throw new SerialPortConfigurationException("Serial configuration failed and the previous state is unverified.",
                    false, new AggregateException(error, restoreError));
            }
            throw new SerialPortConfigurationException("Serial configuration failed; previous settings were restored. " + error.Message,
                true, error);
        }
    }

    private const uint SoftwareFlow = (1u << 8) | (1u << 9);

    // USB CDC drivers can normalize unused XON/XOFF fields on readback.
    // The flow flags themselves must always match, including on rollback.
    internal static bool Matches(Dcb actual, Dcb expected) =>
        actual.BaudRate == expected.BaudRate && actual.ByteSize == expected.ByteSize &&
        actual.Parity == expected.Parity && actual.StopBits == expected.StopBits && actual.Flags == expected.Flags &&
        ((expected.Flags & SoftwareFlow) == 0 ||
         (actual.XonLimit == expected.XonLimit && actual.XoffLimit == expected.XoffLimit &&
          actual.XonChar == expected.XonChar && actual.XoffChar == expected.XoffChar));

    private static string Describe(Dcb value) =>
        $"{value.BaudRate}/{value.ByteSize}/{value.Parity}/{value.StopBits}, flags 0x{value.Flags:X}, " +
        $"XON/XOFF 0x{value.XonChar:X2}/0x{value.XoffChar:X2}, limits {value.XonLimit}/{value.XoffLimit}";

    internal static (SerialControlLineMode Dtr, SerialControlLineMode Rts) DecodeModes(uint flags)
    {
        var dtr = (flags >> 4) & 3;
        return (dtr <= 2 ? (SerialControlLineMode)dtr : SerialControlLineMode.Unknown,
            (SerialControlLineMode)((flags >> 12) & 3));
    }

    internal static uint WithMode(uint flags, SerialControlLine line, SerialControlLineMode mode)
    {
        var shift = line == SerialControlLine.Dtr ? 4 : 12;
        return (flags & ~(3u << shift)) | ((uint)mode << shift);
    }

    private static Dcb ReadState(SafeFileHandle handle)
    {
        var state = new Dcb { Length = (uint)Marshal.SizeOf<Dcb>() };
        if (!GetCommState(handle, ref state)) ThrowDriverError("GetCommState");
        return state;
    }

    private static void ThrowDriverError(string operation) => throw new Win32Exception(
        Marshal.GetLastWin32Error(), operation + " failed for the connected serial port.");

    [StructLayout(LayoutKind.Sequential)]
    internal struct Dcb
    {
        public uint Length, BaudRate, Flags;
        public ushort Reserved, XonLimit, XoffLimit;
        public byte ByteSize, Parity, StopBits, XonChar, XoffChar, ErrorChar, EofChar, EventChar;
        public ushort Reserved1;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCommState(SafeFileHandle handle, ref Dcb state);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommState(SafeFileHandle handle, ref Dcb state);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCommModemStatus(SafeFileHandle handle, out uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EscapeCommFunction(SafeFileHandle handle, uint function);
}

internal sealed class SerialPortConfigurationException(string message, bool stateRestored, Exception inner)
    : IOException(message, inner)
{
    internal bool StateRestored { get; } = stateRestored;
}
