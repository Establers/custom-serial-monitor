namespace SerialMonitor.WinUI.Services;

public enum SerialTransmitMode { Normal, Observe, DirectTest, Sensor }

public sealed partial class SerialService
{
    // The physical write gate protects individual writes only. Admission keeps
    // competing writers and driver changes out for the entire response window.
    private readonly object _transmitAdmissionGate = new();
    private int _normalOperations;
    private ExclusiveSession? _exclusiveSession;
    private SerialTransmitMode _transmitMode;
    public void SetTransmitMode(SerialTransmitMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        lock (_transmitAdmissionGate)
        {
            if (_transmitMode == mode) return;
            if (_exclusiveSession is not null || _normalOperations != 0 || IsRawBridgePriorityEnabled)
                throw new InvalidOperationException("진행 중인 통신을 중지한 뒤 역할을 바꾸세요.");
            _transmitMode = mode;
        }
    }

    public string? ExclusiveSessionOwner
    {
        get { lock (_transmitAdmissionGate) return _exclusiveSession?.Owner; }
    }

    public ISerialExclusiveSession AcquireExclusiveSession(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ThrowIfDisposed();
        lock (_transmitAdmissionGate)
        {
            ThrowIfDisposed();
            var session = Volatile.Read(ref _currentReceiveSession);
            if (!IsConnected || session is null)
                throw new InvalidOperationException("Connect the serial port before starting a Modbus session.");
            if (_tx.Held) throw new SerialTxBlockedException(_tx.Issue?.Message ?? "Incomplete TX.");
            if (_exclusiveSession is not null || _normalOperations != 0 || IsRawBridgePriorityEnabled)
                throw new InvalidOperationException("Serial TX, a driver change, bridge or another exclusive session is active.");
            return _exclusiveSession = new ExclusiveSession(this, owner, session.Generation, session.Port);
        }
    }

    private IDisposable AdmitSerialOperation(ExclusiveSession? exclusive = null, bool transmitting = false)
    {
        lock (_transmitAdmissionGate)
        {
            ThrowIfDisposed();
            // Observation analyzes both directions and permits explicit TX.
            // Only the simulator role restricts writes to its response session.
            if (transmitting && _transmitMode == SerialTransmitMode.Sensor && exclusive?.Owner != ModbusSensorService.Owner)
                throw new InvalidOperationException("장치 시뮬레이터에서는 자동 응답만 송신해요. 직접 보내려면 통신 모니터링이나 장치 직접 시험을 선택하세요.");
            if (exclusive is not null)
            {
                if (!ReferenceEquals(_exclusiveSession, exclusive) || exclusive.Closing)
                    throw new ObjectDisposedException(nameof(ISerialExclusiveSession));
                exclusive.ActiveOperations++;
            }
            else
            {
                if (_exclusiveSession is not null)
                    throw new InvalidOperationException($"Serial port is reserved by {_exclusiveSession.Owner}. Stop it before sending or changing settings.");
                // Do not take the driver gate and then wait for a queued
                // writer which needs that same gate. Reserve configuration
                // against the whole FIFO, including requests not yet started.
                if (!transmitting && _normalOperations != 0)
                    throw new InvalidOperationException("Serial TX or a port settings change is in progress. Try again when idle.");
                _normalOperations++;
            }
            return new OperationAdmission(this, exclusive);
        }
    }

    private void FinishSerialOperation(ExclusiveSession? exclusive)
    {
        lock (_transmitAdmissionGate)
        {
            if (exclusive is null) _normalOperations--;
            else
            {
                exclusive.ActiveOperations--;
                if (exclusive.Closing && exclusive.ActiveOperations == 0) ReleaseExclusiveSession(exclusive);
            }
        }
    }

    private ValueTask CloseExclusiveSession(ExclusiveSession exclusive)
    {
        lock (_transmitAdmissionGate)
        {
            exclusive.Closing = true;
            if (exclusive.ActiveOperations == 0) ReleaseExclusiveSession(exclusive);
            return new ValueTask(exclusive.Closed.Task);
        }
    }

    private async Task DisconnectExclusiveSessionAsync(ExclusiveSession exclusive, CancellationToken cancellationToken)
    {
        using var admission = AdmitSerialOperation(exclusive);
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = Volatile.Read(ref _currentReceiveSession);
            if (session?.Generation == exclusive.Generation)
                await StopCurrentConnectionAsync(cancellationToken, publishDisconnected: true).ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    // Called under the admission gate, after every admitted send has released
    // the physical write gate. Async continuations never execute under this lock.
    private void ReleaseExclusiveSession(ExclusiveSession exclusive)
    {
        if (ReferenceEquals(_exclusiveSession, exclusive))
        {
            exclusive.EndResponseTracking();
            _exclusiveSession = null;
        }
        exclusive.Closed.TrySetResult();
    }

    private sealed class OperationAdmission(SerialService owner, ExclusiveSession? exclusive) : IDisposable
    {
        private SerialService? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.FinishSerialOperation(exclusive);
    }

    private sealed class ExclusiveSession(SerialService service, string owner, long generation, ISerialTransport? port)
        : ISerialExclusiveSession, ISerialResponseTracking
    {
        public string Owner { get; } = owner;
        public long Generation { get; } = generation;
        public long? LastWriteCompletedTimestamp => CheckedPort?.LastWriteCompletedTimestamp;
        public long? LastResponseFenceTimestamp => CheckedPort?.LastResponseFenceTimestamp;
        private ISerialTransport? CheckedPort => _response?.Failure is { } failure
            ? throw new IOException("Could not check the receive queue after TX.", failure) : port;
        public bool Closing { get; set; }
        public int ActiveOperations { get; set; }
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private SerialResponseBoundary? _response;

        public void PrepareResponse(bool verification)
        {
            if (port is not Win32SerialTransport native) return;
            _response = native.ResponseBoundary;
            _response.Prepare(verification);
        }

        public void EndResponseTracking() => _response?.End();

        public Task SendAsync(byte[] payload, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(payload);
            return service.SendPayloadAsync(payload, "", cancellationToken, Generation, this, MockEcho.Exclusive);
        }

        public ValueTask DisposeAsync() => service.CloseExclusiveSession(this);

        public Task DisconnectAsync(CancellationToken cancellationToken) =>
            service.DisconnectExclusiveSessionAsync(this, cancellationToken);
    }
}
