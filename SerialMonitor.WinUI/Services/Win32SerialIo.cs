using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SerialMonitor.WinUI.Services;

// All kernel pointers are confined to one synchronous call on a background
// worker. A pending request must complete before its stack frame or pin ends.
internal static unsafe class Win32SerialIo
{
    internal const uint RxChar = 0x0001, Break = 0x0040, Error = 0x0080, Rx80Full = 0x0400;
    private const int ErrorIoPending = 997, ErrorOperationAborted = 995;

    internal static SafeFileHandle Open(string name)
    {
        if (!IsPortName(name)) throw new ArgumentException("Invalid Windows serial port name.", nameof(name));
        const uint readWrite = 0xc0000000, openExisting = 3, overlapped = 0x40000000;
        var handle = CreateFileW(@"\\.\" + name, readWrite, 0, 0, openExisting, overlapped, 0);
        if (!handle.IsInvalid) return handle;
        int code = Marshal.GetLastPInvokeError();
        var error = Failure("CreateFileW", code);
        handle.Dispose();
        if (code == 5) throw new UnauthorizedAccessException($"Access denied to {name}.", error);
        throw error;
    }

    internal static bool SafeName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 128 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Never interpret profile/automation input as a path or arbitrary NT device.
    internal static bool IsPortName(string name)
    {
        if (!SafeName(name)) return false;
        if (name.Length > 3 && name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
            name.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0) return true;
        // Virtual port drivers can publish names such as CNCA0 instead of COMn.
        using var ports = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        return ports is not null && ports.GetValueNames().Any(key =>
            string.Equals(ports.GetValue(key) as string, name, StringComparison.OrdinalIgnoreCase));
    }

    // Only unsupported operations may degrade to polling. Access loss,
    // unplug and invalid handles must still fault the current session.
    internal static bool Unsupported(int error) => error is 1 or 50 or 87 or 120;

    internal static bool Initialize(SafeFileHandle handle, int intervalMs, out uint receiveCapacity)
    {
        if (!SetupComm(handle, 1024 * 1024, 128 * 1024) && !Unsupported(Marshal.GetLastPInvokeError()))
            throw Failure("SetupComm");
        var timeouts = new CommTimeouts
        {
            ReadInterval = unchecked((uint)intervalMs),
            WriteConstant = 5000
        };
        if (!SetCommTimeouts(handle, ref timeouts)) throw Failure("SetCommTimeouts");
        // SetupComm sizes are hints. A CDC driver can use a much smaller
        // buffer and raise EV_RX80FULL on virtually every small read.
        receiveCapacity = GetCommProperties(handle, out var properties) ? properties.CurrentRxQueue : 0;
        uint warning = receiveCapacity == 0 ? Rx80Full : 0;
        foreach (uint mask in new[] { RxChar | Error | Break | warning, RxChar | Error, RxChar })
        {
            if (SetCommMask(handle, mask)) return true;
            if (!Unsupported(Marshal.GetLastPInvokeError())) throw Failure("SetCommMask");
        }
        return false;
    }

    internal static CommStatus Status(SafeFileHandle handle, out uint errors)
    {
        if (!ClearCommError(handle, out errors, out var status)) throw Failure("ClearCommError");
        return status;
    }

    internal static uint WaitForData(SafeFileHandle handle, ManualResetEvent done, WaitHandle stop, CancellationToken token,
        WaitHandle[]? waits = null)
    {
        var request = Prepare(done, token);
        uint mask = 0;
        var completed = WaitCommEvent(handle, &mask, &request);
        Finish(handle, &request, completed, done, stop, token, "WaitCommEvent", waits);
        return mask;
    }

    internal static int Read(SafeFileHandle handle, Span<byte> bytes, ManualResetEvent done, WaitHandle stop, CancellationToken token,
        WaitHandle[]? waits = null)
    {
        var request = Prepare(done, token);
        fixed (byte* data = bytes)
        {
            var completed = ReadFile(handle, data, bytes.Length, null, &request);
            return Finish(handle, &request, completed, done, stop, token, "ReadFile", waits);
        }
    }

    internal sealed class UnconfirmedWriteException(Exception cause)
        : IOException("Windows did not confirm the pending serial write.", cause);

    // One FIFO writer and one RX worker per handle. The event can be signaled
    // before the writer gets CPU time to collect the overlapped result.
    internal sealed class WriteClock
    {
        private long _nextPart;
        private long _state; // negative part ID, positive observation time, or zero when idle
        private long _submitted;
        private bool _inline;
        internal long ConfirmedAt { get; private set; }

        // Called after Reset, before submitting *each* part. A delayed RX
        // observation cannot be carried over to another part or write.
        internal void BeginPart()
        {
            _inline = false;
            Volatile.Write(ref _state, --_nextPart);
            _submitted = Stopwatch.GetTimestamp();
        }

        internal void CompletedInline() => _inline = true;
        internal bool Inline => _inline;

        internal long BeginRead(ManualResetEvent done)
        {
            var part = Volatile.Read(ref _state);
            if (part >= 0 || !done.WaitOne(0)) return Stopwatch.GetTimestamp();

            var completed = Stopwatch.GetTimestamp();
            Interlocked.CompareExchange(ref _state, completed, part);
            // The response fence uses strict ordering, even on a clock tick
            // shared by the two observations.
            long read;
            do { read = Stopwatch.GetTimestamp(); } while (read == completed);
            return read;
        }

        // Only publish a time after the entire request succeeded. An event
        // by itself says nothing about the result or the transferred length.
        internal long Confirm(bool noFlowControl)
        {
            var now = Stopwatch.GetTimestamp();
            var observed = Interlocked.Exchange(ref _state, 0);
            ConfirmedAt = observed > 0 ? Math.Min(observed, now) : now;
            // A local peer can finish its reply inside a synchronous WriteFile.
            // Only an inline, fully successful final part without flow control
            // may use the call boundary. Never backdate a pending/CTS write.
            return _inline && noFlowControl ? _submitted : ConfirmedAt;
        }

        internal void Abort() => Volatile.Write(ref _state, 0);
    }

    internal static int Write(SafeFileHandle handle, ReadOnlySpan<byte> bytes, ManualResetEvent done, WaitHandle stop,
        CancellationToken token, bool trackSubmission = false, WriteClock? clock = null)
    {
        var request = Prepare(done, token);
        fixed (byte* data = bytes)
        {
            clock?.BeginPart();
            var completed = WriteFile(handle, data, bytes.Length, null, &request);
            if (completed) clock?.CompletedInline();
            bool submitted = completed || Marshal.GetLastPInvokeError() == ErrorIoPending;
            try { return Finish(handle, &request, completed, done, stop, token, "WriteFile"); }
            catch (Exception ex) when (trackSubmission && submitted)
            {
                // A failed overlapped result does not certify a zero-byte
                // write. Never derive a byte count from a failed operation.
                throw new UnconfirmedWriteException(ex);
            }
        }
    }

    private static NativeOverlapped Prepare(ManualResetEvent done, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        done.Reset();
        return new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() };
    }

    private static int Finish(SafeFileHandle handle, NativeOverlapped* request, bool completed,
        ManualResetEvent done, WaitHandle stop, CancellationToken token, string operation, WaitHandle[]? waits = null)
    {
        if (!completed && Marshal.GetLastPInvokeError() != ErrorIoPending) throw Failure(operation);
        if (!completed)
        {
            try
            {
                if (WaitHandle.WaitAny(waits ?? [done, stop, token.WaitHandle]) != 0)
                    CancelIoEx(handle, request);
            }
            catch
            {
                CancelIoEx(handle, request);
                GetOverlappedResult(handle, request, out _, true);
                throw;
            }
        }
        // CancelIoEx only requests cancellation. A racing successful write
        // counts as sent, and the OS may still reference both pointers.
        if (GetOverlappedResult(handle, request, out int count, true)) return count;
        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorOperationAborted && token.IsCancellationRequested)
            throw new OperationCanceledException(token);
        throw Failure(operation, error);
    }

    private static Win32Exception Failure(string operation, int? code = null)
    {
        var error = code ?? Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"{operation} ({error}): {new Win32Exception(error).Message}");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CommStatus
    {
        internal uint Flags, InQueue, OutQueue;
    }

    // Fixed COMMPROP packet. Do not request a provider-specific extension.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct CommProperties
    {
        [FieldOffset(48)] public uint CurrentRxQueue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        internal uint ReadInterval, ReadMultiplier, ReadConstant, WriteMultiplier, WriteConstant;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetupComm(SafeFileHandle handle, uint input, uint output);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommProperties(SafeFileHandle handle, out CommProperties properties);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle handle, ref CommTimeouts timeouts);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommMask(SafeFileHandle handle, uint mask);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ClearCommError(SafeFileHandle handle, out uint errors, out CommStatus status);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WaitCommEvent(SafeFileHandle handle, uint* mask, NativeOverlapped* request);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle handle, byte* data, int length, int* read, NativeOverlapped* request);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle handle, byte* data, int length, int* written, NativeOverlapped* request);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle handle, NativeOverlapped* request);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle handle, NativeOverlapped* request, out int count, bool wait);
}
