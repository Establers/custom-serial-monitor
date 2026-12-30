using System.Reflection;
using System.Runtime.CompilerServices;

namespace SerialMonitor.WinUI.Services;

// Run once on the bridge opening worker. Compiling the first-use paths is
// optional and must never call observers, submit data or touch the device.
internal static class BridgeCodePreparation
{
    internal const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    internal static void Prepare(Delegate? submit, params Delegate?[] callbacks)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled || submit is null) return;
        try
        {
            Compile(submit.Method);
            foreach (var callback in callbacks) Compile(callback?.Method);
            Compile(typeof(BridgeLogProcessor).GetMethod(nameof(BridgeLogProcessor.TryObserve), Instance));
            Compile(typeof(SerialService).GetMethod(nameof(SerialService.TryQueueBridgeLog), Instance));
            SerialService.CompileBridgeAdmission();
            Compile(typeof(SerialQueueWait).GetMethod(nameof(SerialQueueWait.ForWrite), BindingFlags.NonPublic | BindingFlags.Static));
            Compile(typeof(SerialWriteSources).GetMethod(nameof(SerialWriteSources.Check), Instance));
            Compile(typeof(Win32SerialTransport).GetMethod(nameof(Win32SerialTransport.WriteSessionAsync), Instance));
            Compile(typeof(SerialWriteQueue).GetMethod(nameof(SerialWriteQueue.Enqueue), Instance));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or
            ArgumentException or MemberAccessException or AmbiguousMatchException)
        {
            // A runtime without this metadata can compile normally on demand.
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    internal static void Compile(MethodInfo? method)
    {
        if (method is null || method.ContainsGenericParameters) return;
        RuntimeHelpers.PrepareMethod(method.MethodHandle);
        // The async entry point only creates a state machine. Its body,
        // including all checks before the first await, runs in MoveNext.
        var state = method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        if (state?.GetMethod(nameof(IAsyncStateMachine.MoveNext), Instance) is { } body)
            RuntimeHelpers.PrepareMethod(body.MethodHandle);
    }
}
