using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SerialMonitor.WinUI;

// One child, its ConPTY and the two host pipe ends. All calls occur on workers.
// Closing an HPCON can wait for the final frame on Windows versions before 11 24H2.
internal sealed class WindowsPseudoConsole : IDisposable
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const int PseudoConsoleAttribute = 0x00020016;
    private const int StartfUseStdHandles = 0x100;
    private readonly ConsoleHandle _console;
    private readonly ProcessWaitHandle _process;
    internal FileStream Input { get; }
    internal FileStream Output { get; }
    internal int ProcessId { get; }

    private WindowsPseudoConsole(ConsoleHandle console, ProcessInformation child,
        SafeFileHandle input, SafeFileHandle output)
    {
        _console = console;
        _process = new ProcessWaitHandle(child.Process);
        ProcessId = child.ProcessId;
        Input = new FileStream(input, FileAccess.Write, 1);
        Output = new FileStream(output, FileAccess.Read, 1);
    }

    internal static WindowsPseudoConsole Open(LocalProfile profile, int columns, int rows, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = profile.WorkingDirectory;
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new DirectoryNotFoundException(directory);
        token.ThrowIfCancellationRequested();
        var (inputRead, inputWrite) = Pipe();
        using var childInput = inputRead;
        try
        {
            var (outputRead, outputWrite) = Pipe();
            using var childOutput = outputWrite;
            ConsoleHandle? console = null;
            try
            {
                Marshal.ThrowExceptionForHR(CreatePseudoConsole(new(columns, rows), childInput, childOutput, 0, out console));
                token.ThrowIfCancellationRequested();
                var child = Launch(profile.Shell, directory, console);
                using var thread = new SafeWaitHandle(child.Thread, ownsHandle: true);
                return new WindowsPseudoConsole(console, child, inputWrite, outputRead);
            }
            catch
            {
                outputRead.Dispose();
                console?.Dispose();
                throw;
            }
        }
        catch
        {
            inputWrite.Dispose();
            throw;
        }
    }

    private static (SafeFileHandle Read, SafeFileHandle Write) Pipe()
    {
        if (!CreatePipe(out var read, out var write, 0, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (read, write);
    }

    private static ProcessInformation Launch(LocalShell shell, string directory, ConsoleHandle console)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        if (size == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var attributes = Marshal.AllocHGlobal(checked((nint)size));
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            try
            {
                if (!UpdateProcThreadAttribute(attributes, 0, PseudoConsoleAttribute, console, IntPtr.Size, 0, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                // Explicit null std handles keep a redirected parent (e.g. a launcher or test host)
                // from silently overriding the child's console, even with inheritHandles=false.
                var info = new StartupInfoEx
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(), Attributes = attributes, Flags = StartfUseStdHandles
                };
                var command = new StringBuilder($"\"{shell.Executable}\" {shell.Arguments}");
                if (!CreateProcessW(shell.Executable, command, 0, 0, false, ExtendedStartupInfoPresent,
                    0, directory, ref info, out var child))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                return child;
            }
            finally { DeleteProcThreadAttributeList(attributes); }
        }
        finally { Marshal.FreeHGlobal(attributes); }
    }

    internal void Resize(int columns, int rows) =>
        Marshal.ThrowExceptionForHR(ResizePseudoConsole(_console, new(columns, rows)));

    internal async Task<int> WaitForExitAsync()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(_process, (_, _) => ended.TrySetResult(),
            null, Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            await ended.Task.ConfigureAwait(false);
            if (!GetExitCodeProcess(_process.SafeWaitHandle, out var code))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return code;
        }
        finally { registration.Unregister(null); }
    }

    internal void Close() => _console.Dispose();

    internal void StopUnresponsiveClient()
    {
        if (_process.WaitOne(0) || TerminateProcess(_process.SafeWaitHandle, 1)) return;
        var error = Marshal.GetLastPInvokeError();
        if (!_process.WaitOne(0)) throw new Win32Exception(error);
    }

    public void Dispose()
    {
        Close();
        Input.Dispose();
        Output.Dispose();
        _process.Dispose();
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    private sealed class ConsoleHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ConsoleHandle() : base(true) { }
        protected override bool ReleaseHandle() { ClosePseudoConsole(handle); return true; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(int columns, int rows)
    {
        private readonly short _x = (short)Math.Clamp(columns, 2, 1000);
        private readonly short _y = (short)Math.Clamp(rows, 1, 500);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedBytes;
        public nint ReservedData, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint security, int size);
    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, int flags, out ConsoleHandle console);
    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(ConsoleHandle console, Coord size);
    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(nint console);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint attribute, ConsoleHandle console,
        nint size, nint previous, nint returned);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string directory,
        ref StartupInfoEx startup, out ProcessInformation child);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int code);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeWaitHandle process, uint exitCode);
}
