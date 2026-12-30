using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed class FileLogWriter : IFileLogWriter
{
    private const int QueueCapacity = 100_000;
    private const long QueueByteCapacity = 64L * 1024 * 1024;
    private const int FlushLineInterval = 100;
    private const long FlushByteInterval = 1024 * 1024;
    private const int MaximumRecoveryAttempts = 3;
    private const int MaximumLateOperationCount = 4;
    private static readonly TimeSpan DefaultFileIoTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FlushTimeInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FlushCheckInterval = TimeSpan.FromMilliseconds(100);

    private readonly Func<string, FileMode, Stream> _streamFactory;
    private readonly TimeSpan _fileIoTimeout;
    private readonly TimeSpan _shutdownTimeout;
    private readonly long _queueByteCapacity;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly object _queueGate = new();
    private readonly object _lateOperationGate = new();
    private readonly HashSet<StreamWriter> _lateWriters = new();
    private readonly HashSet<Task> _lateOperations = new();
    private Channel<FileLogWriteRequest> _queue = CreateQueue();
    private CancellationTokenSource? _writerCancellation;
    private Task? _writerTask;
    private string _directory = CreateDefaultLogDirectory();
    private string? _currentLogFilePath;
    private string? _lastLogFilePath;
    private string? _lastFileError;
    private FileLogWriterState _state = FileLogWriterState.Stopped;
    private FileLogWriterFaultInfo? _lastFault;
    private long _acceptedLineCount;
    private long _durableLineCount;
    private long _durableByteCount;
    private long _uncertainLineCount;
    private long _abandonedLineCount;
    private long _fileErrorCount;
    private long _droppedLineCount;
    private long _lastDropReportTimestamp;
    private long _recoveryCount;
    private int _pendingRequestCount;
    private long _pendingByteCount;
    private long _startCount;
    private long _stopCount;
    private long _lifecycleErrorCount;
    private long _fileIoTimeoutCount;
    private long _maximumFileSizeBytes;
    private string _lastLifecycleAction = "File logging has not started.";
    private LogFileNamingSnapshot _logFileNaming = new(string.Empty, string.Empty);
    private string _logRunTimeText = string.Empty;
    private bool _rotationRequested;
    private volatile bool _disposed;

    public FileLogWriter(
        Func<string, FileMode, Stream>? streamFactory = null,
        TimeSpan? fileIoTimeout = null,
        TimeSpan? shutdownTimeout = null,
        long queueByteCapacity = QueueByteCapacity)
    {
        _streamFactory = streamFactory ?? OpenFileStream;
        _fileIoTimeout = ValidateTimeout(fileIoTimeout ?? DefaultFileIoTimeout, nameof(fileIoTimeout));
        _shutdownTimeout = ValidateTimeout(shutdownTimeout ?? DefaultShutdownTimeout, nameof(shutdownTimeout));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueByteCapacity);
        _queueByteCapacity = queueByteCapacity;
    }

    public event EventHandler<string>? Error;

    public event EventHandler? StatusChanged;

    public bool IsRunning => State is FileLogWriterState.Starting or FileLogWriterState.Running;

    public FileLogWriterState State
    {
        get
        {
            lock (_stateGate)
            {
                return _state;
            }
        }
    }

    public FileLogWriterFaultInfo? LastFault
    {
        get
        {
            lock (_stateGate)
            {
                return _lastFault;
            }
        }
    }

    public string LogDirectory
    {
        get
        {
            lock (_stateGate)
            {
                return _directory;
            }
        }
    }

    public string? CurrentLogFilePath
    {
        get
        {
            lock (_stateGate)
            {
                return _currentLogFilePath;
            }
        }
    }

    public string? LastLogFilePath
    {
        get
        {
            lock (_stateGate)
            {
                return _lastLogFilePath;
            }
        }
    }

    public string? LastFileError
    {
        get
        {
            lock (_stateGate)
            {
                return _lastFileError;
            }
        }
    }

    public long WrittenLineCount => DurableLineCount;

    public long AcceptedLineCount => Interlocked.Read(ref _acceptedLineCount);

    public long DurableLineCount => Interlocked.Read(ref _durableLineCount);

    public long WrittenByteCount => DurableByteCount;

    public long DurableByteCount => Interlocked.Read(ref _durableByteCount);

    public long UncertainLineCount => Interlocked.Read(ref _uncertainLineCount);

    public long AbandonedLineCount => Interlocked.Read(ref _abandonedLineCount);

    public long FileErrorCount => Interlocked.Read(ref _fileErrorCount);

    public long DroppedLineCount => Interlocked.Read(ref _droppedLineCount);

    public long RecoveryCount => Interlocked.Read(ref _recoveryCount);

    public int PendingRequestCount => Volatile.Read(ref _pendingRequestCount);

    public long StartCount => Interlocked.Read(ref _startCount);

    public long StopCount => Interlocked.Read(ref _stopCount);

    public long LifecycleErrorCount => Interlocked.Read(ref _lifecycleErrorCount);

    public long FileIoTimeoutCount => Interlocked.Read(ref _fileIoTimeoutCount);

    public int PendingLateOperationCount
    {
        get
        {
            lock (_lateOperationGate)
            {
                return _lateOperations.Count;
            }
        }
    }

    public string LastLifecycleAction
    {
        get
        {
            lock (_stateGate)
            {
                return _lastLifecycleAction;
            }
        }
    }

    public long MaximumFileSizeBytes
    {
        get => Interlocked.Read(ref _maximumFileSizeBytes);
        set => Interlocked.Exchange(ref _maximumFileSizeBytes, Math.Max(0, value));
    }

    public void UpdateLogFileName(string? exactLogFileName, bool requestNewFile, string? defaultFileNamePrefix = null)
    {
        var normalizedLogFileName = LogFileNamePolicy.Validate(exactLogFileName);
        var naming = new LogFileNamingSnapshot(normalizedLogFileName, defaultFileNamePrefix ?? string.Empty);

        if (requestNewFile && TryQueueNamingChange(naming))
        {
            SetLifecycleAction(string.IsNullOrWhiteSpace(normalizedLogFileName)
                ? "Log file name cleared; creating a new timestamped log."
                : $"Log file name active: {normalizedLogFileName}");
            return;
        }

        lock (_stateGate)
        {
            _logFileNaming = naming;
            if (requestNewFile && IsRunning)
            {
                _rotationRequested = true;
                _lastLifecycleAction = string.IsNullOrWhiteSpace(normalizedLogFileName)
                    ? "Log file name cleared; creating a new timestamped log."
                    : $"Log file name active: {normalizedLogFileName}";
            }
        }

        RaiseStatusChanged();
    }

    public async Task StartAsync(string directory, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();

            if (_writerTask is not null)
            {
                if (!_writerTask.IsCompleted)
                {
                    SetLifecycleAction("Start ignored: file logging is already running.");
                    return;
                }

                await StopWriterCoreAsync(CancellationToken.None, preserveFault: false);
            }

            var targetDirectory = string.IsNullOrWhiteSpace(directory)
                ? CreateDefaultLogDirectory()
                : directory;
            var naming = GetLogFileNamingSnapshot();
            await RunBlockingFileOperationAsync(
                () =>
                {
                    Directory.CreateDirectory(targetDirectory);
                    if (!string.IsNullOrWhiteSpace(naming.LogFileName))
                    {
                        var explicitPath = Path.Combine(targetDirectory, naming.LogFileName);
                        if (File.Exists(explicitPath) || Directory.Exists(explicitPath))
                        {
                            throw new IOException($"Log file already exists: {explicitPath}");
                        }
                    }
                },
                "directory setup",
                cancellationToken);

            var openedAt = DateTimeOffset.Now;
            lock (_stateGate)
            {
                _directory = targetDirectory;
                _logRunTimeText = openedAt.LocalDateTime.ToString("HHmmss");
                _lastFault = null;
                _lastFileError = null;
            }

            SetCurrentLogFilePath(null);
            var openCompletion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_queueGate)
            {
                _queue = CreateQueue();
                Volatile.Write(ref _pendingRequestCount, 0);
                Interlocked.Exchange(ref _pendingByteCount, 0);
                if (!_queue.Writer.TryWrite(FileLogWriteRequest.ForOpen(openedAt, openCompletion)))
                {
                    throw new InvalidOperationException("Could not queue the initial serial log file open request.");
                }

                Interlocked.Increment(ref _pendingRequestCount);
            }

            // The start command's token must not cancel an already running capture.
            _writerCancellation = new CancellationTokenSource();
            Interlocked.Increment(ref _startCount);
            SetLifecycleAction($"Starting file logging: {targetDirectory}", raiseStatusChanged: false);
            SetState(FileLogWriterState.Starting);
            _writerTask = Task.Run(() => ProcessAsync(_writerCancellation.Token), CancellationToken.None);

            // File open has its own timeout and late-operation cleanup.
            try
            {
                await openCompletion.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The writer may still report an open error after the caller stopped waiting.
                TrackLateTask(openCompletion.Task);
                throw;
            }
            if (State == FileLogWriterState.Starting)
            {
                SetState(FileLogWriterState.Running);
            }
        }
        catch (OperationCanceledException)
        {
            _writerCancellation?.Cancel();
            await StopWriterCoreAsync(CancellationToken.None, preserveFault: true);
            throw;
        }
        catch (Exception ex)
        {
            if (State != FileLogWriterState.Faulted)
            {
                SetFault(ex, ClassifyFault(ex));
            }

            RecordLifecycleError($"File logging start failed: {ex.Message}");
            await StopWriterCoreAsync(CancellationToken.None, preserveFault: true);
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public bool TryEnqueue(LogLine line)
    {
        var state = State;
        if (state is not (FileLogWriterState.Starting or FileLogWriterState.Running))
        {
            if (state == FileLogWriterState.Faulted)
            {
                RecordDroppedLine("File log writer is faulted");
            }

            return false;
        }

        var request = FileLogWriteRequest.ForLine(line);
        var queued = false;
        lock (_queueGate)
        {
            // Recheck after acquiring the gate: stop/fault may have closed admission.
            if (State is not (FileLogWriterState.Starting or FileLogWriterState.Running))
            {
                return false;
            }

            if (Volatile.Read(ref _pendingRequestCount) < QueueCapacity &&
                Interlocked.Read(ref _pendingByteCount) + request.ByteCount <= _queueByteCapacity &&
                _queue.Writer.TryWrite(request))
            {
                Interlocked.Increment(ref _pendingRequestCount);
                Interlocked.Add(ref _pendingByteCount, request.ByteCount);
                Interlocked.Increment(ref _acceptedLineCount);
                queued = true;
            }
        }

        if (!queued)
        {
            RecordDroppedLine("File log queue is full");
            SetFault(new IOException("File log queue capacity exceeded; capture is incomplete. Restart logging after checking storage throughput."),
                FileLogWriterFaultCategory.Unexpected);
            _queue.Writer.TryComplete();
        }

        return queued;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_disposed && _writerTask is null)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await StopWriterCoreAsync(cancellationToken, preserveFault: false);
        }
        finally
        {
            _lifecycleGate.Release();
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
            await StopWriterCoreAsync(CancellationToken.None, preserveFault: false);
        }
        finally
        {
            // A final status notification can queue more StopAsync calls.
            // Leave the managed gate usable until every waiter has returned.
            _lifecycleGate.Release();
        }
    }

    private async Task StopWriterCoreAsync(CancellationToken cancellationToken, bool preserveFault)
    {
        var writerTask = _writerTask;
        if (writerTask is null)
        {
            if (!preserveFault)
            {
                SetState(FileLogWriterState.Stopped);
            }

            SetLifecycleAction("Stop ignored: file logging is not running.");
            return;
        }

        if (State != FileLogWriterState.Faulted)
        {
            SetLifecycleAction("Stopping file logging.");
            SetState(FileLogWriterState.Stopping);
        }

        _queue.Writer.TryComplete();
        var cancellationRequested = false;
        var stopped = false;
        try
        {
            await writerTask.WaitAsync(_shutdownTimeout, cancellationToken);
            stopped = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationRequested = true;
            _writerCancellation?.Cancel();
            stopped = await WaitForWriterCompletionAsync(writerTask);
        }
        catch (TimeoutException)
        {
            _writerCancellation?.Cancel();
            stopped = await WaitForWriterCompletionAsync(writerTask);
            if (!stopped)
            {
                SetFault(
                    new TimeoutException($"File writer did not stop within {_shutdownTimeout}."),
                    FileLogWriterFaultCategory.RetryableIo);
                SetLifecycleAction("File writer stop timed out; the writer remains quarantined.");
                return;
            }
        }

        if (!stopped)
        {
            return;
        }

        _writerCancellation?.Dispose();
        _writerCancellation = null;
        _writerTask = null;
        Interlocked.Increment(ref _stopCount);
        if (!preserveFault && State != FileLogWriterState.Faulted)
        {
            SetState(FileLogWriterState.Stopped);
        }

        SetLifecycleAction("Stopped file logging.", raiseStatusChanged: false);
        RaiseStatusChanged();

        if (cancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private async Task<bool> WaitForWriterCompletionAsync(Task writerTask)
    {
        try
        {
            await writerTask.WaitAsync(_shutdownTimeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private async Task ProcessAsync(CancellationToken cancellationToken)
    {
        StreamWriter? writer = null;
        // Every segment belongs to the first path actually claimed, including its
        // collision suffix. Different tabs can rotate in a different order.
        var firstPath = string.Empty;
        var currentLogIdentity = string.Empty;
        var currentSizeBytes = 0L;
        var rotationIndex = 0;
        var batch = new List<FileRecord>(FlushLineInterval);
        var batchBytes = 0L;
        long? batchStartedAt = null;

        async Task FlushBatchAsync()
        {
            if (batch.Count == 0)
            {
                return;
            }

            // Snapshot ownership is essential: a timed-out operation can finish
            // after the worker clears its batch. Schedule once per batch, not line.
            await WriteBatchAsync(writer!, batch.ToArray(), cancellationToken);
            Interlocked.Add(ref _durableLineCount, batch.Count);
            Interlocked.Add(ref _durableByteCount, batchBytes);
            batch.Clear();
            batchBytes = 0;
            batchStartedAt = null;
            RaiseStatusChanged();
        }

        async Task RecoverBatchAsync(Exception failure)
        {
            if (failure is FileIoTimeoutException || ClassifyFault(failure) == FileLogWriterFaultCategory.StorageFull)
            {
                throw failure;
            }

            if (batch.Count == 0 || writer is null)
            {
                throw failure;
            }

            var retryLines = batch.ToArray();
            var retryBytes = batchBytes;
            Interlocked.Add(ref _uncertainLineCount, retryLines.Length);
            ReportFileError($"File I/O failed; retrying {retryLines.Length:N0} accepted line(s): {failure.Message}");
            AbandonWriter(writer);
            writer = null;

            Exception? lastFailure = failure;
            for (var attempt = 0; attempt < MaximumRecoveryAttempts; attempt++)
            {
                try
                {
                    if (attempt > 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << (attempt - 1))), cancellationToken);
                    }

                    var nextRotationIndex = rotationIndex + 1;
                    var recovery = await CreateSegmentAsync(firstPath, nextRotationIndex, cancellationToken);
                    var recoveryWriter = recovery.Writer;
                    var recoveryPath = recovery.Path;
                    try
                    {
                        await WriteBatchAsync(recoveryWriter, retryLines, cancellationToken);
                    }
                    catch
                    {
                        AbandonWriter(recoveryWriter);
                        throw;
                    }

                    writer = recoveryWriter;
                    rotationIndex = nextRotationIndex;
                    currentSizeBytes = retryBytes;
                    batch.Clear();
                    batchBytes = 0;
                    batchStartedAt = null;
                    Interlocked.Add(ref _durableLineCount, retryLines.Length);
                    Interlocked.Add(ref _durableByteCount, retryBytes);
                    Interlocked.Increment(ref _recoveryCount);
                    SetCurrentLogFilePath(recoveryPath);
                    SetLifecycleAction("Recovered file logging in a new segment.");
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (FileIoTimeoutException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastFailure = ex;
                }
            }

            batch.Clear();
            batchBytes = 0;
            batchStartedAt = null;
            Interlocked.Add(ref _abandonedLineCount, retryLines.Length);
            throw new IOException("File logging recovery failed after bounded retries.", lastFailure);
        }

        async Task FlushBatchWithRecoveryAsync()
        {
            if (batch.Count == 0)
            {
                return;
            }

            try
            {
                await FlushBatchAsync();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await RecoverBatchAsync(ex);
            }
        }

        async Task HandleRequestAsync(FileLogWriteRequest request)
        {
            if (request.Naming.HasValue)
            {
                ApplyLogFileNamingState(request.Naming.Value);
                await FlushBatchWithRecoveryAsync();
                await DisposeWriterAsync(writer, cancellationToken);
                writer = null;
                SetCurrentLogFilePath(null);
                firstPath = string.Empty;
                currentLogIdentity = string.Empty;
                currentSizeBytes = 0;
                rotationIndex = 0;
                return;
            }

            if (request.OpenCompletion is { } completion)
            {
                try
                {
                    var openNaming = GetLogFileNamingSnapshot();
                    var opened = await CreateInitialWriterAsync(request.Record.Timestamp, openNaming, cancellationToken);
                    writer = opened.Writer;
                    firstPath = opened.Path;
                    currentLogIdentity = CreateLogFileIdentity(openNaming);
                    currentSizeBytes = 0;
                    rotationIndex = 0;
                    SetCurrentLogFilePath(firstPath);
                    completion.TrySetResult(firstPath);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                    throw;
                }

                return;
            }

            var line = request.Record;

            var lineWasAddedToBatch = false;
            try
            {
                var naming = GetLogFileNamingSnapshot();
                var lineLogIdentity = CreateLogFileIdentity(naming);
                var rotationRequested = ConsumeRotationRequest();
                if (writer is null ||
                    rotationRequested ||
                    !string.Equals(currentLogIdentity, lineLogIdentity, StringComparison.Ordinal))
                {
                    await FlushBatchWithRecoveryAsync();
                    await DisposeWriterAsync(writer, cancellationToken);
                    var opened = await CreateInitialWriterAsync(line.Timestamp, naming, cancellationToken);
                    writer = opened.Writer;
                    firstPath = opened.Path;
                    currentLogIdentity = lineLogIdentity;
                    currentSizeBytes = 0;
                    rotationIndex = 0;
                    SetCurrentLogFilePath(firstPath);
                }

                var maxFileSizeBytes = MaximumFileSizeBytes;
                if (maxFileSizeBytes > 0 && currentSizeBytes >= maxFileSizeBytes)
                {
                    await FlushBatchWithRecoveryAsync();
                    await DisposeWriterAsync(writer, cancellationToken);
                    rotationIndex++;
                    var rotated = await CreateSegmentAsync(firstPath, rotationIndex, cancellationToken);
                    writer = rotated.Writer;
                    var path = rotated.Path;
                    currentSizeBytes = 0;
                    SetCurrentLogFilePath(path);
                }

                batch.Add(line);
                lineWasAddedToBatch = true;
                batchBytes += line.EncodedBytes;
                batchStartedAt ??= Stopwatch.GetTimestamp();
                currentSizeBytes += line.EncodedBytes;

                if (batch.Count >= FlushLineInterval || batchBytes >= FlushByteInterval ||
                    (batchStartedAt.HasValue && Stopwatch.GetElapsedTime(batchStartedAt.Value) >= FlushTimeInterval))
                {
                    await FlushBatchWithRecoveryAsync();
                }
            }
            catch
            {
                if (!lineWasAddedToBatch)
                {
                    Interlocked.Increment(ref _abandonedLineCount);
                }

                throw;
            }
        }

        try
        {
            using var flushTimer = new PeriodicTimer(FlushCheckInterval);
            var readTask = _queue.Reader.WaitToReadAsync(cancellationToken).AsTask();
            var timerTask = flushTimer.WaitForNextTickAsync(cancellationToken).AsTask();

            while (true)
            {
                var completed = await Task.WhenAny(readTask, timerTask);
                if (ReferenceEquals(completed, timerTask))
                {
                    if (!await timerTask)
                    {
                        break;
                    }

                    if (batchStartedAt.HasValue && Stopwatch.GetElapsedTime(batchStartedAt.Value) >= FlushTimeInterval)
                    {
                        await FlushBatchWithRecoveryAsync();
                    }

                    timerTask = flushTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                    continue;
                }

                if (!await readTask)
                {
                    break;
                }

                while (TryReadRequest(out var request))
                {
                    await HandleRequestAsync(request);
                }

                readTask = _queue.Reader.WaitToReadAsync(cancellationToken).AsTask();
            }

            await FlushBatchWithRecoveryAsync();

            await DisposeWriterAsync(writer, cancellationToken);
            writer = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (batch.Count > 0 || PendingRequestCount > 0)
            {
                SetFault(new IOException("File logging was interrupted before all accepted lines could be flushed."),
                    FileLogWriterFaultCategory.Unexpected);
            }
            _queue.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            if (State != FileLogWriterState.Faulted)
            {
                SetFault(ex, ClassifyFault(ex));
            }

            _queue.Writer.TryComplete(ex);
        }
        finally
        {
            AbandonWriter(writer);
            if (batch.Count > 0)
            {
                Interlocked.Add(ref _abandonedLineCount, batch.Count);
                batch.Clear();
            }

            DrainAcceptedRequests();
            SetCurrentLogFilePath(null);
            if (State != FileLogWriterState.Faulted)
            {
                SetState(FileLogWriterState.Stopped);
            }

            SetLifecycleAction("File writer task stopped.", raiseStatusChanged: false);
            RaiseStatusChanged();
        }
    }

    private Task<(StreamWriter Writer, string Path)> CreateInitialWriterAsync(
        DateTimeOffset timestamp,
        LogFileNamingSnapshot naming,
        CancellationToken cancellationToken)
    {
        var automatic = string.IsNullOrWhiteSpace(naming.LogFileName);
        var fileName = naming.LogFileName;
        if (automatic)
        {
            fileName = LogFileNamePolicy.AddDefaultPrefix(
                $"{timestamp.LocalDateTime:yyyy-MM-dd}_{_logRunTimeText}_serial.log", naming.DefaultFileNamePrefix);
        }

        return CreateNewWriterAsync(Path.Combine(LogDirectory, fileName), allowDuplicates: automatic, cancellationToken);
    }

    private Task<(StreamWriter Writer, string Path)> CreateSegmentAsync(
        string firstPath, int rotationIndex, CancellationToken cancellationToken) =>
        CreateNewWriterAsync(AddSuffix(firstPath, $"_{rotationIndex:D3}"), allowDuplicates: true, cancellationToken);

    private static string AddSuffix(string path, string suffix) =>
        Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}{suffix}{Path.GetExtension(path)}");

    private async Task<(StreamWriter Writer, string Path)> CreateNewWriterAsync(
        string requestedPath,
        bool allowDuplicates,
        CancellationToken cancellationToken)
    {
        EnsureLateOperationCapacity();
        var openTask = Task.Run(() =>
        {
            for (var index = 0; index < 10_000; index++)
            {
                var path = index == 0 ? requestedPath : AddSuffix(requestedPath, $"_dup{index:D3}");
                // The tab already owns its explicit start path. Generated names
                // must skip other tabs' reservations until CreateNew takes over.
                using var reservation = allowDuplicates ? LogPathReservation.TryAcquire(path) : null;
                if (allowDuplicates && reservation is null) continue;
                try
                {
                    return (Writer: CreateWriter(path, FileMode.CreateNew), Path: path);
                }
                catch (IOException) when (allowDuplicates && File.Exists(path))
                {
                }
            }

            throw new IOException("Could not create a unique serial log file.");
        }, CancellationToken.None);

        try
        {
            return await openTask.WaitAsync(_fileIoTimeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            Interlocked.Increment(ref _fileIoTimeoutCount);
            TrackLateWriterCreation(openTask);
            throw new FileIoTimeoutException(
                $"File open timed out after {_fileIoTimeout}.",
                ex);
        }
        catch (OperationCanceledException)
        {
            // The open may have succeeded between WaitAsync cancelling and this
            // handler. No caller took ownership of that stream.
            TrackLateWriterCreation(openTask);
            throw;
        }
    }

    private static string CreateLogFileIdentity(LogFileNamingSnapshot naming)
    {
        return naming.Identity;
    }

    private LogFileNamingSnapshot GetLogFileNamingSnapshot()
    {
        lock (_stateGate)
        {
            return _logFileNaming;
        }
    }

    private bool TryQueueNamingChange(LogFileNamingSnapshot naming)
    {
        lock (_queueGate)
        {
            if (State is not (FileLogWriterState.Starting or FileLogWriterState.Running))
            {
                return false;
            }

            if (!_queue.Writer.TryWrite(FileLogWriteRequest.ForNaming(naming)))
            {
                return false;
            }

            Interlocked.Increment(ref _pendingRequestCount);
            return true;
        }
    }

    private bool TryReadRequest(out FileLogWriteRequest request)
    {
        lock (_queueGate)
        {
            if (!_queue.Reader.TryRead(out request))
            {
                return false;
            }

            Interlocked.Decrement(ref _pendingRequestCount);
            Interlocked.Add(ref _pendingByteCount, -request.ByteCount);
            return true;
        }
    }

    private void DrainAcceptedRequests()
    {
        while (TryReadRequest(out var request))
        {
            if (request.Naming is null && request.OpenCompletion is null)
            {
                Interlocked.Increment(ref _abandonedLineCount);
            }

            request.OpenCompletion?.TrySetException(new IOException("File logging stopped before the request was processed."));
        }

        Volatile.Write(ref _pendingRequestCount, 0);
        Interlocked.Exchange(ref _pendingByteCount, 0);
    }

    private void ApplyLogFileNamingState(LogFileNamingSnapshot naming)
    {
        lock (_stateGate)
        {
            _logFileNaming = naming;
        }
    }

    private bool ConsumeRotationRequest()
    {
        lock (_stateGate)
        {
            if (!_rotationRequested)
            {
                return false;
            }

            _rotationRequested = false;
            return true;
        }
    }

    private StreamWriter CreateWriter(string path, FileMode fileMode)
    {
        var stream = _streamFactory(path, fileMode);
        return new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 64 * 1024);
    }

    private async Task RunBlockingFileOperationAsync(
        Action operation,
        string operationName,
        CancellationToken cancellationToken)
    {
        EnsureLateOperationCapacity();
        var operationTask = Task.Run(operation, CancellationToken.None);
        try
        {
            await operationTask.WaitAsync(_fileIoTimeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            Interlocked.Increment(ref _fileIoTimeoutCount);
            TrackLateTask(operationTask);
            throw new FileIoTimeoutException(
                $"File {operationName} timed out after {_fileIoTimeout}.",
                ex);
        }
        catch (OperationCanceledException) when (!operationTask.IsCompleted)
        {
            TrackLateTask(operationTask);
            throw;
        }
    }

    private static Stream OpenFileStream(string path, FileMode fileMode)
    {
        return new FileStream(
            path,
            fileMode,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 64 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private async Task DisposeWriterAsync(StreamWriter? writer, CancellationToken cancellationToken)
    {
        if (writer is not null)
        {
            await RunFileOperationAsync(
                writer,
                "close",
                _ => writer.DisposeAsync().AsTask(),
                cancellationToken);
        }
    }

    private void AbandonWriter(StreamWriter? writer)
    {
        if (writer is null || IsLateWriter(writer))
        {
            return;
        }

        try
        {
            EnsureLateOperationCapacity();
        }
        catch (FileIoTimeoutException)
        {
            // ponytail: the late-operation ceiling is deliberate; release this
            // last stream on a pool thread instead of blocking the writer worker.
            _ = Task.Run(() => DisposeAbandonedWriter(writer));
            return;
        }

        var cleanupTask = Task.Run(() => DisposeAbandonedWriter(writer));
        lock (_lateOperationGate)
        {
            _lateOperations.Add(cleanupTask);
            _lateWriters.Add(writer);
        }

        _ = CompleteAbandonedWriterAsync(writer, cleanupTask);
    }

    private static void DisposeAbandonedWriter(StreamWriter writer)
    {
        try
        {
            writer.BaseStream.Dispose();
        }
        catch
        {
        }
    }

    private async Task CompleteAbandonedWriterAsync(StreamWriter writer, Task cleanupTask)
    {
        try
        {
            await cleanupTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_lateOperationGate)
            {
                _lateOperations.Remove(cleanupTask);
                _lateWriters.Remove(writer);
            }
        }
    }

    private Task WriteBatchAsync(StreamWriter writer, FileRecord[] lines, CancellationToken cancellationToken)
    {
        return RunFileOperationAsync(writer, "batch write/flush", async operationCancellation =>
        {
            // This scratch space belongs to the I/O operation, including when
            // a slow stream completes after a timeout or recovery.
            var prefix = new char[40];
            foreach (var line in lines)
            {
                operationCancellation.ThrowIfCancellationRequested();
                var used = line.WritePrefix(prefix);
                await writer.WriteAsync(prefix.AsMemory(0, used), operationCancellation).ConfigureAwait(false);
                await writer.WriteLineAsync(line.Text.AsMemory(), operationCancellation).ConfigureAwait(false);
            }

            await writer.FlushAsync(operationCancellation).ConfigureAwait(false);
        }, cancellationToken);
    }

    private async Task RunFileOperationAsync(
        StreamWriter writer,
        string operationName,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        EnsureLateOperationCapacity();
        // WaitAsync observes shutdown. Linking the stream's token directly
        // would run its cancellation callbacks inside StopAsync on the UI thread.
        var operationCancellation = new CancellationTokenSource();
        Task operationTask;
        try
        {
            // Even an Async stream implementation may block before returning its Task.
            operationTask = Task.Run(() => operation(operationCancellation.Token), cancellationToken);
        }
        catch
        {
            operationCancellation.Dispose();
            throw;
        }

        var lateWriterTracked = false;
        try
        {
            await operationTask.WaitAsync(_fileIoTimeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            Interlocked.Increment(ref _fileIoTimeoutCount);
            TrackLateWriter(writer, operationTask, operationCancellation);
            lateWriterTracked = true;
            throw new FileIoTimeoutException(
                $"File {operationName} timed out after {_fileIoTimeout}.",
                ex);
        }
        catch (OperationCanceledException) when (!operationTask.IsCompleted)
        {
            TrackLateWriter(writer, operationTask, operationCancellation);
            lateWriterTracked = true;
            throw;
        }
        finally
        {
            if (!lateWriterTracked)
            {
                operationCancellation.Dispose();
            }
        }
    }

    private void EnsureLateOperationCapacity()
    {
        lock (_lateOperationGate)
        {
            if (_lateOperations.Count >= MaximumLateOperationCount)
            {
                throw new FileIoTimeoutException(
                    $"File writer has {_lateOperations.Count} late I/O operation(s); refusing another operation.");
            }
        }
    }

    private void TrackLateWriter(
        StreamWriter writer,
        Task operationTask,
        CancellationTokenSource operationCancellation)
    {
        // A callback can complete the I/O task before returning. Keep the
        // stream and one late-operation slot until both have actually exited.
        var retirement = Task.WhenAll(operationTask, operationCancellation.CancelAsync());
        lock (_lateOperationGate)
        {
            _lateOperations.Add(retirement);
            _lateWriters.Add(writer);
        }

        _ = CompleteLateWriterAsync(writer, retirement, operationCancellation);
    }

    private async Task CompleteLateWriterAsync(
        StreamWriter writer,
        Task retirement,
        CancellationTokenSource operationCancellation)
    {
        try
        {
            // Even immediate completion must not run a blocking Dispose inline.
            await retirement.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        catch
        {
        }
        finally
        {
            try
            {
                writer.BaseStream.Dispose();
            }
            catch
            {
            }

            lock (_lateOperationGate)
            {
                _lateOperations.Remove(retirement);
                _lateWriters.Remove(writer);
            }

            operationCancellation.Dispose();
        }
    }

    private void TrackLateWriterCreation(Task<(StreamWriter Writer, string Path)> openTask)
    {
        lock (_lateOperationGate)
        {
            _lateOperations.Add(openTask);
        }

        _ = CompleteLateWriterCreationAsync(openTask);
    }

    private async Task CompleteLateWriterCreationAsync(Task<(StreamWriter Writer, string Path)> openTask)
    {
        StreamWriter? writer = null;
        try
        {
            writer = (await openTask.ConfigureAwait(false)).Writer;
            AbandonWriter(writer);
        }
        catch
        {
        }
        finally
        {
            lock (_lateOperationGate)
            {
                _lateOperations.Remove(openTask);
            }
        }
    }

    private void TrackLateTask(Task operationTask)
    {
        lock (_lateOperationGate)
        {
            _lateOperations.Add(operationTask);
        }

        _ = ObserveLateTaskAsync(operationTask);
    }

    private async Task ObserveLateTaskAsync(Task operationTask)
    {
        try
        {
            await operationTask.ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            lock (_lateOperationGate)
            {
                _lateOperations.Remove(operationTask);
            }
        }
    }

    private bool IsLateWriter(StreamWriter writer)
    {
        lock (_lateOperationGate)
        {
            return _lateWriters.Contains(writer);
        }
    }

    private void SetState(FileLogWriterState state)
    {
        lock (_stateGate)
        {
            _state = state;
            if (state == FileLogWriterState.Starting)
            {
                _lastFault = null;
            }
        }

        RaiseStatusChanged();
    }

    private void SetFault(Exception exception, FileLogWriterFaultCategory category)
    {
        var message = $"File logging faulted: {exception.Message}";
        lock (_stateGate)
        {
            _state = FileLogWriterState.Faulted;
            _lastFault = new FileLogWriterFaultInfo(
                category,
                message,
                exception.GetType().Name,
                DateTimeOffset.Now,
                category == FileLogWriterFaultCategory.RetryableIo);
            _lastLifecycleAction = message;
        }

        ReportFileError(message);
    }

    private static FileLogWriterFaultCategory ClassifyFault(Exception exception)
    {
        // HRESULT_FROM_WIN32(ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL).
        if (exception.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027))
        {
            return FileLogWriterFaultCategory.StorageFull;
        }

        return exception is ArgumentException or UnauthorizedAccessException
            ? FileLogWriterFaultCategory.DeterministicConfiguration
            : FileLogWriterFaultCategory.RetryableIo;
    }

    private void SetCurrentLogFilePath(string? path)
    {
        lock (_stateGate)
        {
            _currentLogFilePath = path;
            if (!string.IsNullOrWhiteSpace(path))
            {
                _lastLogFilePath = path;
            }
        }

        RaiseStatusChanged();
    }

    private void SetLifecycleAction(string message, bool raiseStatusChanged = true)
    {
        lock (_stateGate)
        {
            _lastLifecycleAction = message;
        }

        if (raiseStatusChanged)
        {
            RaiseStatusChanged();
        }
    }

    private void RecordLifecycleError(string message)
    {
        Interlocked.Increment(ref _lifecycleErrorCount);
        lock (_stateGate)
        {
            _lastLifecycleAction = message;
        }
    }

    private void RecordDroppedLine(string reason)
    {
        var dropped = Interlocked.Increment(ref _droppedLineCount);
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastDropReportTimestamp);
        // A full disk must not turn every incoming line into a UI/error event.
        // Counters remain exact; publish an aggregate at most once per second.
        if ((dropped == 1 || Stopwatch.GetElapsedTime(previous, now) >= TimeSpan.FromSeconds(1)) &&
            Interlocked.CompareExchange(ref _lastDropReportTimestamp, now, previous) == previous)
        {
            ReportFileError($"{reason}: {dropped:N0}");
        }
    }

    private void ReportFileError(string message)
    {
        Interlocked.Increment(ref _fileErrorCount);
        lock (_stateGate)
        {
            _lastFileError = message;
        }

        SafeRaiseError(message);
        RaiseStatusChanged();
    }

    private void SafeRaiseError(string message)
    {
        try
        {
            Error?.Invoke(this, message);
        }
        catch (Exception ex)
        {
            RecordLifecycleError($"FileLogWriter Error subscriber failed: {ex.Message}");
        }
    }

    private void RaiseStatusChanged()
    {
        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            RecordLifecycleError($"FileLogWriter StatusChanged subscriber failed: {ex.Message}");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static string CreateDefaultLogDirectory()
    {
        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    private static Channel<FileLogWriteRequest> CreateQueue()
    {
        return Channel.CreateBounded<FileLogWriteRequest>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    private static TimeSpan ValidateTimeout(TimeSpan value, string parameterName)
    {
        if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Timeout must be positive and finite.");
        }

        return value;
    }

    private sealed class FileIoTimeoutException : IOException
    {
        public FileIoTimeoutException(string message)
            : base(message)
        {
        }

        public FileIoTimeoutException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private readonly record struct LogFileNamingSnapshot(string LogFileName, string DefaultFileNamePrefix)
    {
        // Reused for every RX record; compose the identity only when naming changes.
        public string Identity { get; } = string.IsNullOrWhiteSpace(LogFileName)
            ? $"automatic|{DefaultFileNamePrefix}"
            : $"explicit|{LogFileName}";
    }

    // Keep only immutable file data. Queuing an RX record must not pin the
    // original byte array, per-read metadata or a separate display preview.
    private readonly record struct FileRecord(DateTimeOffset Timestamp, string Direction, string Text, long EncodedBytes)
    {
        private static readonly string Pattern = LogLine.GetTimestampFormatPattern(TimestampDisplayFormat.DateTimeMilliseconds);

        public static FileRecord Capture(LogLine line)
        {
            // Timestamp, brackets, direction and both spaces are fixed-width ASCII.
            var bytes = Pattern.Length + 4L + line.DirectionText.Length + Environment.NewLine.Length +
                Encoding.UTF8.GetByteCount(line.FileText);
            return new(line.Timestamp, line.DirectionText, line.FileText, bytes);
        }

        public int WritePrefix(Span<char> destination)
        {
            destination[0] = '[';
            if (!Timestamp.LocalDateTime.TryFormat(destination[1..], out var length, Pattern,
                    CultureInfo.InvariantCulture) || length != Pattern.Length)
                throw new InvalidOperationException("Unexpected serial log timestamp length.");
            var used = length + 1;
            destination[used++] = ']';
            destination[used++] = ' ';
            Direction.AsSpan().CopyTo(destination[used..]);
            used += Direction.Length;
            destination[used++] = ' ';
            return used;
        }
    }

    private readonly record struct FileLogWriteRequest(
        FileRecord Record,
        LogFileNamingSnapshot? Naming,
        TaskCompletionSource<string>? OpenCompletion,
        long ByteCount)
    {
        public static FileLogWriteRequest ForLine(LogLine line)
        {
            var record = FileRecord.Capture(line);
            // Preserve the existing conservative admission limit even though
            // the queue no longer retains the entire source record.
            var retainedBytes = 128L + 2L * line.Text.Length + 2L * line.DisplayText.Length +
                (line.RawBytes?.LongLength ?? 0) + line.HexReadStorageBytes;
            if (!ReferenceEquals(line.FileText, line.Text) && !ReferenceEquals(line.FileText, line.DisplayText))
            {
                retainedBytes += 2L * line.FileText.Length;
            }
            return new(record, null, null, Math.Max(record.EncodedBytes, retainedBytes));
        }

        public static FileLogWriteRequest ForNaming(LogFileNamingSnapshot naming) => new(default, naming, null, 0);

        public static FileLogWriteRequest ForOpen(
            DateTimeOffset openedAt,
            TaskCompletionSource<string> completion) => new(new(openedAt, "", "", 0), null, completion, 0);
    }
}
