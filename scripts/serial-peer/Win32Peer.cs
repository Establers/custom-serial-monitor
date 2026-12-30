using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.Tools;

// Lightweight 8N1 endpoint for the stress generator and test peers. Does
// not start the app, run an RX pipeline or require the Windows App SDK.
internal sealed class Win32Peer(string port, int baud) : IDisposable
{
    private readonly ManualResetEvent _rx = new(false), _tx = new(false), _stop = new(false);
    private SafeFileHandle? _handle;
    private bool _events;
    private SafeFileHandle Handle => _handle ?? throw new InvalidOperationException("Port not open.");
    internal bool IsOpen => _handle is { IsClosed: false, IsInvalid: false };
    internal int BytesToWrite => (int)Win32SerialIo.Status(Handle, out _).OutQueue;

    internal void Open()
    {
        if (_handle is not null) throw new InvalidOperationException("Port already opened.");
        _handle = Win32SerialIo.Open(port);
        try
        {
            _events = Win32SerialIo.Initialize(Handle, -1, out _);
            var state = new Dcb { Length = (uint)Marshal.SizeOf<Dcb>() };
            if (!GetCommState(Handle, ref state)) throw new Win32Exception();
            state.Flags = 1;
            state.Baud = checked((uint)baud);
            state.Bits = 8;
            state.Parity = state.Stop = 0;
            state.Xon = 17;
            state.Xoff = 19;
            if (!SetCommState(Handle, ref state)) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }

    internal void DiscardInBuffer() => Purge(8);
    internal void DiscardOutBuffer() => Purge(4);
    private void Purge(uint flags)
    {
        if (!PurgeComm(Handle, flags)) throw new Win32Exception();
    }

    internal ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) =>
        new(Task.Run(() => Read(buffer, token), token));

    // Latency measurements use a continuously armed, dedicated peer reader.
    // Never charge thread-pool dispatch and continuation time to the bridge.
    internal int Read(Memory<byte> buffer, CancellationToken token)
    {
        lock (_rx)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (Win32SerialIo.Status(Handle, out _).InQueue > 0)
                {
                    int count = Win32SerialIo.Read(Handle, buffer.Span, _rx, _stop, token);
                    if (count > 0) return count;
                }
                if (!_events)
                {
                    if (_stop.WaitOne(5)) throw new IOException("Port closed.");
                    continue;
                }
                try { Win32SerialIo.WaitForData(Handle, _rx, _stop, token); }
                catch (Win32Exception ex) when (Win32SerialIo.Unsupported(ex.NativeErrorCode)) { _events = false; }
            }
        }
    }

    internal ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) =>
        new(Task.Run(() => Write(bytes.Span, token), token));

    internal void Write(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        lock (_tx)
        {
            while (!bytes.IsEmpty)
            {
                int count = Math.Min(bytes.Length, Math.Clamp(baud / 12, 1, 65536));
                if (Win32SerialIo.Write(Handle, bytes[..count], _tx, _stop, token) != count)
                    throw new TimeoutException("Incomplete serial peer write.");
                bytes = bytes[count..];
            }
        }
    }

    internal void Flush(CancellationToken token)
    {
        while (BytesToWrite != 0) if (token.WaitHandle.WaitOne(1)) token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        if (_stop.SafeWaitHandle.IsClosed) return;
        _stop.Set();
        lock (_rx)
        lock (_tx)
        {
            _handle?.Dispose();
            _rx.Dispose();
            _tx.Dispose();
            _stop.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint Length, Baud, Flags;
        public ushort Reserved, XonLimit, XoffLimit;
        public byte Bits, Parity, Stop, Xon, Xoff, Error, Eof, Event;
        public ushort Reserved1;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle port, ref Dcb state);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle port, ref Dcb state);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PurgeComm(SafeFileHandle port, uint flags);
}
