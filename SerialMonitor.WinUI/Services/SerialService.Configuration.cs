using System.Diagnostics;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed partial class SerialService
{
    private static readonly TimeSpan ConfigurationTimeout = TimeSpan.FromSeconds(2);
    private SerialPortConfiguration? _appliedConfiguration;
    public SerialPortConfiguration? AppliedConfiguration => IsConnected ? Volatile.Read(ref _appliedConfiguration) : null;

    public async Task<SerialPortConfiguration> ConfigureAsync(SerialPortConfiguration configuration,
        long expectedGeneration, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        configuration.Validate();
        var original = Volatile.Read(ref _currentReceiveSession);
        using var admission = AdmitSerialOperation();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await WaitForConfigurationWriterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!IsConnected || original is null || !IsCurrentReceiveSession(original) ||
                    original.Generation != expectedGeneration || original.ControlLines is null)
                    throw new InvalidOperationException("The original serial connection has ended; settings were not changed.");

                var change = original.NewChange(cancellationToken);
                var operation = Task.Run(ApplyAsync, CancellationToken.None);
                var applied = await AwaitConfigurationAsync(original, operation, cancellationToken).ConfigureAwait(false);
                // Publish every successful completion through one path, including
                // completion racing with the caller's cancellation/deadline.
                Volatile.Write(ref _appliedConfiguration, applied);
                Volatile.Write(ref _appliedBaudRate, applied.BaudRate);
                RaiseStatusChanged();
                return applied;

                async Task<SerialPortConfiguration> ApplyAsync()
                {
                    // Drain accepted TX at the old framing before changing it.
                    var started = Stopwatch.GetTimestamp();
                    while (original.Port is { BytesToWrite: > 0 })
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(1))
                            throw new TimeoutException("Serial TX is still draining; settings were not changed.");
                        await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                    }
                    return await original.ControlLines.ConfigureAsync(configuration, change, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (SerialPortConfigurationException ex) when (!ex.StateRestored)
            {
                FaultConfiguration(original!, ex.Message);
                throw;
            }
            finally { _writeGate.Release(); }
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task WaitForConfigurationWriterAsync(CancellationToken token)
    {
        // TX can win the writer after settings admission. Disconnect needs
        // the lifecycle gate we hold in order to cancel a stalled write.
        // No driver change has started, so the old settings remain valid.
        if (!await _writeGate.WaitAsync(ConfigurationTimeout, token).ConfigureAwait(false))
            throw new TimeoutException("Serial TX is still busy. Settings were not changed.");
    }

    private async Task<T> AwaitConfigurationAsync<T>(ReceiveSession session, Task<T> operation, CancellationToken token)
    {
        // A late native change still owns the handle. Retire it before
        // reconnect, even when the caller has stopped waiting.
        session.ControlLineChangeTask = operation;
        try
        {
            return await operation.WaitAsync(ConfigurationTimeout, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            if (operation.IsCompleted) return await operation.ConfigureAwait(false);
            FaultConfiguration(session, "Serial configuration is still pending; its state is unverified. " + ex.Message);
            throw;
        }
    }

    private void FaultConfiguration(ReceiveSession session, string message)
    {
        Volatile.Write(ref _appliedBaudRate, 0);
        ReportError(message, countConnectionError: true, state: SerialConnectionState.Faulted);
        session.RequestStop();
        session.Channel.Writer.TryComplete();
        _ = StartPortCloseAfterWriteIdle(session, WaitForWriteIdleAsync());
    }
}
