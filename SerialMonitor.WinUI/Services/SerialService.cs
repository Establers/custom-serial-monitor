using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed partial class SerialService : ISerialService
{
    private const int SerialReadBufferBytes = ReceivedByteChunk.MaxParserChunkBytes;
    private const int MockVisualPacketOverheadBytes = 16;
    private static readonly TimeSpan ReceiveTeardownTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly SerialErrorAccumulator _serialErrors = new();
    private static readonly Channel<ReceivedByteChunk> EmptyReceivedBytes = CreateCompletedChannel();
    private ReceiveSession? _currentReceiveSession;
    private Task? _pendingReceiveTeardown;
    private long _receiveGeneration;
    private SerialConnectionState _connectionState = SerialConnectionState.Disconnected;
    private string? _lastError;
    private long _receivedByteCount;
    private long _receivedChunkCount;
    private readonly SerialTxLedger _tx = new();
    private long _connectionErrorCount;
    private long _serialLineErrorBoundarySuppressionCount;
    private int _appliedReceiveIdleTimeoutMs;
    private int _usesNativeReceiveIdleTimeout;
    private int _appliedBaudRate;
    private object? _rawBridge;
    private long _bridgePriorityDroppedPipelineByteCount;
    private long _bridgePriorityDroppedPipelineChunkCount;
    private long _mockGeneratedLineCount;
    private long _mockLastGeneratedSequence;
    private long _mockNoNewlineEmittedBytes;
    private int _mockStressLinesPerSecond = 10;
    private int _mockStressBurstSize = 1;
    private int _mockGeneratorPattern = (int)MockGeneratorPattern.NormalLines;
    private bool _mockStressInjectEvents = true;
    private bool _mockStressInjectInvalidBytes;
    private bool _mockStressRunning;
    private volatile bool _disposed;

    public event EventHandler<string>? Error;

    public event EventHandler? StatusChanged;

    public event Action<BridgeRxChunk>? RawBytesReceived;

    private readonly SerialRxSubscriptions _captures = new();
    private readonly SerialRxSubscriptions _borrowed = new();
    public event Action<long, ReceivedByteChunk>? CaptureBytesReceived
    {
        add => _captures.Add(value);
        remove => _captures.Remove(value);
    }
    // Synchronous subscribers must release the view when the callback
    // returns. CaptureBytesReceived always supplies a durable snapshot.
    internal event Action<long, ReceivedByteChunk>? BorrowedBytesReceived
    {
        add => _borrowed.Add(value);
        remove => _borrowed.Remove(value);
    }

    public bool IsConnected => ConnectionState == SerialConnectionState.Connected;

    public SerialConnectionState ConnectionState
    {
        get
        {
            lock (_stateGate)
            {
                return _connectionState;
            }
        }
    }

    public long ReceiveSessionGeneration =>
        Volatile.Read(ref _currentReceiveSession)?.Generation ?? Interlocked.Read(ref _receiveGeneration);

    public string? LastError
    {
        get
        {
            lock (_stateGate)
            {
                return _lastError ?? _tx.Issue?.Message;
            }
        }
    }

    public long ReceivedByteCount => Interlocked.Read(ref _receivedByteCount);

    public long ReceivedChunkCount => Interlocked.Read(ref _receivedChunkCount);

    public long WrittenByteCount => _tx.Written;
    internal bool IsTxHeld => _tx.Held;
    internal SerialQueueSnapshot TxQueue => Volatile.Read(ref _currentReceiveSession)?.Port is Win32SerialTransport port
        ? port.QueueSnapshot : default;
    internal SerialRxTiming? RxTiming => Volatile.Read(ref _currentReceiveSession)?.Timing;

    public long ConnectionErrorCount => Interlocked.Read(ref _connectionErrorCount);

    public long SerialFrameErrorCount => _serialErrors.FrameCount;

    public long SerialParityErrorCount => _serialErrors.ParityCount;

    public long SerialOverrunErrorCount => _serialErrors.OverrunCount;

    public long SerialRxOverErrorCount => _serialErrors.RxOverCount;

    public long SerialLineErrorBoundarySuppressionCount =>
        Interlocked.Read(ref _serialLineErrorBoundarySuppressionCount);

    public string LastSerialErrorSummary => _serialErrors.LastSummary;

    public int AppliedReceiveIdleTimeoutMs => Volatile.Read(ref _appliedReceiveIdleTimeoutMs);

    public bool UsesNativeReceiveIdleTimeout => Volatile.Read(ref _usesNativeReceiveIdleTimeout) != 0;

    public int AppliedBaudRate => Volatile.Read(ref _appliedBaudRate);

    public bool IsRawBridgePriorityEnabled => Volatile.Read(ref _rawBridge) is not null;

    public long BridgePriorityDroppedPipelineByteCount => Interlocked.Read(ref _bridgePriorityDroppedPipelineByteCount);

    public long BridgePriorityDroppedPipelineChunkCount => Interlocked.Read(ref _bridgePriorityDroppedPipelineChunkCount);

    // Share only the bounded parser queue. External input must not enter
    // device counters, raw observers, Modbus, or the bridge return path.
    internal bool TryQueueBridgeLog(ReceivedByteChunk marker) =>
        marker.External is not null &&
        Volatile.Read(ref _currentReceiveSession)?.Channel.Writer.TryWrite(marker) == true;

    // An observer already entered when Stop began may resume after a
    // reconnect. Check and write through one snapshot, never a second lookup.
    internal Func<ReceivedByteChunk, bool> BindBridgeLogInput()
    {
        var generation = Volatile.Read(ref _currentReceiveSession)?.Generation;
        return marker => marker.External is not null &&
            Volatile.Read(ref _currentReceiveSession) is { } session &&
            session.Generation == generation && !session.CancellationToken.IsCancellationRequested &&
            session.Channel.Writer.TryWrite(marker);
    }

    public ChannelReader<ReceivedByteChunk> ReceivedBytes =>
        Volatile.Read(ref _currentReceiveSession)?.Channel.Reader ?? EmptyReceivedBytes.Reader;

    public bool IsMockStressRunning => Volatile.Read(ref _mockStressRunning);

    public int MockStressLinesPerSecond => Volatile.Read(ref _mockStressLinesPerSecond);

    public int MockStressBurstSize => Volatile.Read(ref _mockStressBurstSize);

    public bool MockStressInjectEvents => Volatile.Read(ref _mockStressInjectEvents);

    public bool MockStressInjectInvalidBytes => Volatile.Read(ref _mockStressInjectInvalidBytes);

    public long MockGeneratedLineCount => Interlocked.Read(ref _mockGeneratedLineCount);

    public long MockLastGeneratedSequence => Interlocked.Read(ref _mockLastGeneratedSequence);

    public MockGeneratorPattern MockGeneratorPattern => NormalizeMockGeneratorPattern(
        (MockGeneratorPattern)Volatile.Read(ref _mockGeneratorPattern));

    public bool IsMockNoNewlineActive => IsMockStressRunning &&
        MockGeneratorPattern is MockGeneratorPattern.NoNewlineZzz or MockGeneratorPattern.NoNewlineZzzBurst;

    public long MockNoNewlineEmittedBytes => Interlocked.Read(ref _mockNoNewlineEmittedBytes);

    public string MockStressStatus => IsMockStressRunning
        ? MockGeneratorPattern switch
        {
            MockGeneratorPattern.NoNewlineZzz => "Stress running: No-newline zzz slow",
            MockGeneratorPattern.NoNewlineZzzBurst => "Stress running: No-newline zzz burst",
            MockGeneratorPattern.VisualHexPackets => "Stress running: Visual HEX AA55 F1/F2/F3, 3-5 ms",
            _ => $"Stress running: {MockStressLinesPerSecond:N0} lps, burst {MockStressBurstSize:N0}"
        }
        : "Stress stopped";

    public async Task<IReadOnlyList<string>> GetAvailablePortsAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        try
        {
            return await ScanPortsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportError($"Port scan failed: {ex.Message}", countConnectionError: false);
            return new[] { "MOCK" };
        }
    }

    internal static Task<IReadOnlyList<string>> ScanPortsAsync(CancellationToken token) => Task.Run(() =>
    {
        return CreatePortListWithMock(WindowsPortDiscovery.Scan(token));
    }, token);

    private static IReadOnlyList<string> CreatePortListWithMock(IEnumerable<string> ports)
    {
        var result = new List<string> { "MOCK" };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "MOCK" };

        foreach (var port in ports)
        {
            if (string.IsNullOrWhiteSpace(port))
            {
                continue;
            }

            var trimmed = port.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    public Task ConnectAsync(SerialSettings settings, SerialReceiveOptions receiveOptions, CancellationToken cancellationToken) =>
        ConnectCoreAsync(settings, receiveOptions, cancellationToken, automatic: false);

    internal Task ReconnectAsync(SerialSettings settings, SerialReceiveOptions receiveOptions, CancellationToken cancellationToken) =>
        ConnectCoreAsync(settings, receiveOptions, cancellationToken, automatic: true);

    private async Task ConnectCoreAsync(SerialSettings settings, SerialReceiveOptions receiveOptions,
        CancellationToken cancellationToken, bool automatic)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(receiveOptions);
        if (settings.BaudRate is < 1 or > 10_000_000)
            throw new ArgumentOutOfRangeException(nameof(settings), "Baud rate must be between 1 and 10,000,000 bps.");
        if (settings.RtsToggleOnTransmit && SerialControlLinePolicy.UsesRtsHandshake(settings.Handshake))
            throw new ArgumentException("RTS TX Toggle cannot be combined with RTS/CTS hardware handshaking.", nameof(settings));

        var normalizedReceiveOptions = receiveOptions.Normalize();

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            await EnsureNoPendingReceiveTeardownAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if ((ConnectionState is SerialConnectionState.Connected or SerialConnectionState.Connecting) &&
                Volatile.Read(ref _currentReceiveSession)?.CancellationToken.IsCancellationRequested != true)
            {
                return;
            }

            await StopCurrentConnectionAsync(cancellationToken, publishDisconnected: false);
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _pendingReceiveTeardown) is not null)
                throw new InvalidOperationException("Previous serial session is still shutting down.");
            // A pending write may only have become uncertain during cleanup.
            if (automatic && _tx.Held) throw new SerialTxBlockedException(_tx.Issue?.Message ?? "Incomplete TX.");

            Volatile.Write(ref _rawBridge, null);
            Interlocked.Exchange(ref _bridgePriorityDroppedPipelineByteCount, 0);
            Interlocked.Exchange(ref _bridgePriorityDroppedPipelineChunkCount, 0);
            ResetSerialErrorCounters();
            Interlocked.Exchange(ref _serialLineErrorBoundarySuppressionCount, 0);
            Volatile.Write(ref _appliedReceiveIdleTimeoutMs, 0);
            Volatile.Write(ref _usesNativeReceiveIdleTimeout, 0);

            var session = new ReceiveSession(
                Interlocked.Increment(ref _receiveGeneration),
                IsMockPort(settings.PortName),
                cancellationToken);
            SetCurrentReceiveSession(session);
            SetConnectionState(SerialConnectionState.Connecting, clearLastError: true);

            if (session.IsMock)
            {
                Volatile.Write(ref _appliedBaudRate, settings.BaudRate);
                session.Worker = Task.Run(
                    () => RunMockReceiverAsync(session, settings.Clone()),
                    CancellationToken.None);
                SetConnectedIfCurrentSession(session);
                StartControlLineRuntime(session, settings);
                await EnsureConnectedAfterStartupAsync(session, cancellationToken);
                return;
            }

            ISerialTransport? serialPort = null;
            Task? openTask = null;
            try
            {
                serialPort = CreateSerialPort(settings, normalizedReceiveOptions, _writeGate, _tx, session.Generation, session.Timing);
                session.Port = serialPort;
                // Subscribe before Open(). Some adapters can report errors as
                // soon as DTR/RTS and the driver state are applied during open.
                serialPort.LineError += OnSerialErrorReceived;
                openTask = Task.Run(serialPort.Open, cancellationToken);
                await openTask.WaitAsync(ReceiveTeardownTimeout, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                ClearCurrentReceiveSession(session);
                session.RequestStop();
                await CleanupFailedReceiveSessionAsync(session, serialPort, openTask, cancellationToken);
                SetConnectionState(SerialConnectionState.Disconnected);
                throw;
            }
            catch (Exception ex)
            {
                ClearCurrentReceiveSession(session);
                session.RequestStop();
                await CleanupFailedReceiveSessionAsync(session, serialPort, openTask, cancellationToken);

                var message = $"Failed to open {settings.PortName}: {ex.Message}";
                ReportError(message, countConnectionError: true, state: SerialConnectionState.Faulted);
                throw new InvalidOperationException(message, ex);
            }

            Volatile.Write(
                ref _appliedReceiveIdleTimeoutMs,
                normalizedReceiveOptions.UseNativeIdleTimeout ? normalizedReceiveOptions.IdleTimeoutMs : 0);
            Volatile.Write(
                ref _usesNativeReceiveIdleTimeout,
                normalizedReceiveOptions.UseNativeIdleTimeout ? 1 : 0);
            Volatile.Write(ref _appliedBaudRate, serialPort!.BaudRate);
            session.Worker = Task.Factory.StartNew(
                () => RunSerialReceiver(session),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            SetConnectedIfCurrentSession(session);
            StartControlLineRuntime(session, settings);
            await EnsureConnectedAfterStartupAsync(session, cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await StopCurrentConnectionAsync(cancellationToken, publishDisconnected: true);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<int> ChangeBaudRateAsync(int baudRate, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (baudRate is < 1 or > 10_000_000)
            throw new ArgumentOutOfRangeException(nameof(baudRate), "Baud rate must be between 1 and 10,000,000 bps.");

        var requestedSession = Volatile.Read(ref _currentReceiveSession);
        using var admission = AdmitSerialOperation();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await WaitForConfigurationWriterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var session = requestedSession;
                if (!IsConnected || session is null || !IsCurrentReceiveSession(session))
                    throw new InvalidOperationException("The original serial connection has ended; baud rate was not changed.");
                cancellationToken.ThrowIfCancellationRequested();

                var applied = baudRate;
                if (session.Port is { } serialPort)
                {
                    // WriteAsync can finish before the driver has transmitted
                    // its queued bytes. Drain those bytes at the previous rate
                    // before changing DCB, without blocking the UI thread or
                    // purging RX/TX buffers. Retain the same port and RX session.
                    var change = session.NewChange(cancellationToken);
                    var operation = Task.Run(async () =>
                    {
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        while (serialPort.BytesToWrite > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            session.CancellationToken.ThrowIfCancellationRequested();
                            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(1))
                                throw new TimeoutException("Serial TX is still draining; baud rate was not changed.");
                            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        session.CancellationToken.ThrowIfCancellationRequested();
                        return SerialBaudRateUpdate.Apply(baudRate,
                            serialPort.ReadOpenPortBaudRate,
                            rate => serialPort.WriteOpenPortBaudRate(rate, change), change);
                    }, cancellationToken);
                    applied = await AwaitConfigurationAsync(session, operation, cancellationToken).ConfigureAwait(false);
                }

                // The driver change is the commit point. Cancellation after
                // it must not leave the effective setting unreported.
                Volatile.Write(ref _appliedBaudRate, applied);
                if (_appliedConfiguration is { } configuration)
                    Volatile.Write(ref _appliedConfiguration, configuration with { BaudRate = applied });
                RaiseStatusChanged();
                return applied;
            }
            catch (SerialBaudRateUpdateException ex) when (!ex.StateRestored)
            {
                FaultConfiguration(requestedSession!, ex.Message);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ConnectionState != SerialConnectionState.Faulted)
            {
                ReportError("Baud rate update failed: " + ex.Message, countConnectionError: false);
                throw;
            }
            finally { _writeGate.Release(); }
        }
        finally { _lifecycleGate.Release(); }
    }

    public async Task SendAsync(TxCommand command, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(command);
        if (command.UseVariables) throw new InvalidOperationException("Enter the quick command values before sending.");

        var payload = Infrastructure.TxPayloadEncoder.Encode(command.CommandText, command.TxMode ?? TxSendMode.Terminal,
            command.LineEndingMode ?? TxLineEndingMode.None);
        await SendPayloadAsync(payload, command.CommandText, cancellationToken);
    }

    public async Task SendBytesAsync(byte[] payload, string mockEchoText, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(payload);

        await SendPayloadAsync(payload, mockEchoText, cancellationToken);
    }

    public Task SendSessionBytesAsync(byte[] payload, string mockEchoText, long expectedSessionGeneration,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(payload);
        return SendPayloadAsync(payload, mockEchoText, cancellationToken, expectedSessionGeneration);
    }

    public Task SendTerminalInputAsync(byte[] payload, long expectedSessionGeneration, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(payload);
        // MOCK echoes a stream too: a keypress must not inject a new line.
        return SendPayloadAsync(payload, "", cancellationToken, expectedSessionGeneration, echo: MockEcho.Terminal);
    }

    internal static void CompileBridgeAdmission()
    {
        BridgeCodePreparation.Compile(typeof(SerialService).GetMethod(nameof(SendPayloadAsync), BridgeCodePreparation.Instance));
        BridgeCodePreparation.Compile(typeof(SerialService).GetMethod(nameof(AdmitSerialOperation), BridgeCodePreparation.Instance));
    }

    internal Func<byte[], CancellationToken, Task>? PrepareBridgeWriter()
    {
        var session = Volatile.Read(ref _currentReceiveSession);
        if (session?.Port is not Win32SerialTransport native) return null;
        var generation = session.Generation;
        native.PrepareWriter();
        return (bytes, token) => SendPayloadAsync(bytes, "", token, generation, echo: MockEcho.Bridge);
    }

    internal Task SendBridgeBytesAsync(byte[] payload, CancellationToken cancellationToken) =>
        SendPayloadAsync(payload, "", cancellationToken, echo: MockEcho.Bridge);

    private enum MockEcho { Line, Terminal, Bridge, Exclusive }

    private async Task SendPayloadAsync(byte[] payload, string mockResponse, CancellationToken cancellationToken,
        long? expectedSessionGeneration = null, ExclusiveSession? exclusiveSession = null, MockEcho echo = MockEcho.Line)
    {
        // Bind before either admission or physical-write contention: connection
        // teardown/reopen does not need the admission lock and may overtake us.
        var session = Volatile.Read(ref _currentReceiveSession);
        using var admission = AdmitSerialOperation(exclusiveSession, transmitting: true);
        if (expectedSessionGeneration.HasValue && session?.Generation != expectedSessionGeneration.Value)
            throw new InvalidOperationException("Transmission belongs to a previous serial connection.");
        // Physical requests are admitted to a bounded FIFO first. Its single
        // worker takes the driver gate, shared with framing/control changes.
        bool takeGate = session?.Port is null;
        if (takeGate) await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsConnected || session is null || !IsCurrentReceiveSession(session))
            {
                const string message = "Write failed: the original serial session is disconnected or has been replaced.";
                if (session is not null && IsCurrentReceiveSession(session) &&
                    ConnectionState != SerialConnectionState.Faulted)
                    ReportError(message, countConnectionError: false);
                throw new InvalidOperationException(message);
            }

            if (_tx.Held) throw new SerialTxBlockedException(_tx.Issue?.Message ?? "Incomplete TX.");
            var serialPort = session.Port;
            if (serialPort is null)
            {
                // Materialize echoes only for the simulated endpoint. In
                // particular a binary bridge write never needs a HEX string.
                var responseBytes = Encoding.UTF8.GetBytes(echo switch
                {
                    MockEcho.Terminal => Encoding.UTF8.GetString(payload),
                    MockEcho.Exclusive => Convert.ToHexString(payload),
                    MockEcho.Bridge => HexFormatter.Format(payload) + Environment.NewLine,
                    _ => mockResponse + Environment.NewLine
                });
                await PublishReceivedChunkAsync(session, ReceivedByteChunk.Capture(responseBytes), cancellationToken,
                    countReceived: false, terminalEcho: echo == MockEcho.Terminal);
                _tx.Record(session.Generation, new(payload.Length, null));
                NotifyTraffic(session);
                return;
            }

            try
            {
                using var writing = CancellationTokenSource.CreateLinkedTokenSource(session.CancellationToken, cancellationToken);
                await serialPort.WriteSessionAsync(payload, writing.Token,
                    new(cancellationToken, session.CancellationToken, session.LifetimeToken));
            }
            catch (SerialWriteInterruptedException ex) when (ex.InnerException is OperationCanceledException)
            {
                NotifyTxIssue(session, ex);
                if (!cancellationToken.IsCancellationRequested && IsCurrentReceiveSession(session) &&
                    ConnectionState == SerialConnectionState.Faulted)
                    throw new InvalidOperationException(LastError ?? ex.Message, ex);
                throw new OperationCanceledException(ex.Message, ex,
                    cancellationToken.IsCancellationRequested ? cancellationToken : session.CancellationToken);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested &&
                IsCurrentReceiveSession(session) && ConnectionState == SerialConnectionState.Faulted)
            {
                // A receive fault cancels linked TX too. Preserve the device
                // failure instead of reporting that the caller canceled it.
                throw new InvalidOperationException(LastError ?? "Serial device disconnected during TX.", ex);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SerialTxBlockedException) { throw; }
            catch (Exception ex) when (ex is SerialQueueFullException or SerialQueueExpiredException or SerialWriteTimeoutException)
            {
                NotifyTxIssue(session, ex);
                throw;
            }
            catch (Exception ex)
            {
                var message = $"Serial write failed: {ex.Message}";
                if (IsCurrentReceiveSession(session))
                {
                    ReportError(message, countConnectionError: true, state: SerialConnectionState.Faulted);
                    session.RequestStop();
                    session.Channel.Writer.TryComplete();
                }

                _ = StartPortCloseAfterWriteIdle(
                    session,
                    WaitForWriteIdleAsync());
                throw new InvalidOperationException(message, ex);
            }

            if (_tx.TakeRecovery(session.Generation)) RaiseStatusChanged();
            else NotifyTraffic(session);
        }
        finally
        {
            if (takeGate) _writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _lifecycleGate.WaitAsync(CancellationToken.None);
        try
        {
            await StopCurrentConnectionAsync(CancellationToken.None, publishDisconnected: true);
        }
        finally
        {
            // Already-admitted operations and late driver retirement can still
            // use both managed gates. Disposal must not strand their waiters.
            _lifecycleGate.Release();
        }
    }

    public void ConfigureMockStress(
        int linesPerSecond,
        int burstSize,
        bool injectEvents,
        bool injectInvalidBytes,
        MockGeneratorPattern pattern)
    {
        Volatile.Write(ref _mockStressLinesPerSecond, Math.Clamp(linesPerSecond, 1, 10_000));
        Volatile.Write(ref _mockStressBurstSize, Math.Clamp(burstSize, 1, 1_000));
        Volatile.Write(ref _mockStressInjectEvents, injectEvents);
        Volatile.Write(ref _mockStressInjectInvalidBytes, injectInvalidBytes);
        Volatile.Write(ref _mockGeneratorPattern, (int)NormalizeMockGeneratorPattern(pattern));
        RaiseStatusChanged();
    }

    public void StartMockStress()
    {
        if (!IsCurrentMockConnection())
        {
            ReportError("Mock stress start ignored: connect to MOCK first.", countConnectionError: false);
            return;
        }

        Volatile.Write(ref _mockStressRunning, true);
        RaiseStatusChanged();
    }

    public void StopMockStress()
    {
        Volatile.Write(ref _mockStressRunning, false);
        RaiseStatusChanged();
    }

    public void ResetMockStressCounters()
    {
        Interlocked.Exchange(ref _mockGeneratedLineCount, 0);
        Interlocked.Exchange(ref _mockLastGeneratedSequence, 0);
        Interlocked.Exchange(ref _mockNoNewlineEmittedBytes, 0);
        RaiseStatusChanged();
    }

    public async Task SendMockCrlfAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        if (!IsCurrentMockConnection())
        {
            ReportError("Mock CRLF ignored: connect to MOCK first.", countConnectionError: false);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes("\r\n");
        var session = Volatile.Read(ref _currentReceiveSession)
            ?? throw new InvalidOperationException("Mock receive session is unavailable.");
        await PublishReceivedBytesAsync(session, bytes, cancellationToken, countReceived: true);
    }

    private async Task StopCurrentConnectionAsync(CancellationToken cancellationToken, bool publishDisconnected)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureNoPendingReceiveTeardownAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var session = TakeCurrentReceiveSession();
        if (session is null)
        {
            if (publishDisconnected && ConnectionState != SerialConnectionState.Disconnected)
            {
                SetConnectionState(SerialConnectionState.Disconnected);
            }

            return;
        }

        SetConnectionState(SerialConnectionState.Disconnecting);
        Volatile.Write(ref _appliedBaudRate, 0);
        Volatile.Write(ref _appliedReceiveIdleTimeoutMs, 0);
        Volatile.Write(ref _usesNativeReceiveIdleTimeout, 0);
        Volatile.Write(ref _rawBridge, null);
        StopMockStress();

        session.RequestStop();
        var writeIdleTask = WaitForWriteIdleAsync();
        var portCloseTask = StartPortCloseAfterWriteIdle(session, writeIdleTask);
        var teardownTask = Task.WhenAll(
            portCloseTask,
            ObserveStopCallbacksAsync(session),
            session.Worker ?? Task.CompletedTask,
            session.ControlLines?.Worker ?? Task.CompletedTask);

        bool completed;
        try { completed = await WaitForTeardownAsync(teardownTask, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Native Close/Dispose may ignore cancellation. Keep ownership and
            // prevent reconnect until it really exits, but release this caller.
            DeferReceiveTeardown(session, teardownTask);
            throw;
        }
        if (!completed)
        {
            SetFaultedConnection("Serial disconnect timed out; the previous session is still shutting down.");
            DeferReceiveTeardown(session, teardownTask);
            return;
        }

        CompleteReceiveSession(session);

        if (publishDisconnected)
        {
            SetConnectionState(SerialConnectionState.Disconnected);
        }
    }

    private async Task EnsureNoPendingReceiveTeardownAsync(CancellationToken cancellationToken = default)
    {
        var pending = Volatile.Read(ref _pendingReceiveTeardown);
        if (pending is null)
        {
            return;
        }

        if (!await WaitForTeardownAsync(pending, cancellationToken))
        {
            SetFaultedConnection("Previous serial session is still shutting down.");
            throw new InvalidOperationException("Previous serial session is still shutting down.");
        }

        _ = Interlocked.CompareExchange(ref _pendingReceiveTeardown, null, pending);
    }

    private async Task CleanupFailedReceiveSessionAsync(
        ReceiveSession session,
        ISerialTransport? serialPort,
        Task? openTask,
        CancellationToken cancellationToken)
    {
        var teardownTask = Task.WhenAll(StartPortCloseAfterOpen(session, serialPort, openTask),
            ObserveStopCallbacksAsync(session));
        // An open that outlived its deadline must not add another ten-second
        // cleanup wait. Closing concurrently with Open is unsafe for drivers.
        if (!teardownTask.IsCompleted && (cancellationToken.IsCancellationRequested || openTask is { IsCompleted: false }))
        {
            DeferReceiveTeardown(session, teardownTask);
            return;
        }
        try
        {
            if (await WaitForTeardownAsync(teardownTask, cancellationToken))
            {
                CompleteReceiveSession(session);
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DeferReceiveTeardown(session, teardownTask);
            return;
        }

        DeferReceiveTeardown(session, teardownTask);
    }

    private void DeferReceiveTeardown(ReceiveSession session, Task teardownTask)
    {
        Volatile.Write(ref _pendingReceiveTeardown, teardownTask);
        _ = FinishTimedOutReceiveTeardownAsync(session, teardownTask);
    }

    private async Task FinishTimedOutReceiveTeardownAsync(ReceiveSession session, Task teardownTask)
    {
        try
        {
            await teardownTask.ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            CompleteReceiveSession(session);
            _ = Interlocked.CompareExchange(ref _pendingReceiveTeardown, null, teardownTask);
            if (!_disposed)
            {
                SetDisconnectedIfStillRetired(session);
            }
        }
    }

    private void SetDisconnectedIfStillRetired(ReceiveSession session)
    {
        // Reconnect can start as soon as the driver close completes. Check
        // ownership under the same lock that publishes the new connection.
        lock (_stateGate)
        {
            if (Volatile.Read(ref _currentReceiveSession) is not null ||
                Interlocked.Read(ref _receiveGeneration) != session.Generation) return;
            _connectionState = SerialConnectionState.Disconnected;
        }
        RaiseStatusChanged();
    }

    private Task StartPortClose(ISerialTransport? serialPort)
    {
        return serialPort is null
            ? Task.CompletedTask
            : Task.Run(() => SafeCloseAndDispose(serialPort));
    }

    private Task StartPortCloseAfterOpen(
        ReceiveSession session,
        ISerialTransport? serialPort,
        Task? openTask)
    {
        return session.StartPortRetirement(() => CloseAfterOpenAsync(serialPort, openTask));
    }

    private Task StartPortCloseAfterWriteIdle(
        ReceiveSession session,
        Task writeIdleTask)
    {
        return session.StartPortRetirement(() => CloseAfterWriteIdleAsync(session, writeIdleTask));
    }

    private async Task CloseAfterOpenAsync(
        ISerialTransport? serialPort,
        Task? openTask)
    {
        if (openTask is not null)
        {
            try
            {
                await openTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await StartPortClose(serialPort).ConfigureAwait(false);
    }

    private async Task CloseAfterWriteIdleAsync(
        ReceiveSession session,
        Task writeIdleTask)
    {
        await writeIdleTask.ConfigureAwait(false);
        if (session.ControlLineChangeTask is { } change)
        {
            try { await change.ConfigureAwait(false); }
            catch (Exception) { } // Its caller reports the update/rollback error.
        }
        if (session.ControlLines is { } control)
            await control.Worker.ConfigureAwait(false);
        await StartPortClose(session.Port).ConfigureAwait(false);
    }

    private async Task EnsureConnectedAfterStartupAsync(ReceiveSession session, CancellationToken cancellationToken)
    {
        bool ready, releasedHold;
        lock (_stateGate)
        {
            // Status observers and control-line startup may have canceled
            // the connection since the first Connected notification.
            ready = IsCurrentReceiveSession(session) && _connectionState == SerialConnectionState.Connected &&
                !cancellationToken.IsCancellationRequested && !session.CancellationToken.IsCancellationRequested;
            releasedHold = ready && _tx.Connected(session.Generation);
        }
        if (ready)
        {
            if (releasedHold) RaiseStatusChanged();
            return;
        }
        if (cancellationToken.IsCancellationRequested)
        {
            await StopCurrentConnectionAsync(CancellationToken.None, publishDisconnected: true);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var message = LastError ?? "Serial receive worker faulted during connection startup.";
        session.RequestStop();
        await StopCurrentConnectionAsync(cancellationToken, publishDisconnected: false);
        throw new InvalidOperationException(message);
    }

    private static async Task WaitForWriteIdleAsyncCore(SemaphoreSlim writeGate)
    {
        await writeGate.WaitAsync(CancellationToken.None);
        writeGate.Release();
    }

    private Task WaitForWriteIdleAsync()
    {
        return WaitForWriteIdleAsyncCore(_writeGate);
    }

    private static async Task<bool> WaitForTeardownAsync(Task teardownTask, CancellationToken cancellationToken = default)
    {
        try
        {
            await teardownTask.WaitAsync(ReceiveTeardownTimeout, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return true;
        }
    }

    private void CompleteReceiveSession(ReceiveSession session)
    {
        // The pipeline owns the reader and drains accepted RX after disconnect.
        session.Channel.Writer.TryComplete();
        session.Dispose();
    }

    private void SetFaultedConnection(string message)
    {
        ReportError(message, countConnectionError: true, state: SerialConnectionState.Faulted);
    }

    private void SetConnectedIfCurrentSession(ReceiveSession session)
    {
        var changed = false;
        lock (_stateGate)
        {
            if (ReferenceEquals(Volatile.Read(ref _currentReceiveSession), session) &&
                !session.CancellationToken.IsCancellationRequested &&
                _connectionState == SerialConnectionState.Connecting)
            {
                _tx.Connected(session.Generation, releaseHold: false);
                _connectionState = SerialConnectionState.Connected;
                _lastError = null;
                changed = true;
            }
        }

        if (changed) RaiseStatusChanged();
    }

    private void OnSessionCanceled(ReceiveSession session)
    {
        lock (_stateGate)
        {
            // Explicit disconnect detaches first. A fault keeps its diagnostic
            // state so automatic reconnect and TX hold can make their decision.
            if (!IsCurrentReceiveSession(session) || _connectionState != SerialConnectionState.Connected) return;
            _connectionState = SerialConnectionState.Disconnecting;
        }

        // Do not wait for an RX/TX worker inside its cancellation callback.
        _ = Task.Run(async () =>
        {
            try
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_disposed && IsCurrentReceiveSession(session) && ConnectionState == SerialConnectionState.Disconnecting)
                        await StopCurrentConnectionAsync(CancellationToken.None, publishDisconnected: true).ConfigureAwait(false);
                }
                finally { _lifecycleGate.Release(); }
            }
            catch (ObjectDisposedException) when (_disposed) { }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("SerialService.SessionCancellation", ex); }
        });
    }

    private async Task ObserveStopCallbacksAsync(ReceiveSession session)
    {
        try { await session.StopCallbacks.ConfigureAwait(false); }
        catch (Exception ex)
        {
            // Preserve any original RX/TX fault and keep retiring the handle.
            SerialObservers.Raise(this, Error, $"Serial shutdown callback failed: {ex.Message}", nameof(Error));
            RuntimeDiagnostics.RecordError("SerialService.StopCallbacks", ex);
        }
    }

    private void ReadSerialPort(ReceiveSession session)
    {
        var serialPort = session.Port!;
        var cancellationToken = session.CancellationToken;
        NativeIntervalDelivery CreateDelivery() => new(read => DeliverInterval(session, read), cancellationToken);
        // Pay the worker startup cost before the first interval read.
        NativeIntervalDelivery? delivery = UsesNativeReceiveIdleTimeout ? CreateDelivery() : null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var completion = serialPort.ReadNativeCompletion(delivery?.ReadToken ?? cancellationToken);
                if (completion.BoundarySuppressedByLineError)
                {
                    Interlocked.Increment(ref _serialLineErrorBoundarySuppressionCount);
                }

                if (completion.Progress is not null && ExclusiveSessionOwner is null)
                {
                    // Only opt-in interval reads need to keep the driver idle
                    // timer armed during observer and parser backpressure.
                    delivery ??= CreateDelivery();
                    PostInterval(session, delivery, completion);
                    continue;
                }

                // Keep exclusive request/response observation synchronous.
                // Finish earlier publication first, in receive order.
                if (delivery is { } previous)
                {
                    delivery = null;
                    previous.Dispose();
                }
                PublishNative(session, completion, cancellationToken);
            }
        }
        finally
        {
            try { delivery?.Dispose(); }
            finally
            {
                // No next chunk can arrive after the producer and publisher
                // have both retired, including an aborted queue admission.
                session.LastInterval?.Abandon();
            }
        }
    }

    private void RunSerialReceiver(ReceiveSession session)
    {
        var cancellationToken = session.CancellationToken;
        try
        {
            ReadSerialPort(session);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested && IsCurrentReceiveSession(session))
            {
                ReportError($"Serial receive failed: {ex.Message}", countConnectionError: true, state: SerialConnectionState.Faulted);
            }
        }
        finally
        {
            var unexpectedStop = !cancellationToken.IsCancellationRequested && IsCurrentReceiveSession(session);
            // The RX wait handle can wake before Cancel has notified a
            // linked TX. Only CompleteReceiveSession may dispose the source
            // after RX, TX and control-line work have all retired.
            session.RequestStop();
            session.Channel.Writer.TryComplete();

            if (unexpectedStop)
            {
                _ = StartPortCloseAfterWriteIdle(
                    session,
                    WaitForWriteIdleAsync());
            }
        }
    }

    private async Task RunMockReceiverAsync(ReceiveSession session, SerialSettings settings)
    {
        var cancellationToken = session.CancellationToken;
        var counter = 0;
        var timedRandom = new Random(384_009_600);
        var timedGroup = 0;
        var timedPacketsInGroup = timedRandom.Next(2, 7);
        var timedPacketIndex = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!IsMockStressRunning)
                {
                    var bytes = Encoding.UTF8.GetBytes(CreateMockMessage(counter, settings));
                    await PublishReceivedBytesAsync(session, bytes, cancellationToken, countReceived: true);
                    counter++;
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                    continue;
                }

                var pattern = MockGeneratorPattern;
                if (pattern == MockGeneratorPattern.VisualHexPackets)
                {
                    timedPacketIndex++;
                    var bytes = CreateMockVisualPacket(
                        timedRandom,
                        timedGroup,
                        timedPacketIndex,
                        timedPacketsInGroup);
                    await PublishReceivedBytesAsync(session, bytes, cancellationToken, countReceived: true);

                    double timedDelayMilliseconds;
                    if (timedPacketIndex == timedPacketsInGroup)
                    {
                        timedGroup++;
                        timedPacketsInGroup = timedRandom.Next(2, 7);
                        timedPacketIndex = 0;
                        timedDelayMilliseconds = 25 + (timedRandom.NextDouble() * 15);
                    }
                    else
                    {
                        timedDelayMilliseconds = 3 + (timedRandom.NextDouble() * 2);
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(timedDelayMilliseconds), cancellationToken);
                    continue;
                }

                if (pattern is MockGeneratorPattern.NoNewlineZzz or MockGeneratorPattern.NoNewlineZzzBurst)
                {
                    var bytes = CreateMockNoNewlineChunk(pattern);
                    await PublishReceivedBytesAsync(session, bytes, cancellationToken, countReceived: true);
                    var delay = pattern == MockGeneratorPattern.NoNewlineZzzBurst
                        ? TimeSpan.FromMilliseconds(100)
                        : TimeSpan.FromMilliseconds(50);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                var stressBytes = CreateMockStressChunk();
                await PublishReceivedBytesAsync(session, stressBytes, cancellationToken, countReceived: true);

                var linesPerSecond = Math.Max(1, MockStressLinesPerSecond);
                var burstSize = Math.Max(1, MockStressBurstSize);
                var delayMilliseconds = Math.Max(1, (int)Math.Round(1000.0 * burstSize / linesPerSecond));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMilliseconds), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested && IsCurrentReceiveSession(session))
            {
                ReportError($"Mock serial receive failed: {ex.Message}", countConnectionError: false, state: SerialConnectionState.Faulted);
            }
        }
        finally
        {
            session.RequestStop();
            session.Channel.Writer.TryComplete();
        }
    }

    private byte[] CreateMockStressChunk()
    {
        var burstSize = Math.Max(1, MockStressBurstSize);
        using var stream = new MemoryStream(capacity: burstSize * 64);
        for (var i = 0; i < burstSize; i++)
        {
            var sequence = Interlocked.Increment(ref _mockLastGeneratedSequence);
            var line = CreateMockStressMessage(sequence);
            var lineBytes = Encoding.UTF8.GetBytes(line);
            stream.Write(lineBytes, 0, lineBytes.Length);

            if (MockStressInjectInvalidBytes && sequence % 97 == 0)
            {
                stream.WriteByte((byte)' ');
                stream.WriteByte(0xFF);
                stream.WriteByte(0xFE);
            }

            var newlineBytes = Encoding.UTF8.GetBytes(Environment.NewLine);
            stream.Write(newlineBytes, 0, newlineBytes.Length);

            Interlocked.Increment(ref _mockGeneratedLineCount);
        }

        return stream.ToArray();
    }

    private byte[] CreateMockNoNewlineChunk(MockGeneratorPattern pattern)
    {
        var sequence = Interlocked.Increment(ref _mockLastGeneratedSequence);
        var length = pattern == MockGeneratorPattern.NoNewlineZzzBurst
            ? 64 + (int)((sequence - 1) % 4) * 64
            : 1 + (int)((sequence - 1) % 3);
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)'z');
        Interlocked.Add(ref _mockNoNewlineEmittedBytes, length);
        return bytes;
    }

    private byte[] CreateMockVisualPacket(
        Random random,
        int group,
        int packetIndex,
        int packetsInGroup)
    {
        var sequence = Interlocked.Increment(ref _mockLastGeneratedSequence);
        var length = random.Next(24, 65);
        var packet = new byte[length];
        packet[0] = 0xAA;
        packet[1] = 0x55;
        packet[2] = packetIndex == 1
            ? (byte)0xF1
            : packetIndex == packetsInGroup
                ? (byte)0xF3
                : (byte)0xF2;
        packet[3] = (byte)(group >> 24);
        packet[4] = (byte)(group >> 16);
        packet[5] = (byte)(group >> 8);
        packet[6] = (byte)group;
        packet[7] = checked((byte)packetIndex);
        packet[8] = checked((byte)packetsInGroup);
        packet[9] = checked((byte)length);
        packet[10] = (byte)(sequence >> 24);
        packet[11] = (byte)(sequence >> 16);
        packet[12] = (byte)(sequence >> 8);
        packet[13] = (byte)sequence;
        packet.AsSpan(14, length - MockVisualPacketOverheadBytes)
            .Fill((byte)(0x40 + packetIndex));
        packet[^2] = 0x55;
        packet[^1] = 0xAA;
        Interlocked.Increment(ref _mockGeneratedLineCount);
        return packet;
    }

    internal static ISerialTransport CreateSerialPort(
        SerialSettings settings,
        SerialReceiveOptions receiveOptions, SemaphoreSlim? driverGate = null, SerialTxLedger? ledger = null,
        long generation = 0, SerialRxTiming? timing = null)
    {
        return new Win32SerialTransport(settings, receiveOptions, driverGate, ledger, generation, timing);
    }

    private void SetCurrentReceiveSession(ReceiveSession session)
    {
        Volatile.Write(ref _currentReceiveSession, session);
        session.FollowLifetime(OnSessionCanceled);
    }

    private ReceiveSession? TakeCurrentReceiveSession()
    {
        return Interlocked.Exchange(ref _currentReceiveSession, null);
    }

    private void ClearCurrentReceiveSession(ReceiveSession session)
    {
        Interlocked.CompareExchange(ref _currentReceiveSession, null, session);
    }

    private bool IsCurrentReceiveSession(ReceiveSession session)
    {
        return ReferenceEquals(Volatile.Read(ref _currentReceiveSession), session);
    }

    private bool IsCurrentMockConnection()
    {
        return IsConnected && Volatile.Read(ref _currentReceiveSession)?.IsMock == true;
    }

    private void AddReceivedChunk(ReceiveSession session, int byteCount)
    {
        Interlocked.Add(ref _receivedByteCount, byteCount);
        Interlocked.Increment(ref _receivedChunkCount);
        NotifyTraffic(session);
    }

    private void NotifyTraffic(ReceiveSession session)
    {
        // Counters remain exact. Only routine progress notifications are
        // coalesced. Connection, line errors and recovery still notify immediately.
        if (IsCurrentReceiveSession(session) && session.Notifications.TryNotify(System.Diagnostics.Stopwatch.GetTimestamp()))
            RaiseStatusChanged();
    }

    private void NotifyTxIssue(ReceiveSession session, Exception error)
    {
        // A newer success may already have cleared this transient error.
        if (!IsCurrentReceiveSession(session) || !ReferenceEquals(_tx.Issue, error)) return;
        SerialObservers.Raise(this, Error, error.Message, nameof(Error));
        RaiseStatusChanged();
    }

    private void OnSerialErrorReceived(ISerialTransport sender, SerialLineError error)
    {
        var session = Volatile.Read(ref _currentReceiveSession);
        if (session is null || !ReferenceEquals(session.Port, sender))
        {
            return;
        }

        // The driver cannot say how many bytes were lost. Keep the real
        // offsets and mark the next chunk in receive order for the parser.
        if ((error & SerialLineError.Overrun) != 0)
            Interlocked.Exchange(ref session.PendingOverrun, 1);
        _serialErrors.Record(
            error,
            DateTimeOffset.Now,
            ReceivedByteCount,
            ReceivedChunkCount);
        RaiseStatusChanged();
    }

    private void ResetSerialErrorCounters()
    {
        _serialErrors.Reset();
    }

    public void SetRawBridgePriorityEnabled(bool enabled)
    {
        lock (_transmitAdmissionGate)
        {
            if (enabled && _exclusiveSession is not null)
                throw new InvalidOperationException("Stop the exclusive serial session before starting a bridge.");
            // Do not replay queued observations to a replacement bridge.
            Volatile.Write(ref _rawBridge, enabled ? _rawBridge ?? new object() : null);
        }
        RaiseStatusChanged();
    }

    private void NotifyObservers(ReceiveSession session, ReceivedByteChunk chunk, long backlogSince = 0,
        in IntervalRead queued = default)
    {
        foreach (var entry in queued.Borrowed ?? _borrowed.Snapshot)
        {
            if (entry.Observer is not { } observer) continue;
            try { observer(session.Generation, chunk); }
            catch (Exception ex) { ReportError($"RX observer failed: {ex.Message}", countConnectionError: false); }
        }
        var observers = queued.Captures ?? _captures.Snapshot;
        var shared = observers.Length > 1 ? new ReceivedByteChunk.CaptureBuffer(chunk.Memory, observers.Length) : null;
        foreach (var entry in observers)
        {
            if (entry.Observer is not { } observer) continue;
            try { observer(session.Generation, chunk.Snapshot(backlogSince, shared)); }
            catch (Exception ex) { ReportError($"Capture RX observer failed: {ex.Message}", countConnectionError: false); }
        }
    }

    // The physical session has a single producer. No semaphore, async state
    // machine or extra chunk object is needed when the parser keeps up.
    private void PublishNative(ReceiveSession session, NativeReadCompletion read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrentReceiveSession(session)) return;
        PublishRental(session, RentNative(session, read), read.BacklogSince, token);
    }

    private static ReceivedByteChunk RentNative(ReceiveSession session, NativeReadCompletion read)
    {
        var chunk = ReceivedByteChunk.Rent(read.Bytes.Span, read.CompletedTimestamp,
            read.EndsAtNativeIdleBoundary, session.PublishedBytes, session.Buffers, read.Progress, read.FirstObserved, read.TxStart,
            followsOverrun: Interlocked.Exchange(ref session.PendingOverrun, 0) != 0,
            bufferedAt: read.BufferedAt, boundaryRisk: read.BoundaryRisk);
        if (read.BoundaryRisk != HexBoundaryRisk.None)
            session.Timing?.NoteHexRisk(read.BoundaryRisk, session.PublishedBytes, read.Bytes.Length);
        session.PublishedBytes += chunk.Length;
        return chunk;
    }

    // The next ReadFile can wait indefinitely. End the stack frame holding
    // subscriber references and the rental before returning to that wait.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void PostInterval(ReceiveSession session, NativeIntervalDelivery delivery, NativeReadCompletion read) =>
        delivery.Post(SnapshotInterval(RentNative(session, read), read.BacklogSince));

    internal IntervalRead SnapshotInterval(ReceivedByteChunk chunk, long backlogSince) =>
        new(chunk, backlogSince, _borrowed.Snapshot, _captures.Snapshot, Volatile.Read(ref _rawBridge));

    private void DeliverInterval(ReceiveSession session, IntervalRead read) =>
        PublishRental(session, read.Chunk, read.BacklogSince, session.CancellationToken, read);

    private void PublishRental(ReceiveSession session, ReceivedByteChunk chunk, long backlogSince,
        CancellationToken token, in IntervalRead queued = default)
    {
        int length = chunk.Length;
        var progress = chunk.Progress;
        bool accepted = false;
        try
        {
            // Drain admitted reads to this session's parser on shutdown, but
            // do not start more callbacks once it has been retired.
            if (queued.Chunk is null || (!token.IsCancellationRequested && IsCurrentReceiveSession(session)))
                NotifyObservers(session, chunk, backlogSince, queued);
            var bridge = Volatile.Read(ref _rawBridge) is { } active &&
                (queued.Chunk is null || ReferenceEquals(active, queued.Bridge) && !token.IsCancellationRequested);
            // Snapshot before transferring the rental. Make one non-blocking
            // parser offer before the peer can reply, then forward regardless
            // of log capacity. The raw path never waits on a parser or file.
            var raw = bridge ? new BridgeRxChunk(chunk.Bytes, chunk.ReceivedTimestamp,
                chunk.EndsAtNativeIdleBoundary, AppliedReceiveIdleTimeoutMs)
            {
                GroupTimestamp = chunk.GroupTimestamp,
                Progress = chunk.Progress
            } : null;
            accepted = session.Channel.Writer.TryWrite(chunk);
            if (raw is not null) PublishRawBytesReceived(raw);
            if (!accepted && bridge)
            {
                Interlocked.Add(ref _bridgePriorityDroppedPipelineByteCount, length);
                Interlocked.Increment(ref _bridgePriorityDroppedPipelineChunkCount);
                RaiseStatusChanged();
            }
            else if (!accepted)
            {
                session.Channel.Writer.WriteAsync(chunk, token).AsTask().GetAwaiter().GetResult();
                accepted = true;
            }
            AddReceivedChunk(session, length);
        }
        finally
        {
            if (progress is not null)
            {
                // Only the previous marker points at the omitted read.
                // The producer can already be collecting a later interval.
                if (!accepted) session.LastInterval?.Abandon();
                session.LastInterval = accepted ? progress : null;
            }
            if (!accepted) chunk.Dispose();
        }
    }

    private async ValueTask PublishReceivedBytesAsync(
        ReceiveSession session,
        byte[] bytes,
        CancellationToken cancellationToken,
        bool countReceived)
    {
        await PublishReceivedChunkAsync(
            session,
            ReceivedByteChunk.Capture(bytes),
            cancellationToken,
            countReceived,
            terminalEcho: false);
    }

    private async ValueTask PublishReceivedChunkAsync(
        ReceiveSession session,
        ReceivedByteChunk receivedChunk,
        CancellationToken cancellationToken,
        bool countReceived,
        bool terminalEcho)
    {
        if (!IsCurrentReceiveSession(session))
        {
            return;
        }

        var sessionCancellation = session.CancellationToken;
        using var linkedCancellation = cancellationToken.CanBeCanceled && cancellationToken != sessionCancellation
            ? CancellationTokenSource.CreateLinkedTokenSource(sessionCancellation, cancellationToken)
            : null;
        var waitToken = linkedCancellation?.Token ?? sessionCancellation;

        await session.PublishGate.WaitAsync(waitToken);
        try
        {
            // The gate can open before a delayed callback cancels the linked wait.
            cancellationToken.ThrowIfCancellationRequested();
            sessionCancellation.ThrowIfCancellationRequested();
            session.LifetimeToken.ThrowIfCancellationRequested();

            var bytes = receivedChunk.Bytes;
            var streamOffset = session.PublishedBytes;
            session.PublishedBytes += bytes.LongLength;
            // Publish in every receive mode, before parser/bridge routing. An
            // observer must only offer to its own bounded queue.
            NotifyObservers(session, receivedChunk);
            // Offering the echo to the console can itself stop the input
            // session. Once observed, the echo belongs to RX. Disconnect can
            // still release a publisher waiting for bounded parser capacity.
            var parserToken = terminalEcho ? sessionCancellation : waitToken;
            var bridgePriority = IsRawBridgePriorityEnabled;
            // Native completions already fit in one read buffer. A large mock
            // echo can exceed it; keep the original observation for raw consumers.
            var offset = 0;
            do
            {
                var length = Math.Min(SerialReadBufferBytes, bytes.Length - offset);
                var end = offset + length;
                var segment = length == bytes.Length ? bytes : bytes[offset..end];
                var parserChunk = new ReceivedByteChunk(segment, receivedChunk.ReceivedTimestamp,
                    end == bytes.Length && receivedChunk.EndsAtNativeIdleBoundary, streamOffset + offset, receivedChunk.ReceivedAt);
                if (bridgePriority)
                {
                    if (!session.Channel.Writer.TryWrite(parserChunk))
                    {
                        Interlocked.Add(ref _bridgePriorityDroppedPipelineByteCount, length);
                        Interlocked.Increment(ref _bridgePriorityDroppedPipelineChunkCount);
                        RaiseStatusChanged();
                    }
                }
                else
                {
                    await session.Channel.Writer.WriteAsync(parserChunk, parserToken);
                }
                offset = end;
            } while (offset < bytes.Length);

            if (bridgePriority)
            {
                PublishRawBytesReceived(new BridgeRxChunk(
                    bytes,
                    receivedChunk.ReceivedTimestamp,
                    receivedChunk.EndsAtNativeIdleBoundary,
                    AppliedReceiveIdleTimeoutMs));
            }

            if (countReceived)
            {
                AddReceivedChunk(session, bytes.Length);
            }
        }
        finally
        {
            session.PublishGate.Release();
        }
    }

    private void PublishRawBytesReceived(BridgeRxChunk chunk)
    {
        var handlers = RawBytesReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(chunk);
            }
            catch (Exception ex)
            {
                ReportError($"Raw RX observer failed: {ex.Message}", countConnectionError: false);
            }
        }
    }

    private void ReportError(string message, bool countConnectionError, SerialConnectionState? state = null)
    {
        if (countConnectionError)
        {
            Interlocked.Increment(ref _connectionErrorCount);
        }

        lock (_stateGate)
        {
            _lastError = message;
            if (state.HasValue)
            {
                _connectionState = state.Value;
            }
        }

        SerialObservers.Raise(this, Error, message, nameof(Error));
        RaiseStatusChanged();
    }

    private void SetConnectionState(SerialConnectionState state, bool clearLastError = false)
    {
        lock (_stateGate)
        {
            _connectionState = state;
            if (clearLastError)
            {
                _lastError = null;
            }
        }

        RaiseStatusChanged();
    }

    private void RaiseStatusChanged()
    {
        SerialObservers.Status(this, StatusChanged);
    }

    private void SafeCloseAndDispose(ISerialTransport? serialPort)
    {
        if (serialPort is null)
        {
            return;
        }

        try
        {
            serialPort.Close();
        }
        catch
        {
        }

        SafeDispose(serialPort);
    }

    private void SafeDispose(ISerialTransport? serialPort)
    {
        if (serialPort is null)
        {
            return;
        }

        try
        {
            serialPort.LineError -= OnSerialErrorReceived;
        }
        catch
        {
        }

        try
        {
            serialPort.Dispose();
        }
        catch
        {
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static string CreateMockMessage(int counter, SerialSettings settings)
    {
        var text = counter switch
        {
            var value when value > 0 && value % 29 == 0 => $"ERROR simulated fault #{counter}",
            var value when value > 0 && value % 11 == 0 => $"WARN mock threshold reached #{counter}",
            _ => $"INFO mock serial sample #{counter} on {settings.PortName} at {settings.BaudRate}"
        };

        return text + Environment.NewLine;
    }

    private string CreateMockStressMessage(long sequence)
    {
        var level = "INFO";
        var message = "mock serial sample";
        if (MockStressInjectEvents)
        {
            if (sequence % 101 == 0)
            {
                level = "ERROR";
                message = "simulated fault";
            }
            else if (sequence % 53 == 0)
            {
                level = "FAULT";
                message = "mock bus fault";
            }
            else if (sequence % 17 == 0)
            {
                level = "WARN";
                message = "mock threshold reached";
            }
        }

        return $"{sequence:D6} {level} {message}";
    }

    private static bool IsMockPort(string portName)
    {
        return string.Equals(portName, "MOCK", StringComparison.OrdinalIgnoreCase);
    }

    private static MockGeneratorPattern NormalizeMockGeneratorPattern(MockGeneratorPattern pattern)
    {
        return Enum.IsDefined(pattern)
            ? pattern
            : MockGeneratorPattern.NormalLines;
    }

    private static Channel<ReceivedByteChunk> CreateChannel(SerialRxTiming? timing = null) =>
        new ByteBoundedChannel<ReceivedByteChunk>(4096, 16L * 1024 * 1024, chunk => chunk.Capacity,
            timing is null ? null : timing.Dequeued, dedicatedReadWakeup: timing is not null);

    private static Channel<ReceivedByteChunk> CreateCompletedChannel()
    {
        var channel = CreateChannel();
        channel.Writer.TryComplete();
        return channel;
    }

    private sealed class ReceiveSession : IDisposable
    {
        // Serial RX and mock TX echo can publish concurrently. Serialize parser
        // offsets with admission, without holding a monitor across channel waits.
        public SemaphoreSlim PublishGate { get; } = new(1, 1);
        // At most eight reusable buffers per power-of-two bucket (<1 MiB
        // total retained). Disconnect releases the pool with the session.
        public System.Buffers.ArrayPool<byte>? Buffers { get; }
        public long PublishedBytes { get; set; }
        public NativeReadProgress? LastInterval { get; set; }
        public int PendingOverrun;
        public SerialRxTiming? Timing { get; }
        public TrafficNotifications Notifications { get; } = new();
        private readonly CancellationTokenSource _cancellation = new();
        private CancellationTokenRegistration _lifetimeRegistration;
        private readonly object _portLifecycleGate = new();
        private Task? _portRetirementTask;
        private Task? _stopCallbacks;
        public Task StopCallbacks => _stopCallbacks ?? Task.CompletedTask;
        private int _disposed;

        public ReceiveSession(long generation, bool isMock, CancellationToken lifetimeToken)
        {
            Generation = generation;
            IsMock = isMock;
            if (!isMock) Buffers = System.Buffers.ArrayPool<byte>.Create(64 * 1024, 8);
            if (!isMock) Timing = new SerialRxTiming();
            Channel = CreateChannel(Timing);
            LifetimeToken = lifetimeToken;
            CancellationToken = _cancellation.Token;
        }

        public void FollowLifetime(Action<ReceiveSession> canceled)
        {
            // A linked CTS would execute every session callback inline on
            // the lifetime owner. Both stop paths must join the same task.
            _lifetimeRegistration = LifetimeToken.UnsafeRegister(_ =>
            {
                RequestStop();
                canceled(this);
            }, null);
        }

        public long Generation { get; }

        public bool IsMock { get; }

        public Channel<ReceivedByteChunk> Channel { get; }

        public CancellationToken LifetimeToken { get; }
        public CancellationToken CancellationToken { get; }

        public ISerialTransport? Port { get; set; }

        public Task? Worker { get; set; }

        public SerialControlLineRuntime? ControlLines { get; set; }

        public Task? ControlLineChangeTask { get; set; }

        public SerialChangeGuard NewChange(CancellationToken caller) =>
            new(caller, CancellationToken, LifetimeToken, ConfigurationTimeout);

        public Task StartPortRetirement(Func<Task> retirementFactory)
        {
            lock (_portLifecycleGate)
            {
                return _portRetirementTask ??= retirementFactory();
            }
        }

        public void RequestStop()
        {
            // Mark the token immediately, but never run arbitrary linked
            // callbacks on the caller (often the UI or RX thread). A second
            // cancellation must still join the first callback pass.
            lock (_portLifecycleGate)
            {
                if (Volatile.Read(ref _disposed) == 0)
                    _stopCallbacks ??= _cancellation.CancelAsync();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Channel.Writer.TryComplete();
            // The lifetime callback only signals stop and checks ownership.
            // Never synchronously wait for it while holding the lifecycle gate.
            _lifetimeRegistration.Unregister();
            _cancellation.Dispose();
        }
    }
}
