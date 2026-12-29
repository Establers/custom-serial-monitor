using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.Core;
using SerialMonitor.WinUI.Models;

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
        var error = Failure("CreateFileW");
        handle.Dispose();
        throw error;
    }

    // Never interpret profile/automation input as a path or arbitrary NT device.
    internal static bool IsPortName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        if (name.Length > 3 && name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
            name.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0) return true;
        // Virtual port drivers can publish names such as CNCA0 instead of COMn.
        using var ports = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        return ports is not null && ports.GetValueNames().Any(key =>
            string.Equals(ports.GetValue(key) as string, name, StringComparison.OrdinalIgnoreCase));
    }

    internal static void Initialize(SafeFileHandle handle, SerialReceiveOptions options)
    {
        if (!SetupComm(handle, 1024 * 1024, 128 * 1024)) throw Failure("SetupComm");
        var timing = SerialReadTimingPolicy.Create(options.UseNativeIdleTimeout, options.IdleTimeoutMs);
        var timeouts = new CommTimeouts
        {
            ReadInterval = unchecked((uint)timing.ReadIntervalTimeout),
            ReadConstant = (uint)timing.ReadTotalTimeoutConstant,
            ReadMultiplier = (uint)timing.ReadTotalTimeoutMultiplier,
            WriteConstant = 1000
        };
        if (!SetCommTimeouts(handle, ref timeouts)) throw Failure("SetCommTimeouts");
        if (!SetCommMask(handle, RxChar | Error | Break | Rx80Full)) throw Failure("SetCommMask");
    }

    internal static CommStatus Status(SafeFileHandle handle, out uint errors)
    {
        if (!ClearCommError(handle, out errors, out var status)) throw Failure("ClearCommError");
        return status;
    }

    internal static uint WaitForData(SafeFileHandle handle, ManualResetEvent done, WaitHandle stop, CancellationToken token)
    {
        var request = Prepare(done, token);
        uint mask = 0;
        var completed = WaitCommEvent(handle, &mask, &request);
        Finish(handle, &request, completed, done, stop, token, "WaitCommEvent");
        return mask;
    }

    internal static int Read(SafeFileHandle handle, Span<byte> bytes, ManualResetEvent done, WaitHandle stop, CancellationToken token)
    {
        var request = Prepare(done, token);
        fixed (byte* data = bytes)
        {
            var completed = ReadFile(handle, data, bytes.Length, null, &request);
            return Finish(handle, &request, completed, done, stop, token, "ReadFile");
        }
    }

    internal static int Write(SafeFileHandle handle, ReadOnlySpan<byte> bytes, ManualResetEvent done, WaitHandle stop, CancellationToken token)
    {
        var request = Prepare(done, token);
        fixed (byte* data = bytes)
        {
            var completed = WriteFile(handle, data, bytes.Length, null, &request);
            return Finish(handle, &request, completed, done, stop, token, "WriteFile");
        }
    }

    private static NativeOverlapped Prepare(ManualResetEvent done, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        done.Reset();
        return new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() };
    }

    private static int Finish(SafeFileHandle handle, NativeOverlapped* request, bool completed,
        ManualResetEvent done, WaitHandle stop, CancellationToken token, string operation)
    {
        if (!completed && Marshal.GetLastPInvokeError() != ErrorIoPending) throw Failure(operation);
        if (!completed)
        {
            try
            {
                if (WaitHandle.WaitAny([done, stop, token.WaitHandle]) != 0)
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
        if (error == ErrorOperationAborted && (token.IsCancellationRequested || stop.WaitOne(0)))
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
