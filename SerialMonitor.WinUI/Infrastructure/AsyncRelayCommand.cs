using System.Windows.Input;

namespace SerialMonitor.WinUI.Infrastructure;

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Predicate<object?>? _canExecute;
    private bool _isExecuting;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public AsyncRelayCommand(Func<object?, Task> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter)
    {
        if (_isExecuting) return false;
        try { return _canExecute?.Invoke(parameter) ?? true; }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("AsyncRelayCommand.CanExecute", ex);
            return false;
        }
    }

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        try
        {
            _isExecuting = true;
            NotifyCanExecuteChanged();
            await _execute(parameter);
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("AsyncRelayCommand.Execute", ex);
        }
        finally
        {
            _isExecuting = false;
            NotifyCanExecuteChanged();
        }
    }

    public void NotifyCanExecuteChanged()
    {
        // A control can detach while an async command is in flight. An
        // exception escaping Execute's finally would fault the UI thread.
        foreach (var observer in Delegate.EnumerateInvocationList(CanExecuteChanged))
        {
            try { observer(this, EventArgs.Empty); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("AsyncRelayCommand.CanExecuteChanged", ex); }
        }
    }
}
