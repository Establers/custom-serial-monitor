using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Services;

// Observer failures are diagnostic events. They must never become transport
// errors or prevent another observer from receiving a state transition.
internal static class SerialObservers
{
    internal static void Status(object sender, EventHandler? observers)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(observers))
        {
            try { observer(sender, EventArgs.Empty); }
            catch (Exception ex) { Record(sender, "StatusChanged", ex); }
        }
    }

    internal static void Raise<T>(object sender, EventHandler<T>? observers, T args, string name)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(observers))
        {
            try { observer(sender, args); }
            catch (Exception ex) { Record(sender, name, ex); }
        }
    }

    private static void Record(object sender, string name, Exception error)
    {
        try { RuntimeDiagnostics.RecordError($"{sender.GetType().Name}.{name}", error); }
        catch (Exception) { } // Diagnostic storage must not interrupt device cleanup.
    }
}
