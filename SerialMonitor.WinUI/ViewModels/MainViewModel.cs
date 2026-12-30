using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.UI.Dispatching;
using SerialMonitor.Core;
using SerialMonitor.Core.Automation;
using SerialMonitor.Core.Sequences;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;

namespace SerialMonitor.WinUI.ViewModels;

public sealed class XtermSearchRequest
{
    public XtermSearchRequest(
        long requestId,
        string searchText,
        bool isCaseSensitive,
        string direction,
        int? resultIndex = null,
        long? targetLineId = null,
        int? targetPayloadOffset = null,
        int? targetPayloadStart = null,
        int? matchLength = null,
        string? expectedText = null,
        int? occurrenceInLine = null,
        int? tabsBeforeMatch = null,
        int? tabsBeforeMatchEnd = null,
        long? terminalSessionId = null,
        long? terminalSnapshotId = null)
    {
        RequestId = requestId;
        SearchText = searchText;
        IsCaseSensitive = isCaseSensitive;
        Direction = direction;
        ResultIndex = resultIndex;
        TargetLineId = targetLineId;
        TargetPayloadOffset = targetPayloadOffset;
        TargetPayloadStart = targetPayloadStart;
        MatchLength = matchLength;
        ExpectedText = expectedText ?? string.Empty;
        OccurrenceInLine = occurrenceInLine;
        TabsBeforeMatch = tabsBeforeMatch;
        TabsBeforeMatchEnd = tabsBeforeMatchEnd;
        TerminalSessionId = terminalSessionId;
        TerminalSnapshotId = terminalSnapshotId;
    }

    public long? TerminalSessionId { get; }

    public long? TerminalSnapshotId { get; }

    public long RequestId { get; }

    public string SearchText { get; }

    public bool IsCaseSensitive { get; }

    public string Direction { get; }

    public int? ResultIndex { get; }

    public long? TargetLineId { get; }

    public int? TargetPayloadOffset { get; }

    public int? TargetPayloadStart { get; }

    public int? MatchLength { get; }

    public string ExpectedText { get; }

    public int? OccurrenceInLine { get; }

    public int? TabsBeforeMatch { get; }

    public int? TabsBeforeMatchEnd { get; }
}

public sealed class ConnectFailureDialogRequest
{
    public ConnectFailureDialogRequest(string portName, int baudRate, string message)
    {
        PortName = portName;
        BaudRate = baudRate;
        Message = message;
    }

    public string PortName { get; }

    public int BaudRate { get; }

    public string Message { get; }
}

public sealed class EventNotificationRequest : EventArgs
{
    public EventNotificationRequest(
        string title,
        string message,
        int eventCount,
        bool showTray,
        bool playSound,
        bool showPopup)
    {
        Title = title;
        Message = message;
        EventCount = eventCount;
        ShowTray = showTray;
        PlaySound = playSound;
        ShowPopup = showPopup;
    }

    public string Title { get; }

    public string Message { get; }

    public int EventCount { get; }

    public bool ShowTray { get; }

    public bool PlaySound { get; }

    public bool ShowPopup { get; }
}

public readonly record struct VisibleLogFilterKey(
    string Name,
    string Keyword,
    LogRuleMatchMode Mode,
    HighlightMatchDirection MatchDirection,
    bool CaseSensitive,
    bool UseRegex = false,
    Guid TabRuleId = default)
{
    internal static VisibleLogFilterKey ForTabRule(Guid id) =>
        new(string.Empty, string.Empty, default, default, false, TabRuleId: id);

    public static VisibleLogFilterKey All { get; } = new(
        "__all",
        string.Empty,
        LogRuleMatchMode.Terminal,
        HighlightMatchDirection.Both,
        false);
}

public sealed class VisibleLogFilterOption : ViewModelBase
{
    private bool _isChecked;

    public VisibleLogFilterOption(VisibleLogFilterKey key, string displayName, HighlightRule? rule)
    {
        Key = key;
        DisplayName = displayName;
        Rule = rule;
    }

    public VisibleLogFilterKey Key { get; }

    public string DisplayName { get; }

    public string RuleToolTip => DisplayName + "\n" + UiText.Get(
        "VisibleFilterRuleCheckBox/[using:SerialMonitor.WinUI.Infrastructure]AppToolTipService/ToolTip",
        "Include lines matching this rule");

    public HighlightRule? Rule { get; }

    public bool IsAll => Rule is null;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value))
            {
                IsCheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    internal event EventHandler? IsCheckedChanged;

    public static VisibleLogFilterOption All() => new(
        VisibleLogFilterKey.All,
        UiText.Get("VisibleFilterAllText", "ALL"),
        null);

    public override string ToString() => DisplayName;
}

public sealed class MockGeneratorPatternOption
{
    public MockGeneratorPatternOption(MockGeneratorPattern pattern, string displayName)
    {
        Pattern = pattern;
        DisplayName = displayName;
    }

    public MockGeneratorPattern Pattern { get; }

    public string DisplayName { get; }

    public override string ToString() => DisplayName;
}

public sealed class TimestampDisplayFormatOption
{
    public TimestampDisplayFormatOption(TimestampDisplayFormat format, string displayName)
    {
        Format = format;
        DisplayName = displayName;
    }

    public TimestampDisplayFormat Format { get; }

    public string DisplayName { get; }

    public override string ToString() => DisplayName;
}

public sealed class XtermFontOption
{
    public XtermFontOption(XtermFontFamily family, string displayName, string cssFontFamily)
    {
        Family = family;
        DisplayName = displayName;
        CssFontFamily = cssFontFamily;
    }

    public XtermFontFamily Family { get; }

    public string DisplayName { get; }

    public string CssFontFamily { get; }

    public override string ToString() => DisplayName;
}

public sealed partial class MainViewModel : ViewModelBase, IAsyncDisposable
{
    private const int MaxRetainedEventContexts = 5_000;
    private const int SearchResultPageSize = 1_000;
    private const int MaxSearchHistoryCount = ProfileInputHistory.MaxSearchHistoryCount;
    private const int PendingVisualWarningThreshold = 5_000;
    // A 16 ms dispatcher timer can land on every second Windows timer tick
    // (~30 ms). Request a single tick during RX, keeping the old idle cadence.
    private const int SmoothVisualRenderIntervalMs = 10;
    private const int EventRenderIntervalMs = 250;
    private const int EventUiMaxItemsPerTick = 250;
    private const int SmoothVisualAppendMaxLines = 40;
    private const int SmoothVisualAppendMaxChars = 32 * 1024;
    private const int DefaultVisibleLogLines = UiSettings.DefaultVisibleLogLines;
    private const int MinVisibleLogLines = 1_000;
    private const int MaxVisibleLogLinesLimit = UiSettings.MaxVisibleLogLinesLimit;
    private const int MinHexGroupTimeoutMs = 1;
    private const int MaxHexGroupTimeoutMs = 5_000;
    private const int DefaultVisibleEventCount = UiSettings.FixedMaxVisibleEventCount;
    private const int MinMockStressLinesPerSecond = 1;
    private const int MaxMockStressLinesPerSecond = 50_000;
    private const int MinMockStressBurstSize = 1;
    private const int MaxMockStressBurstSize = 10_000;
    private const double MinCuteBackgroundOpacity = 0.0;
    private const double MaxCuteBackgroundOpacity = 1.0;
    private const long MinSizeRotationMegabytes = 1;
    private const long MaxSizeRotationMegabytes = 10 * 1024;
    private const long MinSizeRotationBytes = MinSizeRotationMegabytes * LogSettings.BytesPerMegabyte;
    private const long MaxSizeRotationBytes = MaxSizeRotationMegabytes * LogSettings.BytesPerMegabyte;
    private const long DiskWarningFreeBytes = 5L * 1024 * 1024 * 1024;
    private const long DiskErrorFreeBytes = 1L * 1024 * 1024 * 1024;
    private const string MockPortName = "MOCK";
    private const string MockPortDisplayName = "[TEST] MOCK";
    private const string LogObserverHealthKey = "Log observer";
    private const string EventObserverHealthKey = "Event observer";
    private const string SequenceTriggerObserverHealthKey = "Sequence trigger observer";
    private const string EventContextObserverHealthKey = "Event context observer";
    private const string BridgeProcessedObserverHealthKey = "Bridge processed-log observer";
    private static readonly TimeSpan ResourceSnapshotRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecentRuntimeHealthErrorDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan EventNotificationGroupingInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ViewPauseDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly ISerialService _serialService;
    private readonly ILogPipeline _logPipeline;
    private readonly IFileLogWriter _fileLogWriter;
    private readonly IEventDetector _eventDetector;
    private readonly ISerialBridgeService _bridgeService;
    private readonly IBridgeLogProcessor _bridgeLogProcessor;
    private readonly IProfileService _profileService;
    private readonly IUiThreadDispatcher _dispatcherQueue;
    private readonly UiBatchDispatcher<LogLine> _logBatchDispatcher;
    private readonly UiBatchDispatcher<DetectedEvent> _eventBatchDispatcher;
    private readonly UiBatchDispatcher<EventEvidenceReference> _eventContextBatchDispatcher;
    private readonly CoalescingAsyncOperation _portRefreshOperation;
    private readonly LatestRequestAsyncOperation<SearchShortcutRequest> _searchShortcutOperation;
    private readonly DispatcherQueueTimer _statusTimer;
    private readonly SerialBusUtilizationMeter _serialBusUtilizationMeter = new();
    private readonly object _eventNotificationGate = new();
    private readonly Dictionary<EventNotificationKey, PendingEventNotification> _pendingEventNotifications = new();
    private readonly SinglePendingGate _triggeredSequenceGate = new();
    private readonly object _backgroundHealthErrorGate = new();
    private readonly Dictionary<string, string> _activeBackgroundHealthErrors = new(StringComparer.Ordinal);
    private string? _pendingBackgroundError;
    private bool _backgroundErrorPosted;
    private long _backgroundErrorVersion;
    private readonly CancellationTokenSource _eventNotificationCancellation = new();
    private readonly CancellationTokenSource _bridgeVisualLogCancellation = new();
    private readonly CancellationTokenSource _searchShortcutCancellation = new();
    private long _visibleLogGeneration;
    private long _observedBridgeLogLineCount;
    private readonly SemaphoreSlim _connectionLifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _bridgeLifecycleGate = new(1, 1);
    private readonly object _viewPauseGate = new();
    private readonly ViewPauseStateMachine _viewPause = new();
    private readonly Dictionary<Guid, EventEvidenceReference> _eventContextsById = new();
    private readonly Queue<Guid> _eventContextOrder = new();
    private CancellationTokenSource? _connectionCancellation;
    private CancellationTokenSource? _autoReconnectCancellation;
    private Task? _autoReconnectTask;
    private Task? _observeLogsTask;
    private Task? _observeEventsTask;
    private Task? _observeSequenceTriggersTask;
    private Task? _observeBridgeProcessedLogsTask;
    private Task? _observeEventContextsTask;
    private Task? _startupProfileTask;
    private int _bridgeStopForSerialDisconnectRunning;
    private int _autoReconnectArmed;
    private int _autoReconnectStartQueued;
    private int _autoReconnectSessionServicesPreserved;
    private long _pendingLogDropCount;
    private int _backgroundStatusSnapshotDirty;
    private int _bridgeStatusSnapshotDirty;
    private (string Connection, string Status, bool Faulted)? _lastConnectionRefresh;
    private int _serialConnectionFaulted;
    private int _fileLogStatusSnapshotDirty;
    private (bool Active, string Status, string? Path, string? Error)? _lastFileLogUiSnapshot;
    private string? _selectedPort;
    private long _portRefreshGeneration;
    private int _selectedBaudRate = 115200;
    private TxLineEndingMode _selectedTxLineEnding = TxLineEndingMode.Crlf;
    private bool _isConnected;
    private Stopwatch? _connectionUptime;
    private bool _isBusy;
    private bool _isAutoReconnectRunning;
    private bool _isXtermAppendBackpressureActive;
    private bool _isAutoScrollEnabled = true;
    private bool _isXtermReady;
    private SerialSettings _currentSerialSettings = new();
    private BridgeSettings _currentBridgeSettings = new();
    private string? _selectedBridgePort;
    private SerialSettings? _lastSuccessfulSerialSettings;
    private LogSettings _currentLogSettings = new();
    private UiSettings _currentUiSettings = new();
    private RxDisplayMode _appliedRxDisplayMode = RxDisplayMode.Terminal;
    private int _appliedHexGroupTimeoutMs = UiSettings.DefaultHexGroupTimeoutMs;
    private string _hexGroupTimeoutDraftText = UiSettings.DefaultHexGroupTimeoutMs.ToString(CultureInfo.InvariantCulture);
    private EventContextSettings _currentEventContextSettings = new();
    private long _sentCommandCount;
    private long _txErrorCount;
    private long _markerCount;
    private long _markerInsertErrorCount;
    private long _xtermAppendedLineCount;
    private long _xtermAppendBatchCount;
    private long _xtermAppendErrorCount;
    private long _xtermFontLoadWarningCount;
    private long _xtermPendingCharacterCount;
    private long _maxXtermPendingCharacterCount;
    private bool _isWindowMinimized;
    private bool _isVisualAppendSuspendedForMinimize;
    private bool _xtermNeedsFullRerenderAfterRestore;
    private string _lastWindowMinimizeTimeText = "(none)";
    private string _lastWindowRestoreTimeText = "(none)";
    private string _restoreRenderStartedTimeText = "(none)";
    private string _restoreRenderCompletedTimeText = "(none)";
    private string _restoreRenderDurationText = "(none)";
    private int _restoreRenderedLineCount;
    private string _lastRestoreRenderMode = "(none)";
    private long _restoreFullRerenderSuppressedCount;
    private long _windowActivationRerenderSuppressedCount;
    private long _lastRenderedSequenceId;
    private long _pendingVisualDeltaLineCount;
    private bool _isFullXtermRerenderInProgress;
    private string _lastFullXtermRerenderReason = "(none)";
    private int _lastFullXtermRerenderLineCount;
    private string _lastFullXtermRerenderDurationText = "(none)";
    private bool _lastFullXtermScrollRestoreAttempted;
    private string _lastFullXtermFinalScrollAction = "(none)";
    private long _suppressedIntermediateAutoScrollCount;
    private long _fullXtermRerenderRequestCount;
    private long _fullXtermRerenderCoalescedCount;
    private long _fullXtermRerenderCanceledCount;
    private long _lastFullXtermRerenderGeneration;
    private int _lastFullXtermClearCount;
    private int _lastFullXtermVisibilityToggleCount;
    private string _lastFullXtermRerenderError = string.Empty;
    private long _minimizedVisualCoalescedLineCount;
    private long _minimizedVisualCoalescedCharacterCount;
    private long _maxMinimizedVisualCoalescedLineCount;
    private long _maxMinimizedVisualCoalescedCharacterCount;
    private int _suspendedXtermPendingLineCount;
    private long _suspendedXtermPendingCharacterCount;
    private long _suspendedXtermQueueCollapseCount;
    private string _lastSuspendedXtermQueueCollapseReason = "(none)";
    private long _xtermCopyRequestCount;
    private long _xtermCopiedCharacterCount;
    private long _xtermCopyErrorCount;
    private long _xtermSearchRequestCount;
    private long _xtermSearchHitCount;
    private long _xtermSearchErrorCount;
    private long _xtermSearchRequestId;
    private long _lastXtermSearchDurationMs;
    private int _lastVisualAppendLineCount;
    private int _maxVisualAppendLineCount;
    private long _visualAppendBatchCount;
    private long _maxVisualBacklogLineCount;
    private int _lastXtermAppendLineCount;
    private int _lastXtermAppendCharacterCount;
    private int _maxXtermAppendLineCount;
    private int _maxXtermAppendCharacterCount;
    private long _lastXtermAppendDurationMs;
    private long _maxXtermAppendDurationMs;
    private int _maxLateXtermFrameMs;
    internal long LateXtermFrameCount { get; private set; }
    private long _xtermBackpressureEventAutoScrollSuppressedCount;
    private long _xtermBackpressureAutoScrollSuppressedCount;
    private long _xtermBackpressureFullRerenderDeferredCount;
    private string _lastSentCommandText = string.Empty;
    private TxSendMode _lastTxMode = TxSendMode.Terminal;
    private string _lastTxRawInput = string.Empty;
    private int _lastTxByteCount;
    private string _lastTxHexParseError = string.Empty;
    private string _markerText = string.Empty;
    private string _lastMarkerText = string.Empty;
    private string _lastMarkerAction = "No marker inserted.";
    private string _lastMarkerError = string.Empty;
    private string _sessionName = string.Empty;
    private string _currentSessionName = string.Empty;
    private string _lastSessionAction = "No session set.";
    private string _lastSessionError = string.Empty;
    private DateTimeOffset? _sessionStartedTime;
    private long _sessionErrorCount;
    private string _lastTxError = string.Empty;
    private string _lastXtermAppendError = string.Empty;
    private string _lastXtermFontLoadWarning = string.Empty;
    private string _lastXtermCopyError = string.Empty;
    private string _lastXtermSearchError = string.Empty;
    private string _searchText = string.Empty;
    private bool _isSearchCaseSensitive;
    private bool _isSearchWholeWord;
    private bool _isSearchRegularExpression;
    private long _searchMatchCount;
    private long _currentSearchMatchIndex;
    private long? _currentSearchLineId;
    private VisibleLogSearchSnapshot? _activeSearchSnapshot;
    private VisibleLogSearchPosition? _currentSearchPosition;
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _searchResultBuildCancellation;
    private long _searchGeneration;
    private long _searchContentRevision;
    private long _searchNavigationRevision;
    private bool _isSearchRunning;
    private int _lastSearchSnapshotLineCount;
    private long _lastSearchSnapshotCaptureMs;
    private long _lastSearchEngineDurationMs;
    private long _lastSearchResultApplyMs;
    private long _searchErrorCount;
    private long _searchResultBuildErrorCount;
    private long _searchResultJumpErrorCount;
    private long _searchResultsRebuildCount;
    private long _searchResultSelectionLostCount;
    private string _currentSearchMatchedLine = string.Empty;
    private string _lastSearchError = string.Empty;
    private string _searchResultStatusText = UiText.Get("SearchStateInitial", "Enter search text, then search.");
    private string _lastSearchResultBuildError = string.Empty;
    private string _lastSearchResultJumpError = string.Empty;
    private long _searchResultBuildGeneration;
    private VisibleSearchResult? _selectedSearchResult;
    private bool _areSearchResultsStale;
    private bool _areSearchCriteriaStale;
    private int _searchResultPageIndex;
    private string _lastSearchShortcutAction = "No search shortcut used.";
    private string _lastSearchShortcutSource = "(none)";
    private DateTimeOffset? _lastSearchShortcutTime;
    private long _searchShortcutErrorCount;
    private string _lastSearchShortcutError = string.Empty;
    private readonly List<string> _searchHistory = new();
    private int _searchHistoryCursor = -1;
    private string _searchHistoryDraft = string.Empty;
    private bool _isApplyingSearchHistory;
    private DetectedEvent? _selectedEvent;
    private EventRule? _selectedEventRule;
    private HighlightRule? _selectedHighlightRule;
    private LogRule? _selectedLogRule;
    private TxCommand? _selectedSavedCommand;
    private CommandSequence? _selectedCommandSequence;
    private CommandSequenceStep? _selectedCommandSequenceStep;
    private CancellationTokenSource? _sequenceCancellation;
    private readonly ICommandSequenceRunner _sequenceRunner = new CommandSequenceRunner();
    private bool _isSequenceRunning;
    private string _runningSequenceName = "(none)";
    private string _currentSequenceStepText = "(none)";
    private int _completedSequenceSteps;
    private int _runningSequenceTotalSteps;
    private string _lastSequenceActionStatus = "No sequence action yet.";
    private string _lastSequenceError = string.Empty;
    private long _sequenceRunCount;
    private long _sequenceStopCount;
    private long _sequenceErrorCount;
    private string _selectedEventContextText = "Select an event to view captured context.";
    private string _selectedEventContextStatusText = "No event selected";
    private bool _isEventAutoScrollEnabled = true;
    private int _selectedMockStressLinesPerSecond = 10;
    private int _selectedMockStressBurstSize = 1;
    private MockGeneratorPattern _selectedMockGeneratorPattern = MockGeneratorPattern.NormalLines;
    private bool _isMockStressEventInjectionEnabled = true;
    private bool _isMockStressInvalidByteInjectionEnabled;
    private long _mockExpectedSequence = 1;
    private long _mockLastParsedSequence;
    private long _mockMissingSequenceCount;
    private long _mockDuplicateSequenceCount;
    private long _mockOutOfOrderSequenceCount;
    private long _mockMalformedSequenceCount;
    private string _lastMockSequenceError = string.Empty;
    private long _copiedEventContextCount;
    private long _eventContextUiErrorCount;
    private long _eventSelectionErrorCount;
    private long _latestEventSelectCount;
    private long _eventListScrollErrorCount;
    private long _eventListIncrementalUpdateCount;
    private long _eventListResetCount;
    private long _eventSelectionPreservedCount;
    private long _eventSelectionLostCount;
    private long _listUpdateErrorCount;
    private long _inspectorTabLayoutErrorCount;
    private long _searchTabLayoutErrorCount;
    private long _contextRefreshCount;
    private long _contextRefreshErrorCount;
    private long _contextTabActivatedCount;
    private long _contextVisualRefreshCount;
    private long _contextRenderErrorCount;
    private long _xtermFitResizeCount;
    private long _xtermLayoutErrorCount;
    private int _lastAppliedXtermScrollbackSize;
    private long _ruleEditErrorCount;
    private long _commandEditErrorCount;
    private long _eventContextUiDroppedCount;
    private long _eventUiDroppedCount;
    private double _lastEventUiBatchDurationMs;
    private double _maxEventUiBatchDurationMs;
    private string _lastEventContextUiError = string.Empty;
    private string _lastEventSelectionError = string.Empty;
    private string _lastEventListScrollError = string.Empty;
    private string _lastListUpdateError = string.Empty;
    private string _lastInspectorTabLayoutError = string.Empty;
    private string _lastSearchTabLayoutError = string.Empty;
    private string _lastContextRefreshError = string.Empty;
    private string _lastContextVisualRefreshTimeText = "(none)";
    private string _lastContextVisualRefreshEventId = "(none)";
    private string _lastContextVisualRefreshEventSummary = "(none)";
    private int _lastContextVisualRefreshTextLength;
    private string _lastContextRenderError = string.Empty;
    private bool _isContextWebViewReady;
    private long _contextWebViewUpdateCount;
    private long _contextWebViewUpdateErrorCount;
    private string _lastConnectRequestedPort = "(none)";
    private int _lastConnectRequestedBaud;
    private string _lastConnectResult = "No connect attempt yet.";
    private string _lastConnectFailureReason = string.Empty;
    private string _lastConnectExceptionType = string.Empty;
    private string _lastConnectFailureTimeText = "(none)";
    private string _selectedPortAfterConnectFailure = "(none)";
    private string _lastContextWebViewUpdateTimeText = "(none)";
    private string _lastContextWebViewUpdateEventSummary = "(none)";
    private int _lastContextWebViewTextLength;
    private string _lastContextWebViewUpdateError = string.Empty;
    private string _lastXtermLayoutError = string.Empty;
    private string _lastAutoScrollActionTimeText = "(none)";
    private string _lastAutoScrollError = string.Empty;
    private bool? _lastXtermAtBottom;
    private string _lastRuleEditStatus = "No rule edits yet.";
    private string _lastRuleEditError = string.Empty;
    private string _lastRuleColorChange = "No rule color changes yet.";
    private string _lastRuleColorChangeError = string.Empty;
    private long _ruleColorChangeErrorCount;
    private long _invalidRuleColorFallbackCount;
    private long _automaticRuleRerenderSuppressedCount;
    private long _ruleChangesSinceClearCount;
    private string _lastRuleChangeLiveOnlyTimeText = "(none)";
    private string _lastCommandEditStatus = "No command edits yet.";
    private string _lastCommandEditError = string.Empty;
    private DateTimeOffset? _lastSentCommandTime;
    private DateTimeOffset? _lastMarkerTime;
    private string _statusText = "Disconnected";
    private string _footerStatusText = "Ready";
    private string _lastBackgroundError = string.Empty;
    private bool _cuteBackgroundFileExists;
    private bool _cuteBackgroundLoaded;
    private string _cuteBackgroundSource = "none";
    private string _cuteBackgroundBundledPath = string.Empty;
    private string _cuteBackgroundLoadError = string.Empty;
    private string _cuteBackgroundLastAppliedTimeText = "(never)";
    private long _cuteBackgroundApplyCount;
    private long _cuteBackgroundImageReloadCount;
    private long _cuteBackgroundSkippedUnchangedCount;
    private string _lastLogFileActionStatus = string.Empty;
    private string _lastLogFileActionError = string.Empty;
    private long _logFileActionErrorCount;
    private string _lastSaveDirectoryAction = "No save directory browse yet.";
    private string _lastSaveDirectoryError = string.Empty;
    private long _saveDirectoryBrowseErrorCount;
    private string _lastLogToggleAction = "Log saving is OFF.";
    private string _lastLogToggleTimeText = "(none)";
    private string _lastLogToggleError = string.Empty;
    private int _fileLoggingTransitionCount;
    private long _logToggleErrorCount;
    private string _lastSessionFileAction = "Log file naming idle.";
    private string _lastSessionFileNamingError = string.Empty;
    private long _sessionFileNamingErrorCount;
    private long _settingsApplyErrorCount;
    private string _lastSettingsApplyError = string.Empty;
    private long _settingsValidationErrorCount;
    private string _lastSettingsValidationError = string.Empty;
    private string _lastNormalizedSetting = "(none)";
    private string _lastSettingsChange = string.Empty;
    private string _lastSettingsApplyStatus = string.Empty;
    private readonly HashSet<string> _pendingReconnectSettings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingRestartSettings = new(StringComparer.Ordinal);
    private bool _suppressSettingsApplyRecording;
    private long _statusChangedThreadMarshalErrorCount;
    private string _lastStatusChangedThreadMarshalError = string.Empty;
    private int _duplicateMockPortEntryCount;
    private bool _lastPortRefreshIncludedMock;
    private readonly HashSet<string> _lastAvailableActualPorts = new(StringComparer.OrdinalIgnoreCase);
    private string _lastSuccessfulPort = "(none)";
    private int _lastSuccessfulBaudRate;
    private string _lastPortSelectionChangeReason = "No port selection change yet.";
    private bool _lastDisconnectPreservedPort;
    private string _lastPortRefreshResult = "No port refresh yet.";
    private bool _selectedPortAvailable;
    private long _fileWriterDroppedHealthBaseline;
    private long _fileWriterErrorHealthBaseline;
    private long _serialConnectionErrorHealthBaseline;
    private string _healthStateText = "HEALTH OK";
    private string _healthReasonSummary = "No health issues.";
    private string _healthReasonDetails = "No health issues.";
    private string _lastRuntimeError = string.Empty;
    private DateTimeOffset? _lastRuntimeErrorTime;
    private long _lastHealthObservedDecodeErrorCount;
    private bool _hasHealthDecodeBaseline;
    private long _diskFreeBytes;
    private long _diskTotalBytes;
    private long _currentSessionLogSizeBytes;
    private long _processWorkingSetBytes;
    private long _lastResourceSnapshotUtcTicks;
    private int _resourceSnapshotRefreshInProgress;
    private bool _hasResourceSnapshot;
    private string _resourceSnapshotError = string.Empty;
    private long _eventNotificationBatchCount;
    private long _eventNotificationEventCount;
    private int _shutdownStarted;
    private int _autoReconnectAttemptCount;
    private long _autoReconnectSuccessCount;
    private long _autoReconnectFailureCount;
    private string _autoReconnectNextDelayText = "(none)";
    private string _lastAutoReconnectError = string.Empty;
    private string _lastShutdownStartTimeText = "(none)";
    private string _lastShutdownCompletedTimeText = "(none)";
    private string _shutdownCleanupResult = "Shutdown has not run.";
    private string _shutdownDisconnectError = string.Empty;
    private string _shutdownFileFlushError = string.Empty;
    private string _shutdownProfileSaveError = string.Empty;
    private bool _wasSequenceRunningDuringShutdown;
    private bool _wasSerialConnectedDuringShutdown;
    private string _lastXtermContextMenuAction = "No xterm context menu action yet.";
    private string _lastXtermContextMenuError = string.Empty;
    private long _xtermContextMenuErrorCount;
    private int _lastCopyVisibleLineCount;
    private string _lastCopySinceTxActionTimeText = "(none)";
    private int _lastCopySinceTxLineCount;
    private int _lastCopySinceTxCharacterCount;
    private string _lastCopySinceTxResult = "No copy since TX action yet.";
    private string _lastCopySinceTxError = string.Empty;
    private long _copySinceTxErrorCount;
    private string _lastCopySinceMarkActionTimeText = "(none)";
    private int _lastCopySinceMarkLineCount;
    private int _lastCopySinceMarkCharacterCount;
    private string _lastCopySinceMarkResult = "No copy since MARK action yet.";
    private string _lastCopySinceMarkError = string.Empty;
    private long _copySinceMarkErrorCount;
    private int _lastSearchSelectedTextLength;
    private string _lastDisconnectConfirmationResult = "skipped";
    private string _lastDisconnectConfirmationError = string.Empty;
    private long _disconnectConfirmationErrorCount;
    private string _lastTimestampDisplayModeChangeTimeText = "(none)";
    private string _lastTimestampDisplayModeError = string.Empty;
    private long _timestampDisplayModeErrorCount;
    private readonly VisibleLogFilterSelectionState _visibleLogFilterSelection = new();
    private bool _isRefreshingVisibleLogFilterOptions;
    private string _lastVisibleCapChangeTimeText = "(none)";
    private string _lastVisibleFilterChangeTimeText = "(none)";
    private string _lastVisibleFilterError = string.Empty;
    private string _lastVisibleLogRebuildReason = "full re-render";
    private long _visibleFilterErrorCount;
    private SerialBusUtilizationSnapshot _serialBusUtilizationSnapshot;
    private string _serialBusFrameFormatText = string.Empty;
    private DateTimeOffset? _serialBusMeasurementStartedAt;
    private string _lastSerialBusMeasurementResetReason = "not started";

    private enum SettingsApplyBehavior
    {
        Immediate,
        ReconnectRequired,
        NextLogStart,
        NextSession,
        ProfileOnly
    }

    private readonly record struct ResourceSnapshot(
        long DiskFreeBytes,
        long DiskTotalBytes,
        long CurrentSessionLogSizeBytes,
        long ProcessWorkingSetBytes,
        string Error,
        string LastRuntimeError,
        DateTimeOffset? LastRuntimeErrorTime);

    private sealed class PendingEventNotification
    {
        public DetectedEvent? LatestEvent { get; set; }

        public int EventCount { get; set; }

        public bool IsScheduled { get; set; }

        public DateTimeOffset LastNotificationTime { get; set; } = DateTimeOffset.MinValue;

        public bool ShowTray { get; set; }

        public bool PlaySound { get; set; }

        public bool ShowPopup { get; set; }

        public int CooldownSeconds { get; set; } = 30;
    }

    private sealed record SequenceRunRequest(CommandSequence Sequence, string Source);

    private sealed record SearchShortcutRequest(
        int Movement,
        string Source,
        string Action,
        long SearchGeneration,
        long NavigationRevision);

    public MainViewModel(
        ISerialService serialService,
        ILogPipeline logPipeline,
        IFileLogWriter fileLogWriter,
        IEventDetector eventDetector,
        ISerialBridgeService bridgeService,
        IBridgeLogProcessor bridgeLogProcessor,
        IProfileService profileService,
        DispatcherQueue dispatcherQueue,
        ILogHistoryExporter? logHistoryExporter = null,
        IEventEvidenceStore? eventEvidenceStore = null)
    {
        _serialService = serialService;
        PropertyChanged += OnTerminalInputStateChanged;
        _logPipeline = logPipeline;
        _fileLogWriter = fileLogWriter;
        _eventDetector = eventDetector;
        EventStatistics = new EventStatisticsViewModel(eventDetector.Statistics);
        _eventEvidenceStore = eventEvidenceStore ?? new EventEvidenceStore();
        _eventEvidenceStore.Error += OnBackgroundError;
        _bridgeService = bridgeService;
        _bridgeLogProcessor = bridgeLogProcessor;
        if (eventDetector is EventDetector detector)
        {
            var receipts = new RuleReceiptSource(() => detector.CurrentPlan, () => Log.CurrentHighlights);
            if (logPipeline is LogPipeline pipeline) pipeline.RuleSource = receipts;
            if (bridgeLogProcessor is BridgeLogProcessor processor) processor.RuleSource = receipts;
        }
        _profileService = profileService;
        _dispatcherQueue = new UiThreadDispatcher(dispatcherQueue);
        _logHistoryExporter = logHistoryExporter ?? new LogHistoryExporter();
        Log.PropertyChanged += OnLogHistoryPropertyChanged;
        _portRefreshOperation = new CoalescingAsyncOperation(RefreshPortsOnceAsync);
        _searchShortcutOperation = new LatestRequestAsyncOperation<SearchShortcutRequest>(
            RunSearchShortcutAsync,
            _searchShortcutCancellation.Token,
            CombinePendingSearchShortcutRequests);

        var profile = profileService.CreateDefaultProfile();

        _logBatchDispatcher = new UiBatchDispatcher<LogLine>(
            dispatcherQueue,
            TimeSpan.FromMilliseconds(SmoothVisualRenderIntervalMs),
            ApplyLogRenderBatch,
            workBudget: TimeSpan.FromMilliseconds(3),
            maxPendingItems: 10_000,
            maxItemsPerTick: SmoothVisualAppendMaxLines,
            catchUpMaxItemsPerTick: 400,
            catchUpPendingThreshold: 2 * SmoothVisualAppendMaxLines,
            maxBatchCost: SmoothVisualAppendMaxChars,
            getItemCost: line => 64L + (SelectedRxDisplayMode == RxDisplayMode.Hex && line.Direction == LogDirection.Rx
                ? (line.RawBytes?.LongLength ?? 0) * 3
                : line.Text.Length),
            maxPendingBytes: LogViewMemoryPolicy.PendingBytes,
            getRetainedBytes: LogViewMemoryPolicy.EstimateRetainedBytes,
            idleInterval: TimeSpan.FromMilliseconds(16));

        _eventBatchDispatcher = new UiBatchDispatcher<DetectedEvent>(
            dispatcherQueue,
            TimeSpan.FromMilliseconds(EventRenderIntervalMs),
            ApplyEventRenderBatch,
            maxPendingItems: 5_000,
            maxItemsPerTick: EventUiMaxItemsPerTick,
            maxPendingBytes: EventViewMemoryPolicy.PendingBytes,
            getRetainedBytes: EventViewMemoryPolicy.Estimate);

        _eventContextBatchDispatcher = new UiBatchDispatcher<EventEvidenceReference>(
            dispatcherQueue,
            TimeSpan.FromMilliseconds(EventRenderIntervalMs),
            ApplyEventContextBatch,
            maxPendingItems: 256,
            maxItemsPerTick: EventUiMaxItemsPerTick,
            maxPendingBytes: 4 * 1024 * 1024,
            getRetainedBytes: _ => EventEvidenceReference.ReservedMemoryBytes);

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanConnect);
        ToggleConnectionCommand = new AsyncRelayCommand(ToggleConnectionAsync, () => CanToggleConnection);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => IsConnected && !IsBusy);
        SendCommand = new AsyncRelayCommand(SendCurrentCommandAsync, CanSendCurrentCommand);
        SendSavedCommandCommand = new AsyncRelayCommand(
            SendSavedCommandAsync,
            parameter => CanSendManualTx && parameter is TxCommand);
        AddMarkerCommand = new AsyncRelayCommand(AddMarkerAsync, () => IsConnected && !IsBusy);
        AddDefaultMarkerCommand = new AsyncRelayCommand(AddDefaultMarkerAsync, () => IsConnected && !IsBusy);
        ToggleLogRenderingPauseCommand = new AsyncRelayCommand(ToggleLogRenderingPauseAsync);
        ClearScreenCommand = new AsyncRelayCommand(ClearScreenAsync);
        CopyStatusCommand = new AsyncRelayCommand(CopyStatusAsync);
        CopyHelpCommand = new AsyncRelayCommand(CopyHelpAsync);
        OpenLogFolderCommand = new AsyncRelayCommand(OpenLogFolderAsync);
        OpenCurrentLogLocationCommand = new AsyncRelayCommand(OpenCurrentLogLocationAsync);
        OpenCurrentSerialLogCommand = new AsyncRelayCommand(OpenCurrentSerialLogAsync, CanUseCurrentSerialLogPath);
        CopySerialLogPathCommand = new AsyncRelayCommand(CopySerialLogPathAsync, CanUseCurrentSerialLogPath);
        ToggleFileLoggingCommand = new AsyncRelayCommand(ToggleFileLoggingAsync,
            () => !IsShuttingDown && !IsBusy && (FileLoggingEnabled || CanStartFileLogging));
        SaveProfileCommand = new AsyncRelayCommand(() => SaveProfileAsync(explicitSave: true),
            () => !IsBusy && !IsAutomationBusy && !_serialControlLineBusy && !_isProfileSaveActive && !_isLogSaveDirectoryValidating);
        LoadProfileCommand = new AsyncRelayCommand(
            LoadProfileAsync,
            () => !IsBusy && !IsConnected && !IsAutoReconnectRunning && !IsAutomationBusy && !_isProfileSaveActive);
        ResetProfileCommand = new AsyncRelayCommand(
            ResetProfileAsync,
            () => !_profileReset.Pending && !IsBusy && !IsConnected && !IsAutoReconnectRunning &&
                !IsAutomationBusy && !_isProfileSaveActive && !IsShuttingDown);
        ResetCuteBackgroundCommand = new AsyncRelayCommand(ResetCuteBackgroundAsync, () => CanEditBackgroundPresets);
        SelectBackgroundPresetCommand = new AsyncRelayCommand(SelectBackgroundPresetAsync, _ => CanEditBackgroundPresets);
        SelectBackgroundAnchorCommand = new AsyncRelayCommand(SelectBackgroundAnchorAsync, _ => CanEditBackgroundPresets);
        FindNextCommand = new AsyncRelayCommand(FindNextSearchMatchAsync, CanNavigateSearchSnapshot);
        FindPreviousCommand = new AsyncRelayCommand(FindPreviousSearchMatchAsync, CanNavigateSearchSnapshot);
        SearchVisibleLogCommand = new AsyncRelayCommand(
            () => SearchFromInputAsync(previous: false, source: "search button"), CanSearch);
        RefreshSearchResultsCommand = new AsyncRelayCommand(RefreshSearchResultsAsync, CanSearch);
        PreviousSearchResultsPageCommand = new AsyncRelayCommand(
            ShowPreviousSearchResultsPageAsync,
            CanShowPreviousSearchResultsPage);
        NextSearchResultsPageCommand = new AsyncRelayCommand(
            ShowNextSearchResultsPageAsync,
            CanShowNextSearchResultsPage);
        CopyEventContextCommand = new AsyncRelayCommand(CopyEventContextAsync, CanCopyEventContext);
        PreviousEventContextPageCommand = new AsyncRelayCommand(PreviousEventContextPageAsync, () => !_isEventContextLoading && _eventContextPageStarts.Count > 1);
        NextEventContextPageCommand = new AsyncRelayCommand(NextEventContextPageAsync, () => !_isEventContextLoading && _eventContextPage?.HasMore == true);
        SelectLatestEventCommand = new AsyncRelayCommand(SelectLatestEventAsync, CanSelectLatestEvent);
        StartMockStressCommand = new AsyncRelayCommand(StartMockStressAsync, () => CanStartMockStress);
        StopMockStressCommand = new AsyncRelayCommand(StopMockStressAsync, () => CanStopMockStress);
        ResetMockStressCountersCommand = new AsyncRelayCommand(ResetMockStressCountersAsync);
        SendMockCrlfCommand = new AsyncRelayCommand(SendMockCrlfAsync, () => IsConnected && CurrentPortIsMock);
        RunCommandSequenceCommand = new AsyncRelayCommand(
            RunCommandSequenceAsync,
            CanRunCommandSequence);
        StopCommandSequenceCommand = new AsyncRelayCommand(StopCommandSequenceAsync, () => IsSequenceRunning);
        InitializeSequenceDebugCommands();
        SetSessionCommand = new AsyncRelayCommand(SetSessionAsync, () => !IsBusy && !FileLoggingEnabled);
        EndSessionCommand = new AsyncRelayCommand(EndSessionAsync, () => !IsBusy && !FileLoggingEnabled && !string.IsNullOrWhiteSpace(CurrentSessionName));
        BridgeStats = _bridgeMeter.Sample(_bridgeService, _bridgeLogProcessor.ErrorCount);
        ResetBridgeStatisticsCommand = new AsyncRelayCommand(() =>
        {
            RefreshBridgeStatistics(reset: true);
            return Task.CompletedTask;
        });
        RefreshBridgePortsCommand = new AsyncRelayCommand(RefreshBridgePortsAsync);
        StartBridgeCommand = new AsyncRelayCommand(StartBridgeAsync, () => CanStartBridge);
        StopBridgeCommand = new AsyncRelayCommand(StopBridgeAsync, () => CanStopBridge);

        AllVisibleLogFilterOption.IsCheckedChanged += OnVisibleLogFilterOptionCheckedChanged;

        InitializeModbusMonitor();
        ApplyProfile(profile);

        Commands.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CommandViewModel.CurrentCommandText))
            {
                SendCommand.NotifyCanExecuteChanged();
                return;
            }

            if (args.PropertyName == nameof(CommandViewModel.CommandHistoryCount) ||
                args.PropertyName == nameof(CommandViewModel.LastHistoryCommand) ||
                args.PropertyName == nameof(CommandViewModel.LastHistoryUpdateTimeText) ||
                args.PropertyName == nameof(CommandViewModel.HistoryErrorCount) ||
                args.PropertyName == nameof(CommandViewModel.LastHistoryError))
            {
                RefreshStatusBar();
            }
        };

        _serialService.Error += OnBackgroundError;
        _serialService.StatusChanged += OnSerialStatusChanged;
        InitializeProtocolAnalysis();
        _logPipeline.Error += OnBackgroundError;
        _logPipeline.StatusChanged += OnPipelineStatusChanged;
        _fileLogWriter.Error += OnBackgroundError;
        _fileLogWriter.StatusChanged += OnFileLogStatusChanged;
        _eventDetector.Error += OnBackgroundError;
        _eventDetector.StatusChanged += OnEventDetectorStatusChanged;
        _serialService.RawBytesReceived += OnRawBytesReceived;
        SynchronousRx += OnTerminalBytesReceived;
        SynchronousRx += OnBusUtilizationBytesReceived;
        _bridgeService.Error += OnBackgroundError;
        _bridgeService.StatusChanged += OnBridgeStatusChanged;
        _bridgeService.ManualTxStateChanged += OnManualTxStateChanged;
        _bridgeLogProcessor.Error += OnBackgroundError;
        if (serialService is SerialService transport && logPipeline is LogPipeline ordered &&
            bridgeLogProcessor is BridgeLogProcessor formatter)
        {
            formatter.OrderInput = transport.TryQueueBridgeLog;
            ordered.AttachBridgeLogs(formatter);
        }
        else
        {
            ClearActiveBackgroundHealthError(BridgeProcessedObserverHealthKey);
            _observeBridgeProcessedLogsTask = Task.Run(
                () => ObserveBridgeProcessedLogsAsync(_bridgeVisualLogCancellation.Token),
                CancellationToken.None);
        }
        if (bridgeService is SerialBridgeService bridge)
        {
            bridge.ObserveExternalInput = ObserveExternalInput;
            bridge.PrepareDeviceReception = () =>
            {
                _serialService.SetRawBridgePriorityEnabled(true);
                if (_serialService is SerialService serial && _bridgeLogProcessor is BridgeLogProcessor logs &&
                    _logPipeline is LogPipeline)
                    logs.OrderInput = serial.BindBridgeLogInput();
                bridge.SubmitDeviceWrite = (_serialService as SerialService)?.PrepareBridgeWriter();
            };
        }

        _statusTimer = dispatcherQueue.CreateTimer();
        _statusTimer.Interval = TimeSpan.FromSeconds(1);
        _statusTimer.Tick += OnStatusTimerTick;
        _statusTimer.Start();
        RefreshStatusBar();

        _ = RefreshPortsAsync();
    }

    public Task InitializeAsync()
    {
        return _startupProfileTask ??= LoadStartupProfileAsync();
    }

    public event EventHandler<XtermSearchRequest>? XtermSearchRequested;

    public event EventHandler<ConnectFailureDialogRequest>? ConnectFailureDialogRequested;

    public event EventHandler<EventNotificationRequest>? EventNotificationRequested;

    public event EventHandler? TxSent;

    public event Func<CancellationToken, Task<bool>>? ViewPauseDrainRequested;

    public ObservableCollection<string> PortNames { get; } = new();

    public ObservableCollection<string> BridgePortNames { get; } = new();

    public ObservableCollection<int> BaudRates { get; } = CreateBaudRates();

    internal static ObservableCollection<int> CreateBaudRates(int? selected = null)
    {
        ObservableCollection<int> rates = [1200, 4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600];
        if (selected is > 0 and <= 10_000_000 && !rates.Contains(selected.Value)) rates.Add(selected.Value);
        return rates;
    }

    public ObservableCollection<int> DataBitOptions { get; } = new()
    {
        5,
        6,
        7,
        8
    };

    public ObservableCollection<SerialParityMode> ParityModes { get; } = new()
    {
        SerialParityMode.None,
        SerialParityMode.Odd,
        SerialParityMode.Even,
        SerialParityMode.Mark,
        SerialParityMode.Space
    };

    public ObservableCollection<SerialStopBitsMode> StopBitsModes { get; } = new()
    {
        SerialStopBitsMode.One,
        SerialStopBitsMode.OnePointFive,
        SerialStopBitsMode.Two
    };

    public ObservableCollection<SerialHandshakeMode> HandshakeModes { get; } = new()
    {
        SerialHandshakeMode.None,
        SerialHandshakeMode.XOn,
        SerialHandshakeMode.Rts,
        SerialHandshakeMode.Dtr,
        SerialHandshakeMode.RtsXOn,
        SerialHandshakeMode.DtrXOn,
        SerialHandshakeMode.DtrRts,
        SerialHandshakeMode.DtrRtsXOn
    };

    public ObservableCollection<RxLineEndingMode> RxLineEndingModes { get; } = new()
    {
        RxLineEndingMode.Auto,
        RxLineEndingMode.Cr,
        RxLineEndingMode.Lf,
        RxLineEndingMode.Crlf
    };

    public ObservableCollection<TxLineEndingMode> TxLineEndingModes { get; } = new()
    {
        TxLineEndingMode.None,
        TxLineEndingMode.Cr,
        TxLineEndingMode.Lf,
        TxLineEndingMode.Crlf
    };

    public ObservableCollection<RxEncodingMode> RxEncodingModes { get; } = new()
    {
        RxEncodingMode.Ascii,
        RxEncodingMode.Utf8,
        RxEncodingMode.Cp949,
        RxEncodingMode.Hex
    };

    public ObservableCollection<RxDisplayMode> RxDisplayModes { get; } = new()
    {
        RxDisplayMode.Terminal,
        RxDisplayMode.Hex
    };

    public ObservableCollection<TxSendMode> TxSendModes { get; } = new()
    {
        TxSendMode.Terminal,
        TxSendMode.Hex
    };

    public ObservableCollection<int> VisibleLogLineCapOptions { get; } = new()
    {
        10_000,
        50_000,
        100_000,
        200_000,
        500_000,
        1_000_000
    };

    public ObservableCollection<int> MockStressLineRatePresets { get; } = new()
    {
        10,
        50,
        100,
        250,
        500,
        1000,
        2000,
        5000
    };

    public ObservableCollection<int> MockStressBurstSizePresets { get; } = new()
    {
        1,
        5,
        10,
        25,
        50,
        100
    };

    public ObservableCollection<MockGeneratorPatternOption> MockGeneratorPatternOptions { get; } = new()
    {
        new(MockGeneratorPattern.NormalLines, "Normal Lines"),
        new(MockGeneratorPattern.NoNewlineZzz, "No-Newline zzz"),
        new(MockGeneratorPattern.NoNewlineZzzBurst, "No-Newline zzz burst"),
        new(MockGeneratorPattern.VisualHexPackets, "Visual HEX 3-5 ms")
    };

    public LogViewModel Log { get; } = new(DefaultVisibleLogLines);

    public EventStatisticsViewModel EventStatistics { get; }

    public EventViewModel Events { get; } = new(DefaultVisibleEventCount);

    public BulkObservableCollection<VisibleSearchResult> SearchResults { get; } = new();

    public ObservableCollection<EventRule> EventRules { get; } = new();

    public ObservableCollection<HighlightRule> HighlightRules { get; } = new();

    public ObservableCollection<LogRule> LogRules { get; } = new();

    public VisibleLogFilterOption AllVisibleLogFilterOption { get; } = VisibleLogFilterOption.All();

    public ObservableCollection<VisibleLogFilterOption> VisibleLogFilterOptions { get; } = new();

    public ObservableCollection<CommandSequence> CommandSequences { get; } = new();

    public ObservableCollection<string> HighlightColorPresets { get; } = new()
    {
        "Default",
        "Red",
        "Orange",
        "Yellow",
        "Green",
        "Cyan",
        "Blue",
        "Magenta",
        "White",
        "Gray"
    };

    public CommandViewModel Commands { get; } = new();

    public EventRule? SelectedEventRule
    {
        get => _selectedEventRule;
        set
        {
            if (SetProperty(ref _selectedEventRule, value))
            {
                OnPropertyChanged(nameof(HasSelectedEventRule));
            }
        }
    }

    public bool HasSelectedEventRule => SelectedEventRule is not null;

    public HighlightRule? SelectedHighlightRule
    {
        get => _selectedHighlightRule;
        set
        {
            if (SetProperty(ref _selectedHighlightRule, value))
            {
                OnPropertyChanged(nameof(HasSelectedHighlightRule));
            }
        }
    }

    public bool HasSelectedHighlightRule => SelectedHighlightRule is not null;

    public LogRule? SelectedLogRule
    {
        get => _selectedLogRule;
        set
        {
            if (SetProperty(ref _selectedLogRule, value))
            {
                OnPropertyChanged(nameof(HasSelectedLogRule));
            }
        }
    }

    public bool HasSelectedLogRule => SelectedLogRule is not null;

    public string CurrentVisibleFilterText
    {
        get
        {
            var selected = GetSelectedVisibleLogFilterOptions();
            return selected.Count switch
            {
                0 => AllVisibleLogFilterOption.DisplayName,
                1 => selected[0].DisplayName,
                _ => $"{selected[0].DisplayName} +{selected.Count - 1}"
            };
        }
    }

    public string CurrentVisibleFilterToolTip
    {
        get
        {
            var selected = GetSelectedVisibleLogFilterOptions();
            return selected.Count == 0
                ? UiText.Get("VisibleFilterAllToolTip", "ALL: show all retained and incoming logs.")
                : UiText.Format(
                    "VisibleFilterSelectedToolTipFormat",
                    "Selected filters (OR): {0}. Applies to all retained and incoming logs.",
                    string.Join(", ", selected.Select(option => option.DisplayName)));
        }
    }

    public bool HasPendingVisibleLogFilterChanges => _visibleLogFilterSelection.HasPendingChanges;

    public string PendingVisibleFilterSummaryText => _visibleLogFilterSelection.DraftCount == 0
        ? UiText.Get("VisibleFilterAllSummaryText", "All logs")
        : UiText.Format("VisibleFilterSelectedCountFormat", "{0} selected", _visibleLogFilterSelection.DraftCount);

    public int AvailableViewFilterCount => VisibleLogFilterOptions.Count;

    public string LastVisibleFilterChangeTimeText => _lastVisibleFilterChangeTimeText;

    public string LastVisibleCapChangeTimeText => _lastVisibleCapChangeTimeText;

    public string LastVisibleLogRebuildReason => _lastVisibleLogRebuildReason;

    public long VisibleFilterErrorCount => Interlocked.Read(ref _visibleFilterErrorCount);

    public string LastVisibleFilterError => _lastVisibleFilterError;

    public TxCommand? SelectedSavedCommand
    {
        get => _selectedSavedCommand;
        set
        {
            if (SetProperty(ref _selectedSavedCommand, value))
            {
                OnPropertyChanged(nameof(HasSelectedSavedCommand));
            }
        }
    }

    public bool HasSelectedSavedCommand => SelectedSavedCommand is not null;

    public CommandSequence? SelectedCommandSequence
    {
        get => _selectedCommandSequence;
        set
        {
            if (SetProperty(ref _selectedCommandSequence, value))
            {
                SelectedCommandSequenceStep = value?.Steps.FirstOrDefault();
                OnPropertyChanged(nameof(HasSelectedCommandSequence));
                OnPropertyChanged(nameof(CanEditSelectedCommandSequence));
                OnPropertyChanged(nameof(SelectedCommandSequenceStepCount));
                OnPropertyChanged(nameof(SelectedCommandSequenceStepCountText));
                OnPropertyChanged(nameof(SelectedCommandSequenceName));
                OnPropertyChanged(nameof(SequenceStatusText));
                OnPropertyChanged(nameof(SequenceRuntimeStateText));
                OnPropertyChanged(nameof(SequenceCompletedStepsText));
                RefreshSelectedCommandSequenceStepNumbers();
                RunCommandSequenceCommand.NotifyCanExecuteChanged();
                NotifySequenceDebugCommandStates();
                RefreshStatusBar();
            }
        }
    }

    public bool HasSelectedCommandSequence => SelectedCommandSequence is not null;

    public bool CanEditCommandSequences => !IsSequenceRunning && !IsBusy && !IsAutomationBusy &&
        TabGroup?.LibraryWritePending != true;
    internal void RefreshSharedSequenceEditing()
    {
        OnPropertyChanged(nameof(CanEditCommandSequences));
        OnPropertyChanged(nameof(CanEditSelectedCommandSequence));
        OnPropertyChanged(nameof(CanEditSelectedCommandSequenceStep));
    }

    public bool CanEditSelectedCommandSequence => CanEditCommandSequences && HasSelectedCommandSequence;

    public CommandSequenceStep? SelectedCommandSequenceStep
    {
        get => _selectedCommandSequenceStep;
        set
        {
            if (SetProperty(ref _selectedCommandSequenceStep, value))
            {
                OnPropertyChanged(nameof(HasSelectedCommandSequenceStep));
                OnPropertyChanged(nameof(CanEditSelectedCommandSequenceStep));
                NotifySequenceDebugCommandStates();
            }
        }
    }

    public bool HasSelectedCommandSequenceStep => SelectedCommandSequenceStep is not null;

    public bool CanEditSelectedCommandSequenceStep => CanEditCommandSequences && HasSelectedCommandSequenceStep;

    public int SelectedCommandSequenceStepCount => SelectedCommandSequence?.Steps.Count ?? 0;

    public string SelectedCommandSequenceStepCountText => SelectedCommandSequence is null
        ? UiText.Get("SequenceChoose", "Choose or add a sequence")
        : SelectedCommandSequenceStepCount == 0
            ? UiText.Get("StepsEmpty", "No steps.")
            : UiText.Format("StepsEnabled", "{0:N0}/{1:N0} enabled", SelectedCommandSequenceEnabledStepCount, SelectedCommandSequenceStepCount);

    public string SelectedCommandSequenceName => SelectedCommandSequence?.Name ?? "(none)";

    public bool IsSequenceRunning
    {
        get => _isSequenceRunning;
        private set
        {
            if (SetProperty(ref _isSequenceRunning, value))
            {
                OnPropertyChanged(nameof(SequenceStatusText));
                OnPropertyChanged(nameof(SequenceRuntimeStateText));
                OnPropertyChanged(nameof(SequenceCurrentStepDisplayText));
                OnPropertyChanged(nameof(CanStartBridge));
                OnPropertyChanged(nameof(CanEditCommandSequences));
                OnPropertyChanged(nameof(CanChangeTerminalMode));
                OnPropertyChanged(nameof(CanEditSelectedCommandSequence));
                OnPropertyChanged(nameof(CanEditSelectedCommandSequenceStep));
                RunCommandSequenceCommand.NotifyCanExecuteChanged();
                StopCommandSequenceCommand.NotifyCanExecuteChanged();
                NotifySequenceInputChanged();
                NotifySequenceDebugCommandStates();
                StartBridgeCommand.NotifyCanExecuteChanged();
                RefreshModbusAvailability();
            }
        }
    }

    public string RunningSequenceName
    {
        get => _runningSequenceName;
        private set
        {
            if (SetProperty(ref _runningSequenceName, value))
            {
                OnPropertyChanged(nameof(SequenceStatusText));
                OnPropertyChanged(nameof(SequenceCurrentStepDisplayText));
            }
        }
    }

    public string CurrentSequenceStepText
    {
        get => _currentSequenceStepText;
        private set
        {
            if (SetProperty(ref _currentSequenceStepText, value))
            {
                OnPropertyChanged(nameof(SequenceStatusText));
            }
        }
    }

    public int CompletedSequenceSteps
    {
        get => _completedSequenceSteps;
        private set
        {
            if (SetProperty(ref _completedSequenceSteps, value))
            {
                OnPropertyChanged(nameof(SequenceStatusText));
                OnPropertyChanged(nameof(SequenceCompletedStepsText));
            }
        }
    }

    private readonly SequenceTxActivity _sequenceTxActivity = new();
    public string SequenceTxActivityText => _sequenceTxActivity.Summary;
    public string SequenceTxActivityToolTip => _sequenceTxActivity.Details;

    private void RefreshSequenceTxActivity()
    {
        OnPropertyChanged(nameof(SequenceTxActivityText));
        OnPropertyChanged(nameof(SequenceTxActivityToolTip));
    }

    public string LastSequenceError => _lastSequenceError;

    public string LastSequenceActionStatus => _lastSequenceActionStatus;

    public long SequenceRunCount => Interlocked.Read(ref _sequenceRunCount);

    public long SequenceStopCount => Interlocked.Read(ref _sequenceStopCount);

    public long SequenceErrorCount => Interlocked.Read(ref _sequenceErrorCount);

    public int CommandSequenceCount => CommandSequences.Count;

    public string SequenceRuntimeStateText => !IsSequenceRunning ? UiText.Get("SequenceStopped", "Stopped") :
        _sequenceCancellation?.IsCancellationRequested == true ? UiText.Get("SequenceStopping", "Stopping") :
        _sequenceExecutionControl?.IsPaused == true ? UiText.Get("SequencePaused", "Paused") :
        _sequenceExecutionControl?.IsPauseRequested == true ? UiText.Get("SequencePausing", "Pausing") : UiText.Get("SequenceRunning", "Running");

    public string SequenceCurrentStepDisplayText => IsSequenceRunning ? CurrentSequenceStepText : "(none)";

    public string SequenceCompletedStepsText
    {
        get
        {
            var total = IsSequenceRunning
                ? _runningSequenceTotalSteps
                : SelectedCommandSequenceEnabledStepCount * (SelectedCommandSequence?.RepeatCount ?? 1);
            return $"{CompletedSequenceSteps:N0}/{total:N0}";
        }
    }

    public string SequenceStatusText => IsSequenceRunning
        ? $"{SequenceRuntimeStateText} {RunningSequenceName}: {CompletedSequenceSteps:N0}/{_runningSequenceTotalSteps:N0} sent, {CurrentSequenceStepText}"
        : string.IsNullOrWhiteSpace(LastSequenceError)
            ? $"Stopped | selected {SelectedCommandSequenceName}"
            : $"Stopped | last error: {LastSequenceError}";

    public AsyncRelayCommand ConnectCommand { get; }

    public AsyncRelayCommand ToggleConnectionCommand { get; }

    public AsyncRelayCommand DisconnectCommand { get; }

    public AsyncRelayCommand SendCommand { get; }

    public AsyncRelayCommand SendSavedCommandCommand { get; }

    public AsyncRelayCommand AddMarkerCommand { get; }

    public AsyncRelayCommand AddDefaultMarkerCommand { get; }

    public AsyncRelayCommand ToggleLogRenderingPauseCommand { get; }

    public AsyncRelayCommand ClearScreenCommand { get; }

    public AsyncRelayCommand CopyStatusCommand { get; }

    public AsyncRelayCommand CopyHelpCommand { get; }

    public AsyncRelayCommand OpenLogFolderCommand { get; }
    public AsyncRelayCommand OpenCurrentLogLocationCommand { get; }

    public AsyncRelayCommand OpenCurrentSerialLogCommand { get; }

    public AsyncRelayCommand CopySerialLogPathCommand { get; }

    public AsyncRelayCommand ToggleFileLoggingCommand { get; }

    public AsyncRelayCommand SaveProfileCommand { get; }

    public AsyncRelayCommand LoadProfileCommand { get; }

    public AsyncRelayCommand ResetProfileCommand { get; }

    public AsyncRelayCommand ResetCuteBackgroundCommand { get; }

    public AsyncRelayCommand FindNextCommand { get; }

    public AsyncRelayCommand FindPreviousCommand { get; }

    public AsyncRelayCommand SearchVisibleLogCommand { get; }

    public AsyncRelayCommand RefreshSearchResultsCommand { get; }

    public AsyncRelayCommand PreviousSearchResultsPageCommand { get; }

    public AsyncRelayCommand NextSearchResultsPageCommand { get; }

    public AsyncRelayCommand CopyEventContextCommand { get; }

    public AsyncRelayCommand SelectLatestEventCommand { get; }

    public AsyncRelayCommand StartMockStressCommand { get; }

    public AsyncRelayCommand StopMockStressCommand { get; }

    public AsyncRelayCommand ResetMockStressCountersCommand { get; }

    public AsyncRelayCommand SendMockCrlfCommand { get; }

    public AsyncRelayCommand RunCommandSequenceCommand { get; }

    public AsyncRelayCommand StopCommandSequenceCommand { get; }

    public AsyncRelayCommand SetSessionCommand { get; }

    public AsyncRelayCommand EndSessionCommand { get; }

    private readonly BridgeStatisticsMeter _bridgeMeter = new();
    public BridgeStatistics BridgeStats { get; private set; }
    public AsyncRelayCommand ResetBridgeStatisticsCommand { get; }

    private void RefreshBridgeStatistics(bool reset = false)
    {
        var sample = _bridgeMeter.Sample(_bridgeService, _bridgeLogProcessor.ErrorCount, reset);
        if (sample == BridgeStats) return;
        BridgeStats = sample;
        OnPropertyChanged(nameof(BridgeStats));
    }

    public AsyncRelayCommand RefreshBridgePortsCommand { get; }

    public AsyncRelayCommand StartBridgeCommand { get; }

    public AsyncRelayCommand StopBridgeCommand { get; }

    public string? SelectedBridgePort
    {
        get => _selectedBridgePort;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (SetProperty(ref _selectedBridgePort, normalized))
            {
                _currentBridgeSettings.VirtualPortName = normalized ?? string.Empty;
                NotifyBridgePropertiesChanged();
            }
        }
    }

    public bool BridgeRequestedEnabled => _currentBridgeSettings.Enabled;

    public bool IsBridgeActive => _bridgeService.IsRunning;

    public bool CanEditBridgePort => !IsBridgeActive && !IsBridgeStarting && !IsBusy;

    public bool CanStartBridge =>
        !IsTxHeld && Protocol?.SelectedViewIndex is not 4 && !IsShuttingDown && IsConnected &&
        !IsModbusBusy &&
        !IsTerminalDirectInputEnabled &&
        !IsAutomationBusy &&
        !IsBridgeStarting &&
        !IsBusy &&
        !IsSequenceRunning &&
        !IsBridgeActive &&
        !string.IsNullOrWhiteSpace(SelectedBridgePort) &&
        !string.Equals(
            GetActualPortName(SelectedPort),
            SelectedBridgePort,
            StringComparison.OrdinalIgnoreCase);

    public bool CanStopBridge => IsBridgeActive;

    public string BridgeStateText => IsBridgeActive
        ? "BRIDGE ON"
        : "BRIDGE OFF";

    public string BridgeIndicatorText => IsBridgeActive
        ? $"BRIDGE ON {GetActualPortName(SelectedPort) ?? "?"} ↔ {_bridgeService.VirtualPortName}"
        : string.Empty;

    public string BridgeDevicePort => GetActualPortName(SelectedPort) ?? "—";
    public string BridgeVirtualPort => SelectedBridgePort ?? "—";
    public string BridgeRouteText => $"{BridgeDevicePort} ↔ {BridgeVirtualPort}";

    public string BridgeStatusText => IsBridgeActive
        ? UiText.Format("BridgeActive", "Bidirectional raw-byte bridge active: {0}", BridgeRouteText)
        : UiText.Get("BridgeInactive", "Connect the device, select a different virtual port and start the bridge.");

    public long BridgeDeviceToVirtualByteCount => _bridgeService.DeviceToVirtualByteCount;

    public long BridgeDeviceToVirtualChunkCount => _bridgeService.DeviceToVirtualChunkCount;

    public long BridgeVirtualToDeviceByteCount => _bridgeService.VirtualToDeviceByteCount;

    public long BridgeVirtualToDeviceChunkCount => _bridgeService.VirtualToDeviceChunkCount;

    public long BridgeDroppedDeviceToVirtualByteCount => _bridgeService.DroppedDeviceToVirtualByteCount;

    public long BridgeDroppedDeviceToVirtualChunkCount => _bridgeService.DroppedDeviceToVirtualChunkCount;

    public long BridgeDroppedVirtualToDeviceByteCount => _bridgeService.DroppedVirtualToDeviceByteCount;

    public long BridgeDroppedVirtualToDeviceChunkCount => _bridgeService.DroppedVirtualToDeviceChunkCount;

    public long BridgeDroppedByteCount =>
        BridgeDroppedDeviceToVirtualByteCount + BridgeDroppedVirtualToDeviceByteCount;

    public long BridgeDroppedChunkCount =>
        BridgeDroppedDeviceToVirtualChunkCount + BridgeDroppedVirtualToDeviceChunkCount;

    public long BridgeErrorCount => _bridgeService.ErrorCount + _bridgeLogProcessor.ErrorCount;

    public int BridgePendingDeviceToVirtualChunkCount => _bridgeService.PendingDeviceToVirtualChunkCount;

    public int BridgePendingVirtualToDeviceChunkCount => _bridgeService.PendingVirtualToDeviceChunkCount;

    public int BridgePendingDeviceToVirtualByteCount => _bridgeService.PendingDeviceToVirtualByteCount;

    public int BridgePendingVirtualToDeviceByteCount => _bridgeService.PendingVirtualToDeviceByteCount;

    public double BridgeOldestPendingChunkAgeMs => _bridgeService.OldestPendingChunkAgeMs;

    public ManualTxState ManualTxState => _bridgeService.ManualTxState;

    public bool IsManualTxBusy => _bridgeService is { ManualTxState: not ManualTxState.Idle };

    internal bool IsShuttingDown => Volatile.Read(ref _shutdownStarted) != 0;

    public bool CanSendManualTx => !IsTxHeld && Protocol?.SelectedViewIndex is not 4 && !IsShuttingDown && IsConnected && !IsBusy && !IsModbusBusy && !IsManualTxBusy && !IsAutomationBusy && !SequenceLocksInput && !_serialControlLineBusy && !_serialConfigurationBusy;

    public string ManualTxStateText => ManualTxState switch
    {
        ManualTxState.WaitingForBridgeIdle =>
            $"TX waiting for bridge idle ({_bridgeService.ManualTxWaitMs:0} ms, guard {_bridgeService.ManualTxIdleGuardRemainingMs:0} ms)",
        ManualTxState.Sending => "TX sending",
        _ => "TX idle"
    };

    public ObservableCollection<TimestampDisplayFormatOption> TimestampDisplayFormatOptions { get; } = new()
    {
        new(TimestampDisplayFormat.DateTimeMilliseconds, "yyyy-MM-dd HH:mm:ss.fff"),
        new(TimestampDisplayFormat.DateTimeSeconds, "yyyy-MM-dd HH:mm:ss"),
        new(TimestampDisplayFormat.ShortDateTimeMilliseconds, "yy-MM-dd HH:mm:ss.fff"),
        new(TimestampDisplayFormat.ShortDateTimeSeconds, "yy-MM-dd HH:mm:ss"),
        new(TimestampDisplayFormat.MonthDayTimeMilliseconds, "MM-dd HH:mm:ss.fff"),
        new(TimestampDisplayFormat.MonthDayTimeSeconds, "MM-dd HH:mm:ss"),
        new(TimestampDisplayFormat.SlashDateTimeMilliseconds, "yyyy/MM/dd HH:mm:ss.fff"),
        new(TimestampDisplayFormat.SlashDateTimeSeconds, "yyyy/MM/dd HH:mm:ss"),
        new(TimestampDisplayFormat.SlashMonthDayTimeMilliseconds, "MM/dd HH:mm:ss.fff"),
        new(TimestampDisplayFormat.SlashMonthDayTimeSeconds, "MM/dd HH:mm:ss"),
        new(TimestampDisplayFormat.TimeMilliseconds, "HH:mm:ss.fff"),
        new(TimestampDisplayFormat.TimeSeconds, "HH:mm:ss")
    };

    public ObservableCollection<XtermFontOption> XtermFontOptions { get; } = CreateXtermFontOptions();

    internal static ObservableCollection<XtermFontOption> CreateXtermFontOptions() => new()
    {
        new(
            XtermFontFamily.JetBrainsMono,
            "JetBrains Mono (Bundled)",
            "\"JetBrains Mono Bundled\", \"JetBrains Mono\", Consolas, \"Cascadia Mono\", monospace"),
        new(
            XtermFontFamily.CascadiaMono,
            "Cascadia Mono",
            "\"Cascadia Mono\", Consolas, monospace"),
        new(
            XtermFontFamily.Consolas,
            "Consolas",
            "Consolas, \"Cascadia Mono\", monospace"),
        new(
            XtermFontFamily.D2Coding,
            "D2Coding",
            "D2Coding, \"D2Coding ligature\", Consolas, monospace"),
        new(
            XtermFontFamily.CourierNew,
            "Courier New",
            "\"Courier New\", Consolas, monospace"),
        new(
            XtermFontFamily.LucidaConsole,
            "Lucida Console",
            "\"Lucida Console\", Consolas, monospace")
    };

    public ObservableCollection<int> XtermFontSizeOptions { get; } = new()
    {
        10, 11, 12, 13, 14, 15
    };

    public int BridgePendingChunkCount =>
        BridgePendingDeviceToVirtualChunkCount + BridgePendingVirtualToDeviceChunkCount;

    public string BridgePendingText => $"Pending chunks {BridgePendingChunkCount:N0}";

    public string BridgeDroppedChunksText => $"Drop chunks {BridgeDroppedChunkCount:N0}";

    public string BridgeDroppedBytesText => $"Drop bytes {BridgeDroppedByteCount:N0}";

    public string BridgeErrorsText => $"Errors {BridgeErrorCount:N0}";

    public int BridgeVisualLogPendingCount => PendingVisualLineCount;

    public long BridgeVisualLogDroppedCount => Log.DroppedPendingLineCount;

    public string BridgeVisualLogStatusText => UiText.Format("BridgeLogCounts",
        "Log input pending {0:N0} / input drops {1:N0} / output drops {2:N0} / decode errors {3:N0} / UI pending {4:N0} / UI drops {5:N0}",
        _bridgeLogProcessor.PendingInputChunkCount, _bridgeLogProcessor.DroppedInputChunkCount,
        _bridgeLogProcessor.DroppedOutputLineCount, _bridgeLogProcessor.DecodeErrorCount,
        BridgeVisualLogPendingCount, BridgeVisualLogDroppedCount);

    public bool IsRawBridgePriorityEnabled => _serialService.IsRawBridgePriorityEnabled;

    public long BridgePriorityDroppedPipelineByteCount => _serialService.BridgePriorityDroppedPipelineByteCount;

    public long BridgePriorityDroppedPipelineChunkCount => _serialService.BridgePriorityDroppedPipelineChunkCount;

    public string BridgePriorityPipelineStatusText => IsRawBridgePriorityEnabled
        ? UiText.Format("BridgePriorityOn", "Raw bridge priority ON · parser/log drops {0:N0} chunks / {1:N0} bytes", BridgePriorityDroppedPipelineChunkCount, BridgePriorityDroppedPipelineByteCount)
        : UiText.Get("BridgePriorityOff", "Raw bridge priority OFF · normal lossless RX pipeline");

    public string BridgeLastError => _bridgeLogProcessor.LastError ?? _bridgeService.LastError ?? string.Empty;

    public string? SelectedPort
    {
        get => _selectedPort;
        set
        {
            var displayValue = NormalizePortSelectorValue(value, ShowMockTestPort);
            if (SetProperty(ref _selectedPort, displayValue))
            {
                AutoTriggersArmed = false;
                _currentSerialSettings.PortName = GetActualPortName(displayValue) ?? string.Empty;
                if (!_suppressSettingsApplyRecording && !IsConnected && !IsAutoReconnectRunning)
                    SwitchPortInputHistory(GetActualPortName(displayValue));
                OnPropertyChanged(nameof(SelectedActualPortName));
                RecordPortSelectionChange(_suppressSettingsApplyRecording
                    ? $"Restored port selection: {displayValue ?? "(none)"}"
                    : $"Selected port: {displayValue ?? "(none)"}");
                RecordSettingsChange("Port", SettingsApplyBehavior.ReconnectRequired, _currentSerialSettings.PortName);
                OnPropertyChanged(nameof(ConnectionStateText));
                OnPropertyChanged(nameof(CompactConnectionStatusText));
                OnPropertyChanged(nameof(CurrentPortIsMock));
                RefreshBridgePortOptionsFromCurrentPorts();
                NotifyBridgePropertiesChanged();
                NotifyConnectionSelectionCommandState();
            }
        }
    }

    public string SelectedActualPortName => GetActualPortName(SelectedPort) ?? string.Empty;

    public int SelectedBaudRate
    {
        get => _selectedBaudRate;
        set
        {
            if (value is <= 0 or > 10_000_000)
            {
                RecordSettingsValidationError("Baudrate must be a positive integer up to 10,000,000.");
                OnPropertyChanged();
                return;
            }

            if (!_suppressSettingsApplyRecording && RequestLiveSerialParameter(current => current with { BaudRate = value })) return;
            // Duplicated and restored tabs need the same options as an automation connection.
            if (!BaudRates.Contains(value)) BaudRates.Add(value);
            if (SetProperty(ref _selectedBaudRate, value))
            {
                _currentSerialSettings.BaudRate = value;
                RecordSettingsChange("Baudrate", SettingsApplyBehavior.ReconnectRequired, value.ToString(CultureInfo.InvariantCulture));
                RefreshAutomaticHexGroupTimeoutDefault();
                OnPropertyChanged(nameof(HexGroupTimeoutRecommendationText));
                OnPropertyChanged(nameof(ConnectionStateText));
                OnPropertyChanged(nameof(CompactConnectionStatusText));
                NotifyConnectionSelectionCommandState();
            }
        }
    }

    public TxLineEndingMode SelectedTxLineEnding
    {
        get => _selectedTxLineEnding;
        set
        {
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("TX line ending selection is invalid.");
                OnPropertyChanged();
                return;
            }

            if (SetProperty(ref _selectedTxLineEnding, value))
            {
                _currentSerialSettings.TxLineEnding = value;
                RecordSettingsChange("TX line ending", SettingsApplyBehavior.Immediate, value.ToString());
            }
        }
    }

    public bool CanChangeTerminalMode => !IsAutomationBusy && !IsBusy && !IsModbusBusy && !IsSequenceRunning &&
        !IsBridgeActive && !IsBridgeStarting && !IsAutoReconnectRunning && _activeGuiSends == 0;

    public RxDisplayMode SelectedRxDisplayMode
    {
        get => _currentUiSettings.RxDisplayMode;
        set
        {
            var normalized = NormalizeRxDisplayMode(value);
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("Terminal / HEX mode selection is invalid.");
                OnPropertyChanged();
                return;
            }

            var txMode = normalized == RxDisplayMode.Hex
                ? TxSendMode.Hex
                : TxSendMode.Terminal;
            var rxChanged = _currentUiSettings.RxDisplayMode != normalized;
            var txChanged = _currentUiSettings.TxSendMode != txMode;
            if (!rxChanged && !txChanged)
            {
                return;
            }

            _currentUiSettings.RxDisplayMode = normalized;
            _currentUiSettings.TxSendMode = txMode;
            if (normalized != RxDisplayMode.Hex && !string.IsNullOrEmpty(HexTimeoutError))
            {
                HexGroupTimeoutDraftText = HexGroupTimeoutMs.ToString(CultureInfo.InvariantCulture);
                HexTimeoutError = string.Empty;
            }
            var activeRuleMode = ToLogRuleMode(normalized);
            _eventDetector.UpdateRuleMode(activeRuleMode);
            ClearPendingEventNotifications();
            if (rxChanged)
            {
                ApplyRxDisplayRuntime(normalized, HexGroupTimeoutMs, "Terminal / HEX mode change");
            }

            RecordSettingsChange(
                "Terminal / HEX mode",
                SettingsApplyBehavior.Immediate,
                FormatRxDisplayModeName(normalized));

            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedTxSendMode));
            OnPropertyChanged(nameof(IsHexRxViewSelected));
            OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
            OnPropertyChanged(nameof(HexGroupTimeoutHeaderMinWidth));
            OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
            RestartSerialBusUtilizationMeasurement(
                normalized == RxDisplayMode.Hex ? "HEX mode entered" : "Terminal mode selected");
            OnPropertyChanged(nameof(IsTxLineEndingEffective));
            OnPropertyChanged(nameof(TxLineEndingToolTip));
            RefreshVisibleLogFilterOptions(preserveSelection: true, applyFilter: true);
            NotifyRuleEditorStateChanged();
            RefreshStatusBar();
        }
    }

    public bool IsHexRxViewSelected => SelectedRxDisplayMode == RxDisplayMode.Hex;

    public string SerialBusUtilizationHeaderText
    {
        get
        {
            if (!IsHexRxViewSelected)
            {
                return string.Empty;
            }

            if (!_serialBusUtilizationSnapshot.IsAvailable)
            {
                return "RX BUSY -- · IDLE -- · PEAK -- · 1m";
            }

            var windowText = _serialBusUtilizationSnapshot.IsFullWindow
                ? "1m"
                : $"{Math.Max(1, (int)Math.Floor(_serialBusUtilizationSnapshot.ObservationSeconds))}s/1m";
            var peakText = _serialBusUtilizationSnapshot.IsPeakAvailable
                ? FormattableString.Invariant($"{_serialBusUtilizationSnapshot.PeakBusyPercent:0.0}%")
                : "--";
            return FormattableString.Invariant(
                $"RX BUSY {_serialBusUtilizationSnapshot.BusyPercent:0.0}% · IDLE {_serialBusUtilizationSnapshot.IdlePercent:0.0}% · PEAK {peakText} · {windowText}");
        }
    }

    public double SerialBusUtilizationHeaderMinWidth => IsHexRxViewSelected ? 292d : 0d;

    public string SerialBusUtilizationToolTip
    {
        get
        {
            if (!IsHexRxViewSelected)
            {
                return string.Empty;
            }

            const string limitation =
                "RX timing estimate; local TX is not added, although adapter echo can reappear as RX. USB/driver batching hides gaps within a received chunk; line errors can hide wire activity.";
            if (!IsConnected)
            {
                return $"Connect in HEX mode to measure the rolling 60-second RX bus utilization. {limitation}";
            }

            if (!_serialBusUtilizationSnapshot.IsAvailable)
            {
                var startedText = _serialBusMeasurementStartedAt.HasValue
                    ? $" Started {_serialBusMeasurementStartedAt.Value.LocalDateTime:HH:mm:ss}."
                    : string.Empty;
                return $"Collecting the first RX bus sample.{startedText} {_serialBusFrameFormatText} {limitation}";
            }

            var windowText = _serialBusUtilizationSnapshot.IsFullWindow
                ? "rolling 60.0 seconds"
                : FormattableString.Invariant($"{_serialBusUtilizationSnapshot.ObservationSeconds:0.0}-second warm-up window");
            var peakText = _serialBusUtilizationSnapshot.IsPeakAvailable
                ? FormattableString.Invariant(
                    $"Highest fixed one-second bucket in this window: {_serialBusUtilizationSnapshot.PeakBusyPercent:0.0}%.")
                : "PEAK becomes available after a complete 60-second window.";
            var characterMicroseconds = _serialBusUtilizationSnapshot.BitsPerCharacter /
                _serialBusUtilizationSnapshot.BaudRate * 1_000_000d;
            var coalescedText = _serialBusUtilizationSnapshot.HasCoalescedTiming
                ? " Timing storage saturated: some gaps were conservatively counted as busy."
                : string.Empty;
            return FormattableString.Invariant(
                $"{windowText}: average RX busy {_serialBusUtilizationSnapshot.BusyPercent:0.0}%. {peakText} {_serialBusUtilizationSnapshot.ReceivedBytes:0} RX bytes. Busy includes serial framing and one character of quiet time after each observed burst; only subsequent silence is IDLE. Idle qualification: {characterMicroseconds:0.###} µs ({_serialBusUtilizationSnapshot.BitsPerCharacter:0.#} bits ÷ {_serialBusUtilizationSnapshot.BaudRate:N0} bps), independent of HEX group timeout. Started {_serialBusMeasurementStartedAt?.LocalDateTime:HH:mm:ss}; reset reason: {_lastSerialBusMeasurementResetReason}. {_serialBusFrameFormatText} {limitation}{coalescedText}");
        }
    }

    public int HexGroupTimeoutMs
    {
        get => _currentUiSettings.HexGroupTimeoutMs;
        set
        {
            if (!ValidateIntRange("HEX group timeout (ms)", value, MinHexGroupTimeoutMs, MaxHexGroupTimeoutMs))
            {
                OnPropertyChanged();
                OnPropertyChanged(nameof(HexGroupTimeoutMsText));
                return;
            }

            var wasUserConfigured = _currentUiSettings.HexGroupTimeoutUserConfigured;
            _currentUiSettings.HexGroupTimeoutUserConfigured = true;
            if (_currentUiSettings.HexGroupTimeoutMs == value)
            {
                if (!wasUserConfigured)
                {
                    RecordSettingsChange(
                        "HEX group timeout",
                        SettingsApplyBehavior.Immediate,
                        $"{value} ms (custom)");
                    OnPropertyChanged(nameof(HexGroupTimeoutRecommendationText));
                    RefreshStatusBar();
                }
                return;
            }

            _currentUiSettings.HexGroupTimeoutMs = value;
            _logPipeline.ConfigureRxDisplay(_appliedRxDisplayMode, value);
            _appliedHexGroupTimeoutMs = value;

            RecordSettingsChange(
                "HEX group timeout",
                SettingsApplyBehavior.Immediate,
                $"{value} ms");

            OnPropertyChanged();
            _hexGroupTimeoutDraftText = value.ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(HexGroupTimeoutDraftText));
            OnPropertyChanged(nameof(HasPendingHexGroupTimeout));
            OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
            OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
            OnPropertyChanged(nameof(HexGroupTimeoutMsText));
            OnPropertyChanged(nameof(HexGroupTimeoutRecommendationText));
            RefreshStatusBar();
        }
    }

    public string HexGroupTimeoutDraftText
    {
        get => _hexGroupTimeoutDraftText;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_hexGroupTimeoutDraftText, value, StringComparison.Ordinal))
            {
                return;
            }

            _hexGroupTimeoutDraftText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasPendingHexGroupTimeout));
        }
    }

    public bool HasPendingHexGroupTimeout =>
        !int.TryParse(HexGroupTimeoutDraftText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
        parsed != HexGroupTimeoutMs;

    public string HexGroupTimeoutAppliedText
    {
        get
        {
            if (!IsConnected)
            {
                return UiText.Format("HexTimeoutNext", "Next: {0:N0} ms", HexGroupTimeoutMs);
            }

            if (!IsHexRxViewSelected)
            {
                return UiText.Format("HexTimeoutSaved", "Saved: {0:N0} ms", HexGroupTimeoutMs);
            }

            var fullyApplied = _logPipeline.HexGroupTimeoutMs == HexGroupTimeoutMs;
            return fullyApplied
                ? UiText.Format("HexTimeoutApplied", "Applied: {0:N0} ms", HexGroupTimeoutMs)
                : UiText.Format("HexTimeoutActive", "Active: {0:N0} ms", _logPipeline.HexGroupTimeoutMs);
        }
    }

    public string HexGroupTimeoutRecommendationText
    {
        get
        {
            var defaultTimeoutMs = HexGroupTimingPolicy.GetDefaultTimeoutMilliseconds(_currentSerialSettings);
            return _currentUiSettings.HexGroupTimeoutUserConfigured
                ? UiText.Format("HexCustomTimeoutHint", "Custom setting · Auto would use {0:N0} ms", defaultTimeoutMs)
                : $"Auto {defaultTimeoutMs:N0} ms";
        }
    }

    public string HexGroupTimeoutHeaderText
    {
        get
        {
            if (!IsHexRxViewSelected)
            {
                return string.Empty;
            }

            var activeTimeout = IsConnected
                ? _logPipeline.HexGroupTimeoutMs
                : HexGroupTimeoutMs;
            return $"HEX {activeTimeout:N0} ms";
        }
    }

    public double HexGroupTimeoutHeaderMinWidth => IsHexRxViewSelected ? 68d : 0d;

    public bool ApplyHexGroupTimeoutDraft()
    {
        HexTimeoutError = ValidateFormNumber(HexGroupTimeoutDraftText, MinHexGroupTimeoutMs,
            MaxHexGroupTimeoutMs, "ms", HexGroupTimeoutMs, out var normalized);
        if (HexTimeoutError.Length != 0) return false;

        HexGroupTimeoutMs = normalized;
        _hexGroupTimeoutDraftText = normalized.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(HexGroupTimeoutDraftText));
        OnPropertyChanged(nameof(HasPendingHexGroupTimeout));
        OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
        OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
        OnPropertyChanged(nameof(HexGroupTimeoutHeaderMinWidth));
        return true;
    }

    public string HexGroupTimeoutMsText
    {
        get => HexGroupTimeoutMs.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (TryParseIntSetting(
                "HEX group timeout (ms)",
                value,
                MinHexGroupTimeoutMs,
                MaxHexGroupTimeoutMs,
                out var parsed))
            {
                HexGroupTimeoutMs = parsed;
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public TxSendMode SelectedTxSendMode
    {
        get => _currentUiSettings.TxSendMode;
        set
        {
            var normalized = NormalizeTxSendMode(value);
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("Terminal / HEX mode selection is invalid.");
                OnPropertyChanged();
                return;
            }

            SelectedRxDisplayMode = normalized == TxSendMode.Hex
                ? RxDisplayMode.Hex
                : RxDisplayMode.Terminal;
        }
    }

    public bool IsTxLineEndingEffective => SelectedTxSendMode != TxSendMode.Hex;

    public string TxLineEndingToolTip => SelectedTxSendMode == TxSendMode.Hex
        ? UiText.Get("TxEndingHexHint", "HEX sends exactly the bytes you enter. Include 0D 0A if needed.")
        : UiText.Get("TxEndingTerminalHint", "Appended to the next command sent in Terminal mode.");

    private static RxDisplayMode NormalizeRxDisplayMode(RxDisplayMode mode)
    {
        return mode == RxDisplayMode.Hex
            ? RxDisplayMode.Hex
            : RxDisplayMode.Terminal;
    }

    private static TxSendMode NormalizeTxSendMode(TxSendMode mode)
    {
        return mode == TxSendMode.Hex
            ? TxSendMode.Hex
            : TxSendMode.Terminal;
    }

    private static string FormatRxDisplayModeName(RxDisplayMode mode)
    {
        return NormalizeRxDisplayMode(mode) == RxDisplayMode.Hex
            ? "HEX"
            : "Terminal";
    }

    private static string FormatTxSendModeName(TxSendMode mode)
    {
        return NormalizeTxSendMode(mode) == TxSendMode.Hex
            ? "HEX"
            : "Terminal";
    }

    private static LogRuleMatchMode ToLogRuleMode(RxDisplayMode mode)
    {
        return NormalizeRxDisplayMode(mode) == RxDisplayMode.Hex
            ? LogRuleMatchMode.Hex
            : LogRuleMatchMode.Terminal;
    }

    private void RefreshAutomaticHexGroupTimeoutDefault()
    {
        if (_currentUiSettings.HexGroupTimeoutUserConfigured)
        {
            return;
        }

        var defaultTimeoutMs = HexGroupTimingPolicy.GetDefaultTimeoutMilliseconds(_currentSerialSettings);
        if (_currentUiSettings.HexGroupTimeoutMs == defaultTimeoutMs)
        {
            return;
        }

        _currentUiSettings.HexGroupTimeoutMs = defaultTimeoutMs;
        _logPipeline.ConfigureRxDisplay(_appliedRxDisplayMode, defaultTimeoutMs);
        _appliedHexGroupTimeoutMs = defaultTimeoutMs;
        _hexGroupTimeoutDraftText = defaultTimeoutMs.ToString(CultureInfo.InvariantCulture);
        HexTimeoutError = string.Empty;
        OnPropertyChanged(nameof(HexGroupTimeoutMs));
        OnPropertyChanged(nameof(HexGroupTimeoutMsText));
        OnPropertyChanged(nameof(HexGroupTimeoutDraftText));
        OnPropertyChanged(nameof(HasPendingHexGroupTimeout));
        OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
        OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
    }

    private void ApplyRxDisplayRuntime(RxDisplayMode mode, int hexGroupTimeoutMs, string rebuildReason)
    {
        var normalizedMode = NormalizeRxDisplayMode(mode);
        if (_appliedRxDisplayMode != normalizedMode)
        {
            ClearVisibleLogState();
        }
        _logPipeline.ConfigureRxDisplay(normalizedMode, hexGroupTimeoutMs);
        SetVisibleLogRebuildReason(rebuildReason);
        Log.SetRxDisplayMode(normalizedMode, clearExisting: true);
        MarkSearchResultsStale();
        _appliedRxDisplayMode = normalizedMode;
        _appliedHexGroupTimeoutMs = hexGroupTimeoutMs;
    }

    internal static SerialReceiveOptions CreateLiveModeReceiveOptions(int hexGroupTimeoutMs)
    {
        return new SerialReceiveOptions
        {
            // Stable immediate-drain transport timing lets the pipeline switch
            // Terminal/HEX modes without closing and reopening the COM port.
            UseNativeIdleTimeout = false,
            IdleTimeoutMs = Math.Clamp(
                hexGroupTimeoutMs,
                SerialReceiveOptions.MinIdleTimeoutMs,
                SerialReceiveOptions.MaxIdleTimeoutMs)
        };
    }

    private static string FormatMockGeneratorPatternName(MockGeneratorPattern pattern)
    {
        return pattern switch
        {
            MockGeneratorPattern.NoNewlineZzz => "No-Newline zzz",
            MockGeneratorPattern.NoNewlineZzzBurst => "No-Newline zzz burst",
            MockGeneratorPattern.VisualHexPackets => "Visual HEX 3-5 ms",
            _ => "Normal Lines"
        };
    }

    public int SelectedDataBits
    {
        get => _currentSerialSettings.DataBits;
        set
        {
            if (value is < 5 or > 8)
            {
                RecordSettingsValidationError("Data bits must be between 5 and 8.");
                OnPropertyChanged();
                return;
            }

            if (_currentSerialSettings.DataBits == value)
            {
                return;
            }

            if (!_suppressSettingsApplyRecording && RequestLiveSerialParameter(current => current with { DataBits = value })) return;
            _currentSerialSettings.DataBits = value;
            RecordSettingsChange("Data bits", SettingsApplyBehavior.ReconnectRequired, value.ToString(CultureInfo.InvariantCulture));
            RefreshAutomaticHexGroupTimeoutDefault();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HexGroupTimeoutRecommendationText));
        }
    }

    public SerialParityMode SelectedParity
    {
        get => _currentSerialSettings.Parity;
        set
        {
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("Parity selection is invalid.");
                OnPropertyChanged();
                return;
            }

            if (_currentSerialSettings.Parity == value)
            {
                return;
            }

            if (!_suppressSettingsApplyRecording && RequestLiveSerialParameter(current => current with { Parity = value })) return;
            _currentSerialSettings.Parity = value;
            RecordSettingsChange("Parity", SettingsApplyBehavior.ReconnectRequired, value.ToString());
            RefreshAutomaticHexGroupTimeoutDefault();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HexGroupTimeoutRecommendationText));
        }
    }

    public SerialStopBitsMode SelectedStopBits
    {
        get => _currentSerialSettings.StopBits;
        set
        {
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("Stop bits selection is invalid.");
                OnPropertyChanged();
                return;
            }

            if (_currentSerialSettings.StopBits == value)
            {
                return;
            }

            if (!_suppressSettingsApplyRecording && RequestLiveSerialParameter(current => current with { StopBits = value })) return;
            _currentSerialSettings.StopBits = value;
            RecordSettingsChange("Stop bits", SettingsApplyBehavior.ReconnectRequired, value.ToString());
            RefreshAutomaticHexGroupTimeoutDefault();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HexGroupTimeoutRecommendationText));
        }
    }

    public SerialHandshakeMode SelectedHandshake
    {
        get => _currentSerialSettings.Handshake;
        set
        {
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("Handshake selection is invalid.");
                OnPropertyChanged();
                return;
            }

            if (_currentSerialSettings.Handshake == value)
            {
                return;
            }

            if (!_suppressSettingsApplyRecording && RequestLiveSerialParameter(current => current with
            {
                Handshake = value,
                RtsToggleOnTransmit = !SerialControlLinePolicy.UsesRtsHandshake(value) && current.RtsToggleOnTransmit
            })) return;
            _currentSerialSettings.Handshake = value;
            if (SerialControlLinePolicy.UsesRtsHandshake(value))
                _currentSerialSettings.RtsToggleOnTransmit = false;
            RecordSettingsChange("Handshake", SettingsApplyBehavior.ReconnectRequired, value.ToString());
            OnPropertyChanged();
            RefreshSerialControlLineProperties();
        }
    }

    public bool DtrEnable
    {
        get => IsConnected && SerialControlLinePolicy.IsManual(_serialControlLineStatus.Dtr)
            ? _serialControlLineStatus.Dtr == SerialControlLineMode.On : _currentSerialSettings.DtrEnable;
        set
        {
            RequestSerialControlLineChange(SerialControlLine.Dtr, value);
        }
    }

    public bool RtsEnable
    {
        get => IsConnected && SerialControlLinePolicy.IsManual(_serialControlLineStatus.Rts)
            ? _serialControlLineStatus.Rts == SerialControlLineMode.On : _currentSerialSettings.RtsEnable;
        set
        {
            RequestSerialControlLineChange(SerialControlLine.Rts, value);
        }
    }

    public RxLineEndingMode SelectedRxLineEnding
    {
        get => _currentSerialSettings.RxLineEnding;
        set
        {
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("RX line ending selection is invalid.");
                OnPropertyChanged();
                return;
            }

            if (_currentSerialSettings.RxLineEnding == value)
            {
                return;
            }

            _currentSerialSettings.RxLineEnding = value;
            RecordSettingsChange("RX line ending", SettingsApplyBehavior.ReconnectRequired, value.ToString());
            OnPropertyChanged();
        }
    }

    public RxEncodingMode SelectedRxEncoding
    {
        get => _currentSerialSettings.Encoding;
        set
        {
            if (!Enum.IsDefined(value))
            {
                RecordSettingsValidationError("RX encoding selection is invalid.");
                OnPropertyChanged();
                return;
            }

            if (_currentSerialSettings.Encoding == value)
            {
                return;
            }

            _currentSerialSettings.Encoding = value;
            RecordSettingsChange("RX encoding", SettingsApplyBehavior.ReconnectRequired, value.ToString());
            OnPropertyChanged();
        }
    }

    public bool FileLoggingEnabled
    {
        get => _currentLogSettings.FileLoggingEnabled;
        set
        {
            if (_currentLogSettings.FileLoggingEnabled == value)
            {
                return;
            }

            _ = SetFileLoggingEnabledAsync(value, recordSettingChange: true);
        }
    }

    public bool FileLoggingActive => FileLoggingEnabled && _fileLogWriter.State == FileLogWriterState.Running &&
        !string.IsNullOrWhiteSpace(_fileLogWriter.CurrentLogFilePath) && !(IsLogRenderingPaused && !FileLoggingWhileViewPaused);

    internal string FileLoggingStatus => FileLogStatus.Describe(FileLoggingEnabled, _fileLogWriter.State,
        !string.IsNullOrWhiteSpace(_fileLogWriter.CurrentLogFilePath), !string.IsNullOrWhiteSpace(_fileLogWriter.LastFileError),
        IsLogRenderingPaused && !FileLoggingWhileViewPaused);

    public string FileLoggingToggleText => !FileLoggingEnabled
        ? UiText.Get("StartLogSaving", "Start Logging")
        : FileLoggingStatus == "WAITING"
            ? UiText.Get("CancelPendingLogSaving", "Cancel pending logging")
            : UiText.Get("StopLogSaving", "Stop Logging");

    public string FileLoggingMainStatusText => $"Log Save: {FileLoggingStatus}";

    public string FileLoggingToolTip => !FileLoggingEnabled && !CanStartFileLogging
        ? (_isLogSaveDirectoryValidating ? LogFolderSummary : LogDirectoryError)
        : !string.IsNullOrWhiteSpace(_fileLogWriter.LastFileError)
        ? $"{_fileLogWriter.LastFileError} | Flushed: {_fileLogWriter.DurableLineCount:N0}; pending: {_fileLogWriter.PendingRequestCount:N0}; rejected: {_fileLogWriter.DroppedLineCount:N0}; unsaved: {_fileLogWriter.AbandonedLineCount:N0}; uncertain/replayed: {_fileLogWriter.UncertainLineCount:N0}. Stop logging, then start logging again to retry saving."
        : FileLoggingEnabled
        ? UiText.Format("StopLogSavingHelp", "File logging status: {0}. Click to stop saving; existing files are kept.", FileLoggingStatus)
        : UiText.Get("StartLogSavingHelp", "Not saving to a file. Click to start saving new serial logs; receiving and display continue independently.");

    public string FileLoggingToolbarToolTip => FileLoggingToolTip + "\n" + (CanExportLogHistory
        ? UiText.Get("LogHistoryContextHint", "Right-click to export logs or open the log file's folder.")
        : UiText.Get("OpenCurrentLogLocationHint", "Right-click to open the log file's folder."));

    public bool FileLoggingWhileViewPaused
    {
        get => _currentUiSettings.FileLoggingWhileViewPaused;
        set
        {
            if (_currentUiSettings.FileLoggingWhileViewPaused == value)
            {
                return;
            }

            _currentUiSettings.FileLoggingWhileViewPaused = value;
            RecordSettingsChange(
                "File logging while view paused",
                SettingsApplyBehavior.Immediate,
                value ? "enabled" : "disabled");
            OnPropertyChanged();
            OnPropertyChanged(nameof(PauseRenderingToolTip));
            RefreshLogFileActionProperties();
            SetFooter(CreateFooterStatus());
        }
    }

    public bool CanEditLogFileName =>
        !IsShuttingDown &&
        !FileLoggingEnabled &&
        !IsBusy &&
        Volatile.Read(ref _fileLoggingTransitionCount) == 0;

    public string LogSaveDirectory
    {
        get => _currentLogSettings.SaveDirectory;
        set => _ = SetLogSaveDirectoryAsync(value);
    }

    public bool SizeRotationEnabled
    {
        get => _currentLogSettings.SizeRotationEnabled;
        set
        {
            if (_currentLogSettings.SizeRotationEnabled == value)
            {
                return;
            }

            _currentLogSettings.SizeRotationEnabled = value;
            LogRotationError = string.Empty;
            EnsureDefaultSizeRotationBytes();
            ApplySizeRotationSettings();
            RecordSettingsChange("Size rotation", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanEditSizeRotationMegabytes));
        }
    }

    public string SizeRotationMegabytesText
    {
        get => (_currentLogSettings.SizeRotationBytes.GetValueOrDefault() / LogSettings.BytesPerMegabyte)
            .ToString(CultureInfo.InvariantCulture);
        set
        {
            if (string.IsNullOrWhiteSpace(value))
                value = LogSettings.DefaultSizeRotationMegabytes.ToString(CultureInfo.InvariantCulture);
            LogRotationError = ValidateFormNumber(value, MinSizeRotationMegabytes, MaxSizeRotationMegabytes,
                "MB", _currentLogSettings.SizeRotationBytes.GetValueOrDefault() / LogSettings.BytesPerMegabyte,
                out var parsed);
            if (LogRotationError.Length == 0)
            {
                _currentLogSettings.SizeRotationBytes = (long)parsed * LogSettings.BytesPerMegabyte;
                ApplySizeRotationSettings();
                RecordSettingsChange("Size rotation", SettingsApplyBehavior.Immediate, $"{parsed:N0} MB");
            }
            RestoreNumberText(nameof(SizeRotationMegabytesText));
        }
    }

    public int MaxVisibleLogLines
    {
        get => _currentUiSettings.MaxVisibleLogLines;
        set
        {
            if (!ValidateIntRange("Max visible log lines", value, MinVisibleLogLines, MaxVisibleLogLinesLimit))
            {
                OnPropertyChanged();
                OnPropertyChanged(nameof(MaxVisibleLogLinesText));
                return;
            }

            if (_currentUiSettings.MaxVisibleLogLines == value)
            {
                return;
            }

            _currentUiSettings.MaxVisibleLogLines = value;
            SetVisibleLogRebuildReason("visible log capacity change");
            Log.SetCapacity(value);
            _lastVisibleCapChangeTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
            MarkSearchResultsStale();
            RecordSettingsChange("Max visible log lines", SettingsApplyBehavior.Immediate, value.ToString(CultureInfo.InvariantCulture));
            OnPropertyChanged();
            OnPropertyChanged(nameof(MaxVisibleLogLinesText));
            OnPropertyChanged(nameof(EffectiveXtermScrollbackSize));
            OnPropertyChanged(nameof(LastVisibleCapChangeTimeText));
            RefreshStatusBar();
        }
    }

    public string MaxVisibleLogLinesText
    {
        get => MaxVisibleLogLines.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (TryParseIntSetting("Max visible log lines", value, MinVisibleLogLines, MaxVisibleLogLinesLimit, out var parsed))
            {
                MaxVisibleLogLines = parsed;
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public int MaxVisibleEventCount => _currentUiSettings.MaxVisibleEventCount;

    public int EffectiveXtermScrollbackSize => MaxVisibleLogLines;

    public int BeforeContextLines => _currentEventContextSettings.BeforeContextLines;

    public int AfterContextLines => _currentEventContextSettings.AfterContextLines;

    public string MarkerText
    {
        get => _markerText;
        set
        {
            if (SetProperty(ref _markerText, value))
            {
                _currentUiSettings.MarkerText = value?.Trim() ?? string.Empty;
                RecordSettingsChange("Marker text", SettingsApplyBehavior.Immediate, string.IsNullOrWhiteSpace(value) ? "default marker" : value.Trim());
            }
        }
    }

    public int SelectedMockStressLinesPerSecond
    {
        get => _selectedMockStressLinesPerSecond;
        set
        {
            if (!ValidateIntRange("Mock stress lines/sec", value, MinMockStressLinesPerSecond, MaxMockStressLinesPerSecond))
            {
                OnPropertyChanged();
                return;
            }

            if (SetProperty(ref _selectedMockStressLinesPerSecond, value))
            {
                _currentUiSettings.MockStressLinesPerSecond = value;
                ConfigureMockStressFromUi();
                RecordSettingsChange(
                    "Mock stress lines/sec",
                    SettingsApplyBehavior.Immediate,
                    SelectedMockStressLinesPerSecond.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    public int SelectedMockStressBurstSize
    {
        get => _selectedMockStressBurstSize;
        set
        {
            if (!ValidateIntRange("Mock stress burst size", value, MinMockStressBurstSize, MaxMockStressBurstSize))
            {
                OnPropertyChanged();
                return;
            }

            if (SetProperty(ref _selectedMockStressBurstSize, value))
            {
                _currentUiSettings.MockStressBurstSize = value;
                ConfigureMockStressFromUi();
                RecordSettingsChange(
                    "Mock stress burst",
                    SettingsApplyBehavior.Immediate,
                    SelectedMockStressBurstSize.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    public MockGeneratorPatternOption? SelectedMockGeneratorPatternOption
    {
        get => MockGeneratorPatternOptions.FirstOrDefault(option => option.Pattern == _selectedMockGeneratorPattern) ??
            MockGeneratorPatternOptions.FirstOrDefault();
        set
        {
            var pattern = value?.Pattern ?? MockGeneratorPattern.NormalLines;
            if (_selectedMockGeneratorPattern == pattern)
            {
                return;
            }

            _selectedMockGeneratorPattern = pattern;
            _currentUiSettings.MockGeneratorPattern = pattern;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedMockGeneratorPatternText));
            ConfigureMockStressFromUi();
            RecordSettingsChange("Mock pattern", SettingsApplyBehavior.Immediate, FormatMockGeneratorPatternName(pattern));
        }
    }

    public string SelectedMockGeneratorPatternText => FormatMockGeneratorPatternName(_selectedMockGeneratorPattern);

    public bool IsMockStressEventInjectionEnabled
    {
        get => _isMockStressEventInjectionEnabled;
        set
        {
            if (SetProperty(ref _isMockStressEventInjectionEnabled, value))
            {
                _currentUiSettings.MockStressEventInjectionEnabled = value;
                ConfigureMockStressFromUi();
                RecordSettingsChange("Mock event injection", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            }
        }
    }

    public bool IsMockStressInvalidByteInjectionEnabled
    {
        get => _isMockStressInvalidByteInjectionEnabled;
        set
        {
            if (SetProperty(ref _isMockStressInvalidByteInjectionEnabled, value))
            {
                _currentUiSettings.MockStressInvalidByteInjectionEnabled = value;
                ConfigureMockStressFromUi();
                RecordSettingsChange("Mock invalid byte injection", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            }
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                if (value) _connectionUptime = Stopwatch.StartNew();
                else _connectionUptime?.Stop();
                ConnectionRevision++;
                if (!value) AutoTriggersArmed = false;
                if (!value && !IsAutoReconnectRunning)
                    SwitchPortInputHistory(GetActualPortName(SelectedPort));
                OnPropertyChanged(nameof(ConnectionButtonText));
                OnPropertyChanged(nameof(ConnectionStateText));
                OnPropertyChanged(nameof(CompactConnectionStatusText));
                OnPropertyChanged(nameof(CanEditConnectionSettings));
                OnPropertyChanged(nameof(CanEditSizeRotationMegabytes));
                OnPropertyChanged(nameof(CanManualDisconnect));
                OnPropertyChanged(nameof(CanConnect));
                NotifyCommandStates();
                NotifyBridgePropertiesChanged();
            }
        }
    }

    public bool IsAutoReconnectRunning
    {
        get => _isAutoReconnectRunning;
        private set
        {
            if (SetProperty(ref _isAutoReconnectRunning, value))
            {
                OnPropertyChanged(nameof(ConnectionButtonText));
                OnPropertyChanged(nameof(CanEditConnectionSettings));
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(CanToggleConnection));
                OnPropertyChanged(nameof(AutoReconnectStatusText));
                OnPropertyChanged(nameof(ConnectionStateText));
                OnPropertyChanged(nameof(CanChangeTerminalMode));
                NotifyCommandStates();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanEditConnectionSettings));
                OnPropertyChanged(nameof(CanEditSizeRotationMegabytes));
                OnPropertyChanged(nameof(CanEditLogFileName));
                OnPropertyChanged(nameof(CanEditLogSaveDirectory));
                OnPropertyChanged(nameof(CanManualDisconnect));
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(CanEditCommandSequences));
                OnPropertyChanged(nameof(CanEditSelectedCommandSequence));
                OnPropertyChanged(nameof(CanEditSelectedCommandSequenceStep));
                NotifyCommandStates();
                NotifyBridgePropertiesChanged();
            }
        }
    }

    public bool CanEditConnectionSettings => !IsShuttingDown && !IsConnected && !IsBusy && !IsModbusBusy && !IsAutoReconnectRunning && !IsAutomationBusy;

    public bool CanEditSizeRotationMegabytes => !IsShuttingDown && !IsBusy && SizeRotationEnabled;

    public bool CanManualDisconnect => IsConnected && !IsBusy;

    public bool CanToggleConnection => IsAutoReconnectRunning || (IsConnected ? CanManualDisconnect : CanConnect);

    public bool CanConnect =>
        !IsShuttingDown && !IsConnected &&
        !IsModbusBusy &&
        !_isLogSaveDirectoryValidating &&
        !IsAutomationBusy &&
        !IsBusy &&
        !IsAutoReconnectRunning &&
        SelectedPortAvailable && OtherPortOwner is null &&
        BaudRates.Contains(SelectedBaudRate);

    public int AutoReconnectAttemptCount => Volatile.Read(ref _autoReconnectAttemptCount);

    public long AutoReconnectSuccessCount => Interlocked.Read(ref _autoReconnectSuccessCount);

    public long AutoReconnectFailureCount => Interlocked.Read(ref _autoReconnectFailureCount);

    public string LastAutoReconnectError => _lastAutoReconnectError;

    public string AutoReconnectStatusText => IsAutoReconnectRunning
        ? UiText.Format("ReconnectWait", "Attempt {0:N0} · next {1}", AutoReconnectAttemptCount, _autoReconnectNextDelayText)
        : AutoReconnectEnabled
            ? "Ready after an unexpected disconnect"
            : "Off";

    public bool IsLogRenderingPaused
    {
        get
        {
            lock (_viewPauseGate)
            {
                return _viewPause.State != ViewPauseState.Live;
            }
        }
    }

    public bool IsManualLogRenderingPaused => IsLogRenderingPaused;

    public bool IsViewPauseTransitioning
    {
        get
        {
            lock (_viewPauseGate)
            {
                return _viewPause.State == ViewPauseState.Pausing;
            }
        }
    }

    public bool IsViewFullyPaused
    {
        get
        {
            lock (_viewPauseGate)
            {
                return _viewPause.State == ViewPauseState.Paused;
            }
        }
    }

    public bool IsXtermAppendBackpressureActive => _isXtermAppendBackpressureActive;

    public bool IsEffectiveXtermAutoScrollEnabled =>
        IsAutoScrollEnabled && !IsXtermAppendBackpressureActive;

    public bool IsEventAutoScrollSuppressedByXtermBackpressure =>
        IsXtermAppendBackpressureActive && IsEventAutoScrollEnabled;

    public string AutoScrollToolTip => IsAutoScrollEnabled
        ? UiText.Get("FollowLatestLogOn", "Follow latest logs: on. Click to stop following. Enter in the log also toggles this.")
        : UiText.Get("FollowLatestLogOff", "Follow latest logs: off. Click to follow new logs. Enter in the log also toggles this.");

    public bool IsAutoScrollEnabled
    {
        get => _isAutoScrollEnabled;
        set
        {
            if (SetProperty(ref _isAutoScrollEnabled, value))
            {
                _currentUiSettings.AutoScrollEnabled = value;
                OnPropertyChanged(nameof(AutoScrollToolTip));
                OnPropertyChanged(nameof(IsEffectiveXtermAutoScrollEnabled));
                RecordSettingsChange("xterm auto-scroll", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
                RecordAutoScrollAction(value ? "Auto Scroll enabled" : "Auto Scroll disabled", null);
            }
        }
    }

    public bool ConfirmBeforeDisconnect
    {
        get => _currentUiSettings.ConfirmBeforeDisconnect;
        set
        {
            if (_currentUiSettings.ConfirmBeforeDisconnect == value)
            {
                return;
            }

            _currentUiSettings.ConfirmBeforeDisconnect = value;
            RecordSettingsChange("Confirm before disconnect", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            OnPropertyChanged();
        }
    }

    public bool AutoReconnectEnabled
    {
        get => _currentUiSettings.AutoReconnectEnabled;
        set
        {
            if (_currentUiSettings.AutoReconnectEnabled == value)
            {
                return;
            }

            _currentUiSettings.AutoReconnectEnabled = value;
            if (value && IsConnected && !CurrentPortIsMock && !IsTxHeld)
            {
                Volatile.Write(ref _autoReconnectArmed, 1);
            }
            else if (!value)
            {
                Volatile.Write(ref _autoReconnectArmed, 0);
                if (IsAutoReconnectRunning)
                {
                    _autoReconnectCancellation?.Cancel();
                    _ = StopCanceledAutoReconnectAsync();
                }
            }

            RecordSettingsChange("Auto reconnect", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            NotifyAutoReconnectPropertiesChanged();
        }
    }

    public bool ShowTimestampInLogView
    {
        get => _currentUiSettings.ShowTimestampInLogView;
        set
        {
            if (_currentUiSettings.ShowTimestampInLogView == value)
            {
                return;
            }

            try
            {
                _currentUiSettings.ShowTimestampInLogView = value;
                _ = ApplyVisibleLogViewAsync(recordStatus: false, presentationReason: "timestamp display change");
                _lastTimestampDisplayModeChangeTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
                _lastTimestampDisplayModeError = string.Empty;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LastTimestampDisplayModeChangeTimeText));
                OnPropertyChanged(nameof(LastTimestampDisplayModeError));
                RefreshSelectedEventContextText();
                InvalidateSearchResultsForCriteriaChange();
                RecordSettingsChange("Show timestamp in log view", SettingsApplyBehavior.Immediate, value ? "shown" : "hidden");
            }
            catch (Exception ex)
            {
                RecordTimestampDisplayModeError($"Timestamp display mode update failed: {ex.Message}");
                OnPropertyChanged();
            }
        }
    }

    public bool ShowRxTxDirectionPrefixInLogView
    {
        get => _currentUiSettings.ShowRxTxDirectionPrefixInLogView;
        set
        {
            if (_currentUiSettings.ShowRxTxDirectionPrefixInLogView == value)
            {
                return;
            }

            _currentUiSettings.ShowRxTxDirectionPrefixInLogView = value;
            _ = ApplyVisibleLogViewAsync(recordStatus: false, presentationReason: "RX/TX direction prefix display change");
            OnPropertyChanged();
            InvalidateSearchResultsForCriteriaChange();
            RecordSettingsChange(
                "Show RX/TX direction prefixes in log view",
                SettingsApplyBehavior.Immediate,
                value ? "shown" : "hidden");
        }
    }

    public IReadOnlyList<AppTheme> AppThemeOptions { get; } = Enum.GetValues<AppTheme>();

    public AppTheme SelectedAppTheme
    {
        get => _currentUiSettings.Theme;
        set
        {
            if (!Enum.IsDefined(value) || _currentUiSettings.Theme == value)
            {
                return;
            }

            _currentUiSettings.Theme = value;
            OnPropertyChanged();
            RecordSettingsChange("Theme", SettingsApplyBehavior.Immediate, value.ToString());
        }
    }

    public bool CuteBackgroundMode
    {
        get => _currentUiSettings.CuteBackgroundMode;
        set
        {
            if (_currentUiSettings.CuteBackgroundMode == value)
            {
                return;
            }

            _currentUiSettings.CuteBackgroundMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CuteBackgroundLayerOpacity));
            OnPropertyChanged(nameof(CuteBackgroundOpacity));
            OnPropertyChanged(nameof(CuteBackgroundOpacityPercent));
            OnPropertyChanged(nameof(CuteBackgroundTransparencyPercent));
            RecordSettingsChange("Cute background mode", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            RefreshStatusBar();
        }
    }

    public string CuteBackgroundImagePath
    {
        get => _currentUiSettings.CuteBackgroundImagePath;
        set
        {
            _currentUiSettings.EnsureBackgroundPresets();
            var normalized = value?.Trim() ?? string.Empty;
            if (string.Equals(_currentUiSettings.CuteBackgroundImagePath, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _currentUiSettings.CuteBackgroundImagePath = normalized;
            _currentUiSettings.BackgroundPresets![_currentUiSettings.SelectedBackgroundPreset - 1].ImagePath = normalized;
            OnPropertyChanged();
            RecordSettingsChange(
                "Custom cute background image",
                SettingsApplyBehavior.Immediate,
                string.IsNullOrWhiteSpace(normalized) ? "(none)" : normalized);
            RefreshStatusBar();
        }
    }

    public double CuteBackgroundLayerOpacity => CuteBackgroundMode ? 1.0 : 0.0;

    public double CuteBackgroundOpacity
    {
        get => _currentUiSettings.CuteBackgroundOpacity;
        set
        {
            _currentUiSettings.EnsureBackgroundPresets();
            if (!double.IsFinite(value))
            {
                return;
            }

            var clamped = Math.Clamp(value, MinCuteBackgroundOpacity, MaxCuteBackgroundOpacity);
            if (Math.Abs(_currentUiSettings.CuteBackgroundOpacity - clamped) < 0.0001)
            {
                return;
            }

            _currentUiSettings.CuteBackgroundOpacity = clamped;
            _currentUiSettings.BackgroundPresets![_currentUiSettings.SelectedBackgroundPreset - 1].Opacity = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CuteBackgroundOpacityPercent));
            OnPropertyChanged(nameof(CuteBackgroundTransparencyPercent));
            RecordSettingsChange(
                "Cute background opacity",
                SettingsApplyBehavior.Immediate,
                $"{CuteBackgroundOpacityPercent:0.##}%");
            RefreshStatusBar();
        }
    }

    public int CuteBackgroundOpacityPercent
    {
        get => (int)Math.Round(CuteBackgroundOpacity * 100.0, MidpointRounding.AwayFromZero);
        set => CuteBackgroundOpacity = Math.Clamp(value, 0, 100) / 100.0;
    }

    public int CuteBackgroundTransparencyPercent
    {
        get => 100 - CuteBackgroundOpacityPercent;
        set => CuteBackgroundOpacityPercent = 100 - Math.Clamp(value, 0, 100);
    }

    public bool CuteBackgroundFileExists => _cuteBackgroundFileExists;

    public bool CuteBackgroundLoaded => _cuteBackgroundLoaded;

    public string CuteBackgroundSource => _cuteBackgroundSource;

    public string CuteBackgroundBundledPath => _cuteBackgroundBundledPath;

    public string CuteBackgroundLoadError => _cuteBackgroundLoadError;

    public string CuteBackgroundLastAppliedTimeText => _cuteBackgroundLastAppliedTimeText;

    public long CuteBackgroundApplyCount => Interlocked.Read(ref _cuteBackgroundApplyCount);

    public long CuteBackgroundImageReloadCount => Interlocked.Read(ref _cuteBackgroundImageReloadCount);

    public long CuteBackgroundSkippedUnchangedCount => Interlocked.Read(ref _cuteBackgroundSkippedUnchangedCount);

    private async Task ResetCuteBackgroundAsync()
    {
        CuteBackgroundImagePath = string.Empty;
        RecordSettingsChange(
            "Custom cute background image",
            SettingsApplyBehavior.Immediate,
            "reset to bundled default");
        SetStatus("Cute background reset to bundled default.");
        RefreshStatusBar();
        await SaveProfileAsync();
    }

    public void RecordCuteBackgroundApplySkipped()
    {
        Interlocked.Increment(ref _cuteBackgroundSkippedUnchangedCount);
        OnPropertyChanged(nameof(CuteBackgroundSkippedUnchangedCount));
    }

    public void RecordCuteBackgroundImageReloaded()
    {
        Interlocked.Increment(ref _cuteBackgroundImageReloadCount);
        OnPropertyChanged(nameof(CuteBackgroundImageReloadCount));
    }

    public void RecordCuteBackgroundApplyResult(
        bool fileExists,
        bool loaded,
        string? error,
        string? source = null,
        string? bundledPath = null)
    {
        Interlocked.Increment(ref _cuteBackgroundApplyCount);
        _cuteBackgroundLastAppliedTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        _cuteBackgroundFileExists = fileExists;
        _cuteBackgroundLoaded = loaded;
        if (source is not null)
        {
            _cuteBackgroundSource = string.IsNullOrWhiteSpace(source) ? "none" : source.Trim();
        }

        if (bundledPath is not null)
        {
            _cuteBackgroundBundledPath = bundledPath.Trim();
        }

        _cuteBackgroundLoadError = error?.Trim() ?? string.Empty;

        if (CuteBackgroundMode && !string.IsNullOrWhiteSpace(_cuteBackgroundLoadError))
        {
            SetStatus(_cuteBackgroundLoadError);
            if (!loaded)
            {
                _lastBackgroundError = _cuteBackgroundLoadError;
            }
            else
            {
                _lastBackgroundError = string.Empty;
            }
        }
        else if (loaded)
        {
            _lastBackgroundError = string.Empty;
        }

        OnPropertyChanged(nameof(CuteBackgroundLastAppliedTimeText));
        OnPropertyChanged(nameof(CuteBackgroundApplyCount));
        OnPropertyChanged(nameof(CuteBackgroundFileExists));
        OnPropertyChanged(nameof(CuteBackgroundLoaded));
        OnPropertyChanged(nameof(CuteBackgroundSource));
        OnPropertyChanged(nameof(CuteBackgroundBundledPath));
        OnPropertyChanged(nameof(CuteBackgroundLoadError));
        RefreshStatusBar();
    }

    public void RecordCuteBackgroundLoadResult(bool fileExists, bool loaded, string? error)
    {
        RecordCuteBackgroundApplyResult(fileExists, loaded, error);
    }

    public bool ShowMockTestPort
    {
        get => _currentUiSettings.ShowMockTestPort;
        set
        {
            if (_currentUiSettings.ShowMockTestPort == value)
            {
                return;
            }

            _currentUiSettings.ShowMockTestPort = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentPortIsMock));
            RecordSettingsChange("Show MOCK test port", SettingsApplyBehavior.Immediate, value ? "shown" : "hidden");

            if (!value && CurrentPortIsMock)
            {
                SetStatus(IsConnected
                    ? "MOCK test port hidden. Current MOCK connection stays active until disconnect."
                    : "MOCK test port hidden.");
            }

            _ = RefreshPortsAsync();
            RefreshStatusBar();
        }
    }

    public string ConnectionButtonText => IsAutoReconnectRunning
        ? UiText.Get("ActionCancelRetry", "Cancel Reconnect")
        : IsConnected
            ? UiText.Get("ActionDisconnect", "Disconnect")
            : UiText.Get("ActionConnect", "Connect");

    public string PauseRenderingButtonText => IsViewPauseTransitioning
        ? UiText.Get("ActionPausing", "Pausing View")
        : IsViewFullyPaused
            ? UiText.Get("ActionResume", "Resume Live")
            : UiText.Get("ActionPause", "Pause View");

    public string CompactPauseRenderingButtonText => IsLogRenderingPaused ? ">" : "||";

    public string CompactPauseRenderingButtonGlyph => IsLogRenderingPaused ? "\uE768" : "\uE769";

    public string PauseRenderingIconVisibility => IsLogRenderingPaused ? "Collapsed" : "Visible";

    public string ResumeRenderingIconVisibility => IsLogRenderingPaused ? "Visible" : "Collapsed";

    public string PauseRenderingToolTip => IsViewPauseTransitioning
        ? UiText.Get("PausePendingHint", "Finishing display work accepted before the pause boundary. RX, file logging, and events continue.")
        : IsViewFullyPaused
        ? UiText.Get("ResumeViewHint", "Resume live display. Data received while paused is not replayed in the view.")
        : FileLoggingWhileViewPaused
            ? UiText.Get("PauseKeepLogHint", "Freeze the current view. RX, parsing, events, and file logging continue; paused data is not replayed.")
            : UiText.Get("PauseSkipLogHint", "Freeze the current view. RX, parsing, and events continue; paused data is omitted from both the view and file log.");

    public string RenderingPauseReason => IsViewPauseTransitioning
        ? "view pause drain"
        : IsViewFullyPaused
            ? "view paused"
        : _isXtermAppendBackpressureActive
            ? "xterm append backlog"
            : "none";

    public string ConnectionStateText
    {
        get
        {
            if (!IsConnected && OtherPortOwner is { } owner) return $"{SelectedPort} · {owner.TabLabel} 탭에서 사용 중";
            if (IsAutoReconnectRunning) return $"{SelectedPort} · {AutoReconnectStatusText}";
            if (string.IsNullOrWhiteSpace(SelectedPort)) return UiText.Get("PortSelectionHint", "Select a port to connect");
            var state = _serialService.ConnectionState switch
            {
                SerialConnectionState.Connecting => UiText.Get("PortStateConnecting", "Connecting"),
                SerialConnectionState.Connected => UiText.Get("PortStateConnected", "Connected"),
                SerialConnectionState.Disconnecting => UiText.Get("PortStateDisconnecting", "Disconnecting"),
                SerialConnectionState.Disconnected => UiText.Get("PortStateDisconnected", "Disconnected"),
                SerialConnectionState.Faulted => UiText.Get("PortStateFaulted", "Faulted"),
                var other => other.ToString()
            };
            return $"{state} · {SelectedPort} · {SelectedBaudRate:N0} bps";
        }
    }

    public bool IsSerialConnectionFaulted => Volatile.Read(ref _serialConnectionFaulted) != 0;

    public string CompactConnectionStatusText => string.IsNullOrWhiteSpace(StatusText)
        ? ConnectionStateText
        : $"{ConnectionStateText} | {StatusText}";

    public string RenderingStateText => IsVisualAppendSuspendedForMinimize
        ? "Rendering suspended: minimized"
        : IsViewPauseTransitioning
            ? "Rendering state: pausing view"
            : IsViewFullyPaused
                ? "Rendering paused: view paused"
            : _isXtermAppendBackpressureActive
                ? "Rendering catching up: xterm backlog"
            : "Rendering live";

    public int PendingVisualLineCount => _logBatchDispatcher.PendingItemCount;

    internal UiResponsivenessMonitor? UiMonitor
    {
        get => _logBatchDispatcher.Monitor;
        set => _logBatchDispatcher.Monitor = value;
    }

    public long CurrentViewPauseOmittedLineCount
    {
        get { lock (_viewPauseGate) return _viewPause.CurrentOmittedFromView; }
    }

    public long TotalViewPauseOmittedLineCount
    {
        get { lock (_viewPauseGate) return _viewPause.TotalOmittedFromView; }
    }

    public long ViewPauseCount
    {
        get { lock (_viewPauseGate) return _viewPause.PauseCount; }
    }

    public string LastViewPauseSummary
    {
        get { lock (_viewPauseGate) return _viewPause.LastSummary; }
    }

    public long VisualDispatcherFlushCount => _logBatchDispatcher.FlushCount;

    public int MaxVisualDispatcherBatchSize => _logBatchDispatcher.MaxBatchSize;

    public bool SmoothLogRenderingEnabled => true;

    public int VisualRenderIntervalMs => SmoothVisualRenderIntervalMs;

    public int VisualDrainBatchSize => SmoothVisualAppendMaxLines;

    public int VisualDrainMaxChars => SmoothVisualAppendMaxChars;

    public int LastVisualAppendLineCount => Volatile.Read(ref _lastVisualAppendLineCount);

    public int MaxVisualAppendLineCount => Volatile.Read(ref _maxVisualAppendLineCount);

    public long VisualAppendBatchCount => Interlocked.Read(ref _visualAppendBatchCount);

    public long MaxVisualBacklogLineCount => Interlocked.Read(ref _maxVisualBacklogLineCount);

    public string ActiveLogViewModeText => "xterm.js";

    public int ActiveHighlightRuleCount =>
        LogRules.Count(rule =>
            rule.Enabled &&
            rule.Mode == ToLogRuleMode(SelectedRxDisplayMode) &&
            rule.UseForHighlight &&
            !string.IsNullOrWhiteSpace(rule.Keyword));

    public int ActiveEventLogRuleCount =>
        LogRules.Count(rule =>
            rule.Enabled &&
            rule.Mode == ToLogRuleMode(SelectedRxDisplayMode) &&
            rule.UseForEvent &&
            !string.IsNullOrWhiteSpace(rule.Keyword));

    public int ActiveViewFilterRuleCount =>
        LogRules.Count(rule =>
            rule.Enabled &&
            rule.Mode == ToLogRuleMode(SelectedRxDisplayMode) &&
            rule.UseAsViewFilter &&
            !string.IsNullOrWhiteSpace(rule.Keyword));

    public int TerminalLogRuleCount =>
        LogRules.Count(rule => rule.Mode == LogRuleMatchMode.Terminal);

    public int HexLogRuleCount =>
        LogRules.Count(rule => rule.Mode == LogRuleMatchMode.Hex);

    public int InvalidHexLogRuleCount =>
        LogRules.Count(IsInvalidHexLogRule);

    public string LastInvalidHexLogRuleName =>
        LogRules.LastOrDefault(IsInvalidHexLogRule) is { } rule
            ? FormatRuleName(rule)
            : string.Empty;

    public string LastInvalidHexLogRuleError =>
        LogRules.LastOrDefault(IsInvalidHexLogRule) is { } rule
            ? GetHexRuleParseError(rule)
            : string.Empty;

    public bool IsMockStressRunning => _serialService.IsMockStressRunning;

    public string MockStressStatusText => _serialService.MockGeneratorPattern switch
    {
        MockGeneratorPattern.NormalLines =>
            $"{_serialService.MockStressStatus}; Missing sequences: {MockMissingSequenceCount:N0}",
        MockGeneratorPattern.VisualHexPackets =>
            $"{_serialService.MockStressStatus}; Packets: {MockGeneratedLineCount:N0}",
        _ => $"{_serialService.MockStressStatus}; z bytes: {MockNoNewlineEmittedBytes:N0}"
    };

    public long MockGeneratedLineCount => _serialService.MockGeneratedLineCount;

    public bool IsMockNoNewlineActive => _serialService.IsMockNoNewlineActive;

    public long MockNoNewlineEmittedBytes => _serialService.MockNoNewlineEmittedBytes;

    public long MockExpectedSequence => Interlocked.Read(ref _mockExpectedSequence);

    public long MockLastGeneratedSequence => _serialService.MockLastGeneratedSequence;

    public long MockLastParsedSequence => Interlocked.Read(ref _mockLastParsedSequence);

    public long MockMissingSequenceCount => Interlocked.Read(ref _mockMissingSequenceCount);

    public long MockDuplicateSequenceCount => Interlocked.Read(ref _mockDuplicateSequenceCount);

    public long MockOutOfOrderSequenceCount => Interlocked.Read(ref _mockOutOfOrderSequenceCount);

    public long MockMalformedSequenceCount => Interlocked.Read(ref _mockMalformedSequenceCount);

    public string LastMockSequenceError => _lastMockSequenceError;

    public bool IsXtermReady
    {
        get => _isXtermReady;
        private set => SetProperty(ref _isXtermReady, value);
    }

    public long SentCommandCount => Interlocked.Read(ref _sentCommandCount);

    public long TxErrorCount => Interlocked.Read(ref _txErrorCount);

    public long MarkerCount => Interlocked.Read(ref _markerCount);

    public long MarkerInsertErrorCount => Interlocked.Read(ref _markerInsertErrorCount);

    public long XtermAppendedLineCount => Interlocked.Read(ref _xtermAppendedLineCount);

    public long XtermAppendBatchCount => Interlocked.Read(ref _xtermAppendBatchCount);

    public long XtermAppendErrorCount => Interlocked.Read(ref _xtermAppendErrorCount);

    public long XtermFontLoadWarningCount => Interlocked.Read(ref _xtermFontLoadWarningCount);

    public long XtermPendingCharacterCount => Interlocked.Read(ref _xtermPendingCharacterCount);

    public long MaxXtermPendingCharacterCount => Interlocked.Read(ref _maxXtermPendingCharacterCount);

    public bool IsWindowMinimized => _isWindowMinimized;

    public bool IsVisualAppendSuspendedForMinimize => _isVisualAppendSuspendedForMinimize;

    public bool XtermNeedsFullRerenderAfterRestore => _xtermNeedsFullRerenderAfterRestore;

    public string LastWindowMinimizeTimeText => _lastWindowMinimizeTimeText;

    public string LastWindowRestoreTimeText => _lastWindowRestoreTimeText;

    public string RestoreRenderStartedTimeText => _restoreRenderStartedTimeText;

    public string RestoreRenderCompletedTimeText => _restoreRenderCompletedTimeText;

    public string RestoreRenderDurationText => _restoreRenderDurationText;

    public int RestoreRenderedLineCount => Volatile.Read(ref _restoreRenderedLineCount);

    public string LastRestoreRenderMode => _lastRestoreRenderMode;

    public long RestoreFullRerenderSuppressedCount => Interlocked.Read(ref _restoreFullRerenderSuppressedCount);

    public long WindowActivationRerenderSuppressedCount => Interlocked.Read(ref _windowActivationRerenderSuppressedCount);

    public long LastRenderedSequenceId => Interlocked.Read(ref _lastRenderedSequenceId);

    public long PendingVisualDeltaLineCount => Interlocked.Read(ref _pendingVisualDeltaLineCount);

    public bool IsFullXtermRerenderInProgress => _isFullXtermRerenderInProgress;

    public string LastFullXtermRerenderReason => _lastFullXtermRerenderReason;

    public int LastFullXtermRerenderLineCount => Volatile.Read(ref _lastFullXtermRerenderLineCount);

    public string LastFullXtermRerenderDurationText => _lastFullXtermRerenderDurationText;

    public bool LastFullXtermScrollRestoreAttempted => _lastFullXtermScrollRestoreAttempted;

    public string LastFullXtermFinalScrollAction => _lastFullXtermFinalScrollAction;

    public long SuppressedIntermediateAutoScrollCount => Interlocked.Read(ref _suppressedIntermediateAutoScrollCount);

    public long FullXtermRerenderRequestCount => Interlocked.Read(ref _fullXtermRerenderRequestCount);

    public long FullXtermRerenderCoalescedCount => Interlocked.Read(ref _fullXtermRerenderCoalescedCount);

    public long FullXtermRerenderCanceledCount => Interlocked.Read(ref _fullXtermRerenderCanceledCount);

    public long LastFullXtermRerenderGeneration => Interlocked.Read(ref _lastFullXtermRerenderGeneration);

    public int LastFullXtermClearCount => Volatile.Read(ref _lastFullXtermClearCount);

    public int LastFullXtermVisibilityToggleCount => Volatile.Read(ref _lastFullXtermVisibilityToggleCount);

    public string LastFullXtermRerenderError => _lastFullXtermRerenderError;

    public long MinimizedVisualCoalescedLineCount => Interlocked.Read(ref _minimizedVisualCoalescedLineCount);

    public long MinimizedVisualCoalescedCharacterCount => Interlocked.Read(ref _minimizedVisualCoalescedCharacterCount);

    public long MaxMinimizedVisualCoalescedLineCount => Interlocked.Read(ref _maxMinimizedVisualCoalescedLineCount);

    public long MaxMinimizedVisualCoalescedCharacterCount => Interlocked.Read(ref _maxMinimizedVisualCoalescedCharacterCount);

    public int SuspendedXtermPendingLineCount => Volatile.Read(ref _suspendedXtermPendingLineCount);

    public long SuspendedXtermPendingCharacterCount => Interlocked.Read(ref _suspendedXtermPendingCharacterCount);

    public long SuspendedXtermQueueCollapseCount => Interlocked.Read(ref _suspendedXtermQueueCollapseCount);

    public string LastSuspendedXtermQueueCollapseReason => _lastSuspendedXtermQueueCollapseReason;

    public int LastXtermAppendLineCount => Volatile.Read(ref _lastXtermAppendLineCount);

    public int LastXtermAppendCharacterCount => Volatile.Read(ref _lastXtermAppendCharacterCount);

    public int MaxXtermAppendLineCount => Volatile.Read(ref _maxXtermAppendLineCount);

    public int MaxXtermAppendCharacterCount => Volatile.Read(ref _maxXtermAppendCharacterCount);

    public string LastXtermAppendDurationText => $"{Interlocked.Read(ref _lastXtermAppendDurationMs):N0} ms";

    public string MaxXtermAppendDurationText => $"{Interlocked.Read(ref _maxXtermAppendDurationMs):N0} ms";

    public long XtermBackpressureEventAutoScrollSuppressedCount =>
        Interlocked.Read(ref _xtermBackpressureEventAutoScrollSuppressedCount);

    public long XtermBackpressureAutoScrollSuppressedCount =>
        Interlocked.Read(ref _xtermBackpressureAutoScrollSuppressedCount);

    public long XtermBackpressureFullRerenderDeferredCount =>
        Interlocked.Read(ref _xtermBackpressureFullRerenderDeferredCount);

    public long XtermCopyRequestCount => Interlocked.Read(ref _xtermCopyRequestCount);

    public long XtermCopiedCharacterCount => Interlocked.Read(ref _xtermCopiedCharacterCount);

    public long XtermCopyErrorCount => Interlocked.Read(ref _xtermCopyErrorCount);

    public long XtermSearchRequestCount => Interlocked.Read(ref _xtermSearchRequestCount);

    public long XtermSearchHitCount => Interlocked.Read(ref _xtermSearchHitCount);

    public long XtermSearchErrorCount => Interlocked.Read(ref _xtermSearchErrorCount);

    public string LastSentCommandText => _lastSentCommandText;

    public TxSendMode LastTxMode => _lastTxMode;

    public string LastTxRawInput => _lastTxRawInput;

    public int LastTxByteCount => _lastTxByteCount;

    public string LastTxHexParseError => _lastTxHexParseError;

    public string LastMarkerText => _lastMarkerText;

    public string LastMarkerAction => _lastMarkerAction;

    public string LastMarkerError => _lastMarkerError;

    public string SessionName
    {
        get => _sessionName;
        set
        {
            if (SetProperty(ref _sessionName, value))
            {
                RecordSettingsChange("Log file name", SettingsApplyBehavior.NextLogStart, string.IsNullOrWhiteSpace(value) ? "(automatic)" : value);
                OnPropertyChanged(nameof(LogFileName));
                OnPropertyChanged(nameof(ConfiguredLogFileNameDisplayText));
            }
        }
    }

    public string LogFileName
    {
        get => SessionName;
        set => SessionName = value;
    }

    public string ConfiguredLogFileNameDisplayText => string.IsNullOrWhiteSpace(LogFileName)
        ? "(automatic timestamp name)"
        : LogFileName;

    public string CurrentSessionName
    {
        get => _currentSessionName;
        private set
        {
            if (SetProperty(ref _currentSessionName, value))
            {
                OnPropertyChanged(nameof(CurrentSessionDisplayText));
                OnPropertyChanged(nameof(ActiveLogFileName));
                EndSessionCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string CurrentSessionDisplayText => string.IsNullOrWhiteSpace(CurrentSessionName)
        ? "(none)"
        : CurrentSessionName;

    public string SessionStartedTimeText => _sessionStartedTime?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "(none)";

    public string LastSessionAction => _lastSessionAction;

    public string LastSessionError => _lastSessionError;

    public long SessionErrorCount => Interlocked.Read(ref _sessionErrorCount);

    public string ActiveLogFileName => CurrentSessionName;

    public string LastTxError => _lastTxError;

    public string LastXtermAppendError => _lastXtermAppendError;

    public string LastXtermFontLoadWarning => _lastXtermFontLoadWarning;

    public string LastXtermCopyError => _lastXtermCopyError;

    public string LastXtermSearchError => _lastXtermSearchError;

    public string LastSentCommandTimeText => _lastSentCommandTime?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "(none)";

    public string LastMarkerTimeText => _lastMarkerTime?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "(none)";

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                if (!_isApplyingSearchHistory)
                {
                    ResetSearchHistoryNavigation();
                }

                _currentUiSettings.LastSearchText = value ?? string.Empty;
                InvalidateSearchResultsForCriteriaChange();
                RecordSettingsChange("Search text", SettingsApplyBehavior.Immediate, string.IsNullOrWhiteSpace(value) ? "(empty)" : value.Trim());
            }
        }
    }

    public bool IsSearchCaseSensitive
    {
        get => _isSearchCaseSensitive;
        set
        {
            if (SetProperty(ref _isSearchCaseSensitive, value))
            {
                _currentUiSettings.SearchCaseSensitive = value;
                InvalidateSearchResultsForCriteriaChange();
                RecordSettingsChange("Search case", SettingsApplyBehavior.Immediate, value ? "case-sensitive" : "case-insensitive");
            }
        }
    }

    public bool IsSearchWholeWord
    {
        get => _isSearchWholeWord;
        set
        {
            if (SetProperty(ref _isSearchWholeWord, value))
            {
                _currentUiSettings.SearchWholeWord = value;
                InvalidateSearchResultsForCriteriaChange();
                RecordSettingsChange("Search whole word", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            }
        }
    }

    public bool IsSearchRegularExpression
    {
        get => _isSearchRegularExpression;
        set
        {
            if (SetProperty(ref _isSearchRegularExpression, value))
            {
                _currentUiSettings.SearchUseRegularExpression = value;
                InvalidateSearchResultsForCriteriaChange();
                RecordSettingsChange("Search regular expression", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            }
        }
    }

    public bool AreSearchResultsStale
    {
        get => _areSearchResultsStale;
        private set => SetProperty(ref _areSearchResultsStale, value);
    }

    public long SearchMatchCount
    {
        get => _searchMatchCount;
        private set
        {
            if (SetProperty(ref _searchMatchCount, value))
            {
                OnPropertyChanged(nameof(SearchSummaryText));
                OnPropertyChanged(nameof(SearchResultCountsText));
            }
        }
    }

    public long CurrentSearchMatchIndex
    {
        get => _currentSearchMatchIndex;
        private set
        {
            if (SetProperty(ref _currentSearchMatchIndex, value))
            {
                OnPropertyChanged(nameof(SearchSummaryText));
                OnPropertyChanged(nameof(SearchResultCountsText));
                OnPropertyChanged(nameof(SearchHitPosition));
            }
        }
    }

    public string CurrentSearchMatchedLine
    {
        get => _currentSearchMatchedLine;
        private set => SetProperty(ref _currentSearchMatchedLine, value);
    }

    public long SearchErrorCount => Interlocked.Read(ref _searchErrorCount);

    public string LastSearchError => _lastSearchError;

    public string SearchSummaryText => SearchMatchCount == 0
        ? UiText.Get("SearchZero", "0 matches")
        : $"{CurrentSearchMatchIndex:N0} / {SearchMatchCount:N0}";

    public string AppliedSearchCriteriaText => _activeSearchSnapshot is null
        ? UiText.Get("SearchCriteriaNone", "No search applied")
        : VisibleSearchApplyPolicy.FormatAppliedCriteria(
            _activeSearchSnapshot.SearchText,
            _activeSearchSnapshot.Options);

    public string SearchResultStatusText
    {
        get => _searchResultStatusText;
        private set => SetProperty(ref _searchResultStatusText, value);
    }

    public int SearchResultVisibleCount => SearchResults.Count;

    public int SearchResultPageNumber => _activeSearchSnapshot is { MatchedLines.Length: > 0 }
        ? _searchResultPageIndex + 1
        : 0;

    public int SearchResultPageCount => _activeSearchSnapshot is { } snapshot
        ? snapshot.GetMatchedLinePage(_searchResultPageIndex, SearchResultPageSize).PageCount
        : 0;

    public int SearchResultMatchedLineCount => _activeSearchSnapshot?.MatchedLines.Length ?? 0;

    public VisibleSearchResult? SelectedSearchResult
    {
        get => _selectedSearchResult;
        set
        {
            if (SetProperty(ref _selectedSearchResult, value))
            {
                OnPropertyChanged(nameof(SelectedSearchResultIndex));
            }
        }
    }

    public long SelectedSearchResultIndex => SelectedSearchResult?.MatchIndex ?? 0;

    public long SearchResultBuildErrorCount => Interlocked.Read(ref _searchResultBuildErrorCount);

    public long SearchResultJumpErrorCount => Interlocked.Read(ref _searchResultJumpErrorCount);

    public long SearchResultsRebuildCount => Interlocked.Read(ref _searchResultsRebuildCount);

    public long SearchResultSelectionLostCount => Interlocked.Read(ref _searchResultSelectionLostCount);

    public string LastSearchResultBuildError => _lastSearchResultBuildError;

    public string LastSearchResultJumpError => _lastSearchResultJumpError;

    public string LastSearchShortcutAction => _lastSearchShortcutAction;

    public string LastSearchShortcutSource => _lastSearchShortcutSource;

    public string LastSearchShortcutTimeText => _lastSearchShortcutTime?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "(none)";

    public long SearchShortcutErrorCount => Interlocked.Read(ref _searchShortcutErrorCount);

    public string LastSearchShortcutError => _lastSearchShortcutError;

    public DetectedEvent? SelectedEvent
    {
        get => _selectedEvent;
        set
        {
            if (SetProperty(ref _selectedEvent, value))
            {
                _lastEventSelectionError = string.Empty;
                RefreshSelectedEventContextText();
                OnPropertyChanged(nameof(SelectedEventContextAvailable));
                OnPropertyChanged(nameof(SelectedEventRuleName));
                OnPropertyChanged(nameof(SelectedEventContextLineCount));
                OnPropertyChanged(nameof(SelectedEventContextHeaderText));
                OnPropertyChanged(nameof(LastEventSelectionError));
                CopyEventContextCommand.NotifyCanExecuteChanged();
                RefreshStatusBar();
            }
        }
    }

    public string SelectedEventContextText
    {
        get => _selectedEventContextText;
        private set => SetProperty(ref _selectedEventContextText, value);
    }

    public string SelectedEventContextStatusText
    {
        get => _selectedEventContextStatusText;
        private set => SetProperty(ref _selectedEventContextStatusText, value);
    }

    public string SelectedEventContextHeaderText
    {
        get
        {
            if (SelectedEvent is null)
            {
                return "Select an event.";
            }

            return $"{SelectedEvent.RuleName} | {SelectedEvent.CompactDirectionText} | {SelectedEvent.TimeText} | {SelectedEventContextStatusText}";
        }
    }

    public bool SelectedEventContextAvailable =>
        SelectedEvent is not null && (_eventContextsById.ContainsKey(SelectedEvent.Id) || SelectedEvent.Evidence is not null);

    public bool IsEventAutoScrollEnabled
    {
        get => _isEventAutoScrollEnabled;
        set
        {
            if (SetProperty(ref _isEventAutoScrollEnabled, value))
            {
                _currentUiSettings.EventAutoScrollEnabled = value;
                OnPropertyChanged(nameof(IsEventAutoScrollSuppressedByXtermBackpressure));
                RecordSettingsChange("Event auto-scroll", SettingsApplyBehavior.Immediate, value ? "enabled" : "disabled");
            }
        }
    }

    public int DetectedEventUiItemCount => Events.CurrentVisibleEventCount;

    private int RetainedEventContextLimit => Math.Min(
        MaxRetainedEventContexts,
        Math.Max(DefaultVisibleEventCount, MaxVisibleEventCount));

    public int PendingEventUiCount => _eventBatchDispatcher.PendingItemCount;

    public long EventUiFlushCount => _eventBatchDispatcher.FlushCount;

    public long EventUiDroppedCount => Interlocked.Read(ref _eventUiDroppedCount);

    public int MaxEventUiBatchSize => _eventBatchDispatcher.MaxBatchSize;

    public string DetectedEventUiCountText => $"{DetectedEventUiItemCount:N0} visible";

    public string SelectedEventRuleName => SelectedEvent?.RuleName ?? "(none)";

    public int SelectedEventContextLineCount
    {
        get
        {
            if (SelectedEvent is null)
            {
                return 0;
            }

            return _eventContextsById.TryGetValue(SelectedEvent.Id, out var context)
                ? context.BeforeCount + 1 + context.AfterCount
                : SelectedEvent.BeforeContextLines.Count + 1 + SelectedEvent.AfterContextLines.Count;
        }
    }

    public long CopiedEventContextCount => Interlocked.Read(ref _copiedEventContextCount);

    public long EventContextUiErrorCount => Interlocked.Read(ref _eventContextUiErrorCount);

    public long EventContextUiDroppedCount => Interlocked.Read(ref _eventContextUiDroppedCount);

    public int PendingEventContextUiCount => _eventContextBatchDispatcher.PendingItemCount;

    public string LastEventContextUiError => _lastEventContextUiError;

    public long EventSelectionErrorCount => Interlocked.Read(ref _eventSelectionErrorCount);

    public string LastEventSelectionError => _lastEventSelectionError;

    public long LatestEventSelectCount => Interlocked.Read(ref _latestEventSelectCount);

    public long EventListScrollErrorCount => Interlocked.Read(ref _eventListScrollErrorCount);

    public string LastEventListScrollError => _lastEventListScrollError;

    public long EventListIncrementalUpdateCount => Interlocked.Read(ref _eventListIncrementalUpdateCount);

    public long EventListResetCount => Interlocked.Read(ref _eventListResetCount);

    public long EventSelectionPreservedCount => Interlocked.Read(ref _eventSelectionPreservedCount);

    public long EventSelectionLostCount => Interlocked.Read(ref _eventSelectionLostCount);

    public long ListUpdateErrorCount => Interlocked.Read(ref _listUpdateErrorCount);

    public string LastListUpdateError => _lastListUpdateError;

    public long InspectorTabLayoutErrorCount => Interlocked.Read(ref _inspectorTabLayoutErrorCount);

    public string LastInspectorTabLayoutError => _lastInspectorTabLayoutError;

    public long SearchTabLayoutErrorCount => Interlocked.Read(ref _searchTabLayoutErrorCount);

    public string LastSearchTabLayoutError => _lastSearchTabLayoutError;

    public long ContextRefreshCount => Interlocked.Read(ref _contextRefreshCount);

    public long ContextRefreshErrorCount => Interlocked.Read(ref _contextRefreshErrorCount);

    public string LastContextRefreshError => _lastContextRefreshError;

    public long ContextTabActivatedCount => Interlocked.Read(ref _contextTabActivatedCount);

    public long ContextVisualRefreshCount => Interlocked.Read(ref _contextVisualRefreshCount);

    public string LastContextVisualRefreshTimeText => _lastContextVisualRefreshTimeText;

    public string LastContextVisualRefreshEventId => _lastContextVisualRefreshEventId;

    public string LastContextVisualRefreshEventSummary => _lastContextVisualRefreshEventSummary;

    public int LastContextVisualRefreshTextLength => _lastContextVisualRefreshTextLength;

    public long ContextRenderErrorCount => Interlocked.Read(ref _contextRenderErrorCount);

    public string LastContextRenderError => _lastContextRenderError;

    public bool IsContextWebViewReady
    {
        get => _isContextWebViewReady;
        private set => SetProperty(ref _isContextWebViewReady, value);
    }

    public long ContextWebViewUpdateCount => Interlocked.Read(ref _contextWebViewUpdateCount);

    public long ContextWebViewUpdateErrorCount => Interlocked.Read(ref _contextWebViewUpdateErrorCount);

    public string LastContextWebViewUpdateTimeText => _lastContextWebViewUpdateTimeText;

    public string LastContextWebViewUpdateEventSummary => _lastContextWebViewUpdateEventSummary;

    public int LastContextWebViewTextLength => _lastContextWebViewTextLength;

    public string LastContextWebViewUpdateError => _lastContextWebViewUpdateError;

    public long XtermFitResizeCount => Interlocked.Read(ref _xtermFitResizeCount);

    public long XtermLayoutErrorCount => Interlocked.Read(ref _xtermLayoutErrorCount);

    public string LastXtermLayoutError => _lastXtermLayoutError;

    public int LastAppliedXtermScrollbackSize => Volatile.Read(ref _lastAppliedXtermScrollbackSize);

    public string LastAutoScrollActionTimeText => _lastAutoScrollActionTimeText;

    public string LastAutoScrollError => _lastAutoScrollError;

    public string XtermAtBottomText => _lastXtermAtBottom.HasValue
        ? _lastXtermAtBottom.Value.ToString(CultureInfo.InvariantCulture)
        : "(unknown)";

    public int LogRuleEditorCount => LogRules.Count;

    public int EventRuleEditorCount => LogRules.Count(rule => rule.UseForEvent);

    public int HighlightRuleEditorCount => LogRules.Count(rule => rule.UseForHighlight);

    public string RuleMigrationResult => _profileService.LastRuleMigrationResult;

    public int SavedCommandEditorCount => Commands.SavedCommands.Count;

    public IReadOnlyList<string> SavedCommandShortcuts => Commands.SavedCommands
        .Select(command => TryNormalizeSavedCommandShortcut(command.OptionalShortcut, out var shortcut, out _) ? shortcut : null)
        .Where(shortcut => !string.IsNullOrWhiteSpace(shortcut))
        .Select(shortcut => shortcut!)
        .GroupBy(shortcut => shortcut, StringComparer.OrdinalIgnoreCase)
        .Where(group => group.Count() == 1)
        .Select(group => group.Key)
        .ToArray();

    public long RuleEditErrorCount => Interlocked.Read(ref _ruleEditErrorCount);

    public long CommandEditErrorCount => Interlocked.Read(ref _commandEditErrorCount);

    public string LastRuleEditStatus => _lastRuleEditStatus;

    public string LastRuleEditError => _lastRuleEditError;

    public string LastRuleColorChange => _lastRuleColorChange;

    public string LastRuleColorChangeError => _lastRuleColorChangeError;

    public long RuleColorChangeErrorCount => Interlocked.Read(ref _ruleColorChangeErrorCount);

    public long AutomaticRuleRerenderSuppressedCount => Interlocked.Read(ref _automaticRuleRerenderSuppressedCount);

    public long RuleChangesSinceClearCount => Interlocked.Read(ref _ruleChangesSinceClearCount);

    public string LastRuleChangeLiveOnlyTimeText => _lastRuleChangeLiveOnlyTimeText;

    public long InvalidRuleColorFallbackCount =>
        Interlocked.Read(ref _invalidRuleColorFallbackCount) + _profileService.InvalidRuleColorFallbackCount;

    public int UnifiedLogRuleColorCount => LogRules
        .Select(rule => NormalizeRuleColorForCount(rule.ForegroundColor))
        .Where(color => !string.IsNullOrWhiteSpace(color))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Count();

    public string LastCommandEditStatus => _lastCommandEditStatus;

    public string LastCommandEditError => _lastCommandEditError;

    public string CurrentProfilePath => _profileService.DefaultProfilePath;

    public string ProfileStatusText => _profileService.LastStatus;

    public string ProfileLastError => _profileService.LastError ?? string.Empty;

    public long ProfileLoadErrorCount => _profileService.LoadErrorCount;

    public long ProfileSaveErrorCount => _profileService.SaveErrorCount;

    public string CurrentSerialLogPath =>
        _fileLogWriter.CurrentLogFilePath ?? _fileLogWriter.LastLogFilePath ?? string.Empty;

    public string LastLogToggleAction => _lastLogToggleAction;

    public string LastLogToggleTimeText => _lastLogToggleTimeText;

    public string LastLogToggleError => _lastLogToggleError;

    public long LogToggleErrorCount => Interlocked.Read(ref _logToggleErrorCount);

    public string LastLogFileActionStatus => _lastLogFileActionStatus;

    public long LogFileActionErrorCount => Interlocked.Read(ref _logFileActionErrorCount);

    public string LastLogFileActionError => _lastLogFileActionError;

    public string LastSaveDirectoryAction => _lastSaveDirectoryAction;

    public long SaveDirectoryBrowseErrorCount => Interlocked.Read(ref _saveDirectoryBrowseErrorCount);

    public string LastSaveDirectoryError => _lastSaveDirectoryError;

    public string LastSessionFileAction => _lastSessionFileAction;

    public long SessionFileNamingErrorCount => Interlocked.Read(ref _sessionFileNamingErrorCount);

    public string LastSessionFileNamingError => _lastSessionFileNamingError;

    public long SettingsApplyErrorCount => Interlocked.Read(ref _settingsApplyErrorCount);

    public string LastSettingsApplyError => _lastSettingsApplyError;

    public long SettingsValidationErrorCount => Interlocked.Read(ref _settingsValidationErrorCount);

    public string LastSettingsValidationError => _lastSettingsValidationError;

    public string LastNormalizedSetting => _lastNormalizedSetting;

    public long ProfileNormalizationCount => _profileService.ProfileNormalizationCount;

    public bool ProfileLoaded => _profileService.HasLoadedProfile;

    public string ProfileLoadTimeText => _profileService.LastLoadTime.HasValue
        ? FormatDiagnosticTime(_profileService.LastLoadTime.Value)
        : "(none)";

    public string ProfileSaveTimeText => _profileService.LastSaveTime.HasValue
        ? FormatDiagnosticTime(_profileService.LastSaveTime.Value)
        : "(none)";

    public long ProfileLoadCount => _profileService.LoadCount;

    public long ProfileSaveCount => _profileService.SaveCount;

    public int ProfileSchemaVersion => _profileService.LastSchemaVersion;

    public bool ProfileCuteBackgroundCustomPathCleared => _profileService.LastCuteBackgroundCustomPathCleared;

    public string ProfileCuteBackgroundCustomPathClearReason => _profileService.LastCuteBackgroundCustomPathClearReason;

    public string LastSettingsChange => _lastSettingsChange;

    public string LastSettingsApplyStatus => string.IsNullOrEmpty(LastSettingsApplyError) ? _lastSettingsApplyStatus : string.Empty;

    public int PendingReconnectRequiredSettingsCount => _pendingReconnectSettings.Count;

    public int PendingRestartRequiredSettingsCount => _pendingRestartSettings.Count;

    public string SettingsPendingSummaryText
    {
        get
        {
            var pending = new List<string>(3);
            if (PendingReconnectRequiredSettingsCount > 0) pending.Add(UiText.Format("PendingReconnect", "Reconnect {0:N0}", PendingReconnectRequiredSettingsCount));
            if (PendingLogStartSettingsCount > 0) pending.Add(UiText.Format("PendingLogStart", "Log start {0:N0}", PendingLogStartSettingsCount));
            if (PendingRestartRequiredSettingsCount > 0) pending.Add(UiText.Format("PendingRestart", "Restart {0:N0}", PendingRestartRequiredSettingsCount));
            return string.Join(" · ", pending);
        }
    }

    public long StatusChangedThreadMarshalErrorCount => Interlocked.Read(ref _statusChangedThreadMarshalErrorCount);

    public string LastStatusChangedThreadMarshalError => _lastStatusChangedThreadMarshalError;

    public int DuplicateMockPortEntryCount
    {
        get => _duplicateMockPortEntryCount;
        private set => SetProperty(ref _duplicateMockPortEntryCount, value);
    }

    public bool CurrentPortIsMock => IsMockPortName(GetActualPortName(SelectedPort) ?? _currentSerialSettings.PortName);

    public bool CanStartMockStress => IsConnected && CurrentPortIsMock && !IsBusy && !IsMockStressRunning;

    public bool CanStopMockStress => IsMockStressRunning;

    public bool LastPortRefreshIncludedMock => _lastPortRefreshIncludedMock;

    public string LastSuccessfulPort => _lastSuccessfulPort;

    public int LastSuccessfulBaudRate => _lastSuccessfulBaudRate;

    public string LastPortSelectionChangeReason => _lastPortSelectionChangeReason;

    public bool LastDisconnectPreservedPort => _lastDisconnectPreservedPort;

    public string LastPortRefreshResult => _lastPortRefreshResult;

    public bool SelectedPortAvailable => _selectedPortAvailable;

    public int ActiveLogObserverTaskCount => _observeLogsTask is { IsCompleted: false } ? 1 : 0;

    public int ActiveEventObserverTaskCount => _observeEventsTask is { IsCompleted: false } ? 1 : 0;

    public int ActiveSequenceTriggerObserverTaskCount => _observeSequenceTriggersTask is { IsCompleted: false } ? 1 : 0;

    public int ActiveEventContextObserverTaskCount => _observeEventContextsTask is { IsCompleted: false } ? 1 : 0;

    public string LastConnectRequestedPort => _lastConnectRequestedPort;

    public int LastConnectRequestedBaud => _lastConnectRequestedBaud;

    public string LastConnectResult => _lastConnectResult;

    public string LastConnectFailureReason => _lastConnectFailureReason;

    public string LastConnectExceptionType => _lastConnectExceptionType;

    public string LastConnectFailureTimeText => _lastConnectFailureTimeText;

    public string SelectedPortAfterConnectFailure => _selectedPortAfterConnectFailure;

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(CompactConnectionStatusText));
            }
        }
    }

    public string FooterStatusText
    {
        get => _footerStatusText;
        private set => SetProperty(ref _footerStatusText, value);
    }

    public string HexFtdiHelpNoticeText => UiText.Get(
        "HexFtdiHelpNotice",
        "Automatic HEX timeout: 4 ms at 115200 bps, 6 ms at 9600 bps (8N1). FTDI: try Latency Timer = 2 ms in Device Manager, then reconnect. Increase HEX timeout if a packet splits; a driver still at 16 ms may need a longer timeout.");

    private HelpCatalog? _help;
    internal HelpCatalog Help => _help ??= new HelpCatalog(id => UiText.Get(id, id));

    public string AboutVersionText
    {
        get
        {
            var version = typeof(MainViewModel).Assembly.GetName().Version;
            return version is null
                ? "Version (unknown)"
                : $"Version {version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public string HealthStateText
    {
        get => _healthStateText;
        private set
        {
            if (SetProperty(ref _healthStateText, value))
            {
                OnPropertyChanged(nameof(FooterStatusToolTipText));
            }
        }
    }

    public string HealthReasonSummary
    {
        get => _healthReasonSummary;
        private set
        {
            if (SetProperty(ref _healthReasonSummary, value))
            {
                OnPropertyChanged(nameof(FooterStatusToolTipText));
            }
        }
    }

    public string HealthReasonDetails
    {
        get => _healthReasonDetails;
        private set => SetProperty(ref _healthReasonDetails, value);
    }

    public string FooterStatusToolTipText =>
        UiText.Format(
            "FooterStatusToolTipFormat",
            "Health: {0}\n{1}\n\nDRV F/P/O/RX: Frame, Parity, hardware Overrun, RX-buffer warning. " +
            "Q F/E/U: pending File, Event, UI queues. Drop RX/F/UI: overload losses. " +
            "PS: lines intentionally skipped by Pause View. Right-click to copy this status.",
            HealthStateText,
            HealthReasonSummary);

    public long DiskFreeBytes => Interlocked.Read(ref _diskFreeBytes);

    public long DiskTotalBytes => Interlocked.Read(ref _diskTotalBytes);

    public double DiskFreePercent => DiskTotalBytes <= 0
        ? 0
        : DiskFreeBytes * 100.0 / DiskTotalBytes;

    public long CurrentSessionLogSizeBytes => Interlocked.Read(ref _currentSessionLogSizeBytes);

    public long ProcessWorkingSetBytes => Interlocked.Read(ref _processWorkingSetBytes);

    public int TotalPendingUiCount =>
        PendingVisualLineCount + PendingEventUiCount + PendingEventContextUiCount;

    public long RecordedRxDropCount => IsMockPortName(TabPort) ? MockMissingSequenceCount : 0;

    public long RecordedUiDropCount =>
        Log.DroppedPendingLineCount +
        Interlocked.Read(ref _pendingLogDropCount) +
        EventUiDroppedCount + EventContextUiDroppedCount;

    public string LastShutdownStartTimeText => _lastShutdownStartTimeText;

    public string LastShutdownCompletedTimeText => _lastShutdownCompletedTimeText;

    public string ShutdownCleanupResult => _shutdownCleanupResult;

    public string ShutdownDisconnectError => _shutdownDisconnectError;

    public string ShutdownFileFlushError => _shutdownFileFlushError;

    public string ShutdownProfileSaveError => _shutdownProfileSaveError;

    public bool WasSequenceRunningDuringShutdown => _wasSequenceRunningDuringShutdown;

    public bool WasSerialConnectedDuringShutdown => _wasSerialConnectedDuringShutdown;

    public string LastXtermContextMenuAction => _lastXtermContextMenuAction;

    public string LastXtermContextMenuError => _lastXtermContextMenuError;

    public long XtermContextMenuErrorCount => Interlocked.Read(ref _xtermContextMenuErrorCount);

    public int LastCopyVisibleLineCount => _lastCopyVisibleLineCount;

    public string LastCopySinceTxActionTimeText => _lastCopySinceTxActionTimeText;

    public int LastCopySinceTxLineCount => _lastCopySinceTxLineCount;

    public int LastCopySinceTxCharacterCount => _lastCopySinceTxCharacterCount;

    public string LastCopySinceTxResult => _lastCopySinceTxResult;

    public string LastCopySinceTxError => _lastCopySinceTxError;

    public long CopySinceTxErrorCount => Interlocked.Read(ref _copySinceTxErrorCount);

    public string LastCopySinceMarkActionTimeText => _lastCopySinceMarkActionTimeText;

    public int LastCopySinceMarkLineCount => _lastCopySinceMarkLineCount;

    public int LastCopySinceMarkCharacterCount => _lastCopySinceMarkCharacterCount;

    public string LastCopySinceMarkResult => _lastCopySinceMarkResult;

    public string LastCopySinceMarkError => _lastCopySinceMarkError;

    public long CopySinceMarkErrorCount => Interlocked.Read(ref _copySinceMarkErrorCount);

    public int LastSearchSelectedTextLength => _lastSearchSelectedTextLength;

    public string LastDisconnectConfirmationResult => _lastDisconnectConfirmationResult;

    public string LastDisconnectConfirmationError => _lastDisconnectConfirmationError;

    public long DisconnectConfirmationErrorCount => Interlocked.Read(ref _disconnectConfirmationErrorCount);

    public string LastTimestampDisplayModeChangeTimeText => _lastTimestampDisplayModeChangeTimeText;

    public string LastTimestampDisplayModeError => _lastTimestampDisplayModeError;

    public long TimestampDisplayModeErrorCount => Interlocked.Read(ref _timestampDisplayModeErrorCount);

    public async Task ShutdownAsync(TimeSpan timeout)
    {
        using var shutdownCancellation = new CancellationTokenSource(timeout);
        if (!TryBeginShutdown()) return;
        CancelLogHistoryExport();
        _settingsValidationCancellation.Cancel();
        Log.CancelPendingViewFilter();
        Interlocked.Increment(ref _searchGeneration);
        _searchShortcutCancellation.Cancel();
        CancelActiveSearch();

        var startedAt = DateTimeOffset.Now;
        _captures?.Cancel();
        _lastShutdownStartTimeText = FormatDiagnosticTime(startedAt);
        _lastShutdownCompletedTimeText = "(pending)";
        _shutdownCleanupResult = "Shutdown cleanup running.";
        _shutdownDisconnectError = string.Empty;
        _shutdownFileFlushError = string.Empty;
        _shutdownProfileSaveError = string.Empty;
        _wasSerialConnectedDuringShutdown = IsConnected || _serialService.IsConnected;
        NotifyShutdownPropertiesChanged();
        SetStatus("Shutting down...");
        RefreshStatusBar();

        var cleanupErrors = new List<string>();

        try
        {
            // Finish/stop pending automation persistence before taking the shutdown
            // snapshot, otherwise an in-flight registration could be overwritten.
            try { await StopAutomationAsync(shutdownCancellation.Token); }
            catch (Exception ex)
            {
                cleanupErrors.Add($"Shutdown automation stop failed: {ex.Message}");
                RuntimeDiagnostics.RecordError("Shutdown.Automation", ex);
            }
            // Persist preferences before disconnect/flush can consume the shutdown timeout.
            try
            {
                try
                {
                    if (_startupProfileTask is not null)
                        await _startupProfileTask.WaitAsync(shutdownCancellation.Token);
                    if (_backgroundImageImportTask is not null)
                        await _backgroundImageImportTask.WaitAsync(shutdownCancellation.Token);
                }
                finally
                {
                    // A failed prerequisite must not strand the other tabs at the exit barrier.
                    if (TabGroup is not null)
                        await TabGroup.ShutdownSaveAsync(this, shutdownCancellation.Token);
                }
                if (TabGroup is null)
                    await _profileReset.SaveAsync(() => _profileService.SaveAsync(CurrentProfilePath,
                        CreateProfileFromCurrentState(), shutdownCancellation.Token).WaitAsync(shutdownCancellation.Token));
                RefreshProfileProperties();
            }
            catch (Exception ex)
            {
                _shutdownProfileSaveError = $"Shutdown profile save failed: {ex.Message}";
                cleanupErrors.Add(_shutdownProfileSaveError);
            }

            if (IsSequenceRunning)
            {
                try
                {
                    await StopCommandSequenceAsync();
                    await WaitForSequenceStopAsync(shutdownCancellation.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var message = $"Shutdown sequence stop failed: {ex.Message}";
                    cleanupErrors.Add(message);
                    _lastSequenceError = message;
                    OnPropertyChanged(nameof(LastSequenceError));
                }
            }

            try
            {
                // DisconnectAsync is idempotent and also owns cancellation of an
                // active reconnect loop plus cleanup of its preserved session services.
                await DisconnectAsync(shutdownCancellation.Token).WaitAsync(shutdownCancellation.Token);
            }
            catch (Exception ex)
            {
                _shutdownDisconnectError = $"Shutdown disconnect failed: {ex.Message}";
                cleanupErrors.Add(_shutdownDisconnectError);
            }

            try
            {
                await _fileLogWriter.StopAsync(shutdownCancellation.Token).WaitAsync(shutdownCancellation.Token);
            }
            catch (Exception ex)
            {
                _shutdownFileFlushError = $"Shutdown file flush failed: {ex.Message}";
            }
        }
        catch (OperationCanceledException ex)
        {
            cleanupErrors.Add($"Shutdown cleanup timed out after {timeout.TotalSeconds:N0}s: {ex.Message}");
        }
        catch (Exception ex)
        {
            cleanupErrors.Add($"Shutdown cleanup failed: {ex.Message}");
        }
        finally
        {
            RecordShutdownFileLogFailure(cleanupErrors);
            _lastShutdownCompletedTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
            _shutdownCleanupResult = cleanupErrors.Count == 0
                ? "Shutdown cleanup completed."
                : $"Shutdown cleanup completed with {cleanupErrors.Count:N0} issue(s): {string.Join("; ", cleanupErrors)}";

            if (cleanupErrors.Count > 0)
            {
                RuntimeDiagnostics.RecordError(
                    "MainViewModel.ShutdownAsync",
                    new InvalidOperationException(_shutdownCleanupResult));
            }

            var record = BuildShutdownRecord(cleanupErrors);
            if (TabGroup is { } group) group.RecordShutdown(record, cleanupErrors.Count > 0);
            else RuntimeDiagnostics.RecordShutdown(record);
            NotifyShutdownPropertiesChanged();
            SetStatus(_shutdownCleanupResult);
            RefreshStatusBar();
        }
    }

    private void RecordShutdownFileLogFailure(ICollection<string> cleanupErrors)
    {
        var failure = FileLogShutdownStatus.DescribeFailure(_fileLogWriter);
        if (failure is not null)
            _shutdownFileFlushError = string.IsNullOrWhiteSpace(_shutdownFileFlushError)
                ? failure
                : $"{_shutdownFileFlushError} {failure}";

        if (!string.IsNullOrWhiteSpace(_shutdownFileFlushError))
            cleanupErrors.Add(_shutdownFileFlushError);
    }

    private bool TryBeginShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return false;
        ReleaseLogReservation();
        _connectDiagnosticStop.Cancel();
        _ = StopModbusMonitorAsync();
        IsTerminalDirectInputEnabled = false;
        _eventPresentationStop?.Cancel();
        _wasSequenceRunningDuringShutdown = IsSequenceRunning;
        // Cancel before waiting for automation persistence or any other cleanup.
        _sequenceCancellation?.Cancel();
        _automationController?.CancelActiveSequence();
        OnPropertyChanged(nameof(CanSendManualTx));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanStartBridge));
        StartBridgeCommand.NotifyCanExecuteChanged();
        NotifyCommandStates();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _connectDiagnosticStop.Cancel();
        await DisposeProtocolAnalysisAsync();
        IsTerminalDirectInputEnabled = false;
        await _terminalInputCleanup;
        PropertyChanged -= OnTerminalInputStateChanged;
        _settingsValidationCancellation.Cancel();
        Log.CancelPendingViewFilter();
        CancelLogHistoryExport();
        Log.PropertyChanged -= OnLogHistoryPropertyChanged;
        if (_logHistoryExportProgressTimer is not null)
        {
            _logHistoryExportProgressTimer.Stop();
            _logHistoryExportProgressTimer.Tick -= OnLogHistoryExportProgressTick;
        }
        using (var automationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            try { await StopAutomationAsync(automationDeadline.Token); }
            catch (OperationCanceledException) when (automationDeadline.IsCancellationRequested)
            { RuntimeDiagnostics.RecordError("Dispose.Automation", new TimeoutException("Automation cleanup is still pending.")); }
        }
        Interlocked.Increment(ref _searchGeneration);
        _searchShortcutCancellation.Cancel();
        CancelActiveSearch();
        _eventNotificationCancellation.Cancel();
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTimerTick;

        await DisconnectAsync();
        if (_modbusService is not null) await _modbusService.DisposeAsync();
        await _fileLogWriter.StopAsync(CancellationToken.None);
        _serialService.Error -= OnBackgroundError;
        _serialService.StatusChanged -= OnSerialStatusChanged;
        _logPipeline.Error -= OnBackgroundError;
        _logPipeline.StatusChanged -= OnPipelineStatusChanged;
        _fileLogWriter.Error -= OnBackgroundError;
        _fileLogWriter.StatusChanged -= OnFileLogStatusChanged;
        _eventDetector.Error -= OnBackgroundError;
        _eventDetector.StatusChanged -= OnEventDetectorStatusChanged;
        _serialService.RawBytesReceived -= OnRawBytesReceived;
        SynchronousRx -= OnTerminalBytesReceived;
        SynchronousRx -= OnBusUtilizationBytesReceived;
        _bridgeService.Error -= OnBackgroundError;
        _bridgeService.StatusChanged -= OnBridgeStatusChanged;
        _bridgeService.ManualTxStateChanged -= OnManualTxStateChanged;
        _bridgeLogProcessor.Error -= OnBackgroundError;
        await _bridgeService.DisposeAsync();
        await _bridgeLogProcessor.DisposeAsync();
        if (_observeBridgeProcessedLogsTask is not null)
        {
            try
            {
                await _observeBridgeProcessedLogsTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
        _bridgeVisualLogCancellation.Cancel();
        await _serialService.DisposeAsync();
        await _fileLogWriter.DisposeAsync();
        await _eventDetector.DisposeAsync();
        _eventPresentationStop.Cancel();
        _eventContextReadCancellation?.Cancel();
        if (_eventContextReadTask is not null) await _eventContextReadTask;
        if (_eventContextExportTask is not null) await RecordEventExportCompletionAsync(_eventContextExportTask);
        _eventEvidenceStore.Error -= OnBackgroundError;
        await _eventEvidenceStore.DisposeAsync();
        _logBatchDispatcher.Dispose();
        _eventBatchDispatcher.Dispose();
        _eventContextBatchDispatcher.Dispose();
        _eventNotificationCancellation.Dispose();
        _bridgeVisualLogCancellation.Dispose();
        _searchShortcutCancellation.Dispose();
        _settingsValidationCancellation.Dispose();
        // Live capture must finish cleanup before an optional export can consume
        // any of MainWindow's three-second disposal budget.
        if (_logHistoryExportTask is { } exportTask)
        {
            try { await exportTask.WaitAsync(TimeSpan.FromMilliseconds(500)); }
            catch (TimeoutException ex) { RuntimeDiagnostics.RecordError("LogHistoryExport.Shutdown", ex); }
            catch (Exception) { /* ExportLogHistoryAsync reports export errors. */ }
        }
        _logHistoryExportCancellation.Dispose();
        _connectionLifecycleGate.Dispose();
        _bridgeLifecycleGate.Dispose();
    }

    private async Task WaitForSequenceStopAsync(CancellationToken cancellationToken)
    {
        while (IsSequenceRunning)
        {
            await Task.Delay(50, cancellationToken);
        }
    }

    private void NotifyShutdownPropertiesChanged()
    {
        OnPropertyChanged(nameof(LastShutdownStartTimeText));
        OnPropertyChanged(nameof(LastShutdownCompletedTimeText));
        OnPropertyChanged(nameof(ShutdownCleanupResult));
        OnPropertyChanged(nameof(ShutdownDisconnectError));
        OnPropertyChanged(nameof(ShutdownFileFlushError));
        OnPropertyChanged(nameof(ShutdownProfileSaveError));
        OnPropertyChanged(nameof(WasSequenceRunningDuringShutdown));
        OnPropertyChanged(nameof(WasSerialConnectedDuringShutdown));
    }

    private string BuildShutdownRecord(IReadOnlyCollection<string> cleanupErrors)
    {
        var builder = new StringBuilder();
        if (SerialTab is { } tab) builder.AppendLine($"Tab: {TabLabel} ({tab.Id})");
        builder.AppendLine($"Shutdown start: {LastShutdownStartTimeText}");
        builder.AppendLine($"Shutdown completed: {LastShutdownCompletedTimeText}");
        builder.AppendLine($"Result: {ShutdownCleanupResult}");
        builder.AppendLine($"Sequence running during shutdown: {WasSequenceRunningDuringShutdown}");
        builder.AppendLine($"Serial connected during shutdown: {WasSerialConnectedDuringShutdown}");
        builder.AppendLine($"Disconnect error: {(string.IsNullOrWhiteSpace(ShutdownDisconnectError) ? "(none)" : ShutdownDisconnectError)}");
        builder.AppendLine($"File flush error: {(string.IsNullOrWhiteSpace(ShutdownFileFlushError) ? "(none)" : ShutdownFileFlushError)}");
        builder.AppendLine($"Profile save error: {(string.IsNullOrWhiteSpace(ShutdownProfileSaveError) ? "(none)" : ShutdownProfileSaveError)}");
        if (cleanupErrors.Count > 0)
        {
            builder.AppendLine("Errors:");
            foreach (var error in cleanupErrors)
            {
                builder.AppendLine($"  {error}");
            }
        }

        return builder.ToString();
    }

    private static string FormatDiagnosticTime(DateTimeOffset time)
    {
        return time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    public Task RefreshPortsAsync()
    {
        Interlocked.Increment(ref _portRefreshGeneration);
        return _portRefreshOperation.RunAsync();
    }

    public Task RefreshPortsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A reconnect may stop waiting without canceling another caller's scan.
        return RefreshPortsAsync().WaitAsync(cancellationToken);
    }

    private async Task RefreshPortsOnceAsync()
    {
        var refreshGeneration = Volatile.Read(ref _portRefreshGeneration);

        try
        {
            var ports = await _serialService.GetAvailablePortsAsync(CancellationToken.None);
            RunOnUiThread(() =>
            {
                if (refreshGeneration != Volatile.Read(ref _portRefreshGeneration))
                {
                    return;
                }

                var duplicateMockCount = Math.Max(
                    0,
                    ports.Count(IsMockPortName) - 1);
                DuplicateMockPortEntryCount = duplicateMockCount;

                var normalizedPorts = NormalizePortList(ports, ShowMockTestPort);
                UpdateAvailableActualPorts(normalizedPorts);
                _lastPortRefreshIncludedMock = normalizedPorts.Any(IsMockPortSelectorValue);
                OnPropertyChanged(nameof(LastPortRefreshIncludedMock));

                var selectedActualPort = GetActualPortName(SelectedPort);
                var selectedMissingAfterRefresh = !string.IsNullOrWhiteSpace(selectedActualPort) &&
                    !ContainsActualPort(normalizedPorts, selectedActualPort);
                var displayedPorts = normalizedPorts.ToList();
                if (selectedMissingAfterRefresh &&
                    selectedActualPort is not null &&
                    !IsMockPortName(selectedActualPort))
                {
                    displayedPorts.Add(selectedActualPort);
                }

                SynchronizePortNames(displayedPorts);

                RefreshBridgePortOptionsFromCurrentPorts();
                NotifyBridgePropertiesChanged();

                if (IsConnected)
                {
                    UpdateSelectedPortAvailability();
                    _lastPortRefreshResult = $"Ports refreshed while connected; preserved {SelectedPort ?? "(none)"}.";
                    NotifyPortSelectionDiagnosticsChanged();
                    RefreshStatusBar();
                    return;
                }

                if (string.IsNullOrWhiteSpace(selectedActualPort))
                {
                    _lastPortRefreshResult = "Ports refreshed; waiting for port selection.";
                }
                else if (selectedMissingAfterRefresh)
                {
                    _lastPortRefreshResult = $"Selected port {selectedActualPort} not found after refresh; preserving selection.";
                    SetStatus($"Selected port {selectedActualPort} not found after refresh.");
                }
                else
                {
                    _lastPortRefreshResult = $"Ports refreshed; preserved selected port {selectedActualPort}.";
                }

                UpdateSelectedPortAvailability();
                NotifyPortSelectionDiagnosticsChanged();
                RefreshStatusBar();
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (refreshGeneration != Volatile.Read(ref _portRefreshGeneration))
                {
                    return;
                }

                _lastPortRefreshResult = $"Port scan failed: {ex.Message}";
                NotifyPortSelectionDiagnosticsChanged();
                RefreshStatusBar();
            });
            if (refreshGeneration == Volatile.Read(ref _portRefreshGeneration))
            {
                SetStatus($"Port scan failed: {ex.Message}");
            }
        }
    }

    private void SynchronizePortNames(IReadOnlyList<string> desiredPorts)
    {
        for (var desiredIndex = 0; desiredIndex < desiredPorts.Count; desiredIndex++)
        {
            var desiredPort = desiredPorts[desiredIndex];
            if (desiredIndex < PortNames.Count &&
                string.Equals(PortNames[desiredIndex], desiredPort, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var existingIndex = -1;
            for (var index = desiredIndex + 1; index < PortNames.Count; index++)
            {
                if (string.Equals(PortNames[index], desiredPort, StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = index;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                PortNames.Move(existingIndex, desiredIndex);
            }
            else
            {
                PortNames.Insert(desiredIndex, desiredPort);
            }
        }

        while (PortNames.Count > desiredPorts.Count)
        {
            PortNames.RemoveAt(PortNames.Count - 1);
        }
    }

    private void UpdateAvailableActualPorts(IEnumerable<string> ports)
    {
        _lastAvailableActualPorts.Clear();
        foreach (var port in ports)
        {
            var actualPort = GetActualPortName(port);
            if (!string.IsNullOrWhiteSpace(actualPort))
            {
                _lastAvailableActualPorts.Add(actualPort);
            }
        }
    }

    private void RecordPortSelectionChange(string reason)
    {
        _lastPortSelectionChangeReason = reason;
        UpdateSelectedPortAvailability();
        NotifyPortSelectionDiagnosticsChanged();
    }

    private void UpdateSelectedPortAvailability()
    {
        var actualPort = GetActualPortName(SelectedPort);
        _selectedPortAvailable = !string.IsNullOrWhiteSpace(actualPort) &&
            _lastAvailableActualPorts.Contains(actualPort);
    }

    private void NotifyPortSelectionDiagnosticsChanged()
    {
        OnPropertyChanged(nameof(LastPortRefreshIncludedMock));
        OnPropertyChanged(nameof(LastSuccessfulPort));
        OnPropertyChanged(nameof(LastSuccessfulBaudRate));
        OnPropertyChanged(nameof(LastPortSelectionChangeReason));
        OnPropertyChanged(nameof(LastDisconnectPreservedPort));
        OnPropertyChanged(nameof(LastPortRefreshResult));
        OnPropertyChanged(nameof(SelectedPortAvailable));
        NotifyConnectionSelectionCommandState();
    }

    private void NotifyConnectionSelectionCommandState()
    {
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanToggleConnection));
        OnPropertyChanged(nameof(CanStartMockStress));
        ConnectCommand.NotifyCanExecuteChanged();
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        StartMockStressCommand.NotifyCanExecuteChanged();
    }

    internal static IReadOnlyList<string> NormalizePortList(IEnumerable<string> ports, bool includeMock)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPort(string port)
        {
            if (string.IsNullOrWhiteSpace(port))
            {
                return;
            }

            var trimmed = port.Trim();
            var actualPortName = GetActualPortName(trimmed);
            if (string.IsNullOrWhiteSpace(actualPortName))
            {
                return;
            }

            if (IsMockPortName(actualPortName))
            {
                if (includeMock && seen.Add(MockPortName))
                {
                    result.Add(MockPortDisplayName);
                }

                return;
            }

            if (seen.Add(actualPortName))
            {
                result.Add(actualPortName);
            }
        }

        foreach (var port in ports)
        {
            AddPort(port);
        }

        return result;
    }

    private static bool ContainsActualPort(IEnumerable<string> portSelectorValues, string? actualPortName)
    {
        if (string.IsNullOrWhiteSpace(actualPortName))
        {
            return false;
        }

        return portSelectorValues.Any(port =>
            string.Equals(GetActualPortName(port), actualPortName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizePortSelectorValue(string? value, bool showMockTestPort)
    {
        var actualPortName = GetActualPortName(value);
        if (string.IsNullOrWhiteSpace(actualPortName))
        {
            return null;
        }

        if (IsMockPortName(actualPortName))
        {
            return showMockTestPort ? MockPortDisplayName : null;
        }

        return actualPortName.Trim();
    }

    internal static string? GetActualPortName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return IsMockPortName(trimmed) || string.Equals(trimmed, MockPortDisplayName, StringComparison.OrdinalIgnoreCase)
            ? MockPortName
            : trimmed;
    }

    private static bool IsMockPortSelectorValue(string? value)
    {
        return IsMockPortName(GetActualPortName(value));
    }

    private static bool IsMockPortName(string? value)
    {
        return string.Equals(value?.Trim(), MockPortName, StringComparison.OrdinalIgnoreCase);
    }

    private async Task LoadStartupProfileAsync()
    {
        RunOnUiThread(() => IsBusy = true);
        try
        {
            var profile = TabGroup is null
                ? await _profileService.LoadAsync(CurrentProfilePath, CancellationToken.None)
                : SerialTab!.Expand(TabGroup.Library);
            RunOnUiThread(() =>
            {
                if (!IsConnected)
                {
                    ApplyProfile(profile);
                    if (SerialTab is not null)
                    {
                        Protocol.SelectedViewIndex = SerialTab.ProtocolRole;
                        if (Sensor is not null) Sensor.InitialProductId = SerialTab.SensorProductId;
                        TabReady = true;
                    }
                }

                RefreshProfileProperties();
                SetStatus(ProfileStatusText);
                SetFooter(CreateFooterStatus());
                RefreshStatusBar();
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                _lastBackgroundError = $"Startup profile load failed: {ex.Message}";
                SetStatus(_lastBackgroundError);
                RefreshProfileProperties();
                RefreshStatusBar();
            });
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    private readonly ProfileResetSession _profileReset = new();
    internal Func<Task<bool>>? ConfirmProfileResetAsync { get; set; }

    public string ProfileResetNotice => _profileReset.Pending
        ? UiText.Format("ProfileResetNotice", "Automatic saving paused. Save to keep changes or Load to discard. Backup: {0}", _profileReset.BackupPath)
        : string.Empty;

    private async Task SaveProfileAsync(bool explicitSave = false)
    {
        if (IsAutomationBusy || IsBusy || _isProfileSaveActive || _isLogSaveDirectoryValidating)
        {
            SetStatus("Wait for the current operation before saving a profile.");
            return;
        }
        // Reserve profile persistence without pausing the normal GUI sequence's
        // connection-readiness checks, which intentionally use IsBusy.
        _isProfileSaveActive = true;
        NotifyCommandStates();
        try
        {
            var resetPreview = ResetPending;
            if (!await _profileReset.SaveAsync(() => _profileService.SaveAsync(CurrentProfilePath,
                    ApplicationSnapshot(), CancellationToken.None), explicitSave))
            {
                SetStatus(ProfileResetNotice);
                return;
            }
            if (resetPreview && SerialTab is not null)
            {
                SerialTab.CaptureRuleOptions(LogRules);
                _tabBeforeReset = null;
            }
            OnPropertyChanged(nameof(ProfileResetNotice));
            RefreshProfileProperties();
            SetStatus(ProfileStatusText);
            RefreshStatusBar();
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Save profile failed: {ex.Message}";
            SetStatus(_lastBackgroundError);
            RefreshProfileProperties();
            RefreshStatusBar();
        }
        finally
        {
            _isProfileSaveActive = false;
            NotifyCommandStates();
        }
    }

    private async Task LoadProfileAsync()
    {
        if (IsAutomationBusy || IsBusy || _isProfileSaveActive || TabGroup?.LibraryWritePending == true)
        {
            SetStatus("Wait for the current operation before loading a profile.");
            return;
        }
        if (IsConnected)
        {
            SetStatus("Disconnect before loading a profile.");
            return;
        }

        IsBusy = true;
        try
        {
            await _profileReset.LoadAsync(_profileService, CurrentProfilePath, LoadTabOrProfile, CancellationToken.None);
            OnPropertyChanged(nameof(ProfileResetNotice));
            RecordSettingsApplyStatus(
                UiText.Get("LoadSettingsTitle", "Profile load"),
                UiText.Get("LoadSettingsHint", "Profile loaded. Immediate settings applied; reconnect-only settings apply on next connect."));
            RefreshProfileProperties();
            SetStatus(ProfileStatusText);
            SetFooter(CreateFooterStatus());
            RefreshStatusBar();
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Load profile failed: {ex.Message}";
            SetStatus(_lastBackgroundError);
            RefreshProfileProperties();
            RefreshStatusBar();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ResetProfileAsync()
    {
        if (ConfirmProfileResetAsync is not { } confirm || IsAutomationBusy || IsBusy || _isProfileSaveActive ||
            IsConnected || IsAutoReconnectRunning || _profileReset.Pending || IsShuttingDown) return;

        IsBusy = true;
        try
        {
            if (!await confirm() || IsShuttingDown || IsConnected || IsAutomationBusy) return;
            if (SerialTab is not null) SerialTab = SnapshotTab();
            await _profileReset.BeginAsync(CurrentProfilePath, ApplicationSnapshot(), _settingsValidationCancellation.Token);
            if (IsShuttingDown) return;
            OnPropertyChanged(nameof(ProfileResetNotice));
            PreviewTabReset(_profileService.CreateDefaultProfile());
            RecordSettingsApplyStatus(UiText.Get("ResetPreview", "Preview defaults"),
                UiText.Get("ResetUnsaved", "Pending save"));
            RefreshProfileProperties();
            SetStatus(ProfileResetNotice);
            SetFooter(CreateFooterStatus());
            RefreshStatusBar();
        }
        catch (OperationCanceledException) when (IsShuttingDown) { }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Profile.Reset", ex);
            _lastBackgroundError = UiText.Format("ProfileResetFailed", "Profile reset failed: {0}", ex.Message);
            SetStatus(_lastBackgroundError);
            RefreshStatusBar();
        }
        finally { IsBusy = false; }
    }

    private Task FindNextSearchMatchAsync()
    {
        return QueueSearchShortcutAsync(SearchMove.Next, "search results", "Find next");
    }

    private Task FindPreviousSearchMatchAsync()
    {
        return QueueSearchShortcutAsync(SearchMove.Previous, "search results", "Find previous");
    }

    public async Task SearchFromInputAsync(bool previous, string source)
    {
        try
        {
            AddCurrentSearchTextToHistory();
            var move = previous ? SearchMove.Previous : SearchMove.Next;
            var result = await RunManualVisibleLogSearchAsync(move, restartFromBoundary: true);
            if (VisibleSearchApplyPolicy.ShouldRequestXterm(result))
            {
                RequestXtermSearch(move);
            }
            RecordSearchShortcutAction(previous ? "Search and select last" : "Search and select first", source);
        }
        catch (Exception ex)
        {
            RecordSearchShortcutError($"Search from input failed: {ex.Message}", source);
        }

    }

    private async Task RefreshSearchResultsAsync()
    {
        AddCurrentSearchTextToHistory();
        var result = await RunManualVisibleLogSearchAsync(SearchMove.None);
        if (result == VisibleSearchApplyResult.Applied && CanSearch())
        {
            RequestXtermSearch(SearchMove.None);
            SetStatus($"Search results refreshed: {SearchText}");
        }
    }

    private async Task ShowPreviousSearchResultsPageAsync()
    {
        var snapshot = _activeSearchSnapshot;
        if (snapshot is null || _searchResultPageIndex <= 0)
        {
            return;
        }

        var applied = await UpdateSearchResultsPageAsync(
            snapshot,
            _searchResultPageIndex - 1,
            Interlocked.Read(ref _searchGeneration));
        if (applied)
        {
            SetStatus($"Search results page {SearchResultPageNumber:N0} of {SearchResultPageCount:N0}.");
            NotifySearchCommandStates();
        }
    }

    private async Task ShowNextSearchResultsPageAsync()
    {
        var snapshot = _activeSearchSnapshot;
        if (snapshot is null || snapshot.MatchedLines.Length == 0)
        {
            return;
        }

        var page = snapshot.GetMatchedLinePage(_searchResultPageIndex, SearchResultPageSize);
        if (page.PageIndex + 1 < page.PageCount)
        {
            var applied = await UpdateSearchResultsPageAsync(
                snapshot,
                page.PageIndex + 1,
                Interlocked.Read(ref _searchGeneration));
            if (applied)
            {
                SetStatus($"Search results page {SearchResultPageNumber:N0} of {SearchResultPageCount:N0}.");
                NotifySearchCommandStates();
            }

            return;
        }

        var result = await RunManualVisibleLogSearchAsync(SearchMove.None, showLatestResultsPage: true);
        if (result == VisibleSearchApplyResult.Applied && CanSearch())
        {
            SetStatus($"Latest search results refreshed: {SearchText}");
        }
    }

    public Task FindNextFromShortcutAsync(string source)
    {
        return QueueSearchShortcutAsync(SearchMove.Next, source, "Find next");
    }

    public Task FindPreviousFromShortcutAsync(string source)
    {
        return QueueSearchShortcutAsync(SearchMove.Previous, source, "Find previous");
    }

    public void RecordSearchFocusShortcut(string source)
    {
        RecordSearchShortcutAction("Focus search", source);
    }

    public void RecordSearchEscapeShortcut(string source)
    {
        RecordSearchShortcutAction("Leave search", source);
    }

    private Task QueueSearchShortcutAsync(SearchMove move, string source, string action)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0)
        {
            return Task.CompletedTask;
        }

        return _searchShortcutOperation.RunAsync(new SearchShortcutRequest(
            move == SearchMove.Previous ? -1 : 1,
            source,
            action,
            Interlocked.Read(ref _searchGeneration),
            Interlocked.Read(ref _searchNavigationRevision)));
    }

    private static SearchShortcutRequest CombinePendingSearchShortcutRequests(
        SearchShortcutRequest pending,
        SearchShortcutRequest incoming)
    {
        if (pending.SearchGeneration != incoming.SearchGeneration ||
            pending.NavigationRevision != incoming.NavigationRevision)
        {
            return incoming;
        }

        var combinedMovement = Math.Clamp(
            (long)pending.Movement + incoming.Movement,
            int.MinValue,
            int.MaxValue);
        return incoming with { Movement = (int)combinedMovement };
    }

    private async Task RunSearchShortcutAsync(
        SearchShortcutRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            // A page or absolute jump can finish while an earlier F3 still
            // owns the worker. Its queued repeats belong to the old cursor.
            if (request.SearchGeneration != Interlocked.Read(ref _searchGeneration) ||
                request.NavigationRevision != Interlocked.Read(ref _searchNavigationRevision))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(SearchText))
            {
                RecordSearchShortcutAction($"{request.Action}: empty search text", request.Source);
                SetStatus("Search text is empty.");
                return;
            }

            await NavigateSearchSnapshotAsync(
                request.Movement,
                request.SearchGeneration,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (request.SearchGeneration == Interlocked.Read(ref _searchGeneration))
            {
                RecordSearchShortcutAction(request.Action, request.Source);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            RecordSearchShortcutError(
                $"{request.Action} shortcut failed: {ex.Message}",
                request.Source);
        }
    }

    public bool RecallSearchHistory(int direction)
    {
        if (_searchHistory.Count == 0 || direction == 0)
        {
            return false;
        }

        if (_searchHistoryCursor < 0)
        {
            _searchHistoryCursor = _searchHistory.Count;
            _searchHistoryDraft = SearchText;
        }

        if (direction < 0)
        {
            if (_searchHistoryCursor <= 0)
            {
                return true;
            }

            _searchHistoryCursor--;
            ApplySearchHistoryText(_searchHistory[_searchHistoryCursor]);
            return true;
        }

        if (_searchHistoryCursor < _searchHistory.Count - 1)
        {
            _searchHistoryCursor++;
            ApplySearchHistoryText(_searchHistory[_searchHistoryCursor]);
            return true;
        }

        ApplySearchHistoryText(_searchHistoryDraft);
        ResetSearchHistoryNavigation();
        return true;
    }

    private void AddCurrentSearchTextToHistory()
    {
        var term = SearchText;
        if (string.IsNullOrWhiteSpace(term))
        {
            return;
        }

        if (_searchHistory.Count > 0 &&
            string.Equals(_searchHistory[^1], term, StringComparison.Ordinal))
        {
            ResetSearchHistoryNavigation();
            return;
        }

        var existingIndex = _searchHistory.FindIndex(value => string.Equals(value, term, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            _searchHistory.RemoveAt(existingIndex);
        }

        _searchHistory.Add(term);
        while (_searchHistory.Count > MaxSearchHistoryCount)
        {
            _searchHistory.RemoveAt(0);
        }

        ResetSearchHistoryNavigation();
    }

    private void ApplySearchHistoryText(string text)
    {
        _isApplyingSearchHistory = true;
        try
        {
            SearchText = text;
        }
        finally
        {
            _isApplyingSearchHistory = false;
        }
    }

    private void ResetSearchHistoryNavigation()
    {
        _searchHistoryCursor = -1;
        _searchHistoryDraft = string.Empty;
    }

    private bool CanSearch()
    {
        return !string.IsNullOrWhiteSpace(SearchText) ||
            _activeSearchSnapshot is not null ||
            SearchResults.Count > 0;
    }

    private bool CanNavigateSearchSnapshot()
    {
        return Volatile.Read(ref _shutdownStarted) == 0 &&
            !string.IsNullOrWhiteSpace(SearchText) &&
            !_areSearchCriteriaStale &&
            !_isSearchRunning &&
            _activeSearchSnapshot is { TotalMatchCount: > 0 };
    }

    private bool CanShowPreviousSearchResultsPage() => CanNavigateSearchSnapshot() && _searchResultPageIndex > 0;

    private bool CanShowNextSearchResultsPage() => CanNavigateSearchSnapshot();

    private async Task NavigateSearchSnapshotAsync(
        int movement,
        long expectedSearchGeneration,
        CancellationToken cancellationToken,
        long? targetIndex = null)
    {
        var snapshot = _activeSearchSnapshot;
        if (!CanNavigateSearchSnapshot() || snapshot is null)
        {
            SetStatus(_isSearchRunning
                ? "Search is still running."
                : "Click Search or press Enter in the search box to search first.");
            return;
        }

        var navigationRevision = Interlocked.Increment(ref _searchNavigationRevision);
        CancelActiveSearchResultBuild();
        var currentPosition = _currentSearchPosition;
        var position = await Task.Run(
            () => targetIndex is { } index ? snapshot.FindByGlobalIndex(index, cancellationToken)
                : VisibleSearchNavigation.ResolveNavigationPosition(snapshot, currentPosition, movement, cancellationToken),
            cancellationToken);
        if (!position.HasValue ||
            expectedSearchGeneration != Interlocked.Read(ref _searchGeneration) ||
            navigationRevision != Interlocked.Read(ref _searchNavigationRevision) ||
            !ReferenceEquals(snapshot, _activeSearchSnapshot))
        {
            return;
        }

        var pageIndex = VisibleSearchNavigation.GetPageForPosition(snapshot, position.Value, SearchResultPageSize).PageIndex;
        if (pageIndex != _searchResultPageIndex &&
            !await UpdateSearchResultsPageAsync(snapshot, pageIndex, expectedSearchGeneration, cancellationToken, navigationRevision))
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested ||
            expectedSearchGeneration != Interlocked.Read(ref _searchGeneration) ||
            navigationRevision != Interlocked.Read(ref _searchNavigationRevision) ||
            !ReferenceEquals(snapshot, _activeSearchSnapshot) || !CanNavigateSearchSnapshot())
        {
            return;
        }

        ApplySearchSnapshotMatch(position.Value);
        RequestXtermSearch(movement < 0 ? SearchMove.Previous : SearchMove.Next);
        SetStatus($"Search match {CurrentSearchMatchIndex:N0} of {SearchMatchCount:N0}: {SearchText}");
    }

    private void ApplySearchSnapshotMatch(VisibleLogSearchPosition position)
    {
        var snapshot = _activeSearchSnapshot;
        if (snapshot is null || !TrySetCurrentSearchMatch(snapshot, position))
        {
            ClearCurrentSearchMatch();
            return;
        }

        SelectSearchResultForCurrentLine();
    }

    private bool TrySetCurrentSearchMatch(
        VisibleLogSearchSnapshot snapshot,
        VisibleLogSearchPosition position)
    {
        if (position.MatchedLineIndex < 0 ||
            position.MatchedLineIndex >= snapshot.MatchedLines.Length)
        {
            return false;
        }

        var line = snapshot.GetLine(position);
        _currentSearchPosition = position;
        CurrentSearchMatchIndex = position.GlobalMatchIndex + 1;
        CurrentSearchMatchedLine = line.FullText;
        _currentSearchLineId = line.LineId;
        return true;
    }

    private void CommitEmptySearchResults()
    {
        _activeSearchSnapshot = null;
        OnPropertyChanged(nameof(AppliedSearchCriteriaText));
        _searchResultPageIndex = 0;
        SearchMatchCount = 0;
        ClearCurrentSearchMatch();
        SearchResults.Clear();
        SelectedSearchResult = null;
        AreSearchResultsStale = false;
        _areSearchCriteriaStale = false;
        ClearSearchError();
        ClearSearchResultBuildError();
        UpdateSearchResultStatus();
        NotifySearchResultPageProperties();
        RecordSearchResultsRebuild();
    }

    private void CommitFreshSearchResults(
        VisibleLogSearchSnapshot snapshot,
        VisibleLogSearchPage page,
        IReadOnlyList<VisibleSearchResult> results,
        VisibleLogSearchPosition? selectedPosition,
        bool snapshotIsFresh)
    {
        _activeSearchSnapshot = snapshot;
        OnPropertyChanged(nameof(AppliedSearchCriteriaText));
        _searchResultPageIndex = page.PageIndex;
        SearchMatchCount = snapshot.TotalMatchCount;
        AreSearchResultsStale = SearchResultFreshnessPolicy.AfterRendering(
            AreSearchResultsStale,
            snapshotIsFresh);
        _areSearchCriteriaStale = false;

        var hasCurrentMatch = selectedPosition.HasValue &&
            TrySetCurrentSearchMatch(snapshot, selectedPosition.Value);
        if (!hasCurrentMatch)
        {
            ClearCurrentSearchMatch();
        }

        using (_logBatchDispatcher?.Monitor?.Track(UiActivity.SearchPage)) SearchResults.ReplaceAll(results);
        if (hasCurrentMatch)
        {
            SelectSearchResultForCurrentLine();
        }

        ClearSearchError();
        ClearSearchResultBuildError();
        NotifySearchResultPageProperties();
        RecordSearchResultsRebuild();
    }

    private async Task<VisibleSearchApplyResult> RunManualVisibleLogSearchAsync(
        SearchMove move,
        bool showLatestResultsPage = false,
        bool restartFromBoundary = false)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0) return VisibleSearchApplyResult.Canceled;
        Interlocked.Increment(ref _xtermSearchRequestId);
        Interlocked.Increment(ref _searchNavigationRevision);
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            Interlocked.Increment(ref _searchGeneration);
            Interlocked.Increment(ref _searchResultBuildGeneration);
            CancelActiveSearch();
            _terminalSearchContent = null;
            CommitEmptySearchResults();
            XtermSearchRequested?.Invoke(this, new XtermSearchRequest(
                Interlocked.Read(ref _xtermSearchRequestId), string.Empty, false, "next"));
            NotifySearchCommandStates();
            return VisibleSearchApplyResult.Applied;
        }

        var generation = Interlocked.Increment(ref _searchGeneration);
        CancelActiveSearch();
        var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        _isSearchRunning = true;
        UpdateSearchResultStatus();
        NotifySearchCommandStates();

        try
        {
            var previousLineId = SelectedSearchResult?.LineId ?? _currentSearchLineId;
            var previousPayloadOffset = previousLineId == _currentSearchLineId
                ? _currentSearchPosition?.PayloadOffset
                : SelectedSearchResult?.PayloadOffset;
            var restartSelection = restartFromBoundary || _areSearchCriteriaStale;
            var searchText = SearchText;
            var captureStopwatch = Stopwatch.StartNew();
            var terminalSession = IsTerminalDirectInputEnabled ? TerminalDirectInputSessionId : 0;
            TerminalSearchContent? terminalContent = null;
            if (terminalSession != 0)
            {
                var capture = CaptureTerminalSearchContentAsync ??
                    throw new InvalidOperationException("Terminal screen search is not available.");
                terminalContent = await capture(terminalSession, cancellation.Token);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            var searchLines = terminalContent?.Lines ?? Log.GetVisibleSearchContentSnapshot();
            var contentRevision = _searchContentRevision;
            captureStopwatch.Stop();
            Volatile.Write(ref _lastSearchSnapshotLineCount, searchLines.Count);
            Interlocked.Exchange(ref _lastSearchSnapshotCaptureMs, captureStopwatch.ElapsedMilliseconds);
            var searchOptions = new VisibleLogSearchOptions(
                MatchCase: IsSearchCaseSensitive,
                MatchWholeWord: IsSearchWholeWord,
                UseRegularExpression: IsSearchRegularExpression);
            var engineStopwatch = Stopwatch.StartNew();
            var snapshot = await Task.Run(
                () => VisibleLogSearchEngine.Build(
                    searchLines,
                    searchText,
                    searchOptions,
                    cancellation.Token),
                cancellation.Token);
            engineStopwatch.Stop();
            Interlocked.Exchange(ref _lastSearchEngineDurationMs, engineStopwatch.ElapsedMilliseconds);

            if (!VisibleSearchApplyPolicy.CanCommit(
                    generation,
                    Interlocked.Read(ref _searchGeneration),
                    cancellation.IsCancellationRequested))
            {
                return VisibleSearchApplyResult.Canceled;
            }

            var requestedPageIndex = VisibleSearchApplyPolicy.GetRequestedPageIndex(
                restartSelection,
                showLatestResultsPage,
                _searchResultPageIndex);
            var resultApplyStopwatch = Stopwatch.StartNew();
            var pending = await Task.Run(
                () =>
                {
                    var selectedPosition = snapshot.TotalMatchCount == 0
                        ? null
                        : VisibleSearchNavigation.ResolveSearchPosition(
                            snapshot,
                            move == SearchMove.Previous ? -1 : move == SearchMove.Next ? 1 : 0,
                            previousLineId,
                            previousPayloadOffset,
                            restartSelection);
                    var pageIndex = !showLatestResultsPage && selectedPosition.HasValue
                        ? VisibleSearchNavigation.GetPageForPosition(snapshot, selectedPosition.Value, SearchResultPageSize).PageIndex
                        : requestedPageIndex;
                    var page = snapshot.GetMatchedLinePage(pageIndex, SearchResultPageSize);
                    var results = snapshot.TotalMatchCount == 0
                        ? new List<VisibleSearchResult>()
                        : BuildVisibleSearchResults(snapshot, page, cancellation.Token);
                    return (Results: results, SelectedPosition: selectedPosition, Page: page);
                },
                cancellation.Token);
            resultApplyStopwatch.Stop();
            Interlocked.Exchange(ref _lastSearchResultApplyMs, resultApplyStopwatch.ElapsedMilliseconds);

            if (!VisibleSearchApplyPolicy.CanCommit(
                    generation,
                    Interlocked.Read(ref _searchGeneration),
                    cancellation.IsCancellationRequested))
            {
                return VisibleSearchApplyResult.Canceled;
            }

            // Navigation only needs the capture identity. The matched lines
            // already own their text, so release the rest of the screen.
            _terminalSearchContent = terminalContent is null ? null : terminalContent with { Lines = [] };
            CommitFreshSearchResults(
                snapshot,
                pending.Page,
                pending.Results,
                pending.SelectedPosition,
                snapshotIsFresh: contentRevision == _searchContentRevision &&
                    (terminalContent is null || _terminalScreenRevision <= terminalContent.Revision));

            if (snapshot.TotalMatchCount == 0)
            {
                // A successful empty search must not leave the previous match
                // highlighted in the source log after the results list is cleared.
                XtermSearchRequested?.Invoke(this, new XtermSearchRequest(
                    Interlocked.Increment(ref _xtermSearchRequestId), string.Empty, false, "next"));
                if (move is SearchMove.Next or SearchMove.Previous)
                {
                    SetStatus($"Search found no matches: {searchText}");
                }

                ClearSearchError();
                return VisibleSearchApplyResult.Applied;
            }

            ClearSearchError();

            if (move is SearchMove.Next or SearchMove.Previous)
            {
                SetStatus($"Search match {CurrentSearchMatchIndex:N0} of {SearchMatchCount:N0}: {SearchText}");
            }

            return VisibleSearchApplyResult.Applied;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return VisibleSearchApplyResult.Canceled;
        }
        catch (Exception ex)
        {
            if (generation != Interlocked.Read(ref _searchGeneration) || cancellation.IsCancellationRequested)
            {
                return VisibleSearchApplyResult.Canceled;
            }

            Interlocked.Increment(ref _searchErrorCount);
            _lastSearchError = $"Search failed: {ex.Message}";
            AreSearchResultsStale = true;
            OnPropertyChanged(nameof(SearchErrorCount));
            OnPropertyChanged(nameof(LastSearchError));
            SetStatus(_lastSearchError);
            RefreshStatusBar();
            return VisibleSearchApplyResult.Failed;
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, cancellation))
            {
                _searchCancellation = null;
                _isSearchRunning = false;
                UpdateSearchResultStatus();
            }

            cancellation.Dispose();
            NotifySearchCommandStates();
        }
    }

    private async Task<bool> UpdateSearchResultsPageAsync(
        VisibleLogSearchSnapshot snapshot,
        int requestedPageIndex,
        long expectedSearchGeneration,
        CancellationToken cancellationToken = default,
        long? expectedNavigationRevision = null)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0) return false;
        var navigationRevision = expectedNavigationRevision ?? Interlocked.Increment(ref _searchNavigationRevision);
        var buildGeneration = Interlocked.Increment(ref _searchResultBuildGeneration);
        CancelActiveSearchResultBuild();
        var buildCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _searchResultBuildCancellation = buildCancellation;
        var buildToken = buildCancellation.Token;
        bool Superseded() => buildToken.IsCancellationRequested ||
            expectedSearchGeneration != Interlocked.Read(ref _searchGeneration) ||
            navigationRevision != Interlocked.Read(ref _searchNavigationRevision) ||
            buildGeneration != Interlocked.Read(ref _searchResultBuildGeneration) ||
            !ReferenceEquals(snapshot, _activeSearchSnapshot);
        try
        {
            var previousSelection = SelectedSearchResult;
            var page = snapshot.GetMatchedLinePage(requestedPageIndex, SearchResultPageSize);
            var results = await Task.Run(
                () => BuildVisibleSearchResults(snapshot, page, buildToken),
                buildToken);

            if (Superseded()) return false;

            _searchResultPageIndex = page.PageIndex;
            using (_logBatchDispatcher?.Monitor?.Track(UiActivity.SearchPage)) SearchResults.ReplaceAll(results);
            ClearSearchResultBuildError();
            NotifySearchResultPageProperties();
            RestoreSearchResultSelection(previousSelection);
            RecordSearchResultsRebuild();
            NotifySearchCommandStates();
            return true;
        }
        catch (Exception) when (Superseded())
        {
            return false;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _searchResultBuildErrorCount);
            _lastSearchResultBuildError = $"Search result build failed: {ex.Message}";
            UpdateSearchResultStatus();
            OnPropertyChanged(nameof(SearchResultBuildErrorCount));
            OnPropertyChanged(nameof(LastSearchResultBuildError));
            SetStatus(_lastSearchResultBuildError);
            RefreshStatusBar();
            return false;
        }
        finally
        {
            if (ReferenceEquals(_searchResultBuildCancellation, buildCancellation))
            {
                _searchResultBuildCancellation = null;
            }

            buildCancellation.Dispose();
        }
    }

    private static List<VisibleSearchResult> BuildVisibleSearchResults(
        VisibleLogSearchSnapshot snapshot,
        VisibleLogSearchPage page,
        CancellationToken cancellationToken)
    {
        var matcher = new VisibleLogSearchMatcher(snapshot.SearchText, snapshot.Options);
        var results = new List<VisibleSearchResult>(page.Count);
        for (var i = 0; i < page.Count; i++)
        {
            if ((i & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var line = snapshot.MatchedLines[page.StartIndex + i];
            results.Add(VisibleSearchResultParser.Create(
                line.FirstGlobalMatchIndex + 1,
                line.VisibleLineIndex,
                line.LineId,
                line.FirstPayloadOffset,
                line.MatchCount,
                line.FullText,
                line.Direction,
                snapshot.SearchText,
                snapshot.Comparison,
                snapshot.Options,
                matcher,
                cancellationToken,
                payloadStart: line.PayloadStart,
                timestampUnixMilliseconds: line.TimestampUnixMilliseconds));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private void RestoreSearchResultSelection(VisibleSearchResult? previousSelection)
    {
        if (SearchResults.Count == 0)
        {
            if (previousSelection is not null)
            {
                Interlocked.Increment(ref _searchResultSelectionLostCount);
                OnPropertyChanged(nameof(SearchResultSelectionLostCount));
            }

            SelectedSearchResult = null;
            return;
        }

        VisibleSearchResult? restored = null;
        if (previousSelection is not null)
        {
            // Paging within one snapshot must never pick an identical packet on
            // another page as the selected source. Only its line ID is unique.
            restored = SearchResults.FirstOrDefault(result => result.LineId == previousSelection.LineId);
        }

        restored ??= SearchResults.FirstOrDefault(result =>
            result.LineId == _currentSearchLineId);
        SelectedSearchResult = restored;
        if (previousSelection is not null && restored is null)
        {
            Interlocked.Increment(ref _searchResultSelectionLostCount);
            OnPropertyChanged(nameof(SearchResultSelectionLostCount));
        }
    }

    private void MarkSearchResultsStale()
    {
        _searchContentRevision++;
        AreSearchResultsStale = _activeSearchSnapshot is not null || SearchResults.Count > 0 ||
            !string.IsNullOrWhiteSpace(_lastSearchError);
        UpdateSearchResultStatus();
    }

    private void InvalidateSearchResultsForCriteriaChange()
    {
        Interlocked.Increment(ref _xtermSearchRequestId);
        Interlocked.Increment(ref _searchGeneration);
        Interlocked.Increment(ref _searchResultBuildGeneration);
        CancelActiveSearch();
        _areSearchCriteriaStale = true;
        ClearSearchError();
        MarkSearchResultsStale();
        NotifySearchCommandStates();
    }

    private void ClearSearchResultsForVisibleLogReset()
    {
        Interlocked.Increment(ref _xtermSearchRequestId);
        Interlocked.Increment(ref _searchGeneration);
        Interlocked.Increment(ref _searchResultBuildGeneration);
        CancelActiveSearch();
        SearchMatchCount = 0;
        _activeSearchSnapshot = null;
        OnPropertyChanged(nameof(AppliedSearchCriteriaText));
        _searchResultPageIndex = 0;
        ClearCurrentSearchMatch();
        SearchResults.Clear();
        SelectedSearchResult = null;
        _areSearchCriteriaStale = false;
        NotifySearchResultPageProperties();
        MarkSearchResultsStale();
        NotifySearchCommandStates();
    }

    private void RecordSearchResultsRebuild()
    {
        Interlocked.Increment(ref _searchResultsRebuildCount);
        OnPropertyChanged(nameof(SearchResultsRebuildCount));
    }

    private void SelectSearchResultForCurrentLine()
    {
        var index = (_currentSearchPosition?.MatchedLineIndex ?? -1) - _searchResultPageIndex * SearchResultPageSize;
        SelectedSearchResult = (uint)index < (uint)SearchResults.Count && SearchResults[index].LineId == _currentSearchLineId
            ? SearchResults[index] : null;
    }

    private void NotifySearchResultPageProperties()
    {
        OnPropertyChanged(nameof(SearchResultVisibleCount));
        OnPropertyChanged(nameof(SearchResultPageNumber));
        OnPropertyChanged(nameof(SearchResultPageCount));
        OnPropertyChanged(nameof(SearchResultMatchedLineCount));
        OnPropertyChanged(nameof(SearchResultCountsText));
        OnPropertyChanged(nameof(SearchResultPageText));
        NotifySearchPanelChanged();
        UpdateSearchResultStatus();
    }

    private void ClearSearchError()
    {
        if (string.IsNullOrWhiteSpace(_lastSearchError))
        {
            return;
        }

        _lastSearchError = string.Empty;
        OnPropertyChanged(nameof(LastSearchError));
    }

    public bool IsCurrentXtermSearchRequest(XtermSearchRequest request) =>
        request.RequestId == Interlocked.Read(ref _xtermSearchRequestId);

    private void RequestXtermSearch(SearchMove move)
    {
        if (string.IsNullOrWhiteSpace(SearchText) || _areSearchCriteriaStale)
        {
            return;
        }

        try
        {
            if (!TryGetCurrentSearchTarget(out var line, out var position, out var expectedText))
            {
                return;
            }

            var requestId = Interlocked.Increment(ref _xtermSearchRequestId);
            var direction = move == SearchMove.Previous ? "previous" : "next";
            XtermSearchRequested?.Invoke(
                this,
                new XtermSearchRequest(
                    requestId,
                    SearchText,
                    IsSearchCaseSensitive,
                    direction,
                    targetLineId: line.LineId,
                    targetPayloadOffset: position.PayloadOffset,
                    targetPayloadStart: line.PayloadStart,
                    matchLength: position.MatchLength,
                    expectedText: expectedText,
                    occurrenceInLine: position.OccurrenceInLine,
                    tabsBeforeMatch: position.TabsBeforeMatch,
                    tabsBeforeMatchEnd: position.TabsBeforeMatchEnd,
                    terminalSessionId: _terminalSearchContent?.SessionId,
                    terminalSnapshotId: _terminalSearchContent?.SnapshotId));
        }
        catch (Exception ex)
        {
            RecordXtermSearchError($"xterm search request failed: {ex.Message}");
        }
    }

    public void JumpToEventSource(DetectedEvent detectedEvent)
    {
        Interlocked.Increment(ref _searchNavigationRevision);
        try
        {
            if (detectedEvent.SourceLogLine is not { } source ||
                !Log.TryGetSearchLine(source, out var line))
            {
                SetStatus("The event's original log is no longer in the visible log buffer or was filtered out.");
                return;
            }

            var payload = line.PayloadText;
            var length = Math.Min(payload.Length, 256);
            if (length > 0 && length < payload.Length && char.IsHighSurrogate(payload[length - 1]))
            {
                length--;
            }

            if (length == 0)
            {
                SetStatus("The event's original log has no visible text to select.");
                return;
            }

            var expectedText = payload[..length];
            XtermSearchRequested?.Invoke(this, new XtermSearchRequest(
                Interlocked.Increment(ref _xtermSearchRequestId),
                expectedText,
                isCaseSensitive: true,
                direction: "next",
                targetLineId: line.LineId,
                targetPayloadOffset: 0,
                targetPayloadStart: line.PayloadStart,
                matchLength: length,
                expectedText: expectedText,
                tabsBeforeMatch: 0,
                tabsBeforeMatchEnd: expectedText.Count(character => character == '\t')));
            SetStatus($"Event selected in the original log: {detectedEvent.RuleName}");
        }
        catch (Exception ex)
        {
            RecordEventSelectionError($"Event log jump failed: {ex.Message}");
        }
    }

    public async Task JumpToSearchResultAsync(VisibleSearchResult? result)
    {
        if (result is null || _isSearchRunning || Volatile.Read(ref _shutdownStarted) != 0)
        {
            return;
        }

        if (_areSearchCriteriaStale)
        {
            RecordSearchResultJumpError("Search result jump failed: use Search, Enter or Refresh to update stale results first.");
            return;
        }

        if (string.IsNullOrWhiteSpace(SearchText))
        {
            RecordSearchResultJumpError("Search result jump failed: enter search text first.");
            return;
        }

        try
        {
            var navigationRevision = Interlocked.Increment(ref _searchNavigationRevision);
            var snapshot = _activeSearchSnapshot;
            if (snapshot is null)
            {
                RecordSearchResultJumpError("Search result jump failed: the search snapshot is no longer available.");
                return;
            }

            var generation = Interlocked.Read(ref _searchGeneration);
            var resolved = await Task.Run(() =>
            {
                var found = snapshot.TryFind(result.LineId, result.PayloadOffset, out var position);
                return found ? position : (VisibleLogSearchPosition?)null;
            });
            if (generation != Interlocked.Read(ref _searchGeneration) ||
                navigationRevision != Interlocked.Read(ref _searchNavigationRevision) ||
                !ReferenceEquals(snapshot, _activeSearchSnapshot))
            {
                return;
            }

            if (!resolved.HasValue)
            {
                RecordSearchResultJumpError("Search result jump failed: the search snapshot is no longer available.");
                return;
            }

            ApplySearchSnapshotMatch(resolved.Value);
            RequestXtermSearch(SearchMove.None);
            SetStatus($"Search result {result.MatchIndex:N0} selected: {SearchText}");
            RefreshStatusBar();
        }
        catch (Exception ex)
        {
            RecordSearchResultJumpError($"Search result jump failed: {ex.Message}");
        }

    }

    private bool TryGetCurrentSearchTarget(
        out VisibleLogMatchedLine line,
        out VisibleLogSearchPosition position,
        out string expectedText)
    {
        var snapshot = _activeSearchSnapshot;
        if (snapshot is null || !_currentSearchPosition.HasValue)
        {
            line = default;
            position = default;
            expectedText = string.Empty;
            return false;
        }

        position = _currentSearchPosition.Value;
        line = snapshot.GetLine(position);
        expectedText = GetExpectedSearchText(
            line.FullText,
            line.PayloadStart,
            position.PayloadOffset,
            position.MatchLength);
        return expectedText.Length == position.MatchLength;
    }

    private static string GetExpectedSearchText(
        string fullText,
        int payloadStart,
        int payloadOffset,
        int matchLength)
    {
        var start = payloadStart + payloadOffset;
        return start >= 0 && matchLength >= 0 && start <= fullText.Length - matchLength
            ? fullText.Substring(start, matchLength)
            : string.Empty;
    }

    private void ClearCurrentSearchMatch()
    {
        _currentSearchPosition = null;
        CurrentSearchMatchIndex = 0;
        CurrentSearchMatchedLine = string.Empty;
        _currentSearchLineId = null;
        SelectedSearchResult = null;
    }

    private void CancelActiveSearch()
    {
        CancelActiveSearchResultBuild();
        var cancellation = _searchCancellation;
        _searchCancellation = null;
        _isSearchRunning = false;
        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static bool Assign<T>(T value, out T assigned)
    {
        assigned = value;
        return true;
    }

    private void RecordSearchResultJumpError(string message)
    {
        Interlocked.Increment(ref _searchResultJumpErrorCount);
        _lastSearchResultJumpError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(SearchResultJumpErrorCount));
        OnPropertyChanged(nameof(LastSearchResultJumpError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private async Task ToggleConnectionAsync()
    {
        if (IsAutoReconnectRunning)
        {
            await DisconnectAsync();
            return;
        }

        if (IsConnected)
        {
            await DisconnectAsync();
            return;
        }

        await ConnectAsync();
    }

    private async Task RefreshBridgePortsAsync()
    {
        try
        {
            var ports = await _serialService.GetAvailablePortsAsync(CancellationToken.None);
            RunOnUiThread(() =>
            {
                var devicePort = GetActualPortName(SelectedPort);
                var candidates = ports
                    .Where(port => !string.IsNullOrWhiteSpace(port))
                    .Select(port => port.Trim())
                    .Where(port => !IsMockPortName(port))
                    .Where(port => !string.Equals(port, devicePort, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(port => port, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                ReplaceBridgePortOptions(candidates);

                NotifyBridgePropertiesChanged();
                SetStatus($"Bridge ports refreshed: {BridgePortNames.Count:N0} candidate(s).");
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Bridge port refresh failed: {ex.Message}");
        }
    }

    private void RefreshBridgePortOptionsFromCurrentPorts()
    {
        var devicePort = GetActualPortName(SelectedPort);
        var candidates = PortNames
            .Select(GetActualPortName)
            .Where(port => !string.IsNullOrWhiteSpace(port))
            .Cast<string>()
            .Where(port => !IsMockPortName(port))
            .Where(port => !string.Equals(port, devicePort, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(port => port, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        ReplaceBridgePortOptions(candidates);
    }

    private void ReplaceBridgePortOptions(IReadOnlyList<string> candidates)
    {
        var preservedPort = SelectedBridgePort;
        if (string.IsNullOrWhiteSpace(preservedPort) && IsBridgeActive)
        {
            preservedPort = _bridgeService.VirtualPortName;
        }

        var desiredPorts = candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!string.IsNullOrWhiteSpace(preservedPort) &&
            !desiredPorts.Contains(preservedPort, StringComparer.OrdinalIgnoreCase))
        {
            desiredPorts.Add(preservedPort);
        }

        for (var index = BridgePortNames.Count - 1; index >= 0; index--)
        {
            if (!desiredPorts.Contains(BridgePortNames[index], StringComparer.OrdinalIgnoreCase))
            {
                BridgePortNames.RemoveAt(index);
            }
        }

        foreach (var port in desiredPorts)
        {
            if (!BridgePortNames.Contains(port, StringComparer.OrdinalIgnoreCase))
            {
                BridgePortNames.Add(port);
            }
        }

        SelectedBridgePort = preservedPort;
    }

    private async Task StartBridgeAsync()
    {
        if (IsShuttingDown) return;
        if (IsModbusBusy) { SetStatus("Stop Modbus polling before starting the bridge."); return; }
        var startup = _automationControl.TryBeginBridgeStart();
        if (startup is null) { SetStatus("AI/CLI or bridge startup is active. Stop it before starting the bridge."); return; }
        NotifyBridgePropertiesChanged();
        // A bridge start is a one-shot user action, never an armed state that can
        // survive a failed start, disconnect, reconnect, or application restart.
        try
        {
            _currentBridgeSettings.Enabled = false;
            await StartBridgeCoreAsync();
            _currentBridgeSettings.Enabled = _bridgeService.IsRunning;
        }
        finally
        {
            startup.Dispose();
            NotifyBridgePropertiesChanged();
        }
    }

    private async Task StartBridgeCoreAsync()
    {
        await _bridgeLifecycleGate.WaitAsync();
        try
        {
            await StartBridgeSessionAsync();
        }
        finally
        {
            _bridgeLifecycleGate.Release();
        }
    }

    private async Task StartBridgeSessionAsync()
    {
        if (IsShuttingDown) return;
        var devicePort = GetActualPortName(SelectedPort);
        var virtualPort = SelectedBridgePort?.Trim();
        if (!_serialService.IsConnected)
        {
            SetStatus("Connect the device COM port before starting the bridge.");
            return;
        }

        if (string.IsNullOrWhiteSpace(virtualPort))
        {
            SetStatus("Select the app-side virtual COM port.");
            return;
        }

        if (string.Equals(devicePort, virtualPort, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("Bridge virtual port must be different from the device port.");
            return;
        }

        try
        {
            EnsurePortAvailable(virtualPort);
            _bridgeLogProcessor.ResetStream();
            await _bridgeService.StartAsync(
                _currentBridgeSettings.Clone(),
                CreateCurrentSettings(),
                ForwardBridgeBytesToDeviceAsync,
                _connectionCancellation?.Token ?? CancellationToken.None);
            ClearActiveBackgroundHealthError(_bridgeService);
            ClearActiveBackgroundHealthError(_bridgeLogProcessor);
            if (_bridgeService is not SerialBridgeService) _serialService.SetRawBridgePriorityEnabled(true);
            SetStatus($"Bidirectional raw bridge active: {devicePort} ↔ {virtualPort}");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Bridge start canceled.");
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Bridge start failed: {ex.Message}";
            SetActiveBackgroundHealthError(_bridgeService, _lastBackgroundError);
            SetStatus(_lastBackgroundError);
        }
        finally
        {
            if (!_bridgeService.IsRunning) _serialService.SetRawBridgePriorityEnabled(false);
            NotifyBridgePropertiesChanged();
            RefreshStatusBar();
        }
    }

    private Task StopBridgeAsync()
    {
        return StopBridgeCoreAsync(disableRequested: true, CancellationToken.None);
    }

    private async Task StopBridgeCoreAsync(bool disableRequested, CancellationToken cancellationToken)
    {
        try
        {
            await StopBridgeTransportAsync(disableRequested, cancellationToken);
            if (disableRequested)
            {
                SetStatus("Serial bridge stopped.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastBackgroundError = $"Bridge stop failed: {ex.Message}";
            SetActiveBackgroundHealthError(_bridgeService, _lastBackgroundError);
            SetStatus(_lastBackgroundError);
        }
        finally
        {
            NotifyBridgePropertiesChanged();
            RefreshStatusBar();
        }
    }

    private async Task StopBridgeTransportAsync(bool disableRequested, CancellationToken cancellationToken)
    {
        // Include time spent behind another stop or a pending start in
        // the port deadline. Log delivery has its own independent timeout.
        var started = Stopwatch.GetTimestamp();
        var bridge = _bridgeService as SerialBridgeService;
        cancellationToken.ThrowIfCancellationRequested();
        bridge?.RequestStop();
        if (!await _bridgeLifecycleGate.WaitAsync(bridge?.PortTimeout ?? Timeout.InfiniteTimeSpan, cancellationToken))
            throw new TimeoutException("Bridge shutdown timed out waiting for another bridge operation.");
        try
        {
            _serialService.SetRawBridgePriorityEnabled(false);
            if (disableRequested) _currentBridgeSettings.Enabled = false;
            if (bridge is not null) await bridge.StopWithinAsync(started, cancellationToken);
            else await _bridgeService.StopAsync(cancellationToken);
            await FlushBridgeLogsAsync(cancellationToken);
        }
        finally { _bridgeLifecycleGate.Release(); }
    }

    private async Task FlushBridgeLogsAsync(CancellationToken cancellationToken)
    {
        var emittedLineCount = await _bridgeLogProcessor.FlushAsync(cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            // Wait until the observer has also handed the ordered tail to
            // file and event queues before their shutdown begins.
            while (Interlocked.Read(ref _observedBridgeLogLineCount) < emittedLineCount)
            {
                if ((_observeBridgeProcessedLogsTask ?? _observeLogsTask) is not { IsCompleted: false })
                {
                    throw new InvalidOperationException("Bridge log observer stopped before completing log delivery.");
                }
                await Task.Delay(10, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Bridge log delivery timed out.");
        }
    }

    private void ObserveExternalInput(byte[] bytes, DateTimeOffset receivedAt)
    {
        var accepted = _bridgeLogProcessor is BridgeLogProcessor processor
            ? processor.TryObserve(bytes, SelectedRxDisplayMode, SelectedRxEncoding, receivedAt)
            : _bridgeLogProcessor.TryEnqueue(bytes, SelectedRxDisplayMode, SelectedRxEncoding);
        if (!accepted) InvalidateBridgeStatus();
    }

    private async Task ForwardBridgeBytesToDeviceAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        if (_bridgeService is not SerialBridgeService) ObserveExternalInput(bytes, DateTimeOffset.Now);
        if (_serialService is SerialService serial)
            await serial.SendBridgeBytesAsync(bytes, cancellationToken);
        else
            await _serialService.SendBytesAsync(bytes, HexFormatter.Format(bytes), cancellationToken);
    }

    private void NotifyBridgePropertiesChanged()
    {
        OnPropertyChanged(nameof(CanChangeTerminalMode));
        OnPropertyChanged(nameof(SelectedBridgePort));
        OnPropertyChanged(nameof(BridgeRequestedEnabled));
        OnPropertyChanged(nameof(IsBridgeActive));
        OnPropertyChanged(nameof(IsBridgeStarting));
        OnPropertyChanged(nameof(CanEditBridgePort));
        OnPropertyChanged(nameof(CanStartBridge));
        OnPropertyChanged(nameof(CanStopBridge));
        OnPropertyChanged(nameof(BridgeStateText));
        OnPropertyChanged(nameof(BridgeIndicatorText));
        OnPropertyChanged(nameof(BridgeDevicePort));
        OnPropertyChanged(nameof(BridgeVirtualPort));
        OnPropertyChanged(nameof(BridgeRouteText));
        OnPropertyChanged(nameof(BridgeStatusText));
        OnPropertyChanged(nameof(BridgeDeviceToVirtualByteCount));
        OnPropertyChanged(nameof(BridgeDeviceToVirtualChunkCount));
        OnPropertyChanged(nameof(BridgeVirtualToDeviceByteCount));
        OnPropertyChanged(nameof(BridgeVirtualToDeviceChunkCount));
        OnPropertyChanged(nameof(BridgeDroppedByteCount));
        OnPropertyChanged(nameof(BridgeDroppedChunkCount));
        OnPropertyChanged(nameof(BridgeDroppedDeviceToVirtualByteCount));
        OnPropertyChanged(nameof(BridgeDroppedDeviceToVirtualChunkCount));
        OnPropertyChanged(nameof(BridgeDroppedVirtualToDeviceByteCount));
        OnPropertyChanged(nameof(BridgeDroppedVirtualToDeviceChunkCount));
        OnPropertyChanged(nameof(BridgeErrorCount));
        OnPropertyChanged(nameof(BridgePendingChunkCount));
        OnPropertyChanged(nameof(BridgePendingDeviceToVirtualChunkCount));
        OnPropertyChanged(nameof(BridgePendingVirtualToDeviceChunkCount));
        OnPropertyChanged(nameof(BridgePendingDeviceToVirtualByteCount));
        OnPropertyChanged(nameof(BridgePendingVirtualToDeviceByteCount));
        OnPropertyChanged(nameof(BridgeOldestPendingChunkAgeMs));
        OnPropertyChanged(nameof(ManualTxState));
        OnPropertyChanged(nameof(IsManualTxBusy));
        OnPropertyChanged(nameof(CanSendManualTx));
        OnPropertyChanged(nameof(ManualTxStateText));
        OnPropertyChanged(nameof(BridgePendingText));
        OnPropertyChanged(nameof(BridgeDroppedChunksText));
        OnPropertyChanged(nameof(BridgeDroppedBytesText));
        OnPropertyChanged(nameof(BridgeErrorsText));
        OnPropertyChanged(nameof(BridgeVisualLogPendingCount));
        OnPropertyChanged(nameof(BridgeVisualLogDroppedCount));
        OnPropertyChanged(nameof(BridgeVisualLogStatusText));
        OnPropertyChanged(nameof(IsRawBridgePriorityEnabled));
        OnPropertyChanged(nameof(BridgePriorityDroppedPipelineByteCount));
        OnPropertyChanged(nameof(BridgePriorityDroppedPipelineChunkCount));
        OnPropertyChanged(nameof(BridgePriorityPipelineStatusText));
        OnPropertyChanged(nameof(BridgeLastError));
        StartBridgeCommand.NotifyCanExecuteChanged();
        StopBridgeCommand.NotifyCanExecuteChanged();
        SendCommand.NotifyCanExecuteChanged();
        SendSavedCommandCommand.NotifyCanExecuteChanged();
        RunCommandSequenceCommand.NotifyCanExecuteChanged();
    }

    private Task ConnectAsync() => ConnectAsync(CancellationToken.None);

    private async Task ConnectAsync(CancellationToken cancellationToken, bool isAutomation = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsShuttingDown) return;
        if (IsModbusBusy) return;
        if (IsAutomationBusy && !isAutomation) return;
        Volatile.Write(ref _autoReconnectArmed, 0);
        await _connectionLifecycleGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsShuttingDown || (IsAutomationBusy && !isAutomation)) return;
            await ConnectCoreAsync(cancellationToken);
        }
        finally
        {
            _connectionLifecycleGate.Release();
        }
    }

    public TimestampDisplayFormatOption SelectedTimestampDisplayFormatOption
    {
        get => TimestampDisplayFormatOptions.FirstOrDefault(option => option.Format == _currentUiSettings.TimestampDisplayFormat)
            ?? TimestampDisplayFormatOptions[0];
        set
        {
            if (value is null || _currentUiSettings.TimestampDisplayFormat == value.Format)
            {
                return;
            }

            _currentUiSettings.TimestampDisplayFormat = value.Format;
            // Showing timestamps again rebuilds from the latest settings. While
            // hidden, a format change affects other views but not the log snapshot.
            if (ShowTimestampInLogView)
                _ = ApplyVisibleLogViewAsync(recordStatus: false, presentationReason: "timestamp format change");
            _lastTimestampDisplayModeChangeTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
            _lastTimestampDisplayModeError = string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LastTimestampDisplayModeChangeTimeText));
            OnPropertyChanged(nameof(LastTimestampDisplayModeError));
            RefreshSelectedEventContextText();
            if (ShowTimestampInLogView) InvalidateSearchResultsForCriteriaChange();
            RecordSettingsChange("Timestamp format", SettingsApplyBehavior.Immediate, value.DisplayName);
        }
    }

    public XtermFontOption SelectedXtermFontOption
    {
        get => XtermFontOptions.FirstOrDefault(option => option.Family == _currentUiSettings.XtermFontFamily)
            ?? XtermFontOptions[0];
        set
        {
            if (value is null || _currentUiSettings.XtermFontFamily == value.Family)
            {
                return;
            }

            _currentUiSettings.XtermFontFamily = value.Family;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveXtermFontCssFamily));
            RecordSettingsChange("xterm font", SettingsApplyBehavior.Immediate, value.DisplayName);
        }
    }

    public string EffectiveXtermFontCssFamily => SelectedXtermFontOption.CssFontFamily;

    public int XtermFontSize
    {
        get => _currentUiSettings.XtermFontSize;
        set
        {
            if (!ValidateIntRange(
                    "xterm font size",
                    value,
                    UiSettings.MinXtermFontSize,
                    UiSettings.MaxXtermFontSize))
            {
                OnPropertyChanged();
                return;
            }

            if (_currentUiSettings.XtermFontSize == value)
            {
                return;
            }

            _currentUiSettings.XtermFontSize = value;
            OnPropertyChanged();
            RecordSettingsChange(
                "xterm font size",
                SettingsApplyBehavior.Immediate,
                $"{value.ToString(CultureInfo.InvariantCulture)} px");
        }
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requestedSelectedPort = SelectedPort;
        var settings = CreateCurrentSettings();
        var requestedRxDisplayMode = NormalizeRxDisplayMode(SelectedRxDisplayMode);
        var requestedHexGroupTimeoutMs = HexGroupTimeoutMs;
        if (string.IsNullOrWhiteSpace(settings.PortName))
        {
            SetStatus("Select a COM port.");
            return;
        }

        if (!SelectedPortAvailable)
        {
            SetStatus("Select an available serial port.");
            return;
        }

        if (!BaudRates.Contains(SelectedBaudRate))
        {
            SetStatus("Select a baud rate.");
            return;
        }

        if (IsConnected || _serialService.IsConnected)
        {
            SetStatus("Already connected.");
            return;
        }

        IsBusy = true;
        RecordConnectRequested(settings);
        var openingPort = false;
        try
        {
            EnsurePortAvailable(settings.PortName);
            OpeningSerialPort = settings.PortName;
            if (_connectionCancellation is not null && !IsConnected)
            {
                await DisconnectCoreAsync(CancellationToken.None, updateBusy: false);
            }

            _connectionCancellation = new CancellationTokenSource();
            using var startupCancellation = new ConnectionStartupCancellation(cancellationToken, _connectionCancellation);
            cancellationToken.ThrowIfCancellationRequested();
            ApplySizeRotationSettings();
            ApplySessionFileNaming(requestNewFile: false);
            if (FileLoggingEnabled)
            {
                await TryStartFileLoggingAsync(settings.SaveDirectory, _settingsValidationCancellation.Token);
                if (IsShuttingDown) return;
                cancellationToken.ThrowIfCancellationRequested();
            }

            await _eventDetector.StartAsync(
                EventRules,
                _currentEventContextSettings,
                CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            ApplySessionFileNaming(requestNewFile: false);
            openingPort = true;
            await _serialService.ConnectAsync(
                settings,
                CreateLiveModeReceiveOptions(requestedHexGroupTimeoutMs),
                _connectionCancellation.Token);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSerialConnectedAfterStartup();
            openingPort = false;
            ApplyRxDisplayRuntime(
                requestedRxDisplayMode,
                requestedHexGroupTimeoutMs,
                "serial connection mode applied");
            await _logPipeline.StartAsync(_serialService.ReceivedBytes, settings, CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            _eventDetector.Statistics.ConnectionOpened(settings.PortName);
            ClearActiveBackgroundHealthError(_logPipeline);
            ClearActiveBackgroundHealthError(LogObserverHealthKey);
            _observeLogsTask = StartLogObserver(settings.PortName);
            ClearActiveBackgroundHealthError(EventObserverHealthKey);
            _observeEventsTask = Task.Run(() => ObserveEventsAsync(CancellationToken.None), CancellationToken.None);
            ClearActiveBackgroundHealthError(SequenceTriggerObserverHealthKey);
            _observeSequenceTriggersTask = Task.Run(() => ObserveSequenceTriggersAsync(CancellationToken.None), CancellationToken.None);
            ClearActiveBackgroundHealthError(EventContextObserverHealthKey);
            _observeEventContextsTask = Task.Run(() => ObserveEventContextsAsync(CancellationToken.None), CancellationToken.None);

            IsConnected = true;
            OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
            OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
            ClearPendingReconnectSettings();
            RecordConnectSucceeded(settings);
            ArmAutoReconnect(settings);
            RestartSerialBusUtilizationMeasurement("serial connection started");
            SetStatus($"Connected to {settings.PortName} at {settings.BaudRate} bps");
            SetFooter(CreateFooterStatus());
        }
        catch (Exception ex)
        {
            string cleanupError = string.Empty;
            try
            {
                await DisconnectCoreAsync(CancellationToken.None, updateBusy: false);
            }
            catch (Exception cleanupEx)
            {
                cleanupError = $"Connect cleanup failed: {cleanupEx.Message}";
                RuntimeDiagnostics.RecordError("MainViewModel.ConnectAsync.Cleanup", cleanupEx);
            }

            RestoreConnectionSelection(requestedSelectedPort, settings);
            if (cancellationToken.IsCancellationRequested)
            {
                SetStatus(string.IsNullOrEmpty(cleanupError) ? "Connection canceled." : $"Connection canceled. {cleanupError}");
                cancellationToken.ThrowIfCancellationRequested();
            }
            await RecordConnectFailureAsync(settings, ex, cleanupError, cancellationToken, openingPort);
        }
        finally
        {
            OpeningSerialPort = null;
            IsBusy = false;
        }
    }

    private void RestoreConnectionSelection(string? requestedSelectedPort, SerialSettings requestedSettings)
    {
        var actualRequestedPort = GetActualPortName(requestedSelectedPort) ?? requestedSettings.PortName;
        var displayPort = IsMockPortName(actualRequestedPort)
            ? ShowMockTestPort ? MockPortDisplayName : MockPortName
            : actualRequestedPort;

        _currentSerialSettings = requestedSettings.Clone();
        _selectedBaudRate = requestedSettings.BaudRate;
        _selectedTxLineEnding = requestedSettings.TxLineEnding;
        _selectedPort = string.IsNullOrWhiteSpace(displayPort) ? null : displayPort;

        if (!string.IsNullOrWhiteSpace(actualRequestedPort) &&
            !IsMockPortName(actualRequestedPort) &&
            !ContainsActualPort(PortNames, actualRequestedPort))
        {
            PortNames.Add(actualRequestedPort);
        }

        OnPropertyChanged(nameof(SelectedPort));
        OnPropertyChanged(nameof(SelectedBaudRate));
        OnPropertyChanged(nameof(SelectedTxLineEnding));
        OnPropertyChanged(nameof(SelectedDataBits));
        OnPropertyChanged(nameof(SelectedParity));
        OnPropertyChanged(nameof(SelectedStopBits));
        OnPropertyChanged(nameof(SelectedHandshake));
        OnPropertyChanged(nameof(DtrEnable));
        OnPropertyChanged(nameof(RtsEnable));
        OnPropertyChanged(nameof(SelectedRxLineEnding));
        OnPropertyChanged(nameof(SelectedRxEncoding));
        OnPropertyChanged(nameof(ConnectionStateText));
        OnPropertyChanged(nameof(CompactConnectionStatusText));
        OnPropertyChanged(nameof(CurrentPortIsMock));
        RecordPortSelectionChange($"Restored port selection: {_selectedPort ?? "(none)"}");
    }

    private void RecordConnectRequested(SerialSettings settings)
    {
        _lastConnectRequestedPort = settings.PortName;
        _lastConnectRequestedBaud = settings.BaudRate;
        _lastConnectResult = "connecting";
        _lastConnectFailureReason = string.Empty;
        _lastConnectExceptionType = string.Empty;
        _lastConnectFailureTimeText = "(none)";
        _selectedPortAfterConnectFailure = "(none)";
        NotifyConnectDiagnosticsChanged();
        RefreshStatusBar();
    }

    private void RecordConnectSucceeded(SerialSettings settings)
    {
        SwitchPortInputHistory(settings.PortName);
        _lastConnectRequestedPort = settings.PortName;
        _lastConnectRequestedBaud = settings.BaudRate;
        _lastSuccessfulSerialSettings = settings.Clone();
        _lastSuccessfulPort = string.IsNullOrWhiteSpace(settings.PortName) ? "(none)" : settings.PortName;
        _lastSuccessfulBaudRate = settings.BaudRate;
        _lastConnectResult = "connected";
        _lastConnectFailureReason = string.Empty;
        _lastConnectExceptionType = string.Empty;
        _lastConnectFailureTimeText = "(none)";
        _selectedPortAfterConnectFailure = "(none)";
        _serialConnectionErrorHealthBaseline = _serialService.ConnectionErrorCount;
        ClearActiveBackgroundHealthError(_serialService);
        NotifyConnectDiagnosticsChanged();
        NotifyPortSelectionDiagnosticsChanged();
        RefreshStatusBar();
    }

    private void RequestConnectFailureDialog(SerialSettings settings, string reason)
    {
        try
        {
            ConnectFailureDialogRequested?.Invoke(
                this,
                new ConnectFailureDialogRequest(
                    settings.PortName,
                    settings.BaudRate,
                    $"{settings.PortName} @ {settings.BaudRate:N0} bps{Environment.NewLine}{reason}"));
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Connect failure dialog failed: {ex.Message}";
            RuntimeDiagnostics.RecordError("MainViewModel.RequestConnectFailureDialog", ex);
            SetStatus(_lastBackgroundError);
            RefreshStatusBar();
        }
    }

    private void NotifyConnectDiagnosticsChanged()
    {
        OnPropertyChanged(nameof(LastConnectRequestedPort));
        OnPropertyChanged(nameof(LastConnectRequestedBaud));
        OnPropertyChanged(nameof(LastConnectResult));
        OnPropertyChanged(nameof(LastConnectFailureReason));
        OnPropertyChanged(nameof(LastConnectExceptionType));
        OnPropertyChanged(nameof(LastConnectFailureTimeText));
        OnPropertyChanged(nameof(SelectedPortAfterConnectFailure));
    }

    private Task DisconnectAsync()
    {
        return DisconnectAsync(CancellationToken.None);
    }

    private async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        var modbusStopped = StopModbusMonitorAsync();
        _sequenceCancellation?.Cancel();
        Volatile.Write(ref _autoReconnectArmed, 0);
        var reconnectTask = CancelAutoReconnect();
        if (reconnectTask is not null)
        {
            try
            {
                await reconnectTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        await _connectionLifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await DisconnectCoreAsync(cancellationToken, updateBusy: true);
            await modbusStopped.WaitAsync(cancellationToken);
        }
        finally
        {
            _connectionLifecycleGate.Release();
        }
    }

    private async Task DisconnectCoreAsync(CancellationToken cancellationToken, bool updateBusy)
    {
        if (AutoReconnectPolicy.CanSkipDisconnectCleanup(
                IsConnected,
                _connectionCancellation is not null,
                _serialService.ConnectionState,
                Volatile.Read(ref _autoReconnectSessionServicesPreserved) != 0))
        {
            return;
        }

        if (updateBusy)
        {
            IsBusy = true;
        }

        var selectedPortBeforeDisconnect = SelectedPort;
        var settingsBeforeDisconnect = CreateCurrentSettings();
        var cleanupErrors = new List<string>();
        try
        {
            _sequenceCancellation?.Cancel();
            if (IsSequenceRunning)
            {
                await RunDisconnectCleanupAsync("Command sequence stop", () => WaitForSequenceStopAsync(cancellationToken), cleanupErrors);
            }

            await RunDisconnectCleanupAsync("Serial bridge stop", () => StopBridgeCoreAsync(disableRequested: true, cancellationToken), cleanupErrors);

            await RunDisconnectCleanupAsync("Serial disconnect", () => _serialService.DisconnectAsync(cancellationToken), cleanupErrors);
            await RunDisconnectCleanupAsync("Log pipeline drain", () => _logPipeline.DrainAsync(cancellationToken), cleanupErrors);
            _connectionCancellation?.Cancel();

            if (_observeLogsTask is not null)
            {
                await RunDisconnectCleanupAsync("Log observer stop", () => _observeLogsTask.WaitAsync(cancellationToken), cleanupErrors);
            }

            await RunDisconnectCleanupAsync("Event detector stop", () => _eventDetector.StopAsync(cancellationToken), cleanupErrors);
            if (_observeEventsTask is not null)
            {
                await RunDisconnectCleanupAsync("Event observer stop", () => _observeEventsTask.WaitAsync(cancellationToken), cleanupErrors);
            }

            if (_observeSequenceTriggersTask is not null)
            {
                await RunDisconnectCleanupAsync(
                    "Sequence trigger observer stop",
                    () => _observeSequenceTriggersTask.WaitAsync(cancellationToken),
                    cleanupErrors);
            }

            if (_observeEventContextsTask is not null)
            {
                await RunDisconnectCleanupAsync("Event context observer stop", () => _observeEventContextsTask.WaitAsync(cancellationToken), cleanupErrors);
            }

            _connectionCancellation?.Dispose();
            _connectionCancellation = null;
            _observeLogsTask = null;
            _observeEventsTask = null;
            _observeSequenceTriggersTask = null;
            _observeEventContextsTask = null;
            await RunDisconnectCleanupAsync("File writer stop", () => _fileLogWriter.StopAsync(cancellationToken), cleanupErrors);
            Volatile.Write(ref _autoReconnectSessionServicesPreserved, 0);
            IsConnected = _serialService.IsConnected;
            RestartSerialBusUtilizationMeasurement("serial disconnected");
            if (!IsConnected)
            {
                ApplyRxDisplayRuntime(
                    SelectedRxDisplayMode,
                    HexGroupTimeoutMs,
                    "disconnected receive mode applied");
                ClearPendingReconnectSettings();
            }

            OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
            OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
            RecordDisconnectPortPreservation(selectedPortBeforeDisconnect, settingsBeforeDisconnect);
            if (cleanupErrors.Count == 0)
            {
                SetStatus(IsConnected ? "Disconnect incomplete: serial service is still connected." : "Disconnected");
            }
            else
            {
                var message = string.Join(" ", cleanupErrors);
                _lastBackgroundError = IsConnected
                    ? $"Disconnect incomplete: {message}"
                    : $"Disconnected with cleanup warnings: {message}";
                SetStatus(_lastBackgroundError);
                RefreshStatusBar();
            }

            SetFooter(CreateFooterStatus());
            if (!ShowMockTestPort)
            {
                _ = RefreshPortsAsync();
            }
        }
        finally
        {
            if (updateBusy)
            {
                IsBusy = false;
            }
        }
    }

    private void RecordDisconnectPortPreservation(string? selectedPortBeforeDisconnect, SerialSettings settingsBeforeDisconnect)
    {
        var expectedPort = GetActualPortName(selectedPortBeforeDisconnect) ?? settingsBeforeDisconnect.PortName;
        var currentPort = GetActualPortName(SelectedPort) ?? _currentSerialSettings.PortName;
        _lastDisconnectPreservedPort = string.IsNullOrWhiteSpace(expectedPort) ||
            string.Equals(expectedPort, currentPort, StringComparison.OrdinalIgnoreCase);

        if (!_lastDisconnectPreservedPort && !string.IsNullOrWhiteSpace(expectedPort))
        {
            RestoreConnectionSelection(selectedPortBeforeDisconnect, settingsBeforeDisconnect);
            currentPort = GetActualPortName(SelectedPort) ?? _currentSerialSettings.PortName;
            _lastDisconnectPreservedPort = string.Equals(expectedPort, currentPort, StringComparison.OrdinalIgnoreCase);
        }

        _lastPortSelectionChangeReason = _lastDisconnectPreservedPort
            ? $"Disconnect preserved port: {(string.IsNullOrWhiteSpace(expectedPort) ? "(none)" : expectedPort)}"
            : $"Disconnect could not preserve port: {(string.IsNullOrWhiteSpace(expectedPort) ? "(none)" : expectedPort)}";
        UpdateSelectedPortAvailability();
        NotifyPortSelectionDiagnosticsChanged();
    }

    private async Task RunDisconnectCleanupAsync(string label, Func<Task> cleanup, ICollection<string> cleanupErrors)
    {
        try
        {
            await cleanup();
        }
        catch (Exception ex)
        {
            var message = $"{label} failed: {ex.Message}";
            cleanupErrors.Add(message);
            RuntimeDiagnostics.RecordError($"MainViewModel.DisconnectAsync.{label}", ex);
        }
    }

    private Task StartLogObserver(string portName)
    {
        // The selector can change while an old connection drains. Keep the
        // source of this pipeline fixed until its last record is consumed.
        var isMockSource = IsMockPortName(portName);
        return Task.Run(() => ObserveLogsAsync(isMockSource, CancellationToken.None), CancellationToken.None);
    }

    private async Task ObserveLogsAsync(bool isMockSource, CancellationToken cancellationToken)
    {
        try
        {
            // Keep the same reader for the lifetime of this connection.
            // Request one UI wake only after all currently ready records have
            // passed through logging, event detection and pause admission.
            var reader = _logPipeline.Logs;
            while (await reader.WaitToReadAsync(cancellationToken))
            {
                var postedToView = false;
                while (reader.TryRead(out var line))
                {
                    if (isMockSource && !line.IsExternalInput) VerifyMockSequence(line);
                    if (FanOutLogLine(line, fileEligible: !line.IsPartialRxTerminator, detectEvent: true))
                        postedToView = true;
                    if (line.IsExternalInput) Interlocked.Increment(ref _observedBridgeLogLineCount);
                }
                if (postedToView) _logBatchDispatcher.RequestEarlyDrain();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Log observer failed: {ex.Message}";
            SetActiveBackgroundHealthError(LogObserverHealthKey, _lastBackgroundError);
            RuntimeDiagnostics.RecordError("MainViewModel.ObserveLogsAsync", ex);
            SetStatus(_lastBackgroundError);
            RunOnUiThread(RefreshStatusBar);
        }
    }

    private async Task ObserveEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var detectedEvent in _eventDetector.DetectedEvents.ReadAllAsync(cancellationToken))
            {
                var displayEvent = detectedEvent.ShowInEventList
                    ? await _eventEvidenceStore.StoreEventAsync(detectedEvent, _eventPresentationStop.Token)
                    : detectedEvent;
                var routing = DetectedEventRoutingPolicy.Decide(displayEvent);
                if (routing.ShowInEventList)
                {
                    var dropped = _eventBatchDispatcher.Post(displayEvent);
                    if (dropped > 0)
                    {
                        Interlocked.Add(ref _eventUiDroppedCount, dropped);
                    }
                }

                if (routing.QueueNotification)
                {
                    QueueEventNotification(displayEvent);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Event observer failed: {ex.Message}";
            SetActiveBackgroundHealthError(EventObserverHealthKey, _lastBackgroundError);
            RuntimeDiagnostics.RecordError("MainViewModel.ObserveEventsAsync", ex);
            SetStatus(_lastBackgroundError);
            RunOnUiThread(RefreshStatusBar);
        }
    }

    private async Task ObserveSequenceTriggersAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var detectedEvent in _eventDetector.SequenceTriggerEvents.ReadAllAsync(cancellationToken))
            {
                QueueTriggeredSequence(detectedEvent);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Sequence trigger observer failed: {ex.Message}";
            SetActiveBackgroundHealthError(SequenceTriggerObserverHealthKey, _lastBackgroundError);
            RuntimeDiagnostics.RecordError("MainViewModel.ObserveSequenceTriggersAsync", ex);
            SetStatus(_lastBackgroundError);
            RunOnUiThread(RefreshStatusBar);
        }
    }

    private void CancelActiveSearchResultBuild()
    {
        var cancellation = _searchResultBuildCancellation;
        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ArmAutoReconnect(SerialSettings settings)
    {
        var shouldArm = AutoReconnectEnabled && !IsTxHeld && !IsMockPortName(settings.PortName);
        Volatile.Write(ref _autoReconnectArmed, shouldArm ? 1 : 0);
        NotifyAutoReconnectPropertiesChanged();
    }

    private void EnsureSerialConnectedAfterStartup()
    {
        if (_serialService.ConnectionState == SerialConnectionState.Connected)
        {
            return;
        }

        throw new InvalidOperationException(
            _serialService.LastError ?? "Serial connection faulted during startup.");
    }

    private Task? CancelAutoReconnect()
    {
        try
        {
            _autoReconnectCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return _autoReconnectTask;
    }

    private async Task StopCanceledAutoReconnectAsync()
    {
        try
        {
            var reconnectTask = CancelAutoReconnect();
            if (reconnectTask is not null)
            {
                await reconnectTask;
            }

            if (!IsConnected &&
                (_connectionCancellation is not null ||
                    Volatile.Read(ref _autoReconnectSessionServicesPreserved) != 0))
            {
                await DisconnectAsync();
            }

            SetStatus("Auto reconnect disabled.");
        }
        catch (Exception ex)
        {
            _lastAutoReconnectError = $"Stopping auto reconnect failed: {ex.Message}";
            RuntimeDiagnostics.RecordError("MainViewModel.StopCanceledAutoReconnectAsync", ex);
            NotifyAutoReconnectPropertiesChanged();
        }
    }

    private void TryStartAutoReconnect()
    {
        if (IsModbusBusy || IsTxHeld) return;
        var settings = _lastSuccessfulSerialSettings?.Clone();
        if (settings is null ||
            (_autoReconnectTask is not null && !_autoReconnectTask.IsCompleted) ||
            !AutoReconnectPolicy.ShouldStart(
                AutoReconnectEnabled,
                Volatile.Read(ref _autoReconnectArmed) != 0,
                IsMockPortName(settings.PortName),
                Volatile.Read(ref _shutdownStarted) != 0,
                _serialService.ConnectionState))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _autoReconnectCancellation = cancellation;
        Volatile.Write(ref _autoReconnectSessionServicesPreserved, 1);
        Interlocked.Exchange(ref _autoReconnectAttemptCount, 0);
        _autoReconnectNextDelayText = "1 s";
        _lastAutoReconnectError = string.Empty;
        IsAutoReconnectRunning = true;
        AppendAutoReconnectSystemLine(
            $"Unexpected disconnect from {settings.PortName}; automatic reconnect started.");
        SetStatus($"{settings.PortName} disconnected unexpectedly. Reconnecting in 1 s...");
        NotifyAutoReconnectPropertiesChanged();
        _autoReconnectTask = RunAutoReconnectLoopAsync(settings, cancellation);
    }

    private async Task RunAutoReconnectLoopAsync(
        SerialSettings settings,
        CancellationTokenSource runCancellation)
    {
        var cancellationToken = runCancellation.Token;
        var reconnected = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var delay = AutoReconnectPolicy.GetRetryDelay(attempt);
                Interlocked.Exchange(ref _autoReconnectAttemptCount, attempt);
                _autoReconnectNextDelayText = $"{delay.TotalSeconds:0} s";
                NotifyAutoReconnectPropertiesChanged();
                SetStatus($"Auto reconnect attempt {attempt:N0} for {settings.PortName} in {delay.TotalSeconds:0} s...");
                await Task.Delay(delay, cancellationToken);
                if (IsTxHeld) break;

                await RefreshPortsAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!ContainsActualPort(_lastAvailableActualPorts, settings.PortName))
                {
                    SetStatus($"Waiting for {settings.PortName}; auto reconnect attempt {attempt:N0} deferred.");
                    continue;
                }

                await _connectionLifecycleGate.WaitAsync(cancellationToken);
                IsBusy = true;
                try
                {
                    await CleanupTransportForAutoReconnectAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsTxHeld) break;
                    RecordConnectRequested(settings);
                    await StartTransportForAutoReconnectAsync(settings, cancellationToken);

                    reconnected = true;
                    Interlocked.Increment(ref _autoReconnectSuccessCount);
                    _lastAutoReconnectError = string.Empty;
                    AppendAutoReconnectSystemLine(
                        $"Automatically reconnected to {settings.PortName} at {settings.BaudRate:N0} bps after {attempt:N0} attempt(s).");
                    SetStatus($"Reconnected to {settings.PortName} at {settings.BaudRate:N0} bps.");
                    NotifyAutoReconnectPropertiesChanged();
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _autoReconnectFailureCount);
                    _lastAutoReconnectError = ex.Message;
                    RuntimeDiagnostics.RecordError("MainViewModel.AutoReconnectAttempt", ex);
                    await CleanupTransportForAutoReconnectAsync(CancellationToken.None);
                    if (IsTxHeld) break;
                    SetStatus($"Auto reconnect attempt {attempt:N0} failed: {ex.Message}");
                    NotifyAutoReconnectPropertiesChanged();
                }
                finally
                {
                    IsBusy = false;
                    _connectionLifecycleGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!reconnected)
            {
                AppendAutoReconnectSystemLine($"Automatic reconnect to {settings.PortName} canceled.");
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _autoReconnectFailureCount);
            _lastAutoReconnectError = ex.Message;
            RuntimeDiagnostics.RecordError("MainViewModel.RunAutoReconnectLoopAsync", ex);
            SetStatus($"Auto reconnect stopped: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_autoReconnectCancellation, runCancellation))
            {
                _autoReconnectCancellation = null;
            }

            runCancellation.Dispose();
            _autoReconnectTask = null;
            _autoReconnectNextDelayText = "(none)";
            IsAutoReconnectRunning = false;
            if (IsTxHeld)
            {
                Volatile.Write(ref _autoReconnectArmed, 0);
                SetStatus(TxHoldText);
            }
            NotifyAutoReconnectPropertiesChanged();

            if (AutoReconnectPolicy.ShouldStart(
                    AutoReconnectEnabled,
                    Volatile.Read(ref _autoReconnectArmed) != 0,
                    IsMockPortName(settings.PortName),
                    Volatile.Read(ref _shutdownStarted) != 0,
                    _serialService.ConnectionState))
            {
                TryStartAutoReconnect();
            }
        }
    }

    private async Task CleanupTransportForAutoReconnectAsync(CancellationToken cancellationToken)
    {
        var cleanupErrors = new List<string>();
        await RunDisconnectCleanupAsync(
            "Serial bridge stop for reconnect",
            () => StopBridgeCoreAsync(disableRequested: true, cancellationToken),
            cleanupErrors);

        await RunDisconnectCleanupAsync(
            "Serial disconnect for reconnect",
            () => _serialService.DisconnectAsync(cancellationToken),
            cleanupErrors);
        await RunDisconnectCleanupAsync(
            "Log pipeline drain for reconnect",
            () => _logPipeline.DrainAsync(cancellationToken),
            cleanupErrors);
        _connectionCancellation?.Cancel();

        if (_observeLogsTask is not null)
        {
            await RunDisconnectCleanupAsync(
                "Log observer stop for reconnect",
                () => _observeLogsTask.WaitAsync(cancellationToken),
                cleanupErrors);
        }

        _connectionCancellation?.Dispose();
        _connectionCancellation = null;
        _observeLogsTask = null;
        // The detector survives automatic reconnect. End the old RX text before
        // accepting bytes from the next transport session.
        if (_eventDetector is EventDetector detector) detector.ChangeSession();
        _eventDetector.TryEnqueue(LogLine.RxStreamBoundary());
        IsConnected = false;
        RestartSerialBusUtilizationMeasurement("serial reconnect cleanup");

        if (cleanupErrors.Count > 0)
        {
            _lastAutoReconnectError = string.Join(" ", cleanupErrors);
        }
    }

    private async Task StartTransportForAutoReconnectAsync(
        SerialSettings settings,
        CancellationToken cancellationToken)
    {
        var requestedRxDisplayMode = NormalizeRxDisplayMode(SelectedRxDisplayMode);
        var requestedHexGroupTimeoutMs = HexGroupTimeoutMs;
        _connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var receive = CreateLiveModeReceiveOptions(requestedHexGroupTimeoutMs);
        if (_serialService is SerialService serial)
            await serial.ReconnectAsync(settings, receive, _connectionCancellation.Token);
        else
            await _serialService.ConnectAsync(settings, receive, _connectionCancellation.Token);
        EnsureSerialConnectedAfterStartup();
        ApplyRxDisplayRuntime(
            requestedRxDisplayMode,
            requestedHexGroupTimeoutMs,
            "automatic reconnect receive mode applied");
        await _logPipeline.StartAsync(
            _serialService.ReceivedBytes,
            settings,
            CancellationToken.None);
        _eventDetector.Statistics.ConnectionOpened(settings.PortName, autoReconnect: true);
        ClearActiveBackgroundHealthError(_logPipeline);
        ClearActiveBackgroundHealthError(LogObserverHealthKey);
        _observeLogsTask = StartLogObserver(settings.PortName);

        IsConnected = true;
        ClearPendingReconnectSettings();
        RecordConnectSucceeded(settings);
        ArmAutoReconnect(settings);
        RestartSerialBusUtilizationMeasurement("serial automatically reconnected");
        OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
        OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
        SetFooter(CreateFooterStatus());
    }

    private void AppendAutoReconnectSystemLine(string message)
    {
        FanOutLogLine(LogLine.System(message), fileEligible: true, detectEvent: false);
    }

    private void NotifyAutoReconnectPropertiesChanged()
    {
        OnPropertyChanged(nameof(AutoReconnectEnabled));
        OnPropertyChanged(nameof(IsAutoReconnectRunning));
        OnPropertyChanged(nameof(AutoReconnectAttemptCount));
        OnPropertyChanged(nameof(AutoReconnectSuccessCount));
        OnPropertyChanged(nameof(AutoReconnectFailureCount));
        OnPropertyChanged(nameof(LastAutoReconnectError));
        OnPropertyChanged(nameof(AutoReconnectStatusText));
        OnPropertyChanged(nameof(ConnectionStateText));
        OnPropertyChanged(nameof(ConnectionButtonText));
        OnPropertyChanged(nameof(CanEditConnectionSettings));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanToggleConnection));
        ConnectCommand.NotifyCanExecuteChanged();
        ToggleConnectionCommand.NotifyCanExecuteChanged();
    }

    private void QueueTriggeredSequence(DetectedEvent detectedEvent)
    {
        if ((_eventDetector is EventDetector detector && !detector.IsCurrent(detectedEvent)) ||
            (SerialTab is not null && !AutoTriggersArmed) ||
            !DetectedEventRoutingPolicy.ShouldQueueTriggeredSequence(
                detectedEvent,
                Volatile.Read(ref _isSequenceRunning)) ||
            !_triggeredSequenceGate.TryEnter())
        {
            return;
        }

        // Never replay a rejected command. Release admission for the next event.
        if (!RunOnUiThread(() => _ = RunTriggeredSequenceAsync(detectedEvent)))
            _triggeredSequenceGate.Exit();
    }

    private async Task RunTriggeredSequenceAsync(DetectedEvent detectedEvent)
    {
        var sequenceName = detectedEvent.TriggerSequenceName!;
        var ruleName = detectedEvent.RuleName;
        try
        {
            if ((_eventDetector is EventDetector detector && !detector.IsCurrent(detectedEvent)) ||
                IsSequenceRunning || (SerialTab is not null && !AutoTriggersArmed))
            {
                return;
            }

            var sequence = CommandSequences.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, sequenceName, StringComparison.OrdinalIgnoreCase));
            if (sequence is null)
            {
                RecordSequenceError(
                    $"Rule '{ruleName}' trigger skipped: sequence '{sequenceName}' was not found.");
                return;
            }

            if (!CommandSequenceTriggerPolicy.CanUseAsTrigger(sequence))
            {
                RecordSequenceError(
                    $"Rule '{ruleName}' trigger skipped: sequence '{sequenceName}' has no enabled steps.");
                return;
            }

            var request = new SequenceRunRequest(sequence, $"rule '{ruleName}'");
            if (!CanRunCommandSequence(request))
            {
                return;
            }

            await RunCommandSequenceAsync(request);
        }
        catch (Exception ex)
        {
            RecordSequenceError($"Rule '{ruleName}' trigger failed: {ex.Message}");
        }
        finally
        {
            _triggeredSequenceGate.Exit();
        }
    }

    private void QueueEventNotification(DetectedEvent detectedEvent)
    {
        if (_eventDetector is EventDetector detector && !detector.IsCurrent(detectedEvent)) return;
        if (!detectedEvent.TrayNotificationEnabled &&
            !detectedEvent.SoundNotificationEnabled &&
            !detectedEvent.PopupNotificationEnabled)
        {
            return;
        }

        var key = EventNotificationKey.From(detectedEvent);
        TimeSpan delay;
        PendingEventNotification scheduledState;
        lock (_eventNotificationGate)
        {
            if (!_pendingEventNotifications.TryGetValue(key, out var pending))
            {
                pending = new PendingEventNotification();
                _pendingEventNotifications.Add(key, pending);
            }

            pending.LatestEvent = detectedEvent;
            pending.EventCount++;
            pending.ShowTray = detectedEvent.TrayNotificationEnabled;
            pending.PlaySound = detectedEvent.SoundNotificationEnabled;
            pending.ShowPopup = detectedEvent.PopupNotificationEnabled;
            pending.CooldownSeconds = RuleNotificationLimits.ClampCooldown(detectedEvent.NotificationCooldownSeconds);
            if (pending.IsScheduled)
            {
                return;
            }

            var cooldownRemaining = pending.LastNotificationTime == DateTimeOffset.MinValue
                ? TimeSpan.Zero
                : TimeSpan.FromSeconds(pending.CooldownSeconds) - (DateTimeOffset.UtcNow - pending.LastNotificationTime);
            delay = cooldownRemaining > EventNotificationGroupingInterval
                ? cooldownRemaining
                : EventNotificationGroupingInterval;
            pending.IsScheduled = true;
            scheduledState = pending;
        }

        _ = DispatchPendingEventNotificationAsync(key, scheduledState, delay, _eventNotificationCancellation.Token);
    }

    private async Task DispatchPendingEventNotificationAsync(
        EventNotificationKey key,
        PendingEventNotification scheduledState,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);

            EventNotificationRequest? request = null;
            lock (_eventNotificationGate)
            {
                if (!_pendingEventNotifications.TryGetValue(key, out var pending) ||
                    !ReferenceEquals(pending, scheduledState) ||
                    pending.LatestEvent is null ||
                    pending.EventCount <= 0)
                {
                    return;
                }

                var latestEvent = pending.LatestEvent;
                if (_eventDetector is EventDetector detector && !detector.IsCurrent(latestEvent))
                {
                    _pendingEventNotifications.Remove(key);
                    return;
                }
                var count = pending.EventCount;
                var title = count == 1
                    ? $"Serial event: {latestEvent.RuleName}"
                    : $"Serial event: {latestEvent.RuleName} ({count:N0})";
                var latestMessage = FormatEventNotificationMessage(latestEvent);
                var message = count == 1
                    ? $"{latestEvent.TimeText}  {TruncateStatusText(latestMessage, 220)}"
                    : $"{count:N0} events grouped. Latest: {latestEvent.TimeText}  {TruncateStatusText(latestMessage, 180)}";
                request = new EventNotificationRequest(
                    title,
                    message,
                    count,
                    pending.ShowTray,
                    pending.PlaySound,
                    pending.ShowPopup);

                pending.LatestEvent = null;
                pending.EventCount = 0;
                pending.IsScheduled = false;
                pending.LastNotificationTime = DateTimeOffset.UtcNow;
            }

            Interlocked.Increment(ref _eventNotificationBatchCount);
            Interlocked.Add(ref _eventNotificationEventCount, request.EventCount);
            RunOnUiThread(() => EventNotificationRequested?.Invoke(this, request));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainViewModel.DispatchPendingEventNotificationAsync", ex);
        }
    }

    private string FormatEventNotificationMessage(DetectedEvent detectedEvent)
    {
        if (detectedEvent.SourceLogLine?.ContentMode == LogRuleMatchMode.Hex &&
            detectedEvent.Direction == LogDirection.Rx &&
            detectedEvent.SourceLogLine?.RawBytes is { Length: > 0 } rawBytes)
        {
            return $"HEX: {LogRuleMatcher.FormatBytesPreview(rawBytes, 64)}";
        }

        return detectedEvent.Message;
    }

    private void ClearPendingEventNotifications()
    {
        lock (_eventNotificationGate)
        {
            _pendingEventNotifications.Clear();
        }
    }

    private async Task ObserveEventContextsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var context in _eventDetector.CompletedEventContexts.ReadAllAsync(cancellationToken))
            {
                var reference = await _eventEvidenceStore.StoreContextAsync(context, _eventPresentationStop.Token);
                var dropped = _eventContextBatchDispatcher.Post(reference);
                if (dropped > 0)
                {
                    Interlocked.Add(ref _eventContextUiDroppedCount, dropped);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var message = $"Event context observer failed: {ex.Message}";
            SetActiveBackgroundHealthError(EventContextObserverHealthKey, message);
            RunOnUiThread(() => RecordEventContextUiError(message));
        }
    }

    private async Task SendCurrentCommandAsync()
    {
        var text = Commands.CurrentCommandText;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var sent = await SendCommandAsync(new TxCommand(text.Trim(), text), addToHistory: true);
        if (sent)
        {
            Commands.CurrentCommandText = string.Empty;
        }
    }

    private async Task SendSavedCommandAsync(object? parameter)
    {
        if (parameter is TxCommand command)
        {
            await SendQuickCommandAsync(command);
        }
    }

    private async Task AddMarkerAsync()
    {
        await AddMarkerAsync(
            MarkerText,
            string.IsNullOrWhiteSpace(MarkerText) ? "Quick marker" : "Custom marker");
    }

    public async Task AddDefaultMarkerAsync()
    {
        await AddMarkerAsync(null, "Quick marker");
    }

    public string GetVisibleLogPlainTextSnapshot(out int lineCount)
    {
        var copy = LogCopyText.Build(Log.GetVisibleSearchContentSnapshot(), null, CancellationToken.None)!;
        lineCount = copy.LineCount;
        return copy.Text;
    }

    public bool TryGetVisibleLogSinceLastTxPlainTextSnapshot(
        out string text,
        out int lineCount,
        out int characterCount) =>
        TryGetVisibleRange(LogDirection.Tx, out text, out lineCount, out characterCount);

    public bool TryGetVisibleLogSinceLastMarkPlainTextSnapshot(
        out string text,
        out int lineCount,
        out int characterCount) =>
        TryGetVisibleRange(LogDirection.Mark, out text, out lineCount, out characterCount);

    private bool TryGetVisibleRange(LogDirection from, out string text, out int lineCount, out int characterCount)
    {
        var copy = LogCopyText.Build(Log.GetVisibleSearchContentSnapshot(), from, CancellationToken.None);
        text = copy?.Text ?? string.Empty;
        lineCount = copy?.LineCount ?? 0;
        characterCount = text.Length;
        return copy is not null;
    }

    public Task ClearScreenFromXtermContextMenuAsync()
    {
        RecordXtermContextMenuAction("Clear screen");
        return ClearScreenAsync();
    }

    public async Task SearchSelectedTextFromXtermAsync(string? selectedText)
    {
        try
        {
            var searchText = NormalizeSelectedSearchText(selectedText);
            if (string.IsNullOrWhiteSpace(searchText))
            {
                RecordXtermContextMenuError("Search selected text ignored: no xterm selection.");
                return;
            }

            _lastSearchSelectedTextLength = searchText.Length;
            OnPropertyChanged(nameof(LastSearchSelectedTextLength));
            SearchText = searchText;
            AddCurrentSearchTextToHistory();
            var result = await RunManualVisibleLogSearchAsync(SearchMove.Next);
            if (!VisibleSearchApplyPolicy.ShouldRequestXterm(result))
            {
                return;
            }

            RequestXtermSearch(SearchMove.Next);
            RecordXtermContextMenuAction($"Search selected text ({searchText.Length:N0} chars)");
            RefreshStatusBar();
        }
        catch (Exception ex)
        {
            RecordXtermContextMenuError($"Search selected text failed: {ex.Message}");
        }
    }

    public void RecordXtermContextMenuAction(string action)
    {
        _lastXtermContextMenuAction = action;
        _lastXtermContextMenuError = string.Empty;
        OnPropertyChanged(nameof(LastXtermContextMenuAction));
        OnPropertyChanged(nameof(LastXtermContextMenuError));
        SetStatus(action);
        RefreshStatusBar();
    }

    public void RecordXtermContextMenuError(string message)
    {
        Interlocked.Increment(ref _xtermContextMenuErrorCount);
        _lastXtermContextMenuError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(XtermContextMenuErrorCount));
        OnPropertyChanged(nameof(LastXtermContextMenuError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordCopyAllVisibleSuccess(int lineCount)
    {
        _lastCopyVisibleLineCount = Math.Max(0, lineCount);
        OnPropertyChanged(nameof(LastCopyVisibleLineCount));
        RecordXtermContextMenuAction($"Copied all visible log lines: {_lastCopyVisibleLineCount:N0}");
    }

    public void RecordCopySinceLastTxSuccess(int lineCount, int characterCount)
    {
        _lastCopySinceTxActionTimeText = DateTimeOffset.Now.LocalDateTime.ToString(
            "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture);
        _lastCopySinceTxLineCount = Math.Max(0, lineCount);
        _lastCopySinceTxCharacterCount = Math.Max(0, characterCount);
        _lastCopySinceTxResult = "copied";
        _lastCopySinceTxError = string.Empty;
        OnPropertyChanged(nameof(LastCopySinceTxActionTimeText));
        OnPropertyChanged(nameof(LastCopySinceTxLineCount));
        OnPropertyChanged(nameof(LastCopySinceTxCharacterCount));
        OnPropertyChanged(nameof(LastCopySinceTxResult));
        OnPropertyChanged(nameof(LastCopySinceTxError));
        RecordXtermContextMenuAction(
            $"Copied since last TX: {_lastCopySinceTxLineCount:N0} lines, {_lastCopySinceTxCharacterCount:N0} chars");
    }

    public void RecordCopySinceLastTxNoTx()
    {
        _lastCopySinceTxActionTimeText = DateTimeOffset.Now.LocalDateTime.ToString(
            "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture);
        _lastCopySinceTxLineCount = 0;
        _lastCopySinceTxCharacterCount = 0;
        _lastCopySinceTxResult = "no tx found";
        _lastCopySinceTxError = string.Empty;
        _lastXtermContextMenuAction = "Copy since last TX: no TX found";
        _lastXtermContextMenuError = string.Empty;
        OnPropertyChanged(nameof(LastCopySinceTxActionTimeText));
        OnPropertyChanged(nameof(LastCopySinceTxLineCount));
        OnPropertyChanged(nameof(LastCopySinceTxCharacterCount));
        OnPropertyChanged(nameof(LastCopySinceTxResult));
        OnPropertyChanged(nameof(LastCopySinceTxError));
        OnPropertyChanged(nameof(LastXtermContextMenuAction));
        OnPropertyChanged(nameof(LastXtermContextMenuError));
        SetStatus("No TX found in visible buffer.");
        RefreshStatusBar();
    }

    public void RecordCopySinceLastTxError(string message)
    {
        var safeMessage = string.IsNullOrWhiteSpace(message)
            ? "Copy since last TX failed."
            : message.Trim();

        _lastCopySinceTxActionTimeText = DateTimeOffset.Now.LocalDateTime.ToString(
            "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture);
        _lastCopySinceTxResult = "error";
        _lastCopySinceTxError = safeMessage;
        Interlocked.Increment(ref _copySinceTxErrorCount);
        _lastBackgroundError = safeMessage;
        OnPropertyChanged(nameof(LastCopySinceTxActionTimeText));
        OnPropertyChanged(nameof(LastCopySinceTxResult));
        OnPropertyChanged(nameof(LastCopySinceTxError));
        OnPropertyChanged(nameof(CopySinceTxErrorCount));
        RecordXtermContextMenuError(safeMessage);
    }

    public void RecordCopySinceLastMarkSuccess(int lineCount, int characterCount)
    {
        _lastCopySinceMarkActionTimeText = DateTimeOffset.Now.LocalDateTime.ToString(
            "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture);
        _lastCopySinceMarkLineCount = Math.Max(0, lineCount);
        _lastCopySinceMarkCharacterCount = Math.Max(0, characterCount);
        _lastCopySinceMarkResult = "copied";
        _lastCopySinceMarkError = string.Empty;
        OnPropertyChanged(nameof(LastCopySinceMarkActionTimeText));
        OnPropertyChanged(nameof(LastCopySinceMarkLineCount));
        OnPropertyChanged(nameof(LastCopySinceMarkCharacterCount));
        OnPropertyChanged(nameof(LastCopySinceMarkResult));
        OnPropertyChanged(nameof(LastCopySinceMarkError));
        RecordXtermContextMenuAction(
            $"Copied since last MARK: {_lastCopySinceMarkLineCount:N0} lines, {_lastCopySinceMarkCharacterCount:N0} chars");
    }

    public void RecordCopySinceLastMarkNoMark()
    {
        _lastCopySinceMarkActionTimeText = DateTimeOffset.Now.LocalDateTime.ToString(
            "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture);
        _lastCopySinceMarkLineCount = 0;
        _lastCopySinceMarkCharacterCount = 0;
        _lastCopySinceMarkResult = "no mark found";
        _lastCopySinceMarkError = string.Empty;
        _lastXtermContextMenuAction = "Copy since last MARK: no MARK found";
        _lastXtermContextMenuError = string.Empty;
        OnPropertyChanged(nameof(LastCopySinceMarkActionTimeText));
        OnPropertyChanged(nameof(LastCopySinceMarkLineCount));
        OnPropertyChanged(nameof(LastCopySinceMarkCharacterCount));
        OnPropertyChanged(nameof(LastCopySinceMarkResult));
        OnPropertyChanged(nameof(LastCopySinceMarkError));
        OnPropertyChanged(nameof(LastXtermContextMenuAction));
        OnPropertyChanged(nameof(LastXtermContextMenuError));
        SetStatus("No MARK found in visible buffer.");
        RefreshStatusBar();
    }

    public void RecordCopySinceLastMarkError(string message)
    {
        var safeMessage = string.IsNullOrWhiteSpace(message)
            ? "Copy since last MARK failed."
            : message.Trim();

        _lastCopySinceMarkActionTimeText = DateTimeOffset.Now.LocalDateTime.ToString(
            "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture);
        _lastCopySinceMarkResult = "error";
        _lastCopySinceMarkError = safeMessage;
        Interlocked.Increment(ref _copySinceMarkErrorCount);
        _lastBackgroundError = safeMessage;
        OnPropertyChanged(nameof(LastCopySinceMarkActionTimeText));
        OnPropertyChanged(nameof(LastCopySinceMarkResult));
        OnPropertyChanged(nameof(LastCopySinceMarkError));
        OnPropertyChanged(nameof(CopySinceMarkErrorCount));
        RecordXtermContextMenuError(safeMessage);
    }

    public void RecordDisconnectConfirmationResult(string result)
    {
        _lastDisconnectConfirmationResult = string.IsNullOrWhiteSpace(result)
            ? "skipped"
            : result.Trim();
        _lastDisconnectConfirmationError = string.Empty;
        OnPropertyChanged(nameof(LastDisconnectConfirmationResult));
        OnPropertyChanged(nameof(LastDisconnectConfirmationError));
        RefreshStatusBar();
    }

    public void RecordDisconnectConfirmationError(string message)
    {
        var safeMessage = string.IsNullOrWhiteSpace(message)
            ? "Disconnect confirmation failed."
            : message.Trim();

        Interlocked.Increment(ref _disconnectConfirmationErrorCount);
        _lastDisconnectConfirmationError = safeMessage;
        _lastBackgroundError = safeMessage;
        OnPropertyChanged(nameof(DisconnectConfirmationErrorCount));
        OnPropertyChanged(nameof(LastDisconnectConfirmationError));
        SetStatus(safeMessage);
        RefreshStatusBar();
    }

    private void RecordTimestampDisplayModeError(string message)
    {
        var safeMessage = string.IsNullOrWhiteSpace(message)
            ? "Timestamp display mode update failed."
            : message.Trim();

        Interlocked.Increment(ref _timestampDisplayModeErrorCount);
        _lastTimestampDisplayModeError = safeMessage;
        _lastBackgroundError = safeMessage;
        OnPropertyChanged(nameof(TimestampDisplayModeErrorCount));
        OnPropertyChanged(nameof(LastTimestampDisplayModeError));
        SetStatus(safeMessage);
        RefreshStatusBar();
    }

    private async Task SetSessionAsync()
    {
        try
        {
            if (FileLoggingEnabled)
            {
                RecordSessionError("Log file name can be changed only while LOG is OFF.");
                return;
            }

            if (!LogFileNamePolicy.TryValidate(SessionName, out var logFileName, out var validationError))
            {
                RecordSessionError(validationError);
                return;
            }

            if (string.IsNullOrWhiteSpace(logFileName))
            {
                RecordSessionError("Log file name is empty.");
                return;
            }

            CurrentSessionName = logFileName;
            _sessionStartedTime = DateTimeOffset.Now;
            OnPropertyChanged(nameof(SessionStartedTimeText));
            ApplySessionFileNaming(requestNewFile: true);
            if (IsConnected)
            {
                await AddMarkerAsync($"Log file name: {logFileName}", "Log file name marker");
                RecordSessionAction($"Log file name set: {logFileName}");
            }
            else
            {
                RecordSessionAction($"Log file name ready for next connection: {logFileName}");
            }
        }
        catch (Exception ex)
        {
            RecordSessionError($"Set session failed: {ex.Message}");
        }

    }

    private async Task EndSessionAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(CurrentSessionName))
            {
                RecordSessionError("No active session to end.");
                return;
            }

            var endedSessionName = CurrentSessionName;
            if (IsConnected)
            {
                await AddMarkerAsync($"Session end: {endedSessionName}", "Session end marker");
            }

            CurrentSessionName = string.Empty;
            _sessionStartedTime = null;
            OnPropertyChanged(nameof(SessionStartedTimeText));
            ApplySessionFileNaming(requestNewFile: true);
            RecordSessionAction($"Session ended: {endedSessionName}");
        }
        catch (Exception ex)
        {
            RecordSessionError($"End session failed: {ex.Message}");
        }

    }

    private Task AddMarkerAsync(string? markerText, string action)
    {
        try
        {
            if (!IsConnected)
            {
                RecordMarkerError("Marker insert failed: serial monitor is disconnected.");
                return Task.CompletedTask;
            }

            var insertedAt = DateTimeOffset.Now;
            var text = FormatMarkerText(insertedAt, markerText);
            var markerLine = new LogLine(insertedAt, LogDirection.Mark, text);

            FanOutLogLine(markerLine, fileEligible: true, detectEvent: true);
            RecordMarkerSuccess(text, action, insertedAt);
            SetFooter(CreateFooterStatus());
        }
        catch (Exception ex)
        {
            RecordMarkerError($"Marker insert failed: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    private static string FormatMarkerText(DateTimeOffset insertedAt, string? markerText)
    {
        var timestamp = insertedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var trimmedText = markerText?.Trim();
        return string.IsNullOrWhiteSpace(trimmedText)
            ? $"[MARK TIME] {timestamp}"
            : $"[MARK TIME] {timestamp} | {trimmedText}";
    }

    public bool HasSavedCommandShortcut(string shortcutText) => Commands.SavedCommands.Count(command =>
        TryNormalizeSavedCommandShortcut(command.OptionalShortcut, out var shortcut, out _) &&
        string.Equals(shortcut, shortcutText, StringComparison.OrdinalIgnoreCase)) == 1;

    public TxCommand? GetSavedCommandShortcutConflict(string shortcutText, TxCommand? editingCommand) =>
        (TabGroup?.Library.SavedCommands.AsEnumerable() ?? Commands.SavedCommands).FirstOrDefault(command =>
            command.LibraryId != editingCommand?.LibraryId &&
            TryNormalizeSavedCommandShortcut(command.OptionalShortcut, out var shortcut, out _) &&
            string.Equals(shortcut, shortcutText, StringComparison.OrdinalIgnoreCase));

    public bool TryValidateSavedCommandShortcut(string? shortcutText, TxCommand? editingCommand, out string? normalized, out string error)
    {
        if (!TryNormalizeSavedCommandShortcut(shortcutText, out normalized, out error)) return false;
        if (normalized is not null && GetSavedCommandShortcutConflict(normalized, editingCommand) is { } conflict)
        {
            error = $"Shortcut {normalized} is already assigned to {conflict.Name}. Choose another key.";
            return false;
        }
        return true;
    }

    public async Task<bool> SendSavedCommandShortcutAsync(string shortcutText)
    {
        // Stale profiles or WebView messages must never steal a built-in action.
        if (ShortcutReservations.Find(shortcutText) is not null) return false;
        if (IsManualTxBusy)
        {
            SetStatus("TX waiting for bridge idle; saved command shortcut ignored.");
            return true;
        }

        if (!TryNormalizeSavedCommandShortcut(shortcutText, out var normalizedShortcut, out var error) ||
            string.IsNullOrWhiteSpace(normalizedShortcut))
        {
            RecordCommandEditError($"Shortcut ignored: {error}");
            return true;
        }

        var matchingCommands = Commands.SavedCommands
            .Where(command =>
                TryNormalizeSavedCommandShortcut(command.OptionalShortcut, out var commandShortcut, out _) &&
                string.Equals(commandShortcut, normalizedShortcut, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (matchingCommands.Length == 0)
        {
            return false;
        }

        if (matchingCommands.Length > 1)
        {
            RecordCommandEditError($"Shortcut conflict: {normalizedShortcut} is assigned to multiple saved commands.");
            return true;
        }

        await SendQuickCommandAsync(matchingCommands[0]);
        return true;
    }

    private bool CanRunCommandSequence(object? parameter)
    {
        var sequence = parameter is SequenceRunRequest request
            ? request.Sequence
            : SelectedCommandSequence;
        return !IsTxHeld && Protocol?.SelectedViewIndex is not 4 && !IsShuttingDown && IsConnected &&
            !IsBusy &&
            !IsModbusBusy &&
            !IsAutomationBusy &&
            !IsBridgeActive &&
            !IsBridgeStarting &&
            !IsSequenceRunning &&
            _activeGuiSends == 0 && sequence is not null &&
            sequence.Steps.Any(step => step.IsEnabled);
    }

    private async Task RunCommandSequenceAsync(object? parameter)
    {
        if (IsShuttingDown) return;
        var request = parameter as SequenceRunRequest;
        var sourceSequence = request?.Sequence ?? SelectedCommandSequence;
        if (!CanRunCommandSequence(parameter) || sourceSequence is null)
        {
            RecordSequenceError(IsConnected
                ? "Sequence run failed: select a sequence with at least one enabled step."
                : "Sequence run failed: serial port is disconnected.");
            return;
        }

        var sequence = CommandSequenceExecutionPlan.Create(sourceSequence);
        foreach (var step in sequence.Steps)
        {
            step.LineEndingMode ??= SelectedTxLineEnding;
        }
        var runSource = request?.Source ?? "manual run";
        var sequenceSendMode = NormalizeTxSendMode(SelectedTxSendMode);
        if (!TryValidateSequenceTransmitSteps(sequence.Steps, sequenceSendMode, out var validationError))
        {
            RecordSequenceError($"Sequence run failed: {validationError}");
            return;
        }

        try
        {
            var precedingMode = sequenceSendMode;
            foreach (var step in sequence.Steps)
            {
                if (step.Kind == CommandSequenceStepKind.Tx) precedingMode = step.TxMode ?? sequenceSendMode;
                else
                {
                    step.TxMode ??= precedingMode;
                    new SerialMonitor.Core.Sequences.ResponseCheck(step.TxMode == TxSendMode.Hex ? "hex" : "text", step.CommandText).Validate(SequenceResponseEncoding());
                }
                step.ResponseCheck?.Validate(SequenceResponseEncoding());
            }
        }
        catch (ArgumentException ex) { RecordSequenceError("Sequence response check invalid: " + ex.Message); return; }

        _sequenceCancellation?.Dispose();
        _sequenceCancellation = new CancellationTokenSource();
        var cancellationToken = _sequenceCancellation.Token;
        var executionControl = new SequenceExecutionControl();
        _sequenceExecutionControl = executionControl;
        executionControl.StateChanged += OnSequenceExecutionControlChanged;

        IsSequenceRunning = true;
        RunningSequenceName = sequence.Name;
        CurrentSequenceStepText = "(starting)";
        CompletedSequenceSteps = 0;
        _runningSequenceTotalSteps = sequence.Steps.Count * sequence.RepeatCount;
        _sequenceTxActivity.Begin(sequence.Name, sequence.Steps.Count(step => step.Kind == CommandSequenceStepKind.Tx) * sequence.RepeatCount, executionControl);
        RefreshSequenceTxActivity();
        _lastSequenceError = string.Empty;
        _lastSequenceActionStatus = $"Running sequence: {sequence.Name} ({sequence.RepeatCount:N0}x, {runSource})";
        Interlocked.Increment(ref _sequenceRunCount);
        OnPropertyChanged(nameof(SequenceRunCount));
        OnPropertyChanged(nameof(LastSequenceError));
        OnPropertyChanged(nameof(LastSequenceActionStatus));
        SetStatus(_lastSequenceActionStatus);
        RefreshStatusBar();

        SerialMonitor.Core.Sequences.SequenceRunSession? recording = null;
        CancellationTokenSource? recordingCancellation = null;
        var resultState = "completed";
        string? resultError = null;
        try
        {
            await PrepareTerminalInputForSequenceAsync(cancellationToken);
            ICommandSequenceObserver? observer = null;
            // Plain TX sequences retain their original path: no RX collection,
            // result files or storage waits before/between sends.
            if (sequence.Steps.Any(step => step.Kind == CommandSequenceStepKind.RxCheck || step.ResponseCheck is not null))
            {
                var definition = CreateSequenceRunDefinition(sequence, sequenceSendMode);
                recording = await SerialMonitor.Core.Sequences.SequenceRunSession.StartAsync(SequenceResultsStore,
                    definition, SequenceResponseEncoding(), cancellationToken);
                AttachSequenceRecording(recording);
                recordingCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, recording.FailureToken);
                cancellationToken = recordingCancellation.Token;
                observer = new SequenceRunObserver(recording, definition, () => _serialService.ReceiveSessionGeneration, phase =>
                {
                    if (phase == "Delay") _sequenceTxActivity.BeginDelay();
                    else _sequenceTxActivity.SetPhase(phase);
                    RefreshSequenceTxActivity();
                });
            }
            await _sequenceRunner.RunAsync(
                sequence,
                WaitForSequenceConnectionAsync,
                async (step, token) =>
                {
                    var sent = await SendCommandAsync(new TxCommand(step.DisplayName, step.CommandText)
                    {
                        LineEndingMode = step.LineEndingMode
                    }, addToHistory: false, modeOverride: step.TxMode ?? sequenceSendMode, cancellationToken: token,
                        preserveWhitespace: step.TxMode.HasValue, isSequence: true);
                    if (sent) _sequenceTxActivity.Sent(step.CommandText, step.DelayAfterMs);
                    else _sequenceTxActivity.FailedAttempt();
                    return sent;
                },
                () =>
                {
                    var retry = CanWaitForSequenceReconnect();
                    if (retry)
                    {
                        var message = $"Sequence '{sequence.Name}' TX failed during disconnect at step {CompletedSequenceSteps + 1}; waiting to retry after reconnect. Device receipt is unconfirmed; retry may duplicate the command.";
                        RecordSequenceStatus(message);
                        AppendAutoReconnectSystemLine(message);
                    }
                    return retry;
                },
                position =>
                {
                    _sequenceTxActivity.Sending(position, sequence.Steps.Count);
                    var index = position % sequence.Steps.Count;
                    var repeatIndex = position / sequence.Steps.Count;
                    var step = sequence.Steps[index];
                    if (step.Kind == CommandSequenceStepKind.RxCheck) _sequenceTxActivity.SetPhase("RX Check");
                    CurrentSequenceStepText = sequence.RepeatCount == 1
                        ? $"step #{step.StepNumber:N0} ({index + 1:N0}/{sequence.Steps.Count:N0} enabled) {step.DisplayName}"
                        : $"repeat {repeatIndex + 1:N0}/{sequence.RepeatCount:N0}, step #{step.StepNumber:N0} ({index + 1:N0}/{sequence.Steps.Count:N0} enabled) {step.DisplayName}";
                },
                completed => CompletedSequenceSteps = completed,
                cancellationToken, executionControl, observer);

            _sequenceTxActivity.SetPhase("Completed");
            RecordSequenceStatus($"Sequence completed: {sequence.Name} ({sequence.RepeatCount:N0}x, {runSource})");
        }
        catch (OperationCanceledException) when (recording?.Fault is not null)
        {
            resultState = "failed"; resultError = recording.Fault;
            _sequenceTxActivity.SetPhase("Result recording failed");
            RecordSequenceError("Sequence stopped: " + resultError);
        }
        catch (OperationCanceledException)
        {
            resultState = "canceled";
            _sequenceTxActivity.SetPhase("Stopped");
            RecordSequenceStatus($"Sequence stopped: {sequence.Name}");
        }
        catch (Exception ex)
        {
            resultState = "failed"; resultError = ex.Message;
            _sequenceTxActivity.SetPhase($"Error: {ex.Message}");
            RecordSequenceError($"Sequence failed: {ex.Message}");
        }
        finally
        {
            executionControl.StateChanged -= OnSequenceExecutionControlChanged;
            _sequenceExecutionControl = null;
            if (recording is not null)
            {
                NotifySequenceInputChanged();
                NotifySequenceDebugCommandStates();
                DetachSequenceRecording();
                try { await recording.FinishAsync(resultState, resultError); }
                catch (Exception ex) { RecordSequenceError("Saving sequence results failed: " + ex.Message); }
                finally
                {
                    try { await recording.DisposeAsync(); }
                    catch (Exception ex) { RecordSequenceError("Closing sequence results failed: " + ex.Message); }
                }
            }
            recordingCancellation?.Dispose();
            IsSequenceRunning = false;
            RunningSequenceName = "(none)";
            CurrentSequenceStepText = "(none)";
            _runningSequenceTotalSteps = 0;
            _sequenceCancellation?.Dispose();
            _sequenceCancellation = null;
            RefreshSequenceTxActivity();
            NotifyCommandStates();
            RefreshStatusBar();
        }
    }

    private Task StopCommandSequenceAsync()
    {
        if (!IsSequenceRunning)
        {
            return Task.CompletedTask;
        }

        Interlocked.Increment(ref _sequenceStopCount);
        OnPropertyChanged(nameof(SequenceStopCount));
        if (IsAutomationBusy) _automationController?.CancelActiveSequence();
        _sequenceCancellation?.Cancel();
        NotifySequenceInputChanged();
        NotifySequenceDebugCommandStates();
        _sequenceTxActivity.SetPhase("Stopping");
        RefreshSequenceTxActivity();
        RecordSequenceStatus("Stopping command sequence...");
        RefreshStatusBar();
        return Task.CompletedTask;
    }

    private bool CanWaitForSequenceReconnect()
    {
        return !IsTxHeld && AutoReconnectEnabled &&
            Volatile.Read(ref _autoReconnectArmed) != 0 &&
            Volatile.Read(ref _shutdownStarted) == 0 &&
            _autoReconnectCancellation?.IsCancellationRequested != true &&
            (IsAutoReconnectRunning || AutoReconnectPolicy.ShouldStart(
                AutoReconnectEnabled,
                true,
                IsMockPortName(_lastSuccessfulSerialSettings?.PortName),
                false,
                _serialService.ConnectionState));
    }

    private async Task<bool> WaitForSequenceConnectionAsync(CancellationToken cancellationToken)
    {
        var waiting = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsShuttingDown || IsTxHeld) return false;
            if (IsConnected && _serialService.ConnectionState == SerialConnectionState.Connected &&
                !IsAutoReconnectRunning && !IsBusy && !IsBridgeActive)
            {
                if (waiting)
                {
                    var message = $"Sequence resumed after reconnect: {RunningSequenceName}, next step {CompletedSequenceSteps + 1}.";
                    RecordSequenceStatus(message);
                    AppendAutoReconnectSystemLine(message);
                }
                return true;
            }

            if (!CanWaitForSequenceReconnect())
                return false;

            if (!waiting)
            {
                waiting = true;
                _sequenceTxActivity.SetPhase("Waiting for reconnect");
                CurrentSequenceStepText = "Waiting for automatic reconnect...";
                var message = $"Sequence paused for automatic reconnect: {RunningSequenceName}, completed steps {CompletedSequenceSteps}.";
                RecordSequenceStatus(message);
                AppendAutoReconnectSystemLine(message);
            }
            await Task.Delay(100, cancellationToken);
        }
    }

    private Task<bool> SendCommandAsync(TxCommand sourceCommand, bool addToHistory, TxSendMode? modeOverride = null, CancellationToken cancellationToken = default, bool isAutomation = false, bool preserveWhitespace = false, bool isSequence = false) =>
        SendCommandCoreAsync(sourceCommand, addToHistory, modeOverride, cancellationToken, isAutomation, preserveWhitespace, isSequence, null);

    private async Task<bool> SendCommandCoreAsync(TxCommand sourceCommand, bool addToHistory, TxSendMode? modeOverride,
        CancellationToken cancellationToken, bool isAutomation, bool preserveWhitespace, bool isSequence, long? expectedSession)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsShuttingDown || sourceCommand.UseVariables) return false;
        if (IsModbusBusy)
        {
            RecordTxError("TX busy: Modbus owns the serial request and response window.");
            return false;
        }
        if (SequenceLocksInput && !isSequence && !isAutomation)
        {
            RecordTxError("TX busy: a sequence owns the response observation window.");
            return false;
        }
        if (IsAutomationBusy && !isAutomation)
        {
            RecordTxError("TX busy: AI/CLI is collecting RX. Stop the capture before sending another command.");
            return false;
        }
        // Payload is wire data. The flags below control blank-input validation,
        // not whether nonblank commands may lose leading/trailing bytes.
        var commandText = sourceCommand.CommandText;
        if (commandText.Length == 0 || (!isAutomation && !preserveWhitespace && string.IsNullOrWhiteSpace(commandText)))
        {
            return false;
        }

        if (IsTxHeld)
        {
            RecordTxError(TxHoldText);
            return false;
        }

        if (!IsConnected)
        {
            RecordTxError("TX failed: serial port is disconnected.");
            return false;
        }

        var lineEndingMode = sourceCommand.LineEndingMode ?? SelectedTxLineEnding;
        if (sourceCommand.TxMode is not (null or TxSendMode.Terminal or TxSendMode.Hex))
        {
            RecordTxError("Invalid quick command TX mode.");
            return false;
        }
        var sendMode = NormalizeTxSendMode(modeOverride ?? sourceCommand.TxMode ?? SelectedTxSendMode);
        var historyPort = CaptureTransmitHistoryPort();
        var command = new TxCommand(sourceCommand.Name, commandText)
        {
            LineEndingMode = lineEndingMode,
            OptionalShortcut = sourceCommand.OptionalShortcut
        };

        var manualDuringPause = IsSequenceRunning && !isSequence && !isAutomation;
        _activeGuiSends++;
        try
        {
            if (manualDuringPause) ToggleCommandSequenceCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanChangeTerminalMode));
            byte[] txRawBytes;
            var hexParseError = string.Empty;
            try
            {
                txRawBytes = TxPayloadEncoder.Encode(command.CommandText, sendMode, lineEndingMode);
            }
            catch (ArgumentException ex) when (sendMode == TxSendMode.Hex)
            {
                RecordTxAttemptDiagnostics(sendMode, command.CommandText, 0, ex.Message);
                RecordTxError("Invalid HEX TX input.");
                return false;
            }
            var txByteCount = txRawBytes.Length;

            var txDisplayText = FormatTxLogText(sendMode, command.CommandText, txRawBytes);

            Task WriteAsync(CancellationToken token) => expectedSession is long session
                ? _serialService.SendSessionBytesAsync(txRawBytes, txDisplayText, session, token)
                : _serialService.SendBytesAsync(txRawBytes, txDisplayText, token);

            if (IsBridgeActive)
            {
                var transmitResult = await _bridgeService.QueueManualTransmitAsync(
                    WriteAsync,
                    cancellationToken);
                if (transmitResult != ManualTransmitResult.Sent)
                {
                    if (transmitResult == ManualTransmitResult.Canceled)
                        cancellationToken.ThrowIfCancellationRequested();
                    var message = transmitResult switch
                    {
                        ManualTransmitResult.Busy => "TX busy: another manual TX is already waiting or sending.",
                        ManualTransmitResult.Canceled => "TX canceled: bridge stopped or the device disconnected.",
                        ManualTransmitResult.BridgeNotRunning => "TX canceled: bridge state changed; retry the command.",
                        _ => "TX failed in the bridge transmit scheduler."
                    };
                    RecordTxError(message);
                    return false;
                }
            }
            else
            {
                await WriteAsync(cancellationToken);
            }

            // A later cancellation stops subsequent work. It cannot undo a
            // confirmed write or remove that write from the sending port's log.
            var txLine = LogLine.Tx(
                txDisplayText,
                txRawBytes,
                contentMode: sendMode == TxSendMode.Hex
                    ? LogRuleMatchMode.Hex
                    : LogRuleMatchMode.Terminal);
            FanOutLogLine(txLine, fileEligible: true, detectEvent: true);
            RecordTxSuccess(txDisplayText, sendMode, command.CommandText, txByteCount, hexParseError);
            TxSent?.Invoke(this, EventArgs.Empty);
            if (addToHistory)
            {
                RecordTransmittedCommandHistory(historyPort, command.CommandText);
            }

            SetFooter(CreateFooterStatus());
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordTxError($"Send failed: {ex.Message}");
            IsConnected = _serialService.IsConnected;
            return false;
        }
        finally
        {
            _activeGuiSends--;
            if (manualDuringPause) ToggleCommandSequenceCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanChangeTerminalMode));
        }
    }

    private bool CanSendCurrentCommand()
    {
        return CanSendManualTx && !string.IsNullOrWhiteSpace(Commands.CurrentCommandText);
    }

    internal static string FormatTxLogText(TxSendMode mode, string commandText, byte[] rawBytes)
    {
        ArgumentNullException.ThrowIfNull(commandText);
        ArgumentNullException.ThrowIfNull(rawBytes);
        return mode == TxSendMode.Hex
            ? HexFormatter.Format(rawBytes)
            : commandText;
    }

    public bool NavigateCommandHistory(int direction)
    {
        return Commands.NavigateHistory(direction);
    }

    public void SelectCommandHistoryEntry(CommandHistoryEntry? entry)
    {
        Commands.SelectHistoryEntry(entry);
    }

    public async Task SendCommandHistoryEntryAsync(CommandHistoryEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.CommandText))
        {
            return;
        }

        if (IsManualTxBusy)
        {
            SetStatus("TX waiting for bridge idle; history resend ignored.");
            return;
        }

        Commands.SelectHistoryEntry(entry);
        await SendCommandAsync(new TxCommand(entry.CommandText, entry.CommandText), addToHistory: true);
    }

    public void ClearCommandHistory()
    {
        Commands.ClearHistory();
        SetStatus("Command history cleared.");
        RefreshStatusBar();
    }

    public void SelectEventFromUi(object? selectedItem)
    {
        try
        {
            if (selectedItem is null)
            {
                SelectedEvent = null;
                return;
            }

            if (selectedItem is DetectedEvent detectedEvent)
            {
                SelectedEvent = detectedEvent;
                SetStatus($"Selected event: {detectedEvent.RuleName} {detectedEvent.DirectionText}");
                return;
            }

            RecordEventSelectionError($"Event selection ignored unexpected item type: {selectedItem.GetType().Name}");
        }
        catch (Exception ex)
        {
            RecordEventSelectionError($"Event selection failed: {ex.Message}");
        }
    }

    public void RefreshSelectedEventContextForUi()
    {
        RefreshSelectedEventContextText();
        OnPropertyChanged(nameof(SelectedEventContextAvailable));
        OnPropertyChanged(nameof(SelectedEventRuleName));
        OnPropertyChanged(nameof(SelectedEventContextLineCount));
        OnPropertyChanged(nameof(SelectedEventContextHeaderText));
        CopyEventContextCommand.NotifyCanExecuteChanged();
        RefreshStatusBar();
    }

    public bool SelectLatestEventFromUi()
    {
        try
        {
            var latestEvent = Events.Events.LastOrDefault();
            if (latestEvent is null)
            {
                SetStatus("No detected events are available to select.");
                return false;
            }

            SelectedEvent = latestEvent;
            Interlocked.Increment(ref _latestEventSelectCount);
            OnPropertyChanged(nameof(LatestEventSelectCount));
            SetStatus($"Selected latest event: {latestEvent.RuleName} {latestEvent.DirectionText}");
            RefreshStatusBar();
            return true;
        }
        catch (Exception ex)
        {
            RecordEventSelectionError($"Select latest event failed: {ex.Message}");
            return false;
        }
    }

    public bool AddLogRule(LogRule rule)
    {
        if (!TryNormalizeLogRule(rule, out var normalized, out var error))
        {
            RecordRuleEditError(error);
            return false;
        }

        LogRules.Add(normalized);
        SelectedLogRule = normalized;
        ApplyLogRuleChanges($"Added log rule: {normalized.Name}");
        return true;
    }

    public bool ReplaceSelectedLogRule(LogRule replacement)
    {
        if (SelectedLogRule is null)
        {
            RecordRuleEditError("Select a log rule before editing.");
            return false;
        }

        if (!TryNormalizeLogRule(replacement, out var normalized, out var error))
        {
            RecordRuleEditError(error);
            return false;
        }

        var index = LogRules.IndexOf(SelectedLogRule);
        if (index < 0)
        {
            RecordRuleEditError("Selected log rule was not found.");
            return false;
        }

        normalized.TabRuleId = LogRules[index].TabRuleId;
        var localOptionsOnly = SerialTab is not null && LogRules[index].HasSameDefinition(normalized);
        LogRules[index] = normalized;
        SelectedLogRule = normalized;
        if (localOptionsOnly) UpdateRuleOptionsInTab(normalized);
        else ApplyLogRuleChanges($"Updated log rule: {normalized.Name}");
        return true;
    }

    public bool DeleteSelectedLogRule()
    {
        if (SelectedLogRule is null)
        {
            RecordRuleEditError("Select a log rule before deleting.");
            return false;
        }

        var deletedName = SelectedLogRule.Name;
        var index = LogRules.IndexOf(SelectedLogRule);
        if (index < 0)
        {
            RecordRuleEditError("Selected log rule was not found.");
            return false;
        }

        LogRules.RemoveAt(index);
        SelectedLogRule = LogRules.Count == 0
            ? null
            : LogRules[Math.Min(index, LogRules.Count - 1)];
        ApplyLogRuleChanges($"Deleted log rule: {deletedName}");
        return true;
    }

    public bool UpdateLogRuleColorFromUi(LogRule rule, string color, bool isBackground = false)
    {
        if (rule is null)
        {
            RecordRuleColorChangeError("Select a log rule before changing color.");
            return false;
        }

        var index = LogRules.IndexOf(rule);
        if (index < 0)
        {
            RecordRuleColorChangeError("Selected log rule was not found for color update.");
            return false;
        }

        var previousColor = isBackground ? LogRules[index].BackgroundColor ?? "(none)" : LogRules[index].ForegroundColor;
        var replacement = CloneLogRule(LogRules[index]);
        bool usedFallback;
        if (isBackground)
            replacement.BackgroundColor = NormalizeOptionalHighlightColorName(color == "(none)" ? null : color, out usedFallback);
        else
            replacement.ForegroundColor = NormalizeHighlightColorName(color, out usedFallback);
        if (usedFallback)
        {
            Interlocked.Increment(ref _invalidRuleColorFallbackCount);
            OnPropertyChanged(nameof(InvalidRuleColorFallbackCount));
        }

        if (!TryNormalizeLogRule(replacement, out var normalized, out var error))
        {
            RecordRuleColorChangeError(error);
            return false;
        }

        normalized.TabRuleId = LogRules[index].TabRuleId;
        LogRules[index] = normalized;
        SelectedLogRule = normalized;
        var selectedColor = isBackground ? normalized.BackgroundColor ?? "(none)" : normalized.ForegroundColor;
        var colorKind = isBackground ? "background" : "foreground";
        _lastRuleColorChange = $"{normalized.Name} {colorKind}: {previousColor} -> {selectedColor}";
        _lastRuleColorChangeError = string.Empty;
        OnPropertyChanged(nameof(LastRuleColorChange));
        OnPropertyChanged(nameof(LastRuleColorChangeError));
        ApplyLogRuleChanges($"Updated log rule {colorKind} color: {normalized.Name} -> {selectedColor}");
        return true;
    }

    public void ApplyLogRuleChangesFromUi(string status)
    {
        ApplyLogRuleChanges(status);
    }

    public bool AddEventRule(EventRule rule)
    {
        if (!TryNormalizeEventRule(rule, out var normalized, out var error))
        {
            RecordRuleEditError(error);
            return false;
        }

        EventRules.Add(normalized);
        SelectedEventRule = normalized;
        ApplyEventRuleChanges($"Added event rule: {normalized.Name}");
        return true;
    }

    public bool ReplaceSelectedEventRule(EventRule replacement)
    {
        if (SelectedEventRule is null)
        {
            RecordRuleEditError("Select an event rule before editing.");
            return false;
        }

        if (!TryNormalizeEventRule(replacement, out var normalized, out var error))
        {
            RecordRuleEditError(error);
            return false;
        }

        var index = EventRules.IndexOf(SelectedEventRule);
        if (index < 0)
        {
            RecordRuleEditError("Selected event rule was not found.");
            return false;
        }

        EventRules[index] = normalized;
        SelectedEventRule = normalized;
        ApplyEventRuleChanges($"Updated event rule: {normalized.Name}");
        return true;
    }

    public bool DeleteSelectedEventRule()
    {
        if (SelectedEventRule is null)
        {
            RecordRuleEditError("Select an event rule before deleting.");
            return false;
        }

        var deletedName = SelectedEventRule.Name;
        var index = EventRules.IndexOf(SelectedEventRule);
        if (index < 0)
        {
            RecordRuleEditError("Selected event rule was not found.");
            return false;
        }

        EventRules.RemoveAt(index);
        SelectedEventRule = EventRules.Count == 0
            ? null
            : EventRules[Math.Min(index, EventRules.Count - 1)];
        ApplyEventRuleChanges($"Deleted event rule: {deletedName}");
        return true;
    }

    public void ApplyEventRuleChangesFromUi(string status)
    {
        ApplyEventRuleChanges(status);
    }

    public bool AddHighlightRule(HighlightRule rule)
    {
        if (!TryNormalizeHighlightRule(rule, out var normalized, out var error))
        {
            RecordRuleEditError(error);
            return false;
        }

        HighlightRules.Add(normalized);
        SelectedHighlightRule = normalized;
        ApplyHighlightRuleChanges($"Added highlight rule: {normalized.Name}");
        return true;
    }

    public bool ReplaceSelectedHighlightRule(HighlightRule replacement)
    {
        if (SelectedHighlightRule is null)
        {
            RecordRuleEditError("Select a highlight rule before editing.");
            return false;
        }

        if (!TryNormalizeHighlightRule(replacement, out var normalized, out var error))
        {
            RecordRuleEditError(error);
            return false;
        }

        var index = HighlightRules.IndexOf(SelectedHighlightRule);
        if (index < 0)
        {
            RecordRuleEditError("Selected highlight rule was not found.");
            return false;
        }

        HighlightRules[index] = normalized;
        SelectedHighlightRule = normalized;
        ApplyHighlightRuleChanges($"Updated highlight rule: {normalized.Name}");
        return true;
    }

    public bool DeleteSelectedHighlightRule()
    {
        if (SelectedHighlightRule is null)
        {
            RecordRuleEditError("Select a highlight rule before deleting.");
            return false;
        }

        var deletedName = SelectedHighlightRule.Name;
        var index = HighlightRules.IndexOf(SelectedHighlightRule);
        if (index < 0)
        {
            RecordRuleEditError("Selected highlight rule was not found.");
            return false;
        }

        HighlightRules.RemoveAt(index);
        SelectedHighlightRule = HighlightRules.Count == 0
            ? null
            : HighlightRules[Math.Min(index, HighlightRules.Count - 1)];
        ApplyHighlightRuleChanges($"Deleted highlight rule: {deletedName}");
        return true;
    }

    public void ApplyHighlightRuleChangesFromUi(string status)
    {
        ApplyHighlightRuleChanges(status);
    }

    public bool AddSavedCommand(TxCommand command)
    {
        if (!TryNormalizeSavedCommand(command, out var normalized, out var error))
        {
            RecordCommandEditError(error);
            return false;
        }

        if (!TryValidateSavedCommandShortcut(normalized.OptionalShortcut, null, out _, out error))
        {
            RecordCommandEditError(error);
            return false;
        }
        Commands.SavedCommands.Add(normalized);
        SelectedSavedCommand = normalized;
        ApplySavedCommandChanges($"Added saved command: {normalized.Name}");
        return true;
    }

    public bool ReplaceSelectedSavedCommand(TxCommand replacement)
    {
        return ReplaceSavedCommand(SelectedSavedCommand, replacement);
    }

    public bool ReplaceSavedCommand(TxCommand? source, TxCommand replacement)
    {
        if (source is null)
        {
            RecordCommandEditError("Select a saved command before editing.");
            return false;
        }

        if (!TryNormalizeSavedCommand(replacement, out var normalized, out var error))
        {
            RecordCommandEditError(error);
            return false;
        }

        var index = Commands.SavedCommands.IndexOf(source);
        if (index < 0)
        {
            RecordCommandEditError("Selected saved command was not found.");
            return false;
        }

        if (!TryValidateSavedCommandShortcut(normalized.OptionalShortcut, source, out _, out error))
        {
            RecordCommandEditError(error);
            return false;
        }
        normalized.LibraryId = source.LibraryId;
        Commands.SavedCommands[index] = normalized;
        SelectedSavedCommand = normalized;
        ApplySavedCommandChanges($"Updated saved command: {normalized.Name}");
        return true;
    }

    public bool DeleteSelectedSavedCommand()
    {
        return DeleteSavedCommand(SelectedSavedCommand);
    }

    public bool DeleteSavedCommand(TxCommand? source)
    {
        if (source is null)
        {
            RecordCommandEditError("Select a saved command before deleting.");
            return false;
        }

        var deletedName = source.Name;
        var index = Commands.SavedCommands.IndexOf(source);
        if (index < 0)
        {
            RecordCommandEditError("Selected saved command was not found.");
            return false;
        }

        Commands.SavedCommands.RemoveAt(index);
        SelectedSavedCommand = Commands.SavedCommands.Count == 0
            ? null
            : Commands.SavedCommands[Math.Min(index, Commands.SavedCommands.Count - 1)];
        ApplySavedCommandChanges($"Deleted saved command: {deletedName}");
        return true;
    }

    public async Task LoadCommandSequenceFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0 || !EnsureCanEditCommandSequences("Load sequences")) return;
        IsBusy = true;
        try
        {
            ICommandSequenceFileService service = new CommandSequenceFileService();
            var loaded = await Task.Run(() => service.LoadAsync(paths, cancellationToken), cancellationToken);
            var names = new HashSet<string>(CommandSequences.Select(sequence => sequence.Name), StringComparer.OrdinalIgnoreCase);
            // Loaded objects are already validated, normalized and numbered on the worker.
            // Check every name before publishing anything to the bound collections.
            foreach (var sequence in loaded)
            {
                if (!names.Add(sequence.Name))
                    throw new InvalidDataException($"A sequence named '{sequence.Name}' already exists. Change Name in the JSON before loading.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var sequence in loaded) CommandSequences.Add(sequence);
            SelectedCommandSequence = loaded.FirstOrDefault();
            SelectedCommandSequenceStep = SelectedCommandSequence?.Steps.FirstOrDefault();
            ApplyCommandSequenceChanges($"Loaded {loaded.Count} sequence(s).");
        }
        catch (OperationCanceledException) { SetStatus("Sequence load cancelled."); }
        catch (Exception ex) { RecordSequenceError($"Load failed; no sequences added. {ex.Message}"); }
        finally { IsBusy = false; }
    }

    public async Task ExportCommandSequenceFileAsync(string path, CommandSequence sequence, CancellationToken cancellationToken = default)
    {
        if (!EnsureCanEditCommandSequences("Export sequence")) return;
        var snapshot = CloneCommandSequence(sequence);
        IsBusy = true;
        try
        {
            ICommandSequenceFileService service = new CommandSequenceFileService();
            await Task.Run(() => service.ExportAsync(path, snapshot, cancellationToken), cancellationToken);
            SetStatus($"Exported sequence: {snapshot.Name}");
        }
        catch (OperationCanceledException) { SetStatus("Sequence export cancelled."); }
        catch (Exception ex) { RecordSequenceError($"Export failed: {ex.Message}"); }
        finally { IsBusy = false; }
    }

    public void RecordSequenceFilePickerError(string message) => RecordSequenceError(message);

    public bool AddCommandSequence(CommandSequence sequence)
    {
        if (!EnsureCanEditCommandSequences("Add sequence"))
        {
            return false;
        }

        if (!TryNormalizeCommandSequence(sequence, out var normalized, out var error))
        {
            RecordSequenceError(error);
            return false;
        }

        if (CommandSequences.Any(existing =>
                string.Equals(existing.Name, normalized.Name, StringComparison.OrdinalIgnoreCase)))
        {
            RecordSequenceError($"A sequence named '{normalized.Name}' already exists.");
            return false;
        }

        CommandSequences.Add(normalized);
        SelectedCommandSequence = normalized;
        SelectedCommandSequenceStep = normalized.Steps.FirstOrDefault();
        ApplyCommandSequenceChanges($"Added sequence: {normalized.Name}");
        return true;
    }

    internal bool ReplaceSelectedCommandSequence(CommandSequence target, CommandSequence replacement)
    {
        if (!EnsureCanEditCommandSequences("Edit sequence") || !ValidateSequenceTarget(target))
        {
            return false;
        }

        if (SelectedCommandSequence is null)
        {
            RecordSequenceError("Select a sequence before editing.");
            return false;
        }

        if (!TryNormalizeCommandSequence(replacement, out var normalized, out var error))
        {
            RecordSequenceError(error);
            return false;
        }

        if (CommandSequences.Any(existing =>
                !ReferenceEquals(existing, SelectedCommandSequence) &&
                string.Equals(existing.Name, normalized.Name, StringComparison.OrdinalIgnoreCase)))
        {
            RecordSequenceError($"A sequence named '{normalized.Name}' already exists.");
            return false;
        }

        var index = CommandSequences.IndexOf(SelectedCommandSequence);
        if (index < 0)
        {
            RecordSequenceError("Selected sequence was not found.");
            return false;
        }

        var previousName = SelectedCommandSequence.Name;
        CommandSequences[index] = normalized;
        UpdateRuleSequenceReferences(previousName, normalized.Name);
        SelectedCommandSequence = normalized;
        SelectedCommandSequenceStep = normalized.Steps.FirstOrDefault();
        ApplyCommandSequenceChanges($"Updated sequence: {normalized.Name}");
        return true;
    }

    internal bool DeleteSelectedCommandSequence(CommandSequence target)
    {
        if (!EnsureCanEditCommandSequences("Delete sequence") || !ValidateSequenceTarget(target))
        {
            return false;
        }

        if (SelectedCommandSequence is null)
        {
            RecordSequenceError("Select a sequence before deleting.");
            return false;
        }

        var deletedName = SelectedCommandSequence.Name;
        var index = CommandSequences.IndexOf(SelectedCommandSequence);
        if (index < 0)
        {
            RecordSequenceError("Selected sequence was not found.");
            return false;
        }

        CommandSequences.RemoveAt(index);
        UpdateRuleSequenceReferences(deletedName, null);
        SelectedCommandSequence = CommandSequences.Count == 0
            ? null
            : CommandSequences[Math.Min(index, CommandSequences.Count - 1)];
        ApplyCommandSequenceChanges($"Deleted sequence: {deletedName}");
        return true;
    }

    private void UpdateRuleSequenceReferences(string previousName, string? replacementName)
    {
        var changed = false;
        foreach (var rule in LogRules.Where(rule =>
                     string.Equals(rule.TriggerSequenceName, previousName, StringComparison.OrdinalIgnoreCase)))
        {
            rule.TriggerSequenceName = replacementName;
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        RebuildProjectedRulesFromLogRules();
        _eventDetector.UpdateRules(EventRules.Select(CloneEventRule).ToArray());
        NotifyRuleEditorStateChanged();
    }

    internal bool AddCommandSequenceStep(CommandSequence target, CommandSequenceStep step)
    {
        if (!EnsureCanEditCommandSequences("Add sequence step") || !ValidateSequenceTarget(target))
        {
            return false;
        }

        if (SelectedCommandSequence is null)
        {
            RecordSequenceError("Select a sequence before adding a step.");
            return false;
        }

        if (!TryNormalizeCommandSequenceStep(step, out var normalized, out var error))
        {
            RecordSequenceError(error);
            return false;
        }

        SelectedCommandSequence.Steps.Add(normalized);
        SelectedCommandSequenceStep = normalized;
        ApplyCommandSequenceChanges($"Added sequence step: {normalized.DisplayName}");
        return true;
    }

    internal bool ReplaceSelectedCommandSequenceStep(CommandSequence target, CommandSequenceStep targetStep, CommandSequenceStep replacement)
    {
        if (!EnsureCanEditCommandSequences("Edit sequence step") || !ValidateSequenceTarget(target, targetStep))
        {
            return false;
        }

        if (SelectedCommandSequence is null || SelectedCommandSequenceStep is null)
        {
            RecordSequenceError("Select a sequence step before editing.");
            return false;
        }

        if (!TryNormalizeCommandSequenceStep(replacement, out var normalized, out var error))
        {
            RecordSequenceError(error);
            return false;
        }

        var index = SelectedCommandSequence.Steps.IndexOf(SelectedCommandSequenceStep);
        if (index < 0)
        {
            RecordSequenceError("Selected sequence step was not found.");
            return false;
        }

        SelectedCommandSequence.Steps[index] = normalized;
        SelectedCommandSequenceStep = normalized;
        ApplyCommandSequenceChanges($"Updated sequence step: {normalized.DisplayName}");
        return true;
    }

    internal bool DeleteSelectedCommandSequenceStep(CommandSequence target, CommandSequenceStep targetStep)
    {
        if (!EnsureCanEditCommandSequences("Delete sequence step") || !ValidateSequenceTarget(target, targetStep))
        {
            return false;
        }

        if (SelectedCommandSequence is null || SelectedCommandSequenceStep is null)
        {
            RecordSequenceError("Select a sequence step before deleting.");
            return false;
        }

        var deletedName = SelectedCommandSequenceStep.DisplayName;
        var index = SelectedCommandSequence.Steps.IndexOf(SelectedCommandSequenceStep);
        if (index < 0)
        {
            RecordSequenceError("Selected sequence step was not found.");
            return false;
        }

        if (SelectedCommandSequence.Steps.Count == 1)
        {
            var referencingRules = CommandSequenceTriggerPolicy.FindReferencingRuleNames(
                SelectedCommandSequence.Name,
                LogRules);
            if (referencingRules.Count > 0)
            {
                RecordSequenceError(
                    $"Cannot delete the last step from sequence '{SelectedCommandSequence.Name}' because it is used by rule(s): {string.Join(", ", referencingRules)}.");
                return false;
            }
        }

        SelectedCommandSequence.Steps.RemoveAt(index);
        SelectedCommandSequenceStep = SelectedCommandSequence.Steps.Count == 0
            ? null
            : SelectedCommandSequence.Steps[Math.Min(index, SelectedCommandSequence.Steps.Count - 1)];
        ApplyCommandSequenceChanges($"Deleted sequence step: {deletedName}");
        return true;
    }

    public bool MoveSelectedCommandSequenceStep(int direction)
    {
        if (!EnsureCanEditCommandSequences("Move sequence step"))
        {
            return false;
        }

        if (SelectedCommandSequence is null || SelectedCommandSequenceStep is null || direction == 0)
        {
            return false;
        }

        var index = SelectedCommandSequence.Steps.IndexOf(SelectedCommandSequenceStep);
        var newIndex = index + direction;
        if (index < 0 || newIndex < 0 || newIndex >= SelectedCommandSequence.Steps.Count)
        {
            return false;
        }

        SelectedCommandSequence.Steps.Move(index, newIndex);
        SelectedCommandSequenceStep = SelectedCommandSequence.Steps[newIndex];
        ApplyCommandSequenceChanges($"Moved sequence step: {SelectedCommandSequenceStep.DisplayName}");
        return true;
    }

    private bool EnsureCanEditCommandSequences(string action)
    {
        if (CanEditCommandSequences)
        {
            return true;
        }

        RecordSequenceError(IsSequenceRunning
            ? $"{action} failed: stop the running sequence before editing sequences."
            : $"{action} failed: wait for the current operation to finish.");
        return false;
    }

    public void RecordEventSelectionError(string message)
    {
        Interlocked.Increment(ref _eventSelectionErrorCount);
        _lastEventSelectionError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(EventSelectionErrorCount));
        OnPropertyChanged(nameof(LastEventSelectionError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordEventListScrollError(string message)
    {
        Interlocked.Increment(ref _eventListScrollErrorCount);
        _lastEventListScrollError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(EventListScrollErrorCount));
        OnPropertyChanged(nameof(LastEventListScrollError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordListUpdateError(string message)
    {
        Interlocked.Increment(ref _listUpdateErrorCount);
        _lastListUpdateError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(ListUpdateErrorCount));
        OnPropertyChanged(nameof(LastListUpdateError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordInspectorTabLayoutError(string message)
    {
        Interlocked.Increment(ref _inspectorTabLayoutErrorCount);
        _lastInspectorTabLayoutError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(InspectorTabLayoutErrorCount));
        OnPropertyChanged(nameof(LastInspectorTabLayoutError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordSearchTabLayoutError(string message)
    {
        Interlocked.Increment(ref _searchTabLayoutErrorCount);
        _lastSearchTabLayoutError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(SearchTabLayoutErrorCount));
        OnPropertyChanged(nameof(LastSearchTabLayoutError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordContextRenderRefresh()
    {
        Interlocked.Increment(ref _contextRefreshCount);
        _lastContextRefreshError = string.Empty;
        OnPropertyChanged(nameof(ContextRefreshCount));
        OnPropertyChanged(nameof(LastContextRefreshError));
        RefreshStatusBar();
    }

    public void RecordContextTabActivated()
    {
        Interlocked.Increment(ref _contextTabActivatedCount);
        OnPropertyChanged(nameof(ContextTabActivatedCount));
        RefreshStatusBar();
    }

    public void RecordContextVisualRefresh(int textLength, string selectedEventId, string selectedEventSummary)
    {
        Interlocked.Increment(ref _contextVisualRefreshCount);
        _lastContextVisualRefreshTextLength = Math.Max(0, textLength);
        _lastContextVisualRefreshEventId = string.IsNullOrWhiteSpace(selectedEventId) ? "(none)" : selectedEventId;
        _lastContextVisualRefreshEventSummary = string.IsNullOrWhiteSpace(selectedEventSummary) ? "(none)" : selectedEventSummary;
        _lastContextVisualRefreshTimeText = DateTimeOffset.Now.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        _lastContextRenderError = string.Empty;
        OnPropertyChanged(nameof(ContextVisualRefreshCount));
        OnPropertyChanged(nameof(LastContextVisualRefreshTextLength));
        OnPropertyChanged(nameof(LastContextVisualRefreshEventId));
        OnPropertyChanged(nameof(LastContextVisualRefreshEventSummary));
        OnPropertyChanged(nameof(LastContextVisualRefreshTimeText));
        OnPropertyChanged(nameof(LastContextRenderError));
        RefreshStatusBar();
    }

    public void SetContextWebViewReady(bool isReady)
    {
        IsContextWebViewReady = isReady;
        RefreshStatusBar();
    }

    public void RecordContextWebViewUpdate(int textLength, string selectedEventSummary)
    {
        Interlocked.Increment(ref _contextWebViewUpdateCount);
        _lastContextWebViewTextLength = Math.Max(0, textLength);
        _lastContextWebViewUpdateEventSummary = string.IsNullOrWhiteSpace(selectedEventSummary) ? "(none)" : selectedEventSummary;
        _lastContextWebViewUpdateTimeText = DateTimeOffset.Now.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        _lastContextWebViewUpdateError = string.Empty;
        OnPropertyChanged(nameof(ContextWebViewUpdateCount));
        OnPropertyChanged(nameof(LastContextWebViewTextLength));
        OnPropertyChanged(nameof(LastContextWebViewUpdateEventSummary));
        OnPropertyChanged(nameof(LastContextWebViewUpdateTimeText));
        OnPropertyChanged(nameof(LastContextWebViewUpdateError));
        RefreshStatusBar();
    }

    public void RecordContextWebViewUpdateError(string message)
    {
        Interlocked.Increment(ref _contextWebViewUpdateErrorCount);
        _lastContextWebViewUpdateError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(ContextWebViewUpdateErrorCount));
        OnPropertyChanged(nameof(LastContextWebViewUpdateError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordContextRenderRefreshError(string message)
    {
        Interlocked.Increment(ref _contextRefreshErrorCount);
        Interlocked.Increment(ref _contextRenderErrorCount);
        _lastContextRefreshError = message;
        _lastContextRenderError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(ContextRefreshErrorCount));
        OnPropertyChanged(nameof(ContextRenderErrorCount));
        OnPropertyChanged(nameof(LastContextRefreshError));
        OnPropertyChanged(nameof(LastContextRenderError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordXtermFitResizeSuccess()
    {
        Interlocked.Increment(ref _xtermFitResizeCount);
        _lastXtermLayoutError = string.Empty;
        OnPropertyChanged(nameof(XtermFitResizeCount));
        OnPropertyChanged(nameof(LastXtermLayoutError));
    }

    public void RecordXtermScrollbackApplied(int size)
    {
        Volatile.Write(ref _lastAppliedXtermScrollbackSize, Math.Max(0, size));
        OnPropertyChanged(nameof(LastAppliedXtermScrollbackSize));
    }

    public void RecordXtermLayoutError(string message)
    {
        Interlocked.Increment(ref _xtermLayoutErrorCount);
        _lastXtermLayoutError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(XtermLayoutErrorCount));
        OnPropertyChanged(nameof(LastXtermLayoutError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordAutoScrollAction(string action, bool? atBottom)
    {
        _lastAutoScrollActionTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        _lastAutoScrollError = string.Empty;
        _lastXtermAtBottom = atBottom;
        OnPropertyChanged(nameof(LastAutoScrollActionTimeText));
        OnPropertyChanged(nameof(LastAutoScrollError));
        OnPropertyChanged(nameof(XtermAtBottomText));
        RefreshStatusBar();
    }

    public void RecordAutoScrollError(string message)
    {
        _lastAutoScrollActionTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        _lastAutoScrollError = string.IsNullOrWhiteSpace(message)
            ? "Auto Scroll failed."
            : message.Trim();
        _lastXtermLayoutError = _lastAutoScrollError;
        _lastBackgroundError = _lastAutoScrollError;
        Interlocked.Increment(ref _xtermLayoutErrorCount);
        OnPropertyChanged(nameof(LastAutoScrollActionTimeText));
        OnPropertyChanged(nameof(LastAutoScrollError));
        OnPropertyChanged(nameof(LastXtermLayoutError));
        OnPropertyChanged(nameof(XtermLayoutErrorCount));
        SetStatus(_lastAutoScrollError);
        RefreshStatusBar();
    }

    private void SetVisibleLogRebuildReason(string reason)
    {
        var normalized = string.IsNullOrWhiteSpace(reason)
            ? "full re-render"
            : reason.Trim();
        if (string.Equals(_lastVisibleLogRebuildReason, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _lastVisibleLogRebuildReason = normalized;
        OnPropertyChanged(nameof(LastVisibleLogRebuildReason));
    }

    private void ApplyEventRuleChanges(string status)
    {
        ClearPendingEventNotifications();
        _eventDetector.UpdateRules(EventRules.Select(CloneEventRule).ToArray());
        RecordRuleEditStatus(status);
        NotifyRuleEditorStateChanged();
    }

    private void ApplyHighlightRuleChanges(string status)
    {
        Log.SetHighlightRules(HighlightRules.Select(CloneHighlightRule).ToArray());
        RefreshVisibleLogFilterOptions(preserveSelection: true, applyFilter: true);
        RecordAutomaticRuleRerenderSuppressed();
        RecordRuleEditStatus($"{status}. Applies to new logs only.");
        NotifyRuleEditorStateChanged();
    }

    private void ApplyLogRuleChanges(string status, bool publish = true)
    {
        if (publish) TabGroup?.Publish(this, LibraryPart.Rules);
        ClearPendingEventNotifications();
        RebuildProjectedRulesFromLogRules();
        _eventDetector.UpdateRules(EventRules.Select(CloneEventRule).ToArray());
        Log.SetHighlightRules(HighlightRules.Select(CloneHighlightRule).ToArray());
        RecordAutomaticRuleRerenderSuppressed();
        RefreshVisibleLogFilterOptions(preserveSelection: true, applyFilter: true);
        RecordRuleEditStatus(FormatRuleChangeStatus(status));
        NotifyRuleEditorStateChanged();
    }

    private void RebuildProjectedRulesFromLogRules()
    {
        EventRules.Clear();
        HighlightRules.Clear();

        foreach (var rule in LogRules)
        {
            if (rule.RequiresEventDetection &&
                !string.IsNullOrWhiteSpace(rule.Keyword))
            {
                EventRules.Add(CreateEventRuleFromLogRule(rule));
            }

            if (rule.UseForHighlight && !string.IsNullOrWhiteSpace(rule.Keyword))
            {
                HighlightRules.Add(CreateHighlightRuleFromLogRule(rule));
            }
        }

        SelectedEventRule = EventRules.FirstOrDefault();
        SelectedHighlightRule = HighlightRules.FirstOrDefault();
    }

    private void RefreshVisibleLogFilterOptions(bool preserveSelection, bool applyFilter)
    {
        var wasPending = _visibleLogFilterSelection.HasPendingChanges;
        bool selectionChanged;
        _isRefreshingVisibleLogFilterOptions = true;
        try
        {
            foreach (var option in VisibleLogFilterOptions)
            {
                option.IsCheckedChanged -= OnVisibleLogFilterOptionCheckedChanged;
            }

            VisibleLogFilterOptions.Clear();

            foreach (var rule in LogRules.Where(IsRuleAvailableAsViewFilter))
            {
                var displayName = string.IsNullOrWhiteSpace(rule.Name)
                    ? rule.Keyword.Trim()
                    : rule.Name.Trim();
                var option = new VisibleLogFilterOption(
                    SerialTab is not null && rule.TabRuleId != Guid.Empty
                        ? VisibleLogFilterKey.ForTabRule(rule.TabRuleId)
                        : BuildViewFilterKey(rule),
                    displayName,
                    CreateHighlightRuleFromLogRule(rule));
                option.IsCheckedChanged += OnVisibleLogFilterOptionCheckedChanged;
                VisibleLogFilterOptions.Add(option);
            }

            var availableKeys = VisibleLogFilterOptions
                .Select(option => option.Key)
                .ToHashSet();
            selectionChanged = _visibleLogFilterSelection.RetainAvailable(
                availableKeys,
                preserveSelection);
            SynchronizeVisibleLogFilterDraft();
        }
        finally
        {
            _isRefreshingVisibleLogFilterOptions = false;
        }

        OnPropertyChanged(nameof(AvailableViewFilterCount));
        OnPropertyChanged(nameof(CurrentVisibleFilterText));
        OnPropertyChanged(nameof(CurrentVisibleFilterToolTip));
        NotifyPendingVisibleLogFilterStateChanged(wasPending);

        if (applyFilter && (_visibleLogFilterSelection.CurrentCount > 0 || selectionChanged))
        {
            _ = ApplyVisibleLogViewAsync(recordStatus: false);
        }
    }

    public void BeginVisibleLogFilterEdit()
    {
        var wasPending = _visibleLogFilterSelection.HasPendingChanges;
        _visibleLogFilterSelection.BeginEdit();
        SynchronizeVisibleLogFilterDraft();
        NotifyPendingVisibleLogFilterStateChanged(wasPending);
    }

    public void CancelVisibleLogFilterEdit()
    {
        var wasPending = _visibleLogFilterSelection.HasPendingChanges;
        _visibleLogFilterSelection.CancelDraft();
        SynchronizeVisibleLogFilterDraft();
        NotifyPendingVisibleLogFilterStateChanged(wasPending);
    }

    public async Task ApplyVisibleLogFilterEditAsync()
    {
        var wasPending = _visibleLogFilterSelection.HasPendingChanges;
        var selectedKeys = VisibleLogFilterOptions
            .Where(option => option.IsChecked)
            .Select(option => option.Key)
            .ToArray();

        _visibleLogFilterSelection.ReplaceDraft(selectedKeys);
        _visibleLogFilterSelection.ApplyDraft();
        SynchronizeVisibleLogFilterDraft();
        NotifyPendingVisibleLogFilterStateChanged(wasPending);
        await ApplyVisibleLogViewAsync(recordStatus: true);
    }

    private async Task ApplyVisibleLogViewAsync(bool recordStatus, string? presentationReason = null)
    {
        try
        {
            var selected = GetSelectedVisibleLogFilterOptions();
            SetVisibleLogRebuildReason(presentationReason ?? "visible log filter change");
            if (recordStatus)
            {
                SetStatus(UiText.Get("VisibleFilterApplyingStatus", "Applying filter to retained logs..."));
            }
            if (!await Log.SetViewAsync(selected.Select(option => option.Rule!),
                _currentUiSettings.ShowTimestampInLogView, _currentUiSettings.ShowRxTxDirectionPrefixInLogView,
                _currentUiSettings.TimestampDisplayFormat, _settingsValidationCancellation.Token))
            {
                return;
            }
            MarkSearchResultsStale();
            OnPropertyChanged(nameof(CurrentVisibleFilterText));
            OnPropertyChanged(nameof(CurrentVisibleFilterToolTip));
            if (presentationReason is not null) return;
            _lastVisibleFilterChangeTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
            _lastVisibleFilterError = string.Empty;
            OnPropertyChanged(nameof(LastVisibleFilterChangeTimeText));
            OnPropertyChanged(nameof(LastVisibleFilterError));
            OnPropertyChanged(nameof(AvailableViewFilterCount));
            SetFooter(CreateFooterStatus());
            if (recordStatus)
            {
                SetStatus(selected.Count == 0
                    ? UiText.Get(
                        "VisibleFilterAllStatus",
                        "Visible log filter: ALL. Showing all retained and incoming logs.")
                    : UiText.Format(
                        "VisibleFilterSelectedStatusFormat",
                        "Visible log filters (OR): {0}. Applied to all retained and incoming logs.",
                        string.Join(", ", selected.Select(option => option.DisplayName))));
            }

            RefreshStatusBar();
        }
        catch (Exception ex)
        {
            if (presentationReason is not null) RecordTimestampDisplayModeError($"Log display update failed: {ex.Message}");
            else RecordVisibleFilterError($"Visible log filter update failed: {ex.Message}");
        }
    }

    private void OnVisibleLogFilterOptionCheckedChanged(object? sender, EventArgs args)
    {
        if (_isRefreshingVisibleLogFilterOptions || sender is not VisibleLogFilterOption changedOption)
        {
            return;
        }

        _isRefreshingVisibleLogFilterOptions = true;
        try
        {
            if (changedOption.IsAll)
            {
                if (changedOption.IsChecked)
                {
                    foreach (var option in VisibleLogFilterOptions)
                    {
                        option.IsChecked = false;
                    }
                }
                else if (!VisibleLogFilterOptions.Any(option => option.IsChecked))
                {
                    AllVisibleLogFilterOption.IsChecked = true;
                }
            }
            else if (changedOption.IsChecked)
            {
                AllVisibleLogFilterOption.IsChecked = false;
            }
            else if (!VisibleLogFilterOptions.Any(option => option.IsChecked))
            {
                AllVisibleLogFilterOption.IsChecked = true;
            }
        }
        finally
        {
            _isRefreshingVisibleLogFilterOptions = false;
        }

        UpdatePendingVisibleLogFilterState();
    }

    private void SynchronizeVisibleLogFilterDraft()
    {
        var wasRefreshing = _isRefreshingVisibleLogFilterOptions;
        _isRefreshingVisibleLogFilterOptions = true;
        try
        {
            foreach (var option in VisibleLogFilterOptions)
            {
                option.IsChecked = _visibleLogFilterSelection.IsDraft(option.Key);
            }

            AllVisibleLogFilterOption.IsChecked = _visibleLogFilterSelection.DraftCount == 0;
        }
        finally
        {
            _isRefreshingVisibleLogFilterOptions = wasRefreshing;
        }

        UpdatePendingVisibleLogFilterState();
    }

    private void UpdatePendingVisibleLogFilterState()
    {
        var draftKeys = VisibleLogFilterOptions
            .Where(option => option.IsChecked)
            .Select(option => option.Key)
            .ToArray();
        var wasPending = _visibleLogFilterSelection.HasPendingChanges;
        _visibleLogFilterSelection.ReplaceDraft(draftKeys);
        OnPropertyChanged(nameof(PendingVisibleFilterSummaryText));
        if (wasPending != _visibleLogFilterSelection.HasPendingChanges)
        {
            OnPropertyChanged(nameof(HasPendingVisibleLogFilterChanges));
        }
    }

    private void NotifyPendingVisibleLogFilterStateChanged(bool previousValue)
    {
        if (previousValue != _visibleLogFilterSelection.HasPendingChanges)
        {
            OnPropertyChanged(nameof(HasPendingVisibleLogFilterChanges));
        }
    }

    private List<VisibleLogFilterOption> GetSelectedVisibleLogFilterOptions()
    {
        return VisibleLogFilterOptions
            .Where(option => _visibleLogFilterSelection.IsCurrent(option.Key))
            .ToList();
    }

    private void RecordVisibleFilterError(string message)
    {
        Interlocked.Increment(ref _visibleFilterErrorCount);
        _lastVisibleFilterError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(VisibleFilterErrorCount));
        OnPropertyChanged(nameof(LastVisibleFilterError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private bool IsRuleAvailableAsViewFilter(LogRule rule)
    {
        return rule.Enabled &&
            rule.Mode == ToLogRuleMode(SelectedRxDisplayMode) &&
            rule.UseAsViewFilter &&
            LogRuleValidation.TryValidatePattern(rule, out _);
    }

    internal static VisibleLogFilterKey BuildViewFilterKey(LogRule rule)
    {
        var name = string.IsNullOrWhiteSpace(rule.Name)
            ? rule.Keyword
            : rule.Name;
        var normalizedName = rule.CaseSensitive
            ? name.Trim()
            : name.Trim().ToUpperInvariant();
        var normalizedKeyword = rule.CaseSensitive || rule.UseRegex
            ? rule.Keyword
            : rule.Keyword.ToUpperInvariant();
        return new VisibleLogFilterKey(
            normalizedName,
            normalizedKeyword,
            rule.Mode,
            rule.MatchDirection,
            rule.CaseSensitive,
            rule.UseRegex);
    }

    private static bool IsInvalidHexLogRule(LogRule rule)
    {
        return rule.Mode == LogRuleMatchMode.Hex &&
            !LogRuleMatcher.TryParseHexPattern(rule.Keyword, out _, out _);
    }

    private static string GetHexRuleParseError(LogRule rule)
    {
        if (rule.Mode != LogRuleMatchMode.Hex)
        {
            return string.Empty;
        }

        return LogRuleMatcher.TryParseHexPattern(rule.Keyword, out _, out var error)
            ? string.Empty
            : error;
    }

    private static string FormatRuleName(LogRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.Name))
        {
            return rule.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(rule.Keyword)
            ? "(unnamed)"
            : rule.Keyword.Trim();
    }

    private void ApplySavedCommandChanges(string status)
    {
        TabGroup?.Publish(this, LibraryPart.Commands);
        RecordCommandEditStatus(status);
        NotifyCommandEditorStateChanged();
        NotifyCommandStates();
    }

    private void ApplyCommandSequenceChanges(string status)
    {
        TabGroup?.Publish(this, LibraryPart.Sequences);
        RefreshSelectedCommandSequenceStepNumbers();
        RecordSequenceStatus(status);
        NotifyCommandSequenceStateChanged();
        NotifyCommandStates();
    }

    private void RecordAutomaticRuleRerenderSuppressed()
    {
        Interlocked.Increment(ref _automaticRuleRerenderSuppressedCount);
        _lastRuleChangeLiveOnlyTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        OnPropertyChanged(nameof(AutomaticRuleRerenderSuppressedCount));
        OnPropertyChanged(nameof(LastRuleChangeLiveOnlyTimeText));
    }

    private string FormatRuleChangeStatus(string status)
    {
        Interlocked.Increment(ref _ruleChangesSinceClearCount);
        _lastRuleChangeLiveOnlyTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        OnPropertyChanged(nameof(RuleChangesSinceClearCount));
        OnPropertyChanged(nameof(LastRuleChangeLiveOnlyTimeText));

        return $"{status}. Events and highlights apply to new logs; view filters reapply to retained logs.";
    }

    private void RecordRuleEditStatus(string message)
    {
        _lastRuleEditStatus = message;
        _lastRuleEditError = string.Empty;
        OnPropertyChanged(nameof(LastRuleEditStatus));
        OnPropertyChanged(nameof(LastRuleEditError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordRuleEditError(string message)
    {
        Interlocked.Increment(ref _ruleEditErrorCount);
        _lastRuleEditError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(RuleEditErrorCount));
        OnPropertyChanged(nameof(LastRuleEditError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordRuleColorChangeError(string message)
    {
        var safeMessage = string.IsNullOrWhiteSpace(message)
            ? "Rule color change failed."
            : message.Trim();

        Interlocked.Increment(ref _ruleColorChangeErrorCount);
        _lastRuleColorChangeError = safeMessage;
        _lastBackgroundError = safeMessage;
        OnPropertyChanged(nameof(RuleColorChangeErrorCount));
        OnPropertyChanged(nameof(LastRuleColorChangeError));
        SetStatus(safeMessage);
        RefreshStatusBar();
    }

    private void RecordCommandEditStatus(string message)
    {
        _lastCommandEditStatus = message;
        _lastCommandEditError = string.Empty;
        OnPropertyChanged(nameof(LastCommandEditStatus));
        OnPropertyChanged(nameof(LastCommandEditError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordCommandEditError(string message)
    {
        Interlocked.Increment(ref _commandEditErrorCount);
        _lastCommandEditError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(CommandEditErrorCount));
        OnPropertyChanged(nameof(LastCommandEditError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordSequenceStatus(string message)
    {
        _lastSequenceActionStatus = message;
        _lastSequenceError = string.Empty;
        OnPropertyChanged(nameof(LastSequenceActionStatus));
        OnPropertyChanged(nameof(LastSequenceError));
        OnPropertyChanged(nameof(SequenceStatusText));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordSequenceError(string message)
    {
        Interlocked.Increment(ref _sequenceErrorCount);
        _lastSequenceError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(SequenceErrorCount));
        OnPropertyChanged(nameof(LastSequenceError));
        OnPropertyChanged(nameof(SequenceStatusText));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void NotifyRuleEditorStateChanged()
    {
        OnPropertyChanged(nameof(LogRuleEditorCount));
        OnPropertyChanged(nameof(EventRuleEditorCount));
        OnPropertyChanged(nameof(HighlightRuleEditorCount));
        OnPropertyChanged(nameof(ActiveEventLogRuleCount));
        OnPropertyChanged(nameof(ActiveHighlightRuleCount));
        OnPropertyChanged(nameof(ActiveViewFilterRuleCount));
        OnPropertyChanged(nameof(TerminalLogRuleCount));
        OnPropertyChanged(nameof(HexLogRuleCount));
        OnPropertyChanged(nameof(InvalidHexLogRuleCount));
        OnPropertyChanged(nameof(LastInvalidHexLogRuleName));
        OnPropertyChanged(nameof(LastInvalidHexLogRuleError));
        OnPropertyChanged(nameof(RuleMigrationResult));
        OnPropertyChanged(nameof(UnifiedLogRuleColorCount));
        OnPropertyChanged(nameof(InvalidRuleColorFallbackCount));
        OnPropertyChanged(nameof(AutomaticRuleRerenderSuppressedCount));
        OnPropertyChanged(nameof(LastRuleChangeLiveOnlyTimeText));
        OnPropertyChanged(nameof(RuleChangesSinceClearCount));
        OnPropertyChanged(nameof(HasSelectedLogRule));
        OnPropertyChanged(nameof(HasSelectedEventRule));
        OnPropertyChanged(nameof(HasSelectedHighlightRule));
        SetFooter(CreateFooterStatus());
        RefreshStatusBar();
    }

    private void NotifyCommandEditorStateChanged()
    {
        OnPropertyChanged(nameof(SavedCommandEditorCount));
        OnPropertyChanged(nameof(SavedCommandShortcuts));
        OnPropertyChanged(nameof(HasSelectedSavedCommand));
        RefreshStatusBar();
    }

    private void NotifyCommandSequenceStateChanged()
    {
        OnPropertyChanged(nameof(CommandSequenceCount));
        OnPropertyChanged(nameof(HasSelectedCommandSequence));
        OnPropertyChanged(nameof(HasSelectedCommandSequenceStep));
        OnPropertyChanged(nameof(SelectedCommandSequenceStepCount));
        OnPropertyChanged(nameof(SelectedCommandSequenceStepCountText));
        OnPropertyChanged(nameof(SelectedCommandSequenceEnabledStepCount));
        OnPropertyChanged(nameof(SelectedCommandSequenceName));
        OnPropertyChanged(nameof(SequenceStatusText));
        OnPropertyChanged(nameof(SequenceRuntimeStateText));
        OnPropertyChanged(nameof(SequenceCurrentStepDisplayText));
        OnPropertyChanged(nameof(SequenceCompletedStepsText));
        OnPropertyChanged(nameof(LastSequenceActionStatus));
        RunCommandSequenceCommand.NotifyCanExecuteChanged();
        StopCommandSequenceCommand.NotifyCanExecuteChanged();
        NotifySequenceDebugCommandStates();
        RefreshStatusBar();
    }

    private void RefreshSelectedCommandSequenceStepNumbers()
    {
        if (SelectedCommandSequence is null)
        {
            return;
        }

        for (var index = 0; index < SelectedCommandSequence.Steps.Count; index++)
        {
            SelectedCommandSequence.Steps[index].StepNumber = index + 1;
        }
    }

    private bool TryNormalizeLogRule(LogRule rule, out LogRule normalized, out string error, bool validatePattern = true)
    {
        normalized = new LogRule();
        error = string.Empty;

        if (validatePattern && !LogRuleValidation.TryValidatePattern(rule, out error))
        {
            return false;
        }

        normalized = CloneLogRule(rule);
        normalized.Keyword = normalized.Mode == LogRuleMatchMode.Hex ? normalized.Keyword.Trim() : normalized.Keyword;
        normalized.Name = string.IsNullOrWhiteSpace(normalized.Name)
            ? normalized.Keyword
            : normalized.Name.Trim();
        normalized.ForegroundColor = NormalizeHighlightColorName(normalized.ForegroundColor, out var foregroundFallback);
        normalized.BackgroundColor = NormalizeOptionalHighlightColorName(normalized.BackgroundColor, out var backgroundFallback);
        if (!Enum.IsDefined(normalized.Mode))
        {
            normalized.Mode = LogRuleMatchMode.Terminal;
        }

        if (!Enum.IsDefined(normalized.MatchDirection))
        {
            normalized.MatchDirection = HighlightMatchDirection.Both;
        }

        normalized.NotificationCooldownSeconds = RuleNotificationLimits.ClampCooldown(normalized.NotificationCooldownSeconds);
        normalized.TriggerSequenceName = string.IsNullOrWhiteSpace(normalized.TriggerSequenceName)
            ? null
            : normalized.TriggerSequenceName.Trim();
        if (!CommandSequenceTriggerPolicy.SupportsRxTrigger(normalized.MatchDirection))
        {
            normalized.TriggerSequenceName = null;
        }

        if (foregroundFallback || backgroundFallback)
        {
            Interlocked.Increment(ref _invalidRuleColorFallbackCount);
            OnPropertyChanged(nameof(InvalidRuleColorFallbackCount));
        }

        return true;
    }

    private string NormalizeHighlightColorName(string? colorName, out bool usedFallback)
    {
        usedFallback = false;
        if (string.IsNullOrWhiteSpace(colorName))
        {
            return "Default";
        }

        var trimmed = colorName.Trim();
        if (trimmed.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("(none)", StringComparison.OrdinalIgnoreCase))
        {
            return "Default";
        }

        if (trimmed.Equals("Grey", StringComparison.OrdinalIgnoreCase))
        {
            return "Gray";
        }

        foreach (var preset in HighlightColorPresets)
        {
            if (trimmed.Equals(preset, StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }

        usedFallback = true;
        return "Default";
    }

    private string? NormalizeOptionalHighlightColorName(string? colorName, out bool usedFallback)
    {
        usedFallback = false;
        if (string.IsNullOrWhiteSpace(colorName) ||
            colorName.Trim().Equals("None", StringComparison.OrdinalIgnoreCase) ||
            colorName.Trim().Equals("(none)", StringComparison.OrdinalIgnoreCase) ||
            colorName.Trim().Equals("Default", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalized = NormalizeHighlightColorName(colorName, out usedFallback);
        return normalized.Equals("Default", StringComparison.OrdinalIgnoreCase)
            ? null
            : normalized;
    }

    private static string NormalizeRuleColorForCount(string? colorName)
    {
        if (string.IsNullOrWhiteSpace(colorName))
        {
            return "Default";
        }

        var trimmed = colorName.Trim();
        return trimmed.Equals("Grey", StringComparison.OrdinalIgnoreCase)
            ? "Gray"
            : trimmed;
    }

    private static bool TryNormalizeEventRule(EventRule rule, out EventRule normalized, out string error)
    {
        normalized = new EventRule();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rule.Keyword))
        {
            error = "Event rule keyword is required.";
            return false;
        }

        normalized = CloneEventRule(rule);
        normalized.Keyword = normalized.Mode == LogRuleMatchMode.Hex ? normalized.Keyword.Trim() : normalized.Keyword;
        normalized.Name = string.IsNullOrWhiteSpace(normalized.Name)
            ? normalized.Keyword
            : normalized.Name.Trim();
        if (!Enum.IsDefined(normalized.Mode))
        {
            normalized.Mode = LogRuleMatchMode.Terminal;
        }

        if (!Enum.IsDefined(normalized.MatchDirection))
        {
            normalized.MatchDirection = EventMatchDirection.RxOnly;
        }

        normalized.NotificationCooldownSeconds = RuleNotificationLimits.ClampCooldown(normalized.NotificationCooldownSeconds);

        return true;
    }

    private static bool TryNormalizeHighlightRule(HighlightRule rule, out HighlightRule normalized, out string error)
    {
        normalized = new HighlightRule();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rule.Keyword))
        {
            error = "Highlight rule keyword is required.";
            return false;
        }

        normalized = CloneHighlightRule(rule);
        normalized.Keyword = normalized.Mode == LogRuleMatchMode.Hex ? normalized.Keyword.Trim() : normalized.Keyword;
        normalized.Name = string.IsNullOrWhiteSpace(normalized.Name)
            ? normalized.Keyword
            : normalized.Name.Trim();
        normalized.ForegroundColor = string.IsNullOrWhiteSpace(normalized.ForegroundColor)
            ? "Default"
            : normalized.ForegroundColor.Trim();
        normalized.BackgroundColor = string.IsNullOrWhiteSpace(normalized.BackgroundColor)
            ? null
            : normalized.BackgroundColor.Trim();
        if (!Enum.IsDefined(normalized.Mode))
        {
            normalized.Mode = LogRuleMatchMode.Terminal;
        }

        if (!Enum.IsDefined(normalized.MatchDirection))
        {
            normalized.MatchDirection = HighlightMatchDirection.Both;
        }

        return true;
    }

    internal static bool TryNormalizeSavedCommand(TxCommand command, out TxCommand normalized, out string error)
    {
        normalized = new TxCommand();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(command.Name))
        {
            error = "Saved command name is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(command.CommandText))
        {
            error = "Saved command text is required.";
            return false;
        }

        if (command.TxMode is not (null or TxSendMode.Terminal or TxSendMode.Hex))
        {
            error = "Invalid quick command TX mode.";
            return false;
        }
        if (command.UseVariables)
        {
            if (!QuickCommandTemplate.TryParse(command.CommandText, command.TxMode ?? TxSendMode.Terminal,
                    out _, out var reason))
            {
                error = $"Invalid quick command template: {reason}.";
                return false;
            }
        }
        else if (command.TxMode == TxSendMode.Hex && !HexPayloadParser.TryParse(command.CommandText, out _, out error)) return false;
        normalized = CloneTxCommand(command);
        normalized.Group = string.IsNullOrWhiteSpace(command.Group) ? null : command.Group.Trim();
        if (normalized.TxMode == TxSendMode.Hex) normalized.LineEndingMode = TxLineEndingMode.None;
        normalized.Name = normalized.Name.Trim();
        if (!TryNormalizeSavedCommandShortcut(normalized.OptionalShortcut, out var normalizedShortcut, out var shortcutError))
        {
            error = shortcutError;
            return false;
        }

        normalized.OptionalShortcut = normalizedShortcut;
        return true;
    }

    private static bool TryNormalizeCommandSequence(CommandSequence sequence, out CommandSequence normalized, out string error)
    {
        normalized = new CommandSequence();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(sequence.Name))
        {
            error = "Sequence name is required.";
            return false;
        }

        normalized.Name = sequence.Name.Trim();
        normalized.RepeatCount = sequence.RepeatCount;
        if (normalized.RepeatCount is < CommandSequence.MinRepeatCount or > CommandSequence.MaxRepeatCount)
        {
            error = $"Sequence repeat count must be between {CommandSequence.MinRepeatCount:N0} and {CommandSequence.MaxRepeatCount:N0}.";
            return false;
        }

        for (var index = 0; index < sequence.Steps.Count; index++)
        {
            if (!TryNormalizeCommandSequenceStep(
                    sequence.Steps[index],
                    out var normalizedStep,
                    out error))
            {
                error = $"Sequence step {index + 1}: {error}";
                return false;
            }

            normalized.Steps.Add(normalizedStep);
        }

        return true;
    }

    private static bool TryNormalizeCommandSequenceStep(
        CommandSequenceStep step,
        out CommandSequenceStep normalized,
        out string error)
    {
        normalized = new CommandSequenceStep();
        error = string.Empty;
        if (!Enum.IsDefined(step.Kind)) { error = "Invalid sequence step kind."; return false; }

        if (string.IsNullOrEmpty(step.CommandText) || (step.Kind == CommandSequenceStepKind.Tx && !step.TxMode.HasValue && string.IsNullOrWhiteSpace(step.CommandText)))
        {
            error = "Sequence step command text is required.";
            return false;
        }

        const int maxDelayMs = SerialMonitor.Core.Sequences.SequenceRunStep.MaxDelayMs;
        if (step.DelayAfterMs is < 0 or > maxDelayMs || step.DelayAfterMatchMs is < 0 or > maxDelayMs)
        {
            error = $"Sequence step delays must be between 0 and {maxDelayMs:N0} ms.";
            return false;
        }
        if (step.DelayAfterMatchMs.HasValue && step.Kind != CommandSequenceStepKind.RxCheck)
        {
            error = "Only RX Check supports a post-match delay.";
            return false;
        }

        if (step.LineEndingMode.HasValue && !Enum.IsDefined(step.LineEndingMode.Value))
        {
            error = "Sequence step line ending is invalid.";
            return false;
        }

        if (step.TxMode.HasValue && step.TxMode is not (TxSendMode.Terminal or TxSendMode.Hex))
        {
            error = "Sequence step TX mode must be Global, Terminal or Hex.";
            return false;
        }
        if (step.CaptureMs is < 0 or > 60000)
        {
            error = "Sequence step automation capture duration must be between 0 and 60,000 ms.";
            return false;
        }
        if (step.Expect is not null)
        {
            try { _ = AutomationSequenceMatcher.PatternBytes(step.Expect, Encoding.UTF8); }
            catch (AutomationException ex) { error = ex.Message; return false; }
        }
        try { step.ResponseCheck?.Validate(); }
        catch (ArgumentException ex) { error = ex.Message; return false; }

        normalized = CloneCommandSequenceStep(step);
        if (normalized.Kind == CommandSequenceStepKind.Tx && normalized.TxMode is null) normalized.CommandText = normalized.CommandText.Trim();
        normalized.Name = string.IsNullOrWhiteSpace(normalized.Name) ? null : normalized.Name.Trim();
        normalized.Comment = string.IsNullOrWhiteSpace(normalized.Comment) ? null : normalized.Comment.Trim();
        return true;
    }

    private static bool TryValidateSequenceTransmitSteps(
        IEnumerable<CommandSequenceStep> steps,
        TxSendMode defaultMode,
        out string error)
    {
        var index = 0;
        foreach (var step in steps)
        {
            index++;
            if (SingleLineCommandText.IsMultilineTerminalTx(step, defaultMode))
            {
                error = $"step {(step.StepNumber > 0 ? step.StepNumber : index)}: TX contains embedded line breaks. Edit it as one line or split it into separate TX steps; use Line ending for the terminator.";
                return false;
            }
            if (step.Kind == CommandSequenceStepKind.RxCheck || (step.TxMode ?? defaultMode) != TxSendMode.Hex) continue;
            if (!HexPayloadParser.TryParse(step.CommandText, out _, out var parseError))
            {
                error = $"step {(step.StepNumber > 0 ? step.StepNumber : index)} ({step.DisplayName}): {parseError}";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    public static bool TryNormalizeSavedCommandShortcut(string? shortcutText, out string? normalizedShortcut, out string error)
    {
        normalizedShortcut = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(shortcutText))
        {
            return true;
        }

        if (ShortcutReservations.Find(shortcutText) is { } reservation)
        {
            error = $"Shortcut {shortcutText.Trim()} is reserved for {reservation.Action}. Choose another key.";
            return false;
        }

        if (!shortcutText.Contains('+'))
        {
            if (SavedCommandShortcut.TryNormalizeSingleKey(shortcutText.Trim(), out normalizedShortcut)) return true;
            error = "Use a single key (for example F1, A or 1), Ctrl+digit or Alt+letter/digit. Esc is reserved for cancel.";
            return false;
        }

        var parts = shortcutText
            .Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            error = "Use a single key (for example F1), Ctrl+digit or Alt+letter/digit.";
            return false;
        }

        var modifier = parts[0];
        var key = parts[1];
        if (key.Length != 1 || !char.IsAsciiLetterOrDigit(key[0]))
        {
            error = "Shortcut key must be a single letter or digit.";
            return false;
        }

        if (string.Equals(modifier, "Ctrl", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modifier, "Control", StringComparison.OrdinalIgnoreCase))
        {
            if (!char.IsAsciiDigit(key[0]))
            {
                error = "Ctrl shortcuts currently support digits only. Use Alt+letter for letter shortcuts.";
                return false;
            }

            normalizedShortcut = $"Ctrl+{char.ToUpperInvariant(key[0])}";
            return true;
        }

        if (string.Equals(modifier, "Alt", StringComparison.OrdinalIgnoreCase))
        {
            normalizedShortcut = $"Alt+{char.ToUpperInvariant(key[0])}";
            return true;
        }

        error = "Shortcut modifier must be Ctrl or Alt.";
        return false;
    }

    public void RecordXtermAppendSuccess(int appendedLineCount)
    {
        RecordXtermAppendSuccess(appendedLineCount, 0);
    }

    public void RecordXtermAppendSuccess(int appendedLineCount, int appendedCharacterCount)
    {
        if (appendedLineCount <= 0 && appendedCharacterCount <= 0)
        {
            return;
        }

        Interlocked.Add(ref _xtermAppendedLineCount, Math.Max(0, appendedLineCount));
        Interlocked.Increment(ref _xtermAppendBatchCount);
        Volatile.Write(ref _lastXtermAppendLineCount, Math.Max(0, appendedLineCount));
        Volatile.Write(ref _lastXtermAppendCharacterCount, Math.Max(0, appendedCharacterCount));
        UpdateMax(ref _maxXtermAppendLineCount, appendedLineCount);
        UpdateMax(ref _maxXtermAppendCharacterCount, appendedCharacterCount);
    }

    public void RecordXtermAppendDuration(TimeSpan duration)
    {
        var durationMs = Math.Max(0, (long)Math.Round(duration.TotalMilliseconds));
        Interlocked.Exchange(ref _lastXtermAppendDurationMs, durationMs);
        UpdateMax(ref _maxXtermAppendDurationMs, durationMs);
    }

    internal void RecordLateXtermFrame(int delayMs)
    {
        LateXtermFrameCount++;
        _maxLateXtermFrameMs = Math.Max(_maxLateXtermFrameMs, delayMs);
    }

    public void RecordXtermAppendQueued(int characterCount)
    {
        if (characterCount <= 0)
        {
            return;
        }

        var pending = Interlocked.Add(ref _xtermPendingCharacterCount, characterCount);
        UpdateMax(ref _maxXtermPendingCharacterCount, pending);
    }

    public void RecordXtermAppendDequeued(int characterCount)
    {
        if (characterCount <= 0)
        {
            return;
        }

        var pending = Interlocked.Add(ref _xtermPendingCharacterCount, -characterCount);
        if (pending < 0)
        {
            Interlocked.Exchange(ref _xtermPendingCharacterCount, 0);
        }

    }

    public void RecordWindowMinimizeState(bool isMinimized)
    {
        if (_isWindowMinimized == isMinimized)
        {
            return;
        }

        _isWindowMinimized = isMinimized;
        if (isMinimized)
        {
            _lastWindowMinimizeTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
            SetStatus("Window minimized; xterm visual rendering suspended.");
        }
        else
        {
            _lastWindowRestoreTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
            SetStatus("Window restored; xterm visual append resume queued.");
        }

        OnPropertyChanged(nameof(IsWindowMinimized));
        OnPropertyChanged(nameof(LastWindowMinimizeTimeText));
        OnPropertyChanged(nameof(LastWindowRestoreTimeText));
        RefreshStatusBar();
    }

    public void SetVisualAppendSuspendedForMinimize(bool suspended)
    {
        if (_isVisualAppendSuspendedForMinimize == suspended)
        {
            return;
        }

        _isVisualAppendSuspendedForMinimize = suspended;
        _logBatchDispatcher.IsBackground = suspended;
        OnPropertyChanged(nameof(IsVisualAppendSuspendedForMinimize));
        OnPropertyChanged(nameof(RenderingStateText));
        RefreshStatusBar();
    }

    public void SetXtermNeedsFullRerenderAfterRestore(bool needed)
    {
        if (_xtermNeedsFullRerenderAfterRestore == needed)
        {
            return;
        }

        _xtermNeedsFullRerenderAfterRestore = needed;
        OnPropertyChanged(nameof(XtermNeedsFullRerenderAfterRestore));
        RefreshStatusBar();
    }

    public void RecordMinimizedVisualAppendCoalesced(int lineCount, int characterCount)
    {
        if (lineCount > 0)
        {
            var totalLines = Interlocked.Add(ref _minimizedVisualCoalescedLineCount, lineCount);
            UpdateMax(ref _maxMinimizedVisualCoalescedLineCount, totalLines);
        }

        if (characterCount > 0)
        {
            var totalChars = Interlocked.Add(ref _minimizedVisualCoalescedCharacterCount, characterCount);
            UpdateMax(ref _maxMinimizedVisualCoalescedCharacterCount, totalChars);
        }
    }

    public void RecordSuspendedXtermQueueState(int lineCount, long characterCount)
    {
        Volatile.Write(ref _suspendedXtermPendingLineCount, Math.Max(0, lineCount));
        Interlocked.Exchange(ref _suspendedXtermPendingCharacterCount, Math.Max(0, characterCount));
    }

    public void RecordSuspendedXtermQueueCollapsed(string reason)
    {
        Interlocked.Increment(ref _suspendedXtermQueueCollapseCount);
        _lastSuspendedXtermQueueCollapseReason = string.IsNullOrWhiteSpace(reason)
            ? "suspended xterm queue exceeded its bound"
            : reason.Trim();
    }

    public void RecordRestoreRenderStarted()
    {
        RecordRestoreRenderStarted(
            "full re-render",
            pendingLineCount: Log.CurrentVisibleLineCount,
            lastRenderedSequenceId: LastRenderedSequenceId,
            pendingDeltaLineCount: Math.Max(0, Log.DisplayedLineCount - LastRenderedSequenceId));
    }

    public void RecordRestoreRenderStarted(
        string mode,
        int pendingLineCount,
        long lastRenderedSequenceId,
        long pendingDeltaLineCount)
    {
        _restoreRenderStartedTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        _restoreRenderCompletedTimeText = "(pending)";
        _restoreRenderDurationText = "(pending)";
        Volatile.Write(ref _restoreRenderedLineCount, 0);
        _lastRestoreRenderMode = string.IsNullOrWhiteSpace(mode) ? "delta append" : mode.Trim();
        Interlocked.Exchange(ref _lastRenderedSequenceId, Math.Max(0, lastRenderedSequenceId));
        Interlocked.Exchange(ref _pendingVisualDeltaLineCount, Math.Max(0, pendingDeltaLineCount));
        OnPropertyChanged(nameof(RestoreRenderStartedTimeText));
        OnPropertyChanged(nameof(RestoreRenderCompletedTimeText));
        OnPropertyChanged(nameof(RestoreRenderDurationText));
        OnPropertyChanged(nameof(RestoreRenderedLineCount));
        OnPropertyChanged(nameof(LastRestoreRenderMode));
        OnPropertyChanged(nameof(LastRenderedSequenceId));
        OnPropertyChanged(nameof(PendingVisualDeltaLineCount));
        SetStatus(_lastRestoreRenderMode.Contains("delta", StringComparison.OrdinalIgnoreCase)
            ? $"Catching up xterm visual logs: {pendingLineCount:N0} lines."
            : "Redrawing xterm from retained visible buffer.");
        RefreshStatusBar();
    }

    public void RecordFullXtermRerenderRequested(string reason)
    {
        Interlocked.Increment(ref _fullXtermRerenderRequestCount);
        OnPropertyChanged(nameof(FullXtermRerenderRequestCount));
        RefreshStatusBar();
    }

    public void RecordFullXtermRerenderCoalesced(string reason)
    {
        Interlocked.Increment(ref _fullXtermRerenderCoalescedCount);
        OnPropertyChanged(nameof(FullXtermRerenderCoalescedCount));
        RefreshStatusBar();
    }

    public void RecordFullXtermRerenderCanceled(string reason, string error)
    {
        Interlocked.Increment(ref _fullXtermRerenderCanceledCount);
        _lastFullXtermRerenderReason = string.IsNullOrWhiteSpace(reason) ? "full re-render" : reason.Trim();
        _lastFullXtermRerenderError = string.IsNullOrWhiteSpace(error) ? "canceled" : error.Trim();
        OnPropertyChanged(nameof(FullXtermRerenderCanceledCount));
        OnPropertyChanged(nameof(LastFullXtermRerenderReason));
        OnPropertyChanged(nameof(LastFullXtermRerenderError));
        RefreshStatusBar();
    }

    public void RecordFullXtermRerenderStarted(string reason, long generation)
    {
        _isFullXtermRerenderInProgress = true;
        _lastFullXtermRerenderReason = string.IsNullOrWhiteSpace(reason) ? "full re-render" : reason.Trim();
        _lastFullXtermFinalScrollAction = "(pending)";
        _lastFullXtermScrollRestoreAttempted = false;
        _lastFullXtermRerenderError = string.Empty;
        Interlocked.Exchange(ref _lastFullXtermRerenderGeneration, generation);
        Volatile.Write(ref _lastFullXtermClearCount, 0);
        Volatile.Write(ref _lastFullXtermVisibilityToggleCount, 0);
        OnPropertyChanged(nameof(IsFullXtermRerenderInProgress));
        OnPropertyChanged(nameof(LastFullXtermRerenderReason));
        OnPropertyChanged(nameof(LastFullXtermFinalScrollAction));
        OnPropertyChanged(nameof(LastFullXtermScrollRestoreAttempted));
        OnPropertyChanged(nameof(LastFullXtermRerenderError));
        OnPropertyChanged(nameof(LastFullXtermRerenderGeneration));
        OnPropertyChanged(nameof(LastFullXtermClearCount));
        OnPropertyChanged(nameof(LastFullXtermVisibilityToggleCount));
        RefreshStatusBar();
    }

    public void RecordFullXtermRerenderCompleted(
        int renderedLineCount,
        TimeSpan duration,
        bool scrollRestoreAttempted,
        string finalScrollAction,
        int suppressedIntermediateAutoScrollCount,
        long generation,
        int clearCount,
        int visibilityToggleCount)
    {
        _isFullXtermRerenderInProgress = false;
        Volatile.Write(ref _lastFullXtermRerenderLineCount, Math.Max(0, renderedLineCount));
        _lastFullXtermRerenderDurationText = $"{duration.TotalMilliseconds:0} ms";
        _lastFullXtermScrollRestoreAttempted = scrollRestoreAttempted;
        _lastFullXtermFinalScrollAction = string.IsNullOrWhiteSpace(finalScrollAction)
            ? "unchanged"
            : finalScrollAction.Trim();
        _lastFullXtermRerenderError = string.Empty;
        Interlocked.Exchange(ref _lastFullXtermRerenderGeneration, generation);
        Volatile.Write(ref _lastFullXtermClearCount, Math.Max(0, clearCount));
        Volatile.Write(ref _lastFullXtermVisibilityToggleCount, Math.Max(0, visibilityToggleCount));
        if (suppressedIntermediateAutoScrollCount > 0)
        {
            Interlocked.Add(ref _suppressedIntermediateAutoScrollCount, suppressedIntermediateAutoScrollCount);
        }

        OnPropertyChanged(nameof(IsFullXtermRerenderInProgress));
        OnPropertyChanged(nameof(LastFullXtermRerenderLineCount));
        OnPropertyChanged(nameof(LastFullXtermRerenderDurationText));
        OnPropertyChanged(nameof(LastFullXtermScrollRestoreAttempted));
        OnPropertyChanged(nameof(LastFullXtermFinalScrollAction));
        OnPropertyChanged(nameof(SuppressedIntermediateAutoScrollCount));
        OnPropertyChanged(nameof(LastFullXtermRerenderError));
        OnPropertyChanged(nameof(LastFullXtermRerenderGeneration));
        OnPropertyChanged(nameof(LastFullXtermClearCount));
        OnPropertyChanged(nameof(LastFullXtermVisibilityToggleCount));
        RefreshStatusBar();
    }

    public void RecordFullXtermRerenderEndedAfterError(
        string finalScrollAction,
        string error,
        long generation,
        bool canceled = false)
    {
        _isFullXtermRerenderInProgress = false;
        _lastFullXtermFinalScrollAction = string.IsNullOrWhiteSpace(finalScrollAction)
            ? "error"
            : finalScrollAction.Trim();
        _lastFullXtermRerenderError = string.IsNullOrWhiteSpace(error) ? "error" : error.Trim();
        if (generation > 0)
        {
            Interlocked.Exchange(ref _lastFullXtermRerenderGeneration, generation);
        }

        if (canceled)
        {
            Interlocked.Increment(ref _fullXtermRerenderCanceledCount);
        }

        OnPropertyChanged(nameof(IsFullXtermRerenderInProgress));
        OnPropertyChanged(nameof(LastFullXtermFinalScrollAction));
        OnPropertyChanged(nameof(LastFullXtermRerenderError));
        OnPropertyChanged(nameof(LastFullXtermRerenderGeneration));
        OnPropertyChanged(nameof(FullXtermRerenderCanceledCount));
        RefreshStatusBar();
    }

    public void RecordRestoreRenderCompleted(int renderedLineCount, TimeSpan duration)
    {
        RecordRestoreRenderCompleted(renderedLineCount, duration, _lastRestoreRenderMode);
    }

    public void RecordRestoreRenderCompleted(int renderedLineCount, TimeSpan duration, string mode)
    {
        _restoreRenderCompletedTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        _restoreRenderDurationText = $"{duration.TotalMilliseconds:0} ms";
        _lastRestoreRenderMode = string.IsNullOrWhiteSpace(mode) ? _lastRestoreRenderMode : mode.Trim();
        Volatile.Write(ref _restoreRenderedLineCount, Math.Max(0, renderedLineCount));
        Interlocked.Exchange(ref _pendingVisualDeltaLineCount, Math.Max(0, Log.DisplayedLineCount - LastRenderedSequenceId));
        Interlocked.Exchange(ref _minimizedVisualCoalescedLineCount, 0);
        Interlocked.Exchange(ref _minimizedVisualCoalescedCharacterCount, 0);
        OnPropertyChanged(nameof(RestoreRenderCompletedTimeText));
        OnPropertyChanged(nameof(RestoreRenderDurationText));
        OnPropertyChanged(nameof(RestoreRenderedLineCount));
        OnPropertyChanged(nameof(LastRestoreRenderMode));
        OnPropertyChanged(nameof(PendingVisualDeltaLineCount));
        OnPropertyChanged(nameof(MinimizedVisualCoalescedLineCount));
        OnPropertyChanged(nameof(MinimizedVisualCoalescedCharacterCount));
        SetStatus(_lastRestoreRenderMode.Contains("delta", StringComparison.OrdinalIgnoreCase)
            ? $"xterm visual catch-up complete: {renderedLineCount:N0} lines."
            : $"xterm redraw complete: {renderedLineCount:N0} lines.");
        RefreshStatusBar();
    }

    public void RecordRestoreFullRerenderSuppressed(string reason)
    {
        Interlocked.Increment(ref _restoreFullRerenderSuppressedCount);
        _lastRestoreRenderMode = "delta append";
        OnPropertyChanged(nameof(RestoreFullRerenderSuppressedCount));
        OnPropertyChanged(nameof(LastRestoreRenderMode));
        RefreshStatusBar();
    }

    public void RecordWindowActivationRerenderSuppressed()
    {
        Interlocked.Increment(ref _windowActivationRerenderSuppressedCount);
        OnPropertyChanged(nameof(WindowActivationRerenderSuppressedCount));
    }

    public void RecordRenderedSequenceState(long lastRenderedSequenceId, long pendingDeltaLineCount)
    {
        Interlocked.Exchange(ref _lastRenderedSequenceId, Math.Max(0, lastRenderedSequenceId));
        Interlocked.Exchange(ref _pendingVisualDeltaLineCount, Math.Max(0, pendingDeltaLineCount));
    }

    private static void UpdateMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }

    private static void UpdateMax(ref long target, long value)
    {
        var current = Interlocked.Read(ref target);
        while (value > current)
        {
            var previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }

    public void RecordXtermAppendError(string message)
    {
        Interlocked.Increment(ref _xtermAppendErrorCount);
        _lastXtermAppendError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(XtermAppendErrorCount));
        OnPropertyChanged(nameof(LastXtermAppendError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordXtermFontLoadWarning(string message)
    {
        Interlocked.Increment(ref _xtermFontLoadWarningCount);
        _lastXtermFontLoadWarning = message;
        OnPropertyChanged(nameof(XtermFontLoadWarningCount));
        OnPropertyChanged(nameof(LastXtermFontLoadWarning));
        RefreshStatusBar();
    }

    public void RecordXtermCopySuccess(int copiedCharacterCount)
    {
        Interlocked.Increment(ref _xtermCopyRequestCount);
        Interlocked.Add(ref _xtermCopiedCharacterCount, Math.Max(0, copiedCharacterCount));
        _lastXtermCopyError = string.Empty;
        OnPropertyChanged(nameof(XtermCopyRequestCount));
        OnPropertyChanged(nameof(XtermCopiedCharacterCount));
        OnPropertyChanged(nameof(LastXtermCopyError));
        RefreshStatusBar();
    }

    public void RecordXtermCopyError(string message)
    {
        Interlocked.Increment(ref _xtermCopyRequestCount);
        Interlocked.Increment(ref _xtermCopyErrorCount);
        _lastXtermCopyError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(XtermCopyRequestCount));
        OnPropertyChanged(nameof(XtermCopyErrorCount));
        OnPropertyChanged(nameof(LastXtermCopyError));
        SetStatus(message);
        RefreshStatusBar();
    }

    public void RecordXtermSearchRequested()
    {
        Interlocked.Increment(ref _xtermSearchRequestCount);
        OnPropertyChanged(nameof(XtermSearchRequestCount));
        RefreshStatusBar();
    }

    public void RecordXtermSearchResult(bool found, long durationMs)
    {
        Interlocked.Exchange(ref _lastXtermSearchDurationMs, Math.Max(0, durationMs));
        if (!found)
        {
            RecordXtermSearchError(
                "Could not locate the search result in the terminal. Press Enter or Refresh to update results.");
            return;
        }

        Interlocked.Increment(ref _xtermSearchHitCount);
        _lastXtermSearchError = string.Empty;
        _lastSearchError = string.Empty;
        OnPropertyChanged(nameof(XtermSearchHitCount));
        OnPropertyChanged(nameof(LastXtermSearchError));
        OnPropertyChanged(nameof(LastSearchError));
        RefreshStatusBar();
    }

    public void RecordXtermSearchError(string message)
    {
        Interlocked.Increment(ref _xtermSearchErrorCount);
        Interlocked.Increment(ref _searchErrorCount);
        _lastXtermSearchError = message;
        _lastSearchError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(XtermSearchErrorCount));
        OnPropertyChanged(nameof(LastXtermSearchError));
        OnPropertyChanged(nameof(SearchErrorCount));
        OnPropertyChanged(nameof(LastSearchError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordSearchShortcutAction(string action, string source)
    {
        _lastSearchShortcutAction = string.IsNullOrWhiteSpace(action)
            ? "Search shortcut"
            : action.Trim();
        _lastSearchShortcutSource = string.IsNullOrWhiteSpace(source)
            ? "(unknown)"
            : source.Trim();
        _lastSearchShortcutTime = DateTimeOffset.Now;
        _lastSearchShortcutError = string.Empty;
        OnPropertyChanged(nameof(LastSearchShortcutAction));
        OnPropertyChanged(nameof(LastSearchShortcutSource));
        OnPropertyChanged(nameof(LastSearchShortcutTimeText));
        OnPropertyChanged(nameof(LastSearchShortcutError));
        RefreshStatusBar();
    }

    private void RecordSearchShortcutError(string message, string source)
    {
        Interlocked.Increment(ref _searchShortcutErrorCount);
        _lastSearchShortcutAction = "Search shortcut error";
        _lastSearchShortcutSource = string.IsNullOrWhiteSpace(source)
            ? "(unknown)"
            : source.Trim();
        _lastSearchShortcutTime = DateTimeOffset.Now;
        _lastSearchShortcutError = string.IsNullOrWhiteSpace(message)
            ? "Search shortcut failed."
            : message.Trim();
        _lastBackgroundError = _lastSearchShortcutError;
        OnPropertyChanged(nameof(LastSearchShortcutAction));
        OnPropertyChanged(nameof(LastSearchShortcutSource));
        OnPropertyChanged(nameof(LastSearchShortcutTimeText));
        OnPropertyChanged(nameof(SearchShortcutErrorCount));
        OnPropertyChanged(nameof(LastSearchShortcutError));
        SetStatus(_lastSearchShortcutError);
        RefreshStatusBar();
    }

    public void SetXtermReady(bool isReady)
    {
        IsXtermReady = isReady;
        RefreshStatusBar();
    }

    private void RecordTxSuccess(
        string commandText,
        TxSendMode mode,
        string rawInput,
        int byteCount,
        string hexParseError)
    {
        Interlocked.Increment(ref _sentCommandCount);
        _lastSentCommandText = commandText;
        RecordTxAttemptDiagnostics(mode, rawInput, byteCount, hexParseError);
        _lastSentCommandTime = DateTimeOffset.Now;
        _lastTxError = string.Empty;
        OnPropertyChanged(nameof(SentCommandCount));
        OnPropertyChanged(nameof(LastSentCommandText));
        OnPropertyChanged(nameof(LastSentCommandTimeText));
        OnPropertyChanged(nameof(LastTxError));
        SetStatus(mode == TxSendMode.Hex
            ? $"Sent HEX TX: {byteCount:N0} bytes"
            : $"Sent TX command: {commandText}");
        RefreshStatusBar();
    }

    private void RecordTxAttemptDiagnostics(
        TxSendMode mode,
        string rawInput,
        int byteCount,
        string hexParseError)
    {
        _lastTxMode = mode;
        _lastTxRawInput = rawInput;
        _lastTxByteCount = Math.Max(0, byteCount);
        _lastTxHexParseError = hexParseError;
        OnPropertyChanged(nameof(LastTxMode));
        OnPropertyChanged(nameof(LastTxRawInput));
        OnPropertyChanged(nameof(LastTxByteCount));
        OnPropertyChanged(nameof(LastTxHexParseError));
    }

    private void RecordTxError(string message)
    {
        Interlocked.Increment(ref _txErrorCount);
        _lastTxError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(TxErrorCount));
        OnPropertyChanged(nameof(LastTxError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordMarkerSuccess(string markerText, string action, DateTimeOffset insertedAt)
    {
        Interlocked.Increment(ref _markerCount);
        _lastMarkerText = markerText;
        _lastMarkerAction = string.IsNullOrWhiteSpace(action) ? "Marker inserted" : action.Trim();
        _lastMarkerTime = insertedAt;
        _lastMarkerError = string.Empty;
        OnPropertyChanged(nameof(MarkerCount));
        OnPropertyChanged(nameof(LastMarkerText));
        OnPropertyChanged(nameof(LastMarkerAction));
        OnPropertyChanged(nameof(LastMarkerTimeText));
        OnPropertyChanged(nameof(LastMarkerError));
        SetStatus($"{_lastMarkerAction}: {markerText}");
        RefreshStatusBar();
    }

    public void RecordMarkerError(string message)
    {
        Interlocked.Increment(ref _markerInsertErrorCount);
        _lastMarkerError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(MarkerInsertErrorCount));
        OnPropertyChanged(nameof(LastMarkerError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordSessionAction(string message)
    {
        _lastSessionAction = message;
        _lastSessionError = string.Empty;
        OnPropertyChanged(nameof(CurrentSessionName));
        OnPropertyChanged(nameof(CurrentSessionDisplayText));
        OnPropertyChanged(nameof(SessionStartedTimeText));
        OnPropertyChanged(nameof(LastSessionAction));
        OnPropertyChanged(nameof(LastSessionError));
        OnPropertyChanged(nameof(ActiveLogFileName));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordSessionError(string message)
    {
        Interlocked.Increment(ref _sessionErrorCount);
        _lastSessionError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(SessionErrorCount));
        OnPropertyChanged(nameof(LastSessionError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private async Task ToggleLogRenderingPauseAsync()
    {
        if (IsViewFullyPaused)
        {
            ResumeLiveView();
            return;
        }

        lock (_viewPauseGate)
        {
            if (!_viewPause.BeginPause())
            {
                return;
            }
        }

        UpdateLogRenderingPauseState("Pausing view: finishing records accepted before the pause boundary");

        try
        {
            using var timeout = new CancellationTokenSource(ViewPauseDrainTimeout);
            if (!await DrainAcceptedViewWorkAsync(timeout.Token))
            {
                AbortViewPause("xterm drain did not complete");
                return;
            }

            lock (_viewPauseGate)
            {
                _viewPause.CompletePause();
            }

            UpdateLogRenderingPauseState("View paused: incoming records are omitted from the display");
        }
        catch (OperationCanceledException)
        {
            AbortViewPause($"drain timed out after {ViewPauseDrainTimeout.TotalSeconds:0} seconds");
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainViewModel.ToggleLogRenderingPauseAsync", ex);
            AbortViewPause($"drain failed: {ex.Message}");
        }
    }

    private void ResumeLiveView()
    {
        ViewPauseCompletion completion;
        lock (_viewPauseGate)
        {
            completion = _viewPause.GetCompletion();
            if (completion.OmittedFromView > 0 || completion.SkippedFromFile > 0)
            {
                var resumeLine = LogLine.System(completion.Summary);
                var dropped = _logBatchDispatcher.Post(resumeLine);
                RecordPendingUiDrops(dropped);
                if (FileLoggingEnabled && completion.SkippedFromFile > 0)
                {
                    _fileLogWriter.TryEnqueue(resumeLine);
                }
            }

            _viewPause.CompleteResume(completion);
        }

        UpdateLogRenderingPauseState(
            $"Live view resumed; {completion.OmittedFromView:N0} paused records omitted from display");
    }

    private void AbortViewPause(string reason)
    {
        ViewPauseCompletion completion;
        lock (_viewPauseGate)
        {
            completion = _viewPause.GetCompletion();
            var failureSummary =
                $"VIEW PAUSE FAILED - {reason}; PS {completion.OmittedFromView:N0} during transition";
            completion = completion with { Summary = failureSummary };
            var failureLine = LogLine.System(failureSummary);
            RecordPendingUiDrops(_logBatchDispatcher.Post(failureLine));
            if (FileLoggingEnabled && completion.SkippedFromFile > 0)
            {
                _fileLogWriter.TryEnqueue(failureLine);
            }

            _viewPause.CompleteResume(completion);
        }

        UpdateLogRenderingPauseState(reason);
    }

    private async Task<bool> DrainAcceptedViewWorkAsync(CancellationToken cancellationToken)
    {
        while (PendingVisualLineCount > 0)
        {
            await Task.Delay(10, cancellationToken);
        }

        var handlers = ViewPauseDrainRequested;
        if (handlers is null)
        {
            return true;
        }

        foreach (Func<CancellationToken, Task<bool>> handler in handlers.GetInvocationList())
        {
            if (!await handler(cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    public void SetXtermAppendBackpressure(bool active)
    {
        if (_isXtermAppendBackpressureActive == active)
        {
            return;
        }

        _isXtermAppendBackpressureActive = active;
        _logBatchDispatcher.IsPaused = IsViewFullyPaused;
        OnPropertyChanged(nameof(IsXtermAppendBackpressureActive));
        OnPropertyChanged(nameof(IsEffectiveXtermAutoScrollEnabled));
        OnPropertyChanged(nameof(IsEventAutoScrollSuppressedByXtermBackpressure));
        OnPropertyChanged(nameof(RenderingPauseReason));
        OnPropertyChanged(nameof(RenderingStateText));
    }

    public void RecordXtermBackpressureEventAutoScrollSuppressed()
    {
        Interlocked.Increment(ref _xtermBackpressureEventAutoScrollSuppressedCount);
    }

    public void RecordXtermBackpressureAutoScrollSuppressed()
    {
        Interlocked.Increment(ref _xtermBackpressureAutoScrollSuppressedCount);
    }

    public void RecordXtermBackpressureFullRerenderDeferred()
    {
        Interlocked.Increment(ref _xtermBackpressureFullRerenderDeferredCount);
    }

    private async Task ClearScreenAsync()
    {
        const long collectionThresholdBytes = 16 * 1024 * 1024;
        var historyBytes = Log.RetainedMemoryBytes + Log.VisibleCharacterCount * sizeof(char);
        ClearVisibleLogState();
        if (IsHexRxViewSelected)
        {
            RestartSerialBusUtilizationMeasurement("visible log cleared");
        }
        SetFooter(CreateFooterStatus());
        // Idle RX may leave a large discarded history in generation 2 until
        // the next allocation burst. Request a background GC on explicit clear.
        if (historyBytes >= collectionThresholdBytes)
        {
            await Task.Run(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false));
        }
    }

    private void ClearVisibleLogState()
    {
        lock (_viewPauseGate)
        {
            _visibleLogGeneration++;
            _logBatchDispatcher.ClearPending();
        }
        Interlocked.Exchange(ref _pendingLogDropCount, 0);
        Interlocked.Exchange(ref _ruleChangesSinceClearCount, 0);
        Log.Clear(clearTerminalWhenEmpty: IsTerminalDirectInputEnabled);
        ClearSearchResultsForVisibleLogReset();
        OnPropertyChanged(nameof(PendingVisualLineCount));
        OnPropertyChanged(nameof(RuleChangesSinceClearCount));
    }

    private Task CopyStatusAsync()
    {
        try
        {
            var package = new DataPackage();
            package.SetText(
                $"{FooterStatusText}{Environment.NewLine}" +
                CreateSerialDiagnostics() +
                $"{UiText.Get("HealthReasonLabel", "Health reason")}:" +
                $"{Environment.NewLine}{HealthReasonDetails}" +
                $"{Environment.NewLine}Event statistics: {_eventDetector.Statistics.Total:N0} matches since reset. " +
                $"Detector lifetime (including notification and trigger rules): {_eventDetector.DetectedEventCount:N0} matches, " +
                $"{_eventDetector.DroppedInputLineCount:N0} input lines dropped." +
                $"{Environment.NewLine}{UiMonitor?.Summary}" +
                $"{Environment.NewLine}Tab: reduced refresh batches: {_logBatchDispatcher.PressureBatchCount:N0}, " +
                $"xterm frame waits >=50ms: {LateXtermFrameCount:N0}, max late frame: {_maxLateXtermFrameMs}ms, " +
                $"max append: {MaxXtermAppendDurationText}.");
            Clipboard.SetContent(package);
            Clipboard.Flush();
            SetStatus(UiText.Get("FooterStatusCopied", "Footer status copied to clipboard."));
        }
        catch (Exception ex)
        {
            _lastBackgroundError = $"Copy footer status failed: {ex.Message}";
            SetStatus(_lastBackgroundError);
            RefreshStatusBar();
        }

        return Task.CompletedTask;
    }

    private Task CopyHelpAsync()
    {
        try
        {
            var package = new DataPackage();
            package.SetText(Help.ToPlainText());
            Clipboard.SetContent(package);
            Clipboard.Flush();
            SetStatus("Help guide copied to clipboard");
        }
        catch (Exception ex)
        {
            SetStatus($"Copy help failed: {ex.Message}");
            _lastBackgroundError = $"Copy help failed: {ex.Message}";
            RefreshStatusBar();
        }

        return Task.CompletedTask;
    }

    private Task CopyEventContextAsync()
    {
        try
        {
            if (SelectedEvent is null)
            {
                SetStatus("Select an event before copying event context.");
                return Task.CompletedTask;
            }

            if (string.IsNullOrWhiteSpace(SelectedEventContextText))
            {
                SetStatus("No event context text is available to copy.");
                return Task.CompletedTask;
            }

            var package = new DataPackage();
            package.SetText(SelectedEventContextText);
            Clipboard.SetContent(package);
            Clipboard.Flush();

            Interlocked.Increment(ref _copiedEventContextCount);
            _lastEventContextUiError = string.Empty;
            OnPropertyChanged(nameof(CopiedEventContextCount));
            OnPropertyChanged(nameof(LastEventContextUiError));
            SetStatus("Event context copied to clipboard");
            RefreshStatusBar();
        }
        catch (Exception ex)
        {
            RecordEventContextUiError($"Copy event context failed: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    private Task SelectLatestEventAsync()
    {
        SelectLatestEventFromUi();
        return Task.CompletedTask;
    }

    private bool CanSelectLatestEvent()
    {
        return Events.CurrentVisibleEventCount > 0;
    }

    private Task StartMockStressAsync()
    {
        if (!IsConnected ||
            !IsMockPortName(GetActualPortName(SelectedPort)))
        {
            SetStatus("Connect to MOCK before starting stress mode.");
            RefreshStatusBar();
            return Task.CompletedTask;
        }

        ConfigureMockStressFromUi();
        _serialService.StartMockStress();
        SetStatus("Mock stress running.");
        RefreshMockStressProperties();
        RefreshStatusBar();
        return Task.CompletedTask;
    }

    private Task StopMockStressAsync()
    {
        _serialService.StopMockStress();
        SetStatus("Mock stress stopped.");
        RefreshMockStressProperties();
        RefreshStatusBar();
        return Task.CompletedTask;
    }

    private Task ResetMockStressCountersAsync()
    {
        _serialService.ResetMockStressCounters();
        ResetMockSequenceVerificationCounters();
        SetStatus("Mock stress counters reset.");
        RefreshMockStressProperties();
        RefreshStatusBar();
        return Task.CompletedTask;
    }

    private async Task SendMockCrlfAsync()
    {
        if (!IsConnected ||
            !IsMockPortName(GetActualPortName(SelectedPort)))
        {
            SetStatus("Connect to MOCK before sending mock CRLF.");
            RefreshStatusBar();
            return;
        }

        await _serialService.SendMockCrlfAsync(CancellationToken.None);
        SetStatus("MOCK CRLF sent.");
        RefreshMockStressProperties();
        RefreshStatusBar();
    }

    private void ConfigureMockStressFromUi()
    {
        _serialService.ConfigureMockStress(
            SelectedMockStressLinesPerSecond,
            SelectedMockStressBurstSize,
            IsMockStressEventInjectionEnabled,
            IsMockStressInvalidByteInjectionEnabled,
            _selectedMockGeneratorPattern);
        RefreshMockStressProperties();
    }

    private void ResetMockSequenceVerificationCounters()
    {
        Interlocked.Exchange(ref _mockExpectedSequence, 1);
        Interlocked.Exchange(ref _mockLastParsedSequence, 0);
        Interlocked.Exchange(ref _mockMissingSequenceCount, 0);
        Interlocked.Exchange(ref _mockDuplicateSequenceCount, 0);
        Interlocked.Exchange(ref _mockOutOfOrderSequenceCount, 0);
        Interlocked.Exchange(ref _mockMalformedSequenceCount, 0);
        _lastMockSequenceError = string.Empty;
        RefreshMockStressProperties();
    }

    private void VerifyMockSequence(LogLine line)
    {
        if (_serialService.MockGeneratorPattern != MockGeneratorPattern.NormalLines)
        {
            return;
        }

        if (line.Direction != LogDirection.Rx)
        {
            return;
        }

        foreach (var mockLineText in MockStressLogLineSplitter.Split(line))
        {
            VerifyMockSequenceLine(mockLineText);
        }
    }

    private void VerifyMockSequenceLine(string mockLineText)
    {
        if (!TryParseMockSequence(mockLineText, out var sequence))
        {
            if (_serialService.IsMockStressRunning && MockStressLogLineSplitter.LooksMalformed(mockLineText))
            {
                Interlocked.Increment(ref _mockMalformedSequenceCount);
                _lastMockSequenceError = $"Malformed mock sequence line: {mockLineText}";
                RunOnUiThread(() =>
                {
                    SetStatus(_lastMockSequenceError);
                    RefreshMockStressProperties();
                    RefreshStatusBar();
                });
            }

            return;
        }

        var expected = Interlocked.Read(ref _mockExpectedSequence);
        var previous = Interlocked.Read(ref _mockLastParsedSequence);

        if (sequence == expected)
        {
            Interlocked.Exchange(ref _mockExpectedSequence, expected + 1);
            Interlocked.Exchange(ref _mockLastParsedSequence, sequence);
            return;
        }

        if (sequence > expected)
        {
            var missing = sequence - expected;
            Interlocked.Add(ref _mockMissingSequenceCount, missing);
            Interlocked.Exchange(ref _mockExpectedSequence, sequence + 1);
            Interlocked.Exchange(ref _mockLastParsedSequence, sequence);
            _lastMockSequenceError = $"Missing mock sequence(s): expected {expected:D6}, got {sequence:D6}";
            RunOnUiThread(() =>
            {
                SetStatus(_lastMockSequenceError);
                RefreshMockStressProperties();
                RefreshStatusBar();
            });
            return;
        }

        if (sequence == previous)
        {
            Interlocked.Increment(ref _mockDuplicateSequenceCount);
            _lastMockSequenceError = $"Duplicate mock sequence: {sequence:D6}";
        }
        else
        {
            Interlocked.Increment(ref _mockOutOfOrderSequenceCount);
            _lastMockSequenceError = $"Out-of-order mock sequence: expected {expected:D6}, got {sequence:D6}";
        }

        Interlocked.Exchange(ref _mockLastParsedSequence, sequence);
        RunOnUiThread(() =>
        {
            SetStatus(_lastMockSequenceError);
            RefreshMockStressProperties();
            RefreshStatusBar();
        });
    }

    private static bool TryParseMockSequence(string text, out long sequence)
    {
        sequence = 0;
        if (string.IsNullOrWhiteSpace(text) || !char.IsDigit(text[0]))
        {
            return false;
        }

        var index = 0;
        while (index < text.Length && char.IsDigit(text[index]))
        {
            index++;
        }

        if (index < 6 || index >= text.Length || text[index] != ' ')
        {
            return false;
        }

        return long.TryParse(text.AsSpan(0, index), NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
    }

    private bool CanCopyEventContext()
    {
        return !_isEventContextLoading && _eventContextPage is not null &&
            SelectedEvent is not null && !string.IsNullOrWhiteSpace(SelectedEventContextText);
    }

    private Task OpenLogFolderAsync() => OpenLogLocationAsync(useCurrentLogDirectory: false);

    private Task OpenCurrentLogLocationAsync() => OpenLogLocationAsync(useCurrentLogDirectory: true);

    private async Task OpenLogLocationAsync(bool useCurrentLogDirectory)
    {
        // Capture the target before awaiting: a rotation or settings edit must
        // not redirect an action that the user already requested.
        var logPath = useCurrentLogDirectory ? CurrentSerialLogPath : string.Empty;
        var saveDirectory = GetLogFolderPath();
        try
        {
            var folder = await Task.Run(() =>
            {
                var target = string.IsNullOrWhiteSpace(logPath)
                    ? saveDirectory
                    : Path.GetDirectoryName(Path.GetFullPath(logPath)) ?? saveDirectory;
                Directory.CreateDirectory(target);
                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                });
                return target;
            });

            RecordLogFileActionSuccess($"Opened log folder: {folder}");
        }
        catch (Exception ex)
        {
            RecordLogFileActionError($"Open log folder failed: {ex.Message}");
        }
    }

    private async Task ToggleFileLoggingAsync()
    {
        await SetFileLoggingEnabledAsync(!FileLoggingEnabled, recordSettingChange: true);
    }

    private async Task SetFileLoggingEnabledAsync(bool enabled, bool recordSettingChange)
    {
        if (IsShuttingDown || _settingsValidationCancellation.IsCancellationRequested) return;
        var lifetime = _settingsValidationCancellation.Token;
        var gateEntered = false;
        Interlocked.Increment(ref _fileLoggingTransitionCount);
        OnPropertyChanged(nameof(CanEditLogFileName));
        OnPropertyChanged(nameof(CanEditLogSaveDirectory));
        try
        {
            await _connectionLifecycleGate.WaitAsync(lifetime);
            gateEntered = true;
            if (IsShuttingDown || lifetime.IsCancellationRequested) return;

            if (_currentLogSettings.FileLoggingEnabled == enabled)
            {
                RecordLogToggleAction(enabled ? "Log saving already ON." : "Log saving already OFF.");
                return;
            }

            if (enabled)
            {
                if (!CanStartFileLogging)
                {
                    RecordLogToggleAction(FileLoggingToolTip);
                    return;
                }

                if (!await PrepareLogFileNameForNewRunAsync())
                {
                    NotifyFileLoggingStateChanged();
                    return;
                }

                var started = true;
                if (IsConnected)
                {
                    started = await TryStartFileLoggingAsync(LogSaveDirectory, lifetime);
                }

                if (started && !IsShuttingDown && !lifetime.IsCancellationRequested)
                {
                    _currentLogSettings.FileLoggingEnabled = true;
                    if (recordSettingChange)
                    {
                        RecordSettingsChange("Log Save", SettingsApplyBehavior.Immediate, "ON");
                    }

                    RecordLogToggleAction(IsConnected ? "Log saving ON." : "Log saving ON; files open when connected/log lines arrive.");
                    SetStatus("Log saving ON.");
                }
            }
            else
            {
                _currentLogSettings.FileLoggingEnabled = false;
                if (recordSettingChange)
                {
                    RecordSettingsChange("Log Save", SettingsApplyBehavior.Immediate, "OFF");
                }

                NotifyFileLoggingStateChanged();
                await StopFileLoggingAsync(CancellationToken.None);
                RecordLogToggleAction("Log saving OFF.");
                SetStatus("Log saving OFF.");
            }

            NotifyFileLoggingStateChanged();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordLogToggleError($"Log saving toggle failed: {ex.Message}");
            SetStatus("Log saving toggle failed.");
        }
        finally
        {
            if (gateEntered)
            {
                if (!FileLoggingEnabled || IsShuttingDown) ReleaseLogReservation();
                _connectionLifecycleGate.Release();
            }

            Interlocked.Decrement(ref _fileLoggingTransitionCount);
            OnPropertyChanged(nameof(CanEditLogFileName));
            OnPropertyChanged(nameof(CanEditLogSaveDirectory));
        }
    }

    private async Task<bool> TryStartFileLoggingAsync(string directory, CancellationToken cancellationToken)
    {
        try
        {
            ApplySizeRotationSettings();
            await _fileLogWriter.StartAsync(directory, cancellationToken);
            if (IsShuttingDown || cancellationToken.IsCancellationRequested) return false;
            ClearPendingLogStartSettings();
            _fileWriterDroppedHealthBaseline = _fileLogWriter.DroppedLineCount;
            _fileWriterErrorHealthBaseline = _fileLogWriter.FileErrorCount;
            RefreshLogFileActionProperties();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // StartAsync unwinds a cancelled open. An established writer has its
            // own lifetime and is still drained by the normal disconnect path.
            _currentLogSettings.FileLoggingEnabled = false;
            return false;
        }
        catch (Exception ex)
        {
            await StopFileLoggingAfterFailedStartAsync();
            _currentLogSettings.FileLoggingEnabled = false;
            ReleaseLogReservation();
            RecordLogToggleError($"Log saving ON failed: {ex.Message}");
            SetStatus("Log saving failed; continuing without file logging.");
            NotifyFileLoggingStateChanged();
            return false;
        }
    }

    private async Task StopFileLoggingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _fileLogWriter.StopAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            RecordLogToggleError($"Log saving OFF cleanup failed: {ex.Message}");
        }
    }

    private async Task StopFileLoggingAfterFailedStartAsync()
    {
        try
        {
            await _fileLogWriter.StopAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainViewModel.StopFileLoggingAfterFailedStartAsync", ex);
        }
    }

    private void RecordLogToggleAction(string message)
    {
        _lastLogToggleAction = message;
        _lastLogToggleTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        _lastLogToggleError = string.Empty;
        OnPropertyChanged(nameof(LastLogToggleAction));
        OnPropertyChanged(nameof(LastLogToggleTimeText));
        OnPropertyChanged(nameof(LastLogToggleError));
        SetFooter(CreateFooterStatus());
        RefreshStatusBar();
    }

    private void RecordLogToggleError(string message)
    {
        Interlocked.Increment(ref _logToggleErrorCount);
        _lastLogToggleAction = message;
        _lastLogToggleTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
        _lastLogToggleError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(LastLogToggleAction));
        OnPropertyChanged(nameof(LastLogToggleTimeText));
        OnPropertyChanged(nameof(LastLogToggleError));
        OnPropertyChanged(nameof(LogToggleErrorCount));
        SetFooter(CreateFooterStatus());
        RefreshStatusBar();
    }

    private readonly LogFileProbe _logFileProbe = new();

    private Task OpenCurrentSerialLogAsync() => OpenLogFileAsync(CurrentSerialLogPath, "serial log");

    private Task CopySerialLogPathAsync() => CopyLogPathAsync(CurrentSerialLogPath, "serial log");

    public async Task SetLogSaveDirectoryFromPickerAsync(string? selectedDirectory)
    {
        if (IsShuttingDown) return;
        try
        {
            if (string.IsNullOrWhiteSpace(selectedDirectory))
            {
                RecordSaveDirectoryAction("Log folder browse canceled.");
                return;
            }

            var version = _logDestinationVersion;
            if (!await SetLogSaveDirectoryAsync(selectedDirectory))
            {
                if (_settingsValidationCancellation.IsCancellationRequested || version != _logDestinationVersion)
                {
                    return;
                }

                var message = string.IsNullOrWhiteSpace(LastSettingsValidationError)
                    ? "Log folder browse failed: selected directory is invalid."
                    : $"Log folder browse failed: {LastSettingsValidationError}";
                RecordSaveDirectoryError(message);
                OnPropertyChanged(nameof(LogSaveDirectory));
                return;
            }

            RecordSaveDirectoryAction($"Selected log folder; applies when logging next starts: {LogSaveDirectory}");
        }
        catch (Exception ex)
        {
            RecordSaveDirectoryError($"Log folder browse failed: {ex.Message}");
        }
    }

    public void RecordSaveDirectoryBrowseError(string message)
    {
        RecordSaveDirectoryError(message);
    }

    // WinUI reevaluates commands during status updates. Probe only on demand.
    private bool CanUseCurrentSerialLogPath() => !string.IsNullOrWhiteSpace(CurrentSerialLogPath);

    private async Task OpenLogFileAsync(string path, string label)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                RecordLogFileActionError($"Open {label} failed: no current log path.");
                return;
            }

            if (!await _logFileProbe.ExistsAsync(path, _settingsValidationCancellation.Token))
            {
                RecordLogFileActionError($"Open {label} failed: file does not exist: {path}");
                return;
            }

            await Task.Run(() =>
            {
                using var process = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }, _settingsValidationCancellation.Token);

            RecordLogFileActionSuccess($"Opened {label}: {path}");
        }
        catch (Exception ex)
        {
            RecordLogFileActionError($"Open {label} failed: {ex.Message}");
        }
    }

    private async Task CopyLogPathAsync(string path, string label)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                RecordLogFileActionError($"Copy {label} path failed: no current log path.");
                return;
            }

            if (!await _logFileProbe.ExistsAsync(path, _settingsValidationCancellation.Token))
            {
                RecordLogFileActionError($"Copy {label} path failed: file does not exist: {path}");
                return;
            }

            var package = new DataPackage();
            package.SetText(path);
            Clipboard.SetContent(package);
            Clipboard.Flush();

            RecordLogFileActionSuccess($"Copied {label} path: {path}");
        }
        catch (Exception ex)
        {
            RecordLogFileActionError($"Copy {label} path failed: {ex.Message}");
        }
    }

    private void RecordLogFileActionSuccess(string message)
    {
        _lastLogFileActionStatus = message;
        _lastLogFileActionError = string.Empty;
        OnPropertyChanged(nameof(LastLogFileActionStatus));
        OnPropertyChanged(nameof(LastLogFileActionError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordLogFileActionError(string message)
    {
        Interlocked.Increment(ref _logFileActionErrorCount);
        _lastLogFileActionStatus = message;
        _lastLogFileActionError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(LastLogFileActionStatus));
        OnPropertyChanged(nameof(LogFileActionErrorCount));
        OnPropertyChanged(nameof(LastLogFileActionError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordSaveDirectoryAction(string message)
    {
        _lastSaveDirectoryAction = message;
        _lastSaveDirectoryError = string.Empty;
        OnPropertyChanged(nameof(LastSaveDirectoryAction));
        OnPropertyChanged(nameof(LastSaveDirectoryError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordSaveDirectoryError(string message)
    {
        Interlocked.Increment(ref _saveDirectoryBrowseErrorCount);
        _lastSaveDirectoryAction = message;
        _lastSaveDirectoryError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(LastSaveDirectoryAction));
        OnPropertyChanged(nameof(SaveDirectoryBrowseErrorCount));
        OnPropertyChanged(nameof(LastSaveDirectoryError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void ApplySizeRotationSettings()
    {
        EnsureDefaultSizeRotationBytes();
        var maxFileSizeBytes = SizeRotationEnabled
            ? _currentLogSettings.SizeRotationBytes.GetValueOrDefault()
            : 0;
        _fileLogWriter.MaximumFileSizeBytes = Math.Max(0, maxFileSizeBytes);
    }

    private void EnsureDefaultSizeRotationBytes()
    {
        if (_currentLogSettings.SizeRotationBytes is null or < MinSizeRotationBytes or > MaxSizeRotationBytes)
        {
            _currentLogSettings.SizeRotationBytes = LogSettings.DefaultSizeRotationBytes;
            OnPropertyChanged(nameof(SizeRotationMegabytesText));
            return;
        }

        var normalizedBytes = LogSettings.FloorToWholeMegabytes(_currentLogSettings.SizeRotationBytes.Value);
        if (_currentLogSettings.SizeRotationBytes.Value != normalizedBytes)
        {
            _currentLogSettings.SizeRotationBytes = normalizedBytes;
            OnPropertyChanged(nameof(SizeRotationMegabytesText));
        }
    }

    private void ApplySessionFileNaming(bool requestNewFile)
    {
        try
        {
            var logFileName = ActiveLogFileName;
            var isActive = !string.IsNullOrWhiteSpace(logFileName);
            var prefix = LogFileNamePolicy.TabPrefix(SerialTab?.Alias, TabPort);
            _fileLogWriter.UpdateLogFileName(logFileName, requestNewFile, prefix);

            _lastSessionFileAction = isActive
                ? $"Exact log file name active: {logFileName}"
                : "Automatic timestamp log file name active.";
            _lastSessionFileNamingError = string.Empty;
            OnPropertyChanged(nameof(LastSessionFileAction));
            OnPropertyChanged(nameof(LastSessionFileNamingError));
            RefreshLogFileActionProperties();
        }
        catch (Exception ex)
        {
            RecordSessionFileNamingError($"Log file naming failed: {ex.Message}");
        }
    }

    private void RecordSessionFileNamingError(string message)
    {
        Interlocked.Increment(ref _sessionFileNamingErrorCount);
        _lastSessionFileAction = message;
        _lastSessionFileNamingError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(LastSessionFileAction));
        OnPropertyChanged(nameof(SessionFileNamingErrorCount));
        OnPropertyChanged(nameof(LastSessionFileNamingError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private bool TryParseIntSetting(string settingName, string? value, int minValue, int maxValue, out int parsed)
    {
        parsed = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            RecordSettingsValidationError($"{settingName} must not be empty. Valid range: {minValue:N0} to {maxValue:N0}.");
            return false;
        }

        if (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
        {
            RecordSettingsValidationError($"{settingName} must be a whole number. Valid range: {minValue:N0} to {maxValue:N0}.");
            return false;
        }

        return ValidateIntRange(settingName, parsed, minValue, maxValue);
    }

    private bool ValidateIntRange(string settingName, int value, int minValue, int maxValue)
    {
        if (value < minValue || value > maxValue)
        {
            RecordSettingsValidationError($"{settingName} must be between {minValue:N0} and {maxValue:N0}.");
            return false;
        }

        return true;
    }

    private static string FormatByteCount(long bytes)
    {
        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;

        if (bytes % gib == 0)
        {
            return $"{bytes / gib:N0} GB";
        }

        if (bytes % mib == 0)
        {
            return $"{bytes / mib:N0} MB";
        }

        return $"{bytes:N0} bytes";
    }

    private void RecordSettingsChange(string settingName, SettingsApplyBehavior behavior, string valueText)
    {
        if (_suppressSettingsApplyRecording)
        {
            return;
        }

        var safeName = string.IsNullOrWhiteSpace(settingName) ? "Setting" : settingName.Trim();
        var safeValue = string.IsNullOrWhiteSpace(valueText) ? "(blank)" : valueText.Trim();
        _lastSettingsChange = $"{safeName}: {safeValue}";
        _lastSettingsApplyError = string.Empty;

        switch (behavior)
        {
            case SettingsApplyBehavior.Immediate:
                _pendingReconnectSettings.Remove(safeName);
                _pendingRestartSettings.Remove(safeName);
                _pendingLogStartSettings.Remove(safeName);
                _lastSettingsApplyStatus = UiText.Format("ApplySettingNow", "{0}: applied immediately.", safeName);
                break;
            case SettingsApplyBehavior.ReconnectRequired:
                _pendingReconnectSettings.Add(safeName);
                _pendingRestartSettings.Remove(safeName);
                _pendingLogStartSettings.Remove(safeName);
                _lastSettingsApplyStatus = UiText.Format("ApplySettingReconnect", "{0}: saved. Reconnect required.", safeName);
                break;
            case SettingsApplyBehavior.NextLogStart:
                _pendingReconnectSettings.Remove(safeName);
                _pendingRestartSettings.Remove(safeName);
                _pendingLogStartSettings.Add(safeName);
                _lastSettingsApplyStatus = UiText.Format("ApplySettingLog", "{0}: saved. Applies when logging next starts.", safeName);
                break;
            case SettingsApplyBehavior.NextSession:
                _pendingRestartSettings.Add(safeName);
                _lastSettingsApplyStatus = UiText.Format("ApplySettingStart", "{0}: saved. Applies on next start.", safeName);
                break;
            case SettingsApplyBehavior.ProfileOnly:
                _pendingRestartSettings.Add(safeName);
                _lastSettingsApplyStatus = UiText.Format("ApplySettingProfile", "{0}: profile value changed. Not live-applied.", safeName);
                break;
            default:
                _lastSettingsApplyStatus = UiText.Format("ApplySettingSaved", "{0}: saved.", safeName);
                break;
        }

        RefreshSettingsApplyStatusProperties();
        SetStatus(_lastSettingsApplyStatus);
        RefreshStatusBar();
    }

    private void RecordSettingsApplyStatus(string changeText, string statusText)
    {
        if (_suppressSettingsApplyRecording)
        {
            return;
        }

        _lastSettingsChange = string.IsNullOrWhiteSpace(changeText) ? "Settings" : changeText.Trim();
        _lastSettingsApplyStatus = string.IsNullOrWhiteSpace(statusText) ? "Settings updated." : statusText.Trim();
        _lastSettingsApplyError = string.Empty;
        RefreshSettingsApplyStatusProperties();
        SetStatus(_lastSettingsApplyStatus);
        RefreshStatusBar();
    }

    private void RecordSettingsValidationError(string message)
    {
        var safeMessage = string.IsNullOrWhiteSpace(message)
            ? "Invalid setting value."
            : message.Trim();

        Interlocked.Increment(ref _settingsValidationErrorCount);
        _lastSettingsValidationError = safeMessage;
        _lastSettingsApplyError = safeMessage;
        _lastSettingsApplyStatus = safeMessage;
        RefreshSettingsApplyStatusProperties();
        SetStatus(safeMessage);
        RefreshStatusBar();
    }

    private void ClearPendingReconnectSettings()
    {
        if (_pendingReconnectSettings.Count == 0)
        {
            return;
        }

        _pendingReconnectSettings.Clear();
        RefreshSettingsApplyStatusProperties();
    }

    private void RefreshSettingsApplyStatusProperties()
    {
        OnPropertyChanged(nameof(LastSettingsChange));
        OnPropertyChanged(nameof(LastSettingsApplyStatus));
        OnPropertyChanged(nameof(SettingsApplyErrorCount));
        OnPropertyChanged(nameof(LastSettingsApplyError));
        OnPropertyChanged(nameof(SettingsValidationErrorCount));
        OnPropertyChanged(nameof(LastSettingsValidationError));
        OnPropertyChanged(nameof(LastNormalizedSetting));
        OnPropertyChanged(nameof(ProfileNormalizationCount));
        OnPropertyChanged(nameof(PendingReconnectRequiredSettingsCount));
        OnPropertyChanged(nameof(PendingRestartRequiredSettingsCount));
        OnPropertyChanged(nameof(PendingLogStartSettingsCount));
        OnPropertyChanged(nameof(SettingsPendingSummaryText));
    }

    private void RecordSettingsApplyError(string message)
    {
        Interlocked.Increment(ref _settingsApplyErrorCount);
        _lastSettingsApplyError = message;
        _lastBackgroundError = message;
        _lastSettingsApplyStatus = message;
        RefreshSettingsApplyStatusProperties();
        SetStatus(message);
        RefreshStatusBar();
    }

    private void RecordStatusChangedThreadMarshalError(string message)
    {
        RecordStatusChangedThreadMarshalErrorWithoutUi(message);
        try
        {
            // Already on the UI thread. Do not dispatch another update
            // through this same error handler if a binding has detached.
            OnPropertyChanged(nameof(StatusChangedThreadMarshalErrorCount));
            OnPropertyChanged(nameof(LastStatusChangedThreadMarshalError));
            StatusText = message;
            RefreshStatusBar();
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("MainViewModel.ReportUiError", ex); }
    }

    private void RecordStatusChangedThreadMarshalErrorWithoutUi(string message)
    {
        Interlocked.Increment(ref _statusChangedThreadMarshalErrorCount);
        _lastStatusChangedThreadMarshalError = message;
        _lastBackgroundError = message;
    }

    // True only when this call posted directly to the visual queue.
    private bool FanOutLogLine(
        LogLine line,
        bool fileEligible,
        bool detectEvent,
        bool renderInView = true,
        long? protocolSession = null)
    {
        OfferProtocolTransmit(line, protocolSession);
        if (detectEvent)
        {
            _eventDetector.TryEnqueue(line);
        }

        lock (_viewPauseGate)
        {
            var decision = _viewPause.ClassifyRecord(
                fileEligible,
                FileLoggingEnabled,
                FileLoggingWhileViewPaused);
            if (decision.EnqueueFile)
            {
                _fileLogWriter.TryEnqueue(line);
            }

            if (decision.OmitFromView || !renderInView)
            {
                return false;
            }

            PostAcceptedVisualLog(line);
            return true;
        }
    }

    private void PostAcceptedVisualLog(LogLine line)
    {
        var dropped = _logBatchDispatcher.Post(line);
        RecordPendingUiDrops(dropped);
        UpdateMax(ref _maxVisualBacklogLineCount, PendingVisualLineCount);
    }

    private void ApplyLogRenderBatch(IEnumerable<LogLine> batch)
    {
        using var activity = UiMonitor?.Track(UiActivity.LogBatch);
        using var work = UiWorkScope.Start();
        var pendingDrops = Interlocked.Exchange(ref _pendingLogDropCount, 0);
        Log.AddPendingDropCount((int)Math.Min(int.MaxValue, pendingDrops));
        UpdateMax(ref _maxVisualBacklogLineCount, PendingVisualLineCount);
        // Once a hidden tab needs a fresh snapshot, no delta can be replayed.
        // Continue maintaining the same retained rows, filters and rule state.
        var omitDelta = IsVisualAppendSuspendedForMinimize && XtermNeedsFullRerenderAfterRestore;
        var count = Log.AddStream(batch, omitDelta);
        Volatile.Write(ref _lastVisualAppendLineCount, count);
        if (count == 0) return;
        UpdateMax(ref _maxVisualAppendLineCount, count);
        Interlocked.Increment(ref _visualAppendBatchCount);
        if (omitDelta)
        {
            RecordMinimizedVisualAppendCoalesced(count, 0);
            RecordRenderedSequenceState(LastRenderedSequenceId, Log.DisplayedLineCount - LastRenderedSequenceId);
        }
        if (_terminalSearchContent is null)
            _activeSearchSnapshot?.MatchedLines.CompactBefore(Log.FirstRetainedVisibleLineId);
        MarkSearchResultsStale();

    }

    private EventCollectionState CurrentEventCollectionState => IsAutoReconnectRunning ? EventCollectionState.Reconnecting
        : !IsConnected ? EventCollectionState.Disconnected
        : !_eventDetector.IsRunning ? EventCollectionState.DetectorStopped
        : !EventRules.Any(r => r.Enabled && r.ShowInEventList && r.Mode == _eventDetector.ActiveRuleMode)
            ? EventCollectionState.NoRules
        : IsLogRenderingPaused ? EventCollectionState.ViewPaused
        : EventCollectionState.Collecting;

    internal void RefreshEventStatistics()
    {
        if (IsWindowMinimized || !EventStatistics.IsVisible) return;
        try
        {
            EventStatistics.Refresh(CurrentEventCollectionState);
        }
        catch (Exception ex) { RecordListUpdateError($"Event statistics update failed: {ex.Message}"); }
    }

    private void ApplyEventRenderBatch(IReadOnlyList<DetectedEvent> events)
    {
        if (events.Count == 0)
        {
            SetFooter(CreateFooterStatus());
            return;
        }

        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var previouslySelectedEvent = SelectedEvent;
            var previousSelectedEventId = previouslySelectedEvent?.Id;
            Events.AddRange(events);
            if (events.Count >= Events.Capacity)
            {
                Interlocked.Increment(ref _eventListResetCount);
                OnPropertyChanged(nameof(EventListResetCount));
            }
            else
            {
                Interlocked.Increment(ref _eventListIncrementalUpdateCount);
                OnPropertyChanged(nameof(EventListIncrementalUpdateCount));
            }

            PreserveSelectedEventAfterIncrementalUpdate(previouslySelectedEvent, previousSelectedEventId);
            _lastListUpdateError = string.Empty;
            OnPropertyChanged(nameof(LastListUpdateError));
            OnPropertyChanged(nameof(DetectedEventUiItemCount));
            OnPropertyChanged(nameof(DetectedEventUiCountText));
            SelectLatestEventCommand.NotifyCanExecuteChanged();
            SetFooter(CreateFooterStatus());
        }
        catch (Exception ex)
        {
            RecordListUpdateError($"Event list update failed: {ex.Message}");
        }
        finally
        {
            _lastEventUiBatchDurationMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            _maxEventUiBatchDurationMs = Math.Max(_maxEventUiBatchDurationMs, _lastEventUiBatchDurationMs);
        }
    }

    private void PreserveSelectedEventAfterIncrementalUpdate(DetectedEvent? previouslySelectedEvent, Guid? previousSelectedEventId)
    {
        if (previouslySelectedEvent is null || previousSelectedEventId is null)
        {
            return;
        }

        var retainedEvent = Events.Events.FirstOrDefault(detectedEvent => detectedEvent.Id == previousSelectedEventId.Value);
        if (retainedEvent is not null)
        {
            if (!ReferenceEquals(SelectedEvent, retainedEvent))
            {
                SelectedEvent = retainedEvent;
            }

            Interlocked.Increment(ref _eventSelectionPreservedCount);
            OnPropertyChanged(nameof(EventSelectionPreservedCount));
            return;
        }

        if (SelectedEvent?.Id == previousSelectedEventId.Value ||
            ReferenceEquals(SelectedEvent, previouslySelectedEvent))
        {
            SelectedEvent = null;
        }

        Interlocked.Increment(ref _eventSelectionLostCount);
        OnPropertyChanged(nameof(EventSelectionLostCount));
    }

    private void ApplyEventContextBatch(IReadOnlyList<EventEvidenceReference> contexts)
    {
        if (contexts.Count == 0)
        {
            return;
        }

        var selectedEventId = SelectedEvent?.Id;
        var selectedContextUpdated = false;
        foreach (var context in contexts)
        {
            var isNewContext = !_eventContextsById.ContainsKey(context.EventId);
            _eventContextsById[context.EventId] = context;
            if (isNewContext)
            {
                _eventContextOrder.Enqueue(context.EventId);
            }

            selectedContextUpdated |= selectedEventId == context.EventId;
        }

        TrimRetainedEventContextsToLimit();

        if (selectedContextUpdated)
        {
            RefreshSelectedEventContextText();
        }

        OnPropertyChanged(nameof(SelectedEventContextAvailable));
        OnPropertyChanged(nameof(SelectedEventContextLineCount));
        OnPropertyChanged(nameof(SelectedEventContextHeaderText));
        CopyEventContextCommand.NotifyCanExecuteChanged();
    }

    private int TrimRetainedEventContextsToLimit()
    {
        var removedCount = 0;
        var limit = RetainedEventContextLimit;
        while (_eventContextsById.Count > limit &&
            _eventContextOrder.TryDequeue(out var expiredEventId))
        {
            if (_eventContextsById.Remove(expiredEventId))
            {
                removedCount++;
            }
        }

        return removedCount;
    }

    private string CreateMissingContextStatus()
    {
        return IsConnected || _eventDetector.ActivePendingContextCount > 0
            ? "Context pending..."
            : "Context unavailable.";
    }

    private static string FormatDirection(LogDirection direction)
    {
        return direction switch
        {
            LogDirection.Tx => "TX",
            LogDirection.Rx => "RX",
            LogDirection.Mark => "MARK",
            _ => "SYS"
        };
    }

    private void RecordEventContextUiError(string message)
    {
        Interlocked.Increment(ref _eventContextUiErrorCount);
        _lastEventContextUiError = message;
        _lastBackgroundError = message;
        OnPropertyChanged(nameof(EventContextUiErrorCount));
        OnPropertyChanged(nameof(LastEventContextUiError));
        SetStatus(message);
        RefreshStatusBar();
    }

    private void UpdateLogRenderingPauseState(string statusMessage)
    {
        // During Pausing, accepted pre-boundary work must continue draining. The dispatcher is
        // suspended only after the xterm/UI boundary has completed.
        _logBatchDispatcher.IsPaused = IsViewFullyPaused;
        OnPropertyChanged(nameof(IsLogRenderingPaused));
        RefreshLogFileActionProperties();
        OnPropertyChanged(nameof(IsManualLogRenderingPaused));
        OnPropertyChanged(nameof(IsViewPauseTransitioning));
        OnPropertyChanged(nameof(IsViewFullyPaused));
        OnPropertyChanged(nameof(RenderingPauseReason));
        OnPropertyChanged(nameof(RenderingStateText));
        OnPropertyChanged(nameof(PauseRenderingButtonText));
        OnPropertyChanged(nameof(CompactPauseRenderingButtonText));
        OnPropertyChanged(nameof(CompactPauseRenderingButtonGlyph));
        OnPropertyChanged(nameof(PauseRenderingIconVisibility));
        OnPropertyChanged(nameof(ResumeRenderingIconVisibility));
        OnPropertyChanged(nameof(PauseRenderingToolTip));
        OnPropertyChanged(nameof(PendingVisualLineCount));
        SetStatus(statusMessage);
        SetFooter(CreateFooterStatus());
        RefreshStatusBar();
    }

    private SerialSettings CreateCurrentSettings()
    {
        var settings = _currentSerialSettings.Clone();
        settings.PortName = SelectedActualPortName;
        settings.BaudRate = SelectedBaudRate;
        settings.TxLineEnding = SelectedTxLineEnding;
        settings.SaveDirectory = string.IsNullOrWhiteSpace(_currentLogSettings.SaveDirectory)
            ? settings.SaveDirectory
            : _currentLogSettings.SaveDirectory;
        return settings;
    }

    internal AppProfile CreateProfileFromCurrentState()
    {
        CaptureCurrentPortInputHistory();
        var serialSettings = CreateCurrentSettings();
        var logSettings = _currentLogSettings.Clone();
        logSettings.SaveDirectory = serialSettings.SaveDirectory;
        logSettings.FileLoggingEnabled = false;
        var uiSettings = _currentUiSettings.Clone();
        uiSettings.AutoScrollEnabled = IsAutoScrollEnabled;
        uiSettings.EventAutoScrollEnabled = IsEventAutoScrollEnabled;
        uiSettings.SearchCaseSensitive = IsSearchCaseSensitive;
        uiSettings.SearchWholeWord = IsSearchWholeWord;
        uiSettings.SearchUseRegularExpression = IsSearchRegularExpression;
        uiSettings.LastSearchText = SearchText;
        uiSettings.SearchHistory = _searchHistory.ToList();
        uiSettings.MarkerText = MarkerText;
        uiSettings.RxDisplayMode = SelectedRxDisplayMode;
        uiSettings.TxSendMode = SelectedTxSendMode;
        uiSettings.ShowMockTestPort = ShowMockTestPort;
        uiSettings.CuteBackgroundMode = CuteBackgroundMode;
        uiSettings.CuteBackgroundImagePath = CuteBackgroundImagePath;
        uiSettings.CuteBackgroundOpacity = CuteBackgroundOpacity;
        uiSettings.XtermBackgroundOpacity = XtermBackgroundOpacity;
        uiSettings.MockStressLinesPerSecond = SelectedMockStressLinesPerSecond;
        uiSettings.MockStressBurstSize = SelectedMockStressBurstSize;
        uiSettings.MockStressEventInjectionEnabled = IsMockStressEventInjectionEnabled;
        uiSettings.MockStressInvalidByteInjectionEnabled = IsMockStressInvalidByteInjectionEnabled;
        uiSettings.MockGeneratorPattern = _selectedMockGeneratorPattern;

        return new AppProfile
        {
            ProfileSchemaVersion = ProfileSchemaVersion,
            Name = "Default",
            CurrentSessionName = LogFileName,
            SerialSettings = serialSettings,
            LastSuccessfulSerialSettings = _lastSuccessfulSerialSettings?.Clone(),
            LogSettings = logSettings,
            UiSettings = uiSettings,
            EventContextSettings = _currentEventContextSettings.Clone(),
            BridgeSettings = CreatePersistedBridgeSettings(),
            ModbusSettings = Modbus?.CreatePersistableSettingsSnapshot() ?? new ModbusMonitorSettings(),
            ModbusMonitorProducts = Protocol.GetMonitorProducts(),
            ModbusPolling = Modbus?.CreatePersistablePollingSettingsSnapshot(),
            ModbusCommands = Modbus?.CreatePersistableCommandSettingsSnapshot(),
            LogRules = LogRules.Select(CloneLogRule).ToList(),
            EventRules = EventRules.Select(CloneEventRule).ToList(),
            HighlightRules = HighlightRules.Select(CloneHighlightRule).ToList(),
            SavedCommands = Commands.SavedCommands.Select(CloneTxCommand).ToList(),
            CommandHistory = Commands.GetHistorySnapshot().ToList(),
            PortHistories = _portInputHistories.Snapshot(),
            ActiveHistoryPort = _portInputHistories.ActivePort,
            PortHistoryMigrationVersion = 1,
            CommandSequences = CommandSequences.Select(CloneCommandSequence).ToList()
        };
    }

    private BridgeSettings CreatePersistedBridgeSettings()
    {
        var settings = _currentBridgeSettings.Clone();
        settings.Enabled = false;
        return settings;
    }

    private void ApplyProfile(AppProfile profile)
    {
        _logDestinationVersion++;
        var previousSuppress = _suppressSettingsApplyRecording;
        _suppressSettingsApplyRecording = true;
        try
        {
            Modbus?.ApplySettings(profile.ModbusSettings);
            Protocol.RestoreMonitorProducts(profile.ModbusMonitorProducts);
            Modbus?.ApplySavedPollingSettings(profile.ModbusPolling);
            Modbus?.ApplySavedCommandSettings(profile.ModbusCommands);
            _currentSerialSettings = profile.SerialSettings.Clone();
            _lastSuccessfulSerialSettings = profile.LastSuccessfulSerialSettings?.Clone();
            _lastSuccessfulPort = string.IsNullOrWhiteSpace(_lastSuccessfulSerialSettings?.PortName)
                ? "(none)"
                : _lastSuccessfulSerialSettings.PortName;
            _lastSuccessfulBaudRate = _lastSuccessfulSerialSettings?.BaudRate ?? 0;
            ReleaseLogReservation();
            _currentLogSettings = profile.LogSettings.Clone();
            _currentLogSettings.FileLoggingEnabled = false;
            _rejectedLogDirectory = null;
            LogDirectoryErrorDetail = string.Empty;
            LogRotationError = LogMemoryError = HexTimeoutError = string.Empty;
            _currentUiSettings = profile.UiSettings.Clone();
            _hexGroupTimeoutDraftText = _currentUiSettings.HexGroupTimeoutMs.ToString(CultureInfo.InvariantCulture);
            _currentUiSettings.RxDisplayMode = NormalizeRxDisplayMode(_currentUiSettings.RxDisplayMode);
            if (_appliedRxDisplayMode != _currentUiSettings.RxDisplayMode)
            {
                ClearVisibleLogState();
            }
            _currentUiSettings.TxSendMode = _currentUiSettings.RxDisplayMode == RxDisplayMode.Hex
                ? TxSendMode.Hex
                : TxSendMode.Terminal;
            _eventDetector.UpdateRuleMode(ToLogRuleMode(_currentUiSettings.RxDisplayMode));
            ClearPendingEventNotifications();
            _currentEventContextSettings = profile.EventContextSettings.Clone();
            _currentBridgeSettings = profile.BridgeSettings.Clone();
            _currentBridgeSettings.Enabled = false;
            _sessionName = profile.CurrentSessionName ?? string.Empty;
            _currentSessionName = string.Empty;
            _sessionStartedTime = null;

            if (string.IsNullOrWhiteSpace(_currentLogSettings.SaveDirectory))
            {
                _currentLogSettings.SaveDirectory = _currentSerialSettings.SaveDirectory;
            }

            _currentSerialSettings.SaveDirectory = _currentLogSettings.SaveDirectory;

            SelectedPort = _currentSerialSettings.PortName;
            SelectedBridgePort = _currentBridgeSettings.VirtualPortName;
            SelectedBaudRate = _currentSerialSettings.BaudRate;
            SelectedTxLineEnding = _currentSerialSettings.TxLineEnding;
            IsAutoScrollEnabled = _currentUiSettings.AutoScrollEnabled;
            Events.SetCapacity(_currentUiSettings.MaxVisibleEventCount);
            SetVisibleLogRebuildReason("profile visible log capacity restore");
            Log.SetCapacity(_currentUiSettings.MaxVisibleLogLines);
            Log.SetMemoryBudgetMiB(_currentUiSettings.LogMemoryBudgetMiB);
            _lastVisibleCapChangeTimeText = FormatDiagnosticTime(DateTimeOffset.Now);
            SetVisibleLogRebuildReason("profile RX view restore");
            Log.SetRxDisplayMode(_currentUiSettings.RxDisplayMode, clearExisting: true);
            _logPipeline.ConfigureRxDisplay(
                _currentUiSettings.RxDisplayMode,
                _currentUiSettings.HexGroupTimeoutMs);
            _appliedRxDisplayMode = _currentUiSettings.RxDisplayMode;
            _appliedHexGroupTimeoutMs = _currentUiSettings.HexGroupTimeoutMs;
            ApplyProfileUiRuntimeSettings(_currentUiSettings);

            LogRules.Clear();
            foreach (var rule in profile.LogRules.Select(CloneLogRule))
            {
                if (TryNormalizeLogRule(rule, out var normalizedRule, out _, validatePattern: false))
                {
                    LogRules.Add(normalizedRule);
                }
            }

            SelectedLogRule = LogRules.FirstOrDefault();
            RebuildProjectedRulesFromLogRules();
            _eventDetector.UpdateRules(EventRules.Select(CloneEventRule).ToArray());
            _eventDetector.UpdateContextSettings(_currentEventContextSettings);
            Log.SetHighlightRules(HighlightRules.Select(CloneHighlightRule).ToArray());
            RefreshVisibleLogFilterOptions(preserveSelection: false, applyFilter: false);
            _ = ApplyVisibleLogViewAsync(recordStatus: false, presentationReason: "profile visible filter restore");
            RefreshBridgePortOptionsFromCurrentPorts();
            NotifyBridgePropertiesChanged();

            Commands.SavedCommands.Clear();
            foreach (var command in profile.SavedCommands.Select(CloneTxCommand))
            {
                Commands.SavedCommands.Add(command);
            }
            SelectedSavedCommand = Commands.SavedCommands.FirstOrDefault();
            RestorePortInputHistory(profile);

            CommandSequences.Clear();
            foreach (var sequence in profile.CommandSequences.Select(CloneCommandSequence))
            {
                CommandSequences.Add(sequence);
            }
            SelectedCommandSequence = CommandSequences.FirstOrDefault();
            SelectedCommandSequenceStep = SelectedCommandSequence?.Steps.FirstOrDefault();
            ApplySizeRotationSettings();
            ApplySessionFileNaming(requestNewFile: false);
        }
        finally
        {
            _suppressSettingsApplyRecording = previousSuppress;
        }

        OnPropertyChanged(nameof(ActiveHighlightRuleCount));
        OnPropertyChanged(nameof(SessionName));
        OnPropertyChanged(nameof(LogFileName));
        OnPropertyChanged(nameof(CurrentSessionName));
        OnPropertyChanged(nameof(CurrentSessionDisplayText));
        OnPropertyChanged(nameof(SessionStartedTimeText));
        OnPropertyChanged(nameof(ActiveLogFileName));
        ClearPendingSettings();
        RefreshSettingsProperties();
        NotifyRuleEditorStateChanged();
        NotifyCommandEditorStateChanged();
        NotifyCommandSequenceStateChanged();
        OnPropertyChanged(nameof(IsAutoScrollEnabled));
        OnPropertyChanged(nameof(AutoScrollToolTip));
        NotifyCommandStates();

        if (!IsConnected)
        {
            _ = RefreshPortsAsync();
        }
    }

    private void ApplyProfileUiRuntimeSettings(UiSettings settings)
    {
        _markerText = settings.MarkerText?.Trim() ?? string.Empty;
        _searchText = settings.LastSearchText ?? string.Empty;
        RestoreSearchHistory(settings.SearchHistory);
        _isSearchCaseSensitive = settings.SearchCaseSensitive;
        _isSearchWholeWord = settings.SearchWholeWord;
        _isSearchRegularExpression = settings.SearchUseRegularExpression;
        _isEventAutoScrollEnabled = settings.EventAutoScrollEnabled;
        _selectedMockStressLinesPerSecond = settings.MockStressLinesPerSecond;
        _selectedMockStressBurstSize = settings.MockStressBurstSize;
        _selectedMockGeneratorPattern = settings.MockGeneratorPattern;
        _isMockStressEventInjectionEnabled = settings.MockStressEventInjectionEnabled;
        _isMockStressInvalidByteInjectionEnabled = settings.MockStressInvalidByteInjectionEnabled;

        ConfigureMockStressFromUi();
        InvalidateSearchResultsForCriteriaChange();
        NotifySearchCommandStates();
    }

    private void RefreshProfileProperties()
    {
        if (!string.IsNullOrWhiteSpace(ProfileLastError))
        {
            _lastNormalizedSetting = ProfileLastError;
        }

        OnPropertyChanged(nameof(CurrentProfilePath));
        OnPropertyChanged(nameof(ProfileStatusText));
        OnPropertyChanged(nameof(ProfileLastError));
        OnPropertyChanged(nameof(ProfileLoadErrorCount));
        OnPropertyChanged(nameof(ProfileSaveErrorCount));
        OnPropertyChanged(nameof(ProfileNormalizationCount));
        OnPropertyChanged(nameof(ProfileLoaded));
        OnPropertyChanged(nameof(ProfileLoadTimeText));
        OnPropertyChanged(nameof(ProfileSaveTimeText));
        OnPropertyChanged(nameof(ProfileLoadCount));
        OnPropertyChanged(nameof(ProfileSaveCount));
        OnPropertyChanged(nameof(ProfileSchemaVersion));
        OnPropertyChanged(nameof(ProfileCuteBackgroundCustomPathCleared));
        OnPropertyChanged(nameof(ProfileCuteBackgroundCustomPathClearReason));
        OnPropertyChanged(nameof(RuleMigrationResult));
        OnPropertyChanged(nameof(LastNormalizedSetting));
        OnPropertyChanged(nameof(LogRuleEditorCount));
        OnPropertyChanged(nameof(ActiveEventLogRuleCount));
        OnPropertyChanged(nameof(ActiveHighlightRuleCount));
        OnPropertyChanged(nameof(ActiveViewFilterRuleCount));
        OnPropertyChanged(nameof(EventRuleEditorCount));
        OnPropertyChanged(nameof(HighlightRuleEditorCount));
        OnPropertyChanged(nameof(SavedCommandEditorCount));
        OnPropertyChanged(nameof(CommandSequenceCount));
        RefreshSettingsProperties(includeBackgroundVisualSettings: false);
    }

    private void RefreshSettingsProperties(bool includeBackgroundVisualSettings = true)
    {
        RefreshSerialControlLineProperties();
        OnPropertyChanged(nameof(CanEditConnectionSettings));
        OnPropertyChanged(nameof(CanEditSizeRotationMegabytes));
        OnPropertyChanged(nameof(CanEditLogFileName));
        OnPropertyChanged(nameof(CanEditLogSaveDirectory));
        OnPropertyChanged(nameof(SelectedDataBits));
        OnPropertyChanged(nameof(SelectedParity));
        OnPropertyChanged(nameof(SelectedStopBits));
        OnPropertyChanged(nameof(SelectedHandshake));
        OnPropertyChanged(nameof(DtrEnable));
        OnPropertyChanged(nameof(RtsEnable));
        OnPropertyChanged(nameof(SelectedRxLineEnding));
        OnPropertyChanged(nameof(SelectedRxEncoding));
        OnPropertyChanged(nameof(SelectedRxDisplayMode));
        OnPropertyChanged(nameof(IsHexRxViewSelected));
        OnPropertyChanged(nameof(HexGroupTimeoutMs));
        OnPropertyChanged(nameof(HexGroupTimeoutDraftText));
        OnPropertyChanged(nameof(HasPendingHexGroupTimeout));
        OnPropertyChanged(nameof(HexGroupTimeoutAppliedText));
        OnPropertyChanged(nameof(HexGroupTimeoutHeaderText));
        OnPropertyChanged(nameof(HexGroupTimeoutHeaderMinWidth));
        OnPropertyChanged(nameof(HexGroupTimeoutMsText));
        OnPropertyChanged(nameof(HexGroupTimeoutRecommendationText));
        OnPropertyChanged(nameof(SelectedTxSendMode));
        OnPropertyChanged(nameof(IsTxLineEndingEffective));
        OnPropertyChanged(nameof(TxLineEndingToolTip));
        OnPropertyChanged(nameof(FileLoggingEnabled));
        OnPropertyChanged(nameof(FileLoggingActive));
        OnPropertyChanged(nameof(FileLoggingToggleText));
        OnPropertyChanged(nameof(FileLoggingMainStatusText));
        OnPropertyChanged(nameof(FileLoggingToolTip));
        OnPropertyChanged(nameof(FileLoggingWhileViewPaused));
        OnPropertyChanged(nameof(LogSaveDirectory));
        OnPropertyChanged(nameof(LogDirectoryInput));
        OnPropertyChanged(nameof(LogDirectoryError));
        OnPropertyChanged(nameof(LogDirectoryErrorDetail));
        OnPropertyChanged(nameof(LogFolderSummary));
        OnPropertyChanged(nameof(LogFolderPrefix));
        OnPropertyChanged(nameof(LogFolderSuffix));
        OnPropertyChanged(nameof(SizeRotationEnabled));
        OnPropertyChanged(nameof(SizeRotationMegabytesText));
        OnPropertyChanged(nameof(SessionName));
        OnPropertyChanged(nameof(LogFileName));
        OnPropertyChanged(nameof(ConfiguredLogFileNameDisplayText));
        OnPropertyChanged(nameof(CurrentSessionDisplayText));
        OnPropertyChanged(nameof(SessionStartedTimeText));
        OnPropertyChanged(nameof(LastSessionAction));
        OnPropertyChanged(nameof(LastSessionError));
        OnPropertyChanged(nameof(SessionErrorCount));
        OnPropertyChanged(nameof(ActiveLogFileName));
        OnPropertyChanged(nameof(LastSessionFileAction));
        OnPropertyChanged(nameof(SessionFileNamingErrorCount));
        OnPropertyChanged(nameof(LastSessionFileNamingError));
        OnPropertyChanged(nameof(LastSaveDirectoryAction));
        OnPropertyChanged(nameof(SaveDirectoryBrowseErrorCount));
        OnPropertyChanged(nameof(LastSaveDirectoryError));
        OnPropertyChanged(nameof(MaxVisibleLogLines));
        OnPropertyChanged(nameof(MaxVisibleLogLinesText));
        OnPropertyChanged(nameof(LogMemoryBudgetMiB));
        OnPropertyChanged(nameof(LogMemoryBudgetMiBText));
        OnPropertyChanged(nameof(LastVisibleCapChangeTimeText));
        OnPropertyChanged(nameof(MaxVisibleEventCount));
        OnPropertyChanged(nameof(EffectiveXtermScrollbackSize));
        OnPropertyChanged(nameof(ConfirmBeforeDisconnect));
        NotifyAutoReconnectPropertiesChanged();
        OnPropertyChanged(nameof(IsAutoScrollEnabled));
        OnPropertyChanged(nameof(AutoScrollToolTip));
        OnPropertyChanged(nameof(ShowTimestampInLogView));
        OnPropertyChanged(nameof(ShowRxTxDirectionPrefixInLogView));
        OnPropertyChanged(nameof(SelectedTimestampDisplayFormatOption));
        OnPropertyChanged(nameof(SelectedXtermFontOption));
        OnPropertyChanged(nameof(SelectedAppTheme));
        OnPropertyChanged(nameof(EffectiveXtermFontCssFamily));
        OnPropertyChanged(nameof(XtermFontSize));
        NotifyTerminalConsoleSettingsChanged();
        if (includeBackgroundVisualSettings)
        {
            NotifyBackgroundPresetPropertiesChanged();
            InvalidateBackgroundImage();
            OnPropertyChanged(nameof(CuteBackgroundMode));
            OnPropertyChanged(nameof(CuteBackgroundImagePath));
            OnPropertyChanged(nameof(CuteBackgroundLayerOpacity));
            OnPropertyChanged(nameof(CuteBackgroundOpacity));
            OnPropertyChanged(nameof(CuteBackgroundOpacityPercent));
            OnPropertyChanged(nameof(CuteBackgroundFileExists));
            OnPropertyChanged(nameof(CuteBackgroundLoaded));
            OnPropertyChanged(nameof(CuteBackgroundSource));
            OnPropertyChanged(nameof(CuteBackgroundBundledPath));
            OnPropertyChanged(nameof(CuteBackgroundLoadError));
            OnPropertyChanged(nameof(CuteBackgroundLastAppliedTimeText));
            OnPropertyChanged(nameof(CuteBackgroundApplyCount));
            OnPropertyChanged(nameof(CuteBackgroundImageReloadCount));
            OnPropertyChanged(nameof(CuteBackgroundSkippedUnchangedCount));
        }
        OnPropertyChanged(nameof(ShowMockTestPort));
        OnPropertyChanged(nameof(CurrentPortIsMock));
        OnPropertyChanged(nameof(LastPortRefreshIncludedMock));
        OnPropertyChanged(nameof(LastSuccessfulPort));
        OnPropertyChanged(nameof(LastSuccessfulBaudRate));
        OnPropertyChanged(nameof(LastPortSelectionChangeReason));
        OnPropertyChanged(nameof(LastDisconnectPreservedPort));
        OnPropertyChanged(nameof(LastPortRefreshResult));
        OnPropertyChanged(nameof(SelectedPortAvailable));
        OnPropertyChanged(nameof(MarkerText));
        OnPropertyChanged(nameof(SearchText));
        OnPropertyChanged(nameof(IsSearchCaseSensitive));
        OnPropertyChanged(nameof(IsSearchWholeWord));
        OnPropertyChanged(nameof(IsSearchRegularExpression));
        OnPropertyChanged(nameof(IsEventAutoScrollEnabled));
        OnPropertyChanged(nameof(SelectedMockStressLinesPerSecond));
        OnPropertyChanged(nameof(SelectedMockStressBurstSize));
        OnPropertyChanged(nameof(SelectedMockGeneratorPatternOption));
        OnPropertyChanged(nameof(SelectedMockGeneratorPatternText));
        OnPropertyChanged(nameof(IsMockStressEventInjectionEnabled));
        OnPropertyChanged(nameof(IsMockStressInvalidByteInjectionEnabled));
        OnPropertyChanged(nameof(BeforeContextLines));
        OnPropertyChanged(nameof(AfterContextLines));
        RefreshSettingsApplyStatusProperties();
    }

    private void RefreshLogFileActionProperties()
    {
        OnPropertyChanged(nameof(FileLoggingEnabled));
        OnPropertyChanged(nameof(FileLoggingActive));
        OnPropertyChanged(nameof(FileLoggingToggleText));
        OnPropertyChanged(nameof(FileLoggingMainStatusText));
        OnPropertyChanged(nameof(FileLoggingToolTip));
        OnPropertyChanged(nameof(FileLoggingToolbarToolTip));
        OnPropertyChanged(nameof(CurrentSerialLogPath));
        OnPropertyChanged(nameof(LastLogFileActionStatus));
        OnPropertyChanged(nameof(LogFileActionErrorCount));
        OnPropertyChanged(nameof(LastLogFileActionError));
        OnPropertyChanged(nameof(LastSaveDirectoryAction));
        OnPropertyChanged(nameof(SaveDirectoryBrowseErrorCount));
        OnPropertyChanged(nameof(LastSaveDirectoryError));
        OnPropertyChanged(nameof(LastSessionFileAction));
        OnPropertyChanged(nameof(SessionFileNamingErrorCount));
        OnPropertyChanged(nameof(LastSessionFileNamingError));
        NotifyLogFileActionCommandStates();
    }

    private void RefreshFileLogRuntimeProperties()
    {
        var snapshot = (FileLoggingActive, FileLoggingStatus, _fileLogWriter.CurrentLogFilePath, _fileLogWriter.LastFileError);
        if (_lastFileLogUiSnapshot == snapshot)
        {
            return;
        }

        _lastFileLogUiSnapshot = snapshot;
        OnPropertyChanged(nameof(FileLoggingActive));
        OnPropertyChanged(nameof(FileLoggingToggleText));
        OnPropertyChanged(nameof(FileLoggingMainStatusText));
        OnPropertyChanged(nameof(FileLoggingToolTip));
        OnPropertyChanged(nameof(FileLoggingToolbarToolTip));
        OnPropertyChanged(nameof(CurrentSerialLogPath));
    }

    private void RefreshMockStressProperties()
    {
        OnPropertyChanged(nameof(ShowMockTestPort));
        OnPropertyChanged(nameof(CurrentPortIsMock));
        OnPropertyChanged(nameof(LastPortRefreshIncludedMock));
        OnPropertyChanged(nameof(IsMockStressRunning));
        OnPropertyChanged(nameof(CanStartMockStress));
        OnPropertyChanged(nameof(CanStopMockStress));
        OnPropertyChanged(nameof(MockStressStatusText));
        OnPropertyChanged(nameof(MockGeneratedLineCount));
        OnPropertyChanged(nameof(IsMockNoNewlineActive));
        OnPropertyChanged(nameof(MockNoNewlineEmittedBytes));
        OnPropertyChanged(nameof(SelectedMockGeneratorPatternText));
        OnPropertyChanged(nameof(MockExpectedSequence));
        OnPropertyChanged(nameof(MockLastGeneratedSequence));
        OnPropertyChanged(nameof(MockLastParsedSequence));
        OnPropertyChanged(nameof(MockMissingSequenceCount));
        OnPropertyChanged(nameof(MockDuplicateSequenceCount));
        OnPropertyChanged(nameof(MockOutOfOrderSequenceCount));
        OnPropertyChanged(nameof(MockMalformedSequenceCount));
        OnPropertyChanged(nameof(LastMockSequenceError));
        StartMockStressCommand.NotifyCanExecuteChanged();
        StopMockStressCommand.NotifyCanExecuteChanged();
    }

    private static EventRule CloneEventRule(EventRule rule)
    {
        return new EventRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            MatchDirection = rule.MatchDirection,
            HighlightColor = rule.HighlightColor,
            BackgroundColor = rule.BackgroundColor,
            TrayNotificationEnabled = rule.TrayNotificationEnabled,
            SoundNotificationEnabled = rule.SoundNotificationEnabled,
            PopupNotificationEnabled = rule.PopupNotificationEnabled,
            NotificationCooldownSeconds = rule.NotificationCooldownSeconds,
            ShowInEventList = rule.ShowInEventList,
            TriggerSequenceName = rule.TriggerSequenceName
        };
    }

    private static LogRule CloneLogRule(LogRule rule)
    {
        return rule.Clone();
    }

    private static EventRule CreateEventRuleFromLogRule(LogRule rule)
    {
        return new EventRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            MatchDirection = ConvertDirection(rule.MatchDirection),
            HighlightColor = rule.ForegroundColor,
            BackgroundColor = rule.BackgroundColor,
            TrayNotificationEnabled = rule.TrayNotificationEnabled,
            SoundNotificationEnabled = rule.SoundNotificationEnabled,
            PopupNotificationEnabled = rule.PopupNotificationEnabled,
            NotificationCooldownSeconds = rule.NotificationCooldownSeconds,
            ShowInEventList = rule.UseForEvent,
            TriggerSequenceName = rule.TriggerSequenceName
        };
    }

    private static HighlightRule CreateHighlightRuleFromLogRule(LogRule rule)
    {
        return new HighlightRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            UseAsViewFilter = rule.UseAsViewFilter,
            ForegroundColor = rule.ForegroundColor,
            BackgroundColor = rule.BackgroundColor,
            Priority = rule.Priority,
            MatchDirection = rule.MatchDirection
        };
    }

    private static HighlightRule CloneHighlightRule(HighlightRule rule)
    {
        return new HighlightRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            UseAsViewFilter = rule.UseAsViewFilter,
            ForegroundColor = rule.ForegroundColor,
            BackgroundColor = rule.BackgroundColor,
            Priority = rule.Priority,
            MatchDirection = rule.MatchDirection
        };
    }

    private static EventMatchDirection ConvertDirection(HighlightMatchDirection direction)
    {
        return direction switch
        {
            HighlightMatchDirection.TxOnly => EventMatchDirection.TxOnly,
            HighlightMatchDirection.DeviceRx => EventMatchDirection.DeviceRx,
            HighlightMatchDirection.ExternalTx => EventMatchDirection.ExternalTx,
            HighlightMatchDirection.Both => EventMatchDirection.Both,
            _ => EventMatchDirection.RxOnly
        };
    }

    internal static TxCommand CloneTxCommand(TxCommand command)
    {
        return new TxCommand(command.Name, command.CommandText)
        {
            UseVariables = command.UseVariables,
            TxMode = command.TxMode,
            Group = command.Group,
            LineEndingMode = command.LineEndingMode,
            LibraryId = command.LibraryId,
            OptionalShortcut = command.OptionalShortcut
        };
    }

    internal static CommandSequence CloneCommandSequence(CommandSequence sequence)
    {
        return new CommandSequence
        {
            Name = sequence.Name,
            RepeatCount = sequence.RepeatCount,
            Steps = new ObservableCollection<CommandSequenceStep>(
                sequence.Steps.Select(CloneCommandSequenceStep))
        };
    }

    private static CommandSequenceStep CloneCommandSequenceStep(CommandSequenceStep step)
    {
        return CommandSequenceExecutionPlan.CloneStep(step);
    }

    private void OnBackgroundError(object? sender, string message)
    {
        if (ReferenceEquals(sender, _bridgeService) || ReferenceEquals(sender, _bridgeLogProcessor))
        {
            _bridgeMeter.RecordError(message);
            InvalidateBridgeStatus();
        }
        if (ReferenceEquals(sender, _serialService))
            CaptureSerialConnectionFaultState();
        var source = GetBackgroundHealthSourceName(sender);
        long version;
        lock (_backgroundHealthErrorGate)
        {
            _activeBackgroundHealthErrors[source] = message;
            _pendingBackgroundError = message;
            version = ++_backgroundErrorVersion;
            if (_backgroundErrorPosted) return;
            _backgroundErrorPosted = true;
        }
        // Posting may fail while another producer replaces the message. Give
        // that producer one new attempt. Never spin on a closed dispatcher.
        if (RunOnUiThread(ApplyBackgroundError)) return;
        lock (_backgroundHealthErrorGate)
        {
            if (version == _backgroundErrorVersion)
            {
                _backgroundErrorPosted = false;
                return;
            }
        }
        TryPostBackgroundError();
    }

    private void TryPostBackgroundError()
    {
        if (RunOnUiThread(ApplyBackgroundError)) return;
        lock (_backgroundHealthErrorGate) _backgroundErrorPosted = false;
    }

    private void ApplyBackgroundError()
    {
        string? message;
        lock (_backgroundHealthErrorGate)
        {
            message = _pendingBackgroundError;
            _pendingBackgroundError = null;
            _backgroundErrorPosted = false;
        }
        if (message is null) return;
        _lastBackgroundError = message;
        StatusText = message;
        IsConnected = _serialService.IsConnected;
        OnPropertyChanged(nameof(ConnectionStateText));
        OnPropertyChanged(nameof(CompactConnectionStatusText));
        FooterStatusText = CreateFooterStatus();
        RefreshStatusBar();
    }

    private void SetActiveBackgroundHealthError(object? source, string message)
    {
        SetActiveBackgroundHealthError(GetBackgroundHealthSourceName(source), message);
    }

    private void SetActiveBackgroundHealthError(string sourceKey, string message)
    {
        lock (_backgroundHealthErrorGate)
        {
            _activeBackgroundHealthErrors[sourceKey] = message;
        }
    }

    private void ClearActiveBackgroundHealthError(object? source)
    {
        ClearActiveBackgroundHealthError(GetBackgroundHealthSourceName(source));
    }

    private void ClearActiveBackgroundHealthError(string sourceKey)
    {
        lock (_backgroundHealthErrorGate)
        {
            _activeBackgroundHealthErrors.Remove(sourceKey);
        }
    }

    private string[] GetActiveBackgroundHealthErrors()
    {
        lock (_backgroundHealthErrorGate)
        {
            return _activeBackgroundHealthErrors
                .Select(pair => $"{pair.Key}: {pair.Value}")
                .ToArray();
        }
    }

    private string GetBackgroundHealthSourceName(object? source)
    {
        if (ReferenceEquals(source, _serialService))
        {
            return "Serial service";
        }

        if (ReferenceEquals(source, _logPipeline))
        {
            return "Log pipeline service";
        }

        if (ReferenceEquals(source, _fileLogWriter))
        {
            return "File writer service";
        }

        if (ReferenceEquals(source, _eventDetector))
        {
            return "Event detector service";
        }

        if (ReferenceEquals(source, _bridgeService))
        {
            return "Bridge service";
        }

        if (ReferenceEquals(source, _bridgeLogProcessor))
        {
            return "Bridge log processor service";
        }

        return source?.GetType().Name ?? "Background task";
    }

    private void OnSerialStatusChanged(object? sender, EventArgs args)
    {
        if (IsTxHeld)
        {
            Volatile.Write(ref _autoReconnectArmed, 0);
            if (_autoReconnectCancellation is not null)
                RunOnUiThread(() => { if (IsTxHeld) CancelAutoReconnect(); });
        }
        CaptureSerialConnectionFaultState();
        if (_serialService.IsConnected && string.IsNullOrWhiteSpace(_serialService.LastError))
        {
            ClearActiveBackgroundHealthError(_serialService);
        }

        var successfulSettings = _lastSuccessfulSerialSettings;
        if (!IsModbusBusy && successfulSettings is not null &&
            AutoReconnectPolicy.ShouldStart(
                _currentUiSettings.AutoReconnectEnabled,
                Volatile.Read(ref _autoReconnectArmed) != 0,
                IsMockPortName(successfulSettings.PortName),
                Volatile.Read(ref _shutdownStarted) != 0,
                _serialService.ConnectionState) &&
            Interlocked.CompareExchange(ref _autoReconnectStartQueued, 1, 0) == 0)
        {
            if (!RunOnUiThread(() =>
            {
                Interlocked.Exchange(ref _autoReconnectStartQueued, 0);
                TryStartAutoReconnect();
            }))
                Interlocked.Exchange(ref _autoReconnectStartQueued, 0);
        }

        if (!_serialService.IsConnected &&
            _bridgeService.IsRunning &&
            Interlocked.CompareExchange(ref _bridgeStopForSerialDisconnectRunning, 1, 0) == 0)
        {
            _ = StopBridgeAfterSerialDisconnectAsync();
        }

        Volatile.Write(ref _backgroundStatusSnapshotDirty, 1);
    }

    private void CaptureSerialConnectionFaultState()
    {
        // Keep the failure visible through reconnect cleanup/waiting states.
        // Idle RX, view pause, and a normal manual disconnect never set it.
        var state = _serialService.ConnectionState;
        if (state == SerialConnectionState.Faulted)
            Interlocked.Exchange(ref _serialConnectionFaulted, 1);
        else if (state == SerialConnectionState.Connected && string.IsNullOrWhiteSpace(_serialService.LastError))
            Interlocked.Exchange(ref _serialConnectionFaulted, 0);
    }

    private async Task StopBridgeAfterSerialDisconnectAsync()
    {
        try
        {
            await StopBridgeTransportAsync(disableRequested: false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainViewModel.StopBridgeAfterSerialDisconnectAsync", ex);
            _lastBackgroundError = $"Bridge stop after serial disconnect failed: {ex.Message}";
            SetActiveBackgroundHealthError(_bridgeService, _lastBackgroundError);
        }
        finally
        {
            Volatile.Write(ref _bridgeStopForSerialDisconnectRunning, 0);
            InvalidateBridgeStatus();
        }
    }

    private void RecordPendingUiDrops(int count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _pendingLogDropCount, count);
        }
    }

    private async Task<bool> PrepareLogFileNameForNewRunAsync()
    {
        var requestedName = LogFileName;
        if (!LogFileNamePolicy.TryValidate(requestedName, out var logFileName, out var validationError))
        {
            RecordLogToggleError($"LOG ON failed: {validationError}");
            SetStatus("LOG ON failed. Check the log file name.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(logFileName))
        {
            try
            {
                var version = _logDestinationVersion;
                var directory = LogSaveDirectory;
                var path = Path.Combine(directory, logFileName);
                if (LogDestinationConflict(path) is { } conflict)
                {
                    RecordLogToggleError(conflict);
                    RecordLogFileActionError(conflict);
                    return false;
                }
                _logReservation = LogPathReservation.Acquire(path);
                var exists = await _logFileProbe.ExistsAsync(path, _settingsValidationCancellation.Token);
                if (_settingsValidationCancellation.IsCancellationRequested) return false;
                if (version != _logDestinationVersion || requestedName != LogFileName || directory != LogSaveDirectory)
                {
                    RecordLogToggleError("LOG ON canceled: log destination changed. Check the folder and file name.");
                    SetStatus(LastLogToggleError);
                    return false;
                }
                if (exists)
                {
                    RecordLogToggleError($"LOG ON failed: log file already exists: {path}");
                    SetStatus("LOG ON failed. Choose a new log file name.");
                    return false;
                }
            }
            catch (Exception ex)
            {
                RecordLogToggleError($"LOG ON failed: could not check log file path: {ex.Message}");
                SetStatus("LOG ON failed. Check the log folder and file name.");
                return false;
            }
        }

        CurrentSessionName = logFileName;
        _sessionStartedTime = DateTimeOffset.Now;
        OnPropertyChanged(nameof(SessionStartedTimeText));
        ApplySessionFileNaming(requestNewFile: false);
        return true;
    }

    private void OnPipelineStatusChanged(object? sender, EventArgs args)
    {
        Volatile.Write(ref _backgroundStatusSnapshotDirty, 1);
    }

    private void OnFileLogStatusChanged(object? sender, EventArgs args)
    {
        if (_fileLogWriter.IsRunning && string.IsNullOrWhiteSpace(_fileLogWriter.LastFileError))
        {
            ClearActiveBackgroundHealthError(_fileLogWriter);
        }

        Volatile.Write(ref _fileLogStatusSnapshotDirty, 1);
        Volatile.Write(ref _backgroundStatusSnapshotDirty, 1);
    }

    private void OnEventDetectorStatusChanged(object? sender, EventArgs args)
    {
        if (_eventDetector.IsRunning && string.IsNullOrWhiteSpace(_eventDetector.LastError))
        {
            ClearActiveBackgroundHealthError(_eventDetector);
        }

        Volatile.Write(ref _backgroundStatusSnapshotDirty, 1);
    }

    private void InvalidateBridgeStatus()
    {
        Volatile.Write(ref _bridgeStatusSnapshotDirty, 1);
        Volatile.Write(ref _backgroundStatusSnapshotDirty, 1);
    }

    private void OnBridgeStatusChanged(object? sender, EventArgs args)
    {
        if (_bridgeService.IsRunning && string.IsNullOrWhiteSpace(_bridgeService.LastError))
        {
            ClearActiveBackgroundHealthError(_bridgeService);
        }

        if (!_bridgeService.IsRunning)
        {
            _serialService.SetRawBridgePriorityEnabled(false);
            RunOnUiThread(() =>
            {
                _currentBridgeSettings.Enabled = false;
                NotifyBridgePropertiesChanged();
            });
        }

        InvalidateBridgeStatus();
    }

    private void OnManualTxStateChanged(object? sender, ManualTxStateChangedEventArgs args)
    {
        RunOnUiThread(NotifyManualTxUiStateChanged);
    }

    private void NotifyManualTxUiStateChanged()
    {
        OnPropertyChanged(nameof(ManualTxState));
        OnPropertyChanged(nameof(IsManualTxBusy));
        OnPropertyChanged(nameof(CanSendManualTx));
        OnPropertyChanged(nameof(ManualTxStateText));
        SendCommand.NotifyCanExecuteChanged();
        SendSavedCommandCommand.NotifyCanExecuteChanged();
    }

    private void OnRawBytesReceived(BridgeRxChunk chunk)
    {
        _bridgeService.TryEnqueueDeviceChunk(chunk);
    }

    private void OnBusUtilizationBytesReceived(long generation, ReceivedByteChunk chunk) =>
        _serialBusUtilizationMeter.Offer(
            generation,
            chunk.ReceivedTimestamp / (double)Stopwatch.Frequency,
            chunk.Length,
            chunk.EndsAtNativeIdleBoundary,
            _serialService.AppliedReceiveIdleTimeoutMs);

    private async Task ObserveBridgeProcessedLogsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var line in _bridgeLogProcessor.Logs.ReadAllAsync(cancellationToken))
            {
                if (FanOutLogLine(line, fileEligible: !line.IsPartialRxTerminator, detectEvent: true))
                    _logBatchDispatcher.RequestEarlyDrain();
                Interlocked.Increment(ref _observedBridgeLogLineCount);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainViewModel.ObserveBridgeProcessedLogsAsync", ex);
            _lastBackgroundError = $"Bridge log observer failed: {ex.Message}";
            SetActiveBackgroundHealthError(BridgeProcessedObserverHealthKey, _lastBackgroundError);
            InvalidateBridgeStatus();
        }
    }

    private void OnStatusTimerTick(DispatcherQueueTimer sender, object args) =>
        RuntimeDiagnostics.RunTimerTick(this, static owner => owner.RefreshStatusOnTick());

    private void RefreshStatusOnTick()
    {
        if (IsShuttingDown) return;
        // A rejected post retains its message even if no more errors arrive.
        bool retry;
        lock (_backgroundHealthErrorGate)
        {
            retry = !_backgroundErrorPosted && _pendingBackgroundError is not null;
            if (retry) _backgroundErrorPosted = true;
        }
        if (retry) TryPostBackgroundError();
        using var work = UiWorkScope.Start();
        RefreshSerialControlLineProperties(onlyIfChanged: true);
        RefreshSequenceTxActivity();
        SampleSerialRates();
        // ProtocolView owns the visible role's presentation timer.
        StartResourceSnapshotRefreshIfDue();
        var backgroundStatusChanged = Interlocked.Exchange(ref _backgroundStatusSnapshotDirty, 0) != 0;
        if (Interlocked.Exchange(ref _fileLogStatusSnapshotDirty, 0) != 0)
        {
            RefreshFileLogRuntimeProperties();
        }
        RefreshBridgeStatistics();
        if (backgroundStatusChanged)
        {
            IsConnected = _serialService.IsConnected;
            var connection = (ConnectionStateText, StatusText, IsSerialConnectionFaulted);
            if (_lastTxHeld != IsTxHeld)
            {
                _lastTxHeld = IsTxHeld;
                OnPropertyChanged(nameof(CanSendManualTx));
                OnPropertyChanged(nameof(CanStartBridge));
                OnPropertyChanged(nameof(CanEnableTerminalDirectInput));
                StartBridgeCommand.NotifyCanExecuteChanged();
                NotifyCommandStates();
            }
            if (_lastConnectionRefresh != connection)
            {
                _lastConnectionRefresh = connection;
                OnPropertyChanged(nameof(ConnectionStateText));
                OnPropertyChanged(nameof(CompactConnectionStatusText));
            }
        }
        // File flushes, parser progress and RX counts share the status tick.
        // They must not invalidate every bridge binding and TX command.
        // Consume the final stop/fault notice even when the bridge is idle.
        if (Interlocked.Exchange(ref _bridgeStatusSnapshotDirty, 0) != 0 ||
            (backgroundStatusChanged && (IsBridgeActive || IsBridgeStarting)))
            NotifyBridgePropertiesChanged();

        RefreshEventStatistics();
        RefreshSerialBusUtilizationMeasurement();
        if (IsMockStressRunning)
        {
            RefreshMockStressProperties();
        }

        RefreshStatusBar();
    }

    private void RestartSerialBusUtilizationMeasurement(string reason)
    {
        _serialBusUtilizationMeter.Stop();
        _serialBusUtilizationSnapshot = default;
        _serialBusFrameFormatText = string.Empty;
        _serialBusMeasurementStartedAt = null;
        _lastSerialBusMeasurementResetReason = string.IsNullOrWhiteSpace(reason)
            ? "measurement restarted"
            : reason.Trim();

        if (IsConnected && IsHexRxViewSelected)
        {
            var settings = (_lastSuccessfulSerialSettings ?? CreateCurrentSettings()).Clone();
            _serialBusUtilizationMeter.Start(
                GetMonotonicSeconds(),
                _serialService.ReceiveSessionGeneration,
                settings.BaudRate,
                settings.DataBits,
                settings.Parity,
                settings.StopBits);
            _serialBusMeasurementStartedAt = DateTimeOffset.Now;
            var bitsPerCharacter = SerialBusUtilizationMeter.CalculateBitsPerCharacter(
                settings.DataBits,
                settings.Parity,
                settings.StopBits);
            _serialBusFrameFormatText =
                $"Frame {settings.DataBits}{FormatParityCode(settings.Parity)}{FormatStopBitsCode(settings.StopBits)} " +
                FormattableString.Invariant($"({bitsPerCharacter:0.#} bits/character).");
        }

        NotifySerialBusUtilizationChanged();
    }

    private void RefreshSerialBusUtilizationMeasurement()
    {
        if (!IsConnected || !IsHexRxViewSelected)
        {
            if (_serialBusUtilizationMeter.IsActive || _serialBusUtilizationSnapshot.IsAvailable)
            {
                RestartSerialBusUtilizationMeasurement(
                    IsHexRxViewSelected ? "serial connection inactive" : "Terminal mode selected");
            }

            return;
        }

        if (!_serialBusUtilizationMeter.IsActive)
        {
            RestartSerialBusUtilizationMeasurement("HEX measurement synchronized");
            return;
        }

        _serialBusUtilizationSnapshot = _serialBusUtilizationMeter.Sample(GetMonotonicSeconds());
        NotifySerialBusUtilizationChanged();
    }

    private void NotifySerialBusUtilizationChanged()
    {
        OnPropertyChanged(nameof(SerialBusUtilizationHeaderText));
        OnPropertyChanged(nameof(SerialBusUtilizationHeaderMinWidth));
        OnPropertyChanged(nameof(SerialBusUtilizationToolTip));
    }

    private static double GetMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    internal static string FormatParityCode(SerialParityMode parity) => parity switch
    {
        SerialParityMode.Odd => "O",
        SerialParityMode.Even => "E",
        SerialParityMode.Mark => "M",
        SerialParityMode.Space => "S",
        _ => "N"
    };

    internal static string FormatStopBitsCode(SerialStopBitsMode stopBits) => stopBits switch
    {
        SerialStopBitsMode.OnePointFive => "1.5",
        SerialStopBitsMode.Two => "2",
        _ => "1"
    };

    internal void ReportDialogError(string message)
    {
        _lastBackgroundError = $"Dialog failed: {message}";
        SetStatus(_lastBackgroundError);
        RefreshStatusBar();
    }

    private void SetStatus(string message)
    {
        RunOnUiThread(() => StatusText = message);
    }

    private void SetFooter(string message)
    {
        RunOnUiThread(() => FooterStatusText = message);
    }

    internal static string FormatUptime(TimeSpan elapsed) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");

    private string CreateFooterStatus()
    {
        return
            $"{HealthStateText} | " +
            $"Uptime {FormatUptime(_connectionUptime?.Elapsed ?? TimeSpan.Zero)} | " +
            $"{CreateTxStatus()} | " +
            $"RX {_logPipeline.ParsedLineCount:N0} l / {_serialService.ReceivedByteCount:N0} B | " +
            $"Drop RX/F/UI {RecordedRxDropCount:N0}/{_fileLogWriter.DroppedLineCount:N0}/{RecordedUiDropCount:N0} | " +
            $"Lost F {_fileLogWriter.AbandonedLineCount:N0} | " +
            $"PS {TotalViewPauseOmittedLineCount:N0} | " +
            $"Events {_eventDetector.Statistics.Total:N0} | " +
            CreateResourceStatusText() + " | " +
            $"DRV F/P/O/RX {_serialService.SerialFrameErrorCount:N0}/{_serialService.SerialParityErrorCount:N0}/{_serialService.SerialOverrunErrorCount:N0}/{_serialService.SerialRxOverErrorCount:N0} | " +
            CreateLogFileStatusText();
    }

    private string CreateResourceStatusText()
    {
        var diskText = _hasResourceSnapshot && DiskTotalBytes > 0
            ? $"Disk {FormatByteSize(DiskFreeBytes)} {DiskFreePercent:0.#}%"
            : "Disk n/a";
        var sessionText = _hasResourceSnapshot
            ? FormatByteSize(CurrentSessionLogSizeBytes)
            : "n/a";
        var memoryText = _hasResourceSnapshot
            ? FormatByteSize(ProcessWorkingSetBytes)
            : "n/a";

        return $"{diskText} | Session {sessionText} | Mem {memoryText} | " +
               $"UI {Log.TotalRetainedLineCount:N0}/{Log.Capacity:N0} | " +
               $"Q F/E/U {_fileLogWriter.PendingRequestCount:N0}/{_eventDetector.PendingInputLineCount:N0}/{TotalPendingUiCount:N0}";
    }

    private string CreateLogFileStatusText()
    {
        var status = FileLoggingStatus;
        var path = _fileLogWriter.CurrentLogFilePath;
        return string.IsNullOrWhiteSpace(path)
            ? $"File {status}"
            : $"File {status} {Path.GetFileName(path)}";
    }

    private void RefreshHealthSummary()
    {
        var reasons = new List<string>();
        var hasError = false;
        var hasWarning = false;

        if (IsTxHeld)
        {
            hasError = true;
            reasons.Add(TxHoldText);
        }

        foreach (var backgroundError in GetActiveBackgroundHealthErrors())
        {
            hasError = true;
            reasons.Add($"Active background error: {backgroundError}");
        }

        if (!string.IsNullOrWhiteSpace(_lastRuntimeError) &&
            _lastRuntimeErrorTime is { } runtimeErrorTime &&
            DateTimeOffset.UtcNow - runtimeErrorTime <= RecentRuntimeHealthErrorDuration)
        {
            hasWarning = true;
            reasons.Add($"Recent runtime error: {TruncateStatusText(_lastRuntimeError, 240)}");
        }

        var missingMockLines = RecordedRxDropCount;
        if (missingMockLines > 0)
        {
            hasError = true;
            reasons.Add($"Missing mock sequences: {missingMockLines:N0}");
        }

        var fileWriterDroppedSinceBaseline = Math.Max(
            0,
            _fileLogWriter.DroppedLineCount - _fileWriterDroppedHealthBaseline);
        if (FileLoggingEnabled && fileWriterDroppedSinceBaseline > 0)
        {
            hasError = true;
            reasons.Add($"File writer dropped lines: {fileWriterDroppedSinceBaseline:N0}");
        }

        if (_eventDetector.DroppedInputLineCount > 0)
        {
            hasError = true;
            reasons.Add($"Event detector dropped input lines: {_eventDetector.DroppedInputLineCount:N0}");
        }

        if (_eventDetector.DroppedOutputEventCount > 0)
        {
            hasError = true;
            reasons.Add($"Event detector dropped output events: {_eventDetector.DroppedOutputEventCount:N0}");
        }

        if (XtermAppendErrorCount > 0)
        {
            hasError = true;
            reasons.Add($"xterm append errors: {XtermAppendErrorCount:N0}");
        }

        var fileWriterErrorsSinceBaseline = Math.Max(
            0,
            _fileLogWriter.FileErrorCount - _fileWriterErrorHealthBaseline);
        if (FileLoggingEnabled && fileWriterErrorsSinceBaseline > 0)
        {
            hasError = true;
            reasons.Add($"File writer errors: {fileWriterErrorsSinceBaseline:N0}");
        }

        var serialConnectionErrorsSinceBaseline = Math.Max(
            0,
            _serialService.ConnectionErrorCount - _serialConnectionErrorHealthBaseline);
        if (serialConnectionErrorsSinceBaseline > 0)
        {
            hasError = true;
            reasons.Add($"Serial connection errors: {serialConnectionErrorsSinceBaseline:N0}");
        }

        if (BridgeDroppedChunkCount > 0)
        {
            hasError = true;
            reasons.Add($"Bridge dropped chunks: {BridgeDroppedChunkCount:N0}");
        }

        var diskSpaceCritical =
            _hasResourceSnapshot &&
            DiskTotalBytes > 0 &&
            (DiskFreeBytes < DiskErrorFreeBytes || DiskFreePercent < 2);
        if (diskSpaceCritical)
        {
            hasError = true;
            reasons.Add($"Log disk space critically low: {FormatByteSize(DiskFreeBytes)} ({DiskFreePercent:0.#}%)");
        }

        if (PendingVisualLineCount >= PendingVisualWarningThreshold)
        {
            hasWarning = true;
            reasons.Add($"Pending visual lines high: {PendingVisualLineCount:N0}");
        }

        if (IsVisualAppendSuspendedForMinimize &&
            MinimizedVisualCoalescedLineCount >= PendingVisualWarningThreshold)
        {
            hasWarning = true;
            reasons.Add($"Minimized visual backlog high: {MinimizedVisualCoalescedLineCount:N0}");
        }

        if (Log.DroppedPendingLineCount > 0)
        {
            hasWarning = true;
            reasons.Add($"UI pending lines dropped: {Log.DroppedPendingLineCount:N0}");
        }

        if (_eventDetector.ContextCaptureDroppedCount > 0)
        {
            hasWarning = true;
            reasons.Add($"Event context captures dropped: {_eventDetector.ContextCaptureDroppedCount:N0}");
        }

        if (_eventDetector.MaxContextCaptureScanCount >= 500)
        {
            hasWarning = true;
            reasons.Add($"Event context scan fan-out high: {_eventDetector.MaxContextCaptureScanCount:N0}");
        }

        if (_eventDetector.IsContextCaptureOverloadActive)
        {
            hasWarning = true;
            reasons.Add($"Event context overload active: {_eventDetector.ActivePendingContextCount:N0} pending");
        }

        if (_eventDetector.ContextCaptureOverloadSkippedCount > 0)
        {
            hasWarning = true;
            reasons.Add($"Event contexts skipped during overload: {_eventDetector.ContextCaptureOverloadSkippedCount:N0}");
        }

        if (EventUiDroppedCount > 0)
        {
            hasWarning = true;
            reasons.Add($"UI event list updates dropped: {EventUiDroppedCount:N0}");
        }

        if (EventContextUiDroppedCount > 0)
        {
            hasWarning = true;
            reasons.Add($"UI event context updates dropped: {EventContextUiDroppedCount:N0}");
        }

        if (_eventDetector.ContextCaptureFailedCount > 0)
        {
            hasWarning = true;
            reasons.Add($"Event context captures failed: {_eventDetector.ContextCaptureFailedCount:N0}");
        }

        if (Log.XtermFormattingErrorCount > 0)
        {
            hasWarning = true;
            reasons.Add($"xterm formatting errors: {Log.XtermFormattingErrorCount:N0}");
        }

        if (XtermLayoutErrorCount > 0)
        {
            hasWarning = true;
            reasons.Add($"xterm layout errors: {XtermLayoutErrorCount:N0}");
        }

        if (XtermFontLoadWarningCount > 0)
        {
            hasWarning = true;
            reasons.Add($"xterm font fallback warnings: {XtermFontLoadWarningCount:N0}");
        }

        var diskSpaceLow =
            _hasResourceSnapshot &&
            DiskTotalBytes > 0 &&
            !diskSpaceCritical &&
            (DiskFreeBytes < DiskWarningFreeBytes || DiskFreePercent < 10);
        if (diskSpaceLow)
        {
            hasWarning = true;
            reasons.Add($"Log disk space low: {FormatByteSize(DiskFreeBytes)} ({DiskFreePercent:0.#}%)");
        }

        if (FileLoggingEnabled &&
            _hasResourceSnapshot &&
            !string.IsNullOrWhiteSpace(_resourceSnapshotError))
        {
            hasWarning = true;
            reasons.Add($"Resource status unavailable: {_resourceSnapshotError}");
        }

        if (BridgeErrorCount > 0)
        {
            hasWarning = true;
            reasons.Add($"Bridge errors: {BridgeErrorCount:N0}");
        }

        if (_bridgeLogProcessor.DroppedInputChunkCount > 0 ||
            _bridgeLogProcessor.DroppedOutputLineCount > 0)
        {
            hasWarning = true;
            reasons.Add(
                $"Bridge log processing drops: input {_bridgeLogProcessor.DroppedInputChunkCount:N0}, " +
                $"output {_bridgeLogProcessor.DroppedOutputLineCount:N0}");
        }

        if (_bridgeLogProcessor.DecodeErrorCount > 0)
        {
            hasWarning = true;
            reasons.Add($"Bridge decode errors: {_bridgeLogProcessor.DecodeErrorCount:N0}");
        }

        if (BridgePriorityDroppedPipelineChunkCount > 0)
        {
            hasWarning = true;
            reasons.Add($"Bridge-priority parser chunks dropped: {BridgePriorityDroppedPipelineChunkCount:N0}");
        }

        var decodeErrorCount = _logPipeline.DecodeErrorCount;
        if ((!_hasHealthDecodeBaseline || decodeErrorCount > _lastHealthObservedDecodeErrorCount) &&
            decodeErrorCount > 0)
        {
            hasWarning = true;
            reasons.Add($"Decode errors increased to: {decodeErrorCount:N0}");
        }

        _lastHealthObservedDecodeErrorCount = decodeErrorCount;
        _hasHealthDecodeBaseline = true;

        HealthStateText = hasError
            ? "ERROR"
            : hasWarning
                ? "WARNING"
                : "HEALTH OK";
        var noIssuesText = UiText.Get("NoHealthIssues", "No health issues.");
        HealthReasonDetails = reasons.Count == 0
            ? noIssuesText
            : string.Join(Environment.NewLine, reasons);
        HealthReasonSummary = CreateHealthReasonSummary(
            reasons,
            maxVisibleReasons: 5,
            noIssuesText,
            UiText.Get("AdditionalHealthReasonsFormat", "+{0} more"));
    }

    internal static string CreateHealthReasonSummary(
        IReadOnlyList<string> reasons,
        int maxVisibleReasons,
        string noIssuesText,
        string additionalReasonsFormat)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxVisibleReasons, 1);

        if (reasons.Count == 0)
        {
            return noIssuesText;
        }

        var visibleReasons = reasons.Take(maxVisibleReasons).ToList();
        var hiddenReasonCount = reasons.Count - visibleReasons.Count;
        if (hiddenReasonCount > 0)
        {
            visibleReasons.Add(string.Format(
                CultureInfo.CurrentCulture,
                additionalReasonsFormat,
                hiddenReasonCount));
        }

        return string.Join(Environment.NewLine, visibleReasons);
    }

    private void StartResourceSnapshotRefreshIfDue()
    {
        var lastRefreshTicks = Interlocked.Read(ref _lastResourceSnapshotUtcTicks);
        var now = DateTimeOffset.UtcNow;
        if (lastRefreshTicks > 0 &&
            now - new DateTimeOffset(lastRefreshTicks, TimeSpan.Zero) < ResourceSnapshotRefreshInterval)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _resourceSnapshotRefreshInProgress, 1, 0) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _lastResourceSnapshotUtcTicks, now.UtcTicks);
        var saveDirectory = LogSaveDirectory;
        var serialLogPath = CurrentSerialLogPath;
        _ = RefreshResourceSnapshotAsync(saveDirectory, serialLogPath);
    }

    private async Task RefreshResourceSnapshotAsync(
        string saveDirectory,
        string serialLogPath)
    {
        ResourceSnapshot snapshot;
        try
        {
            snapshot = await Task.Run(() => CaptureResourceSnapshot(saveDirectory, serialLogPath));
        }
        catch (Exception ex)
        {
            snapshot = new ResourceSnapshot(0, 0, 0, 0, ex.Message, string.Empty, null);
        }
        finally
        {
            Interlocked.Exchange(ref _resourceSnapshotRefreshInProgress, 0);
        }

        RunOnUiThread(() => ApplyResourceSnapshot(snapshot));
    }

    private static ResourceSnapshot CaptureResourceSnapshot(
        string saveDirectory,
        string serialLogPath)
    {
        long diskFreeBytes = 0;
        long diskTotalBytes = 0;
        var errors = new List<string>();

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(saveDirectory));
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new InvalidOperationException("Log drive could not be resolved.");
            }

            var drive = new DriveInfo(root);
            diskFreeBytes = drive.AvailableFreeSpace;
            diskTotalBytes = drive.TotalSize;
        }
        catch (Exception ex)
        {
            errors.Add($"disk: {ex.Message}");
        }

        long sessionLogSizeBytes = 0;
        if (!string.IsNullOrWhiteSpace(serialLogPath))
        {
            try
            {
                var file = new FileInfo(serialLogPath);
                if (file.Exists)
                {
                    sessionLogSizeBytes = file.Length;
                }
            }
            catch (Exception ex)
            {
                errors.Add($"log size: {ex.Message}");
            }
        }

        long processWorkingSetBytes = 0;
        try
        {
            using var process = Process.GetCurrentProcess();
            processWorkingSetBytes = process.WorkingSet64;
        }
        catch (Exception ex)
        {
            errors.Add($"memory: {ex.Message}");
        }

        var lastRuntimeError = RuntimeDiagnostics.ReadLastError();
        DateTimeOffset? lastRuntimeErrorTime = null;
        if (!string.IsNullOrWhiteSpace(lastRuntimeError))
        {
            try
            {
                lastRuntimeErrorTime = File.GetLastWriteTimeUtc(RuntimeDiagnostics.LastErrorPath);
            }
            catch (Exception ex)
            {
                errors.Add($"runtime error timestamp: {ex.Message}");
            }
        }

        return new ResourceSnapshot(
            diskFreeBytes,
            diskTotalBytes,
            sessionLogSizeBytes,
            processWorkingSetBytes,
            string.Join("; ", errors),
            lastRuntimeError,
            lastRuntimeErrorTime);
    }

    private void ApplyResourceSnapshot(ResourceSnapshot snapshot)
    {
        Interlocked.Exchange(ref _diskFreeBytes, Math.Max(0, snapshot.DiskFreeBytes));
        Interlocked.Exchange(ref _diskTotalBytes, Math.Max(0, snapshot.DiskTotalBytes));
        Interlocked.Exchange(ref _currentSessionLogSizeBytes, Math.Max(0, snapshot.CurrentSessionLogSizeBytes));
        Interlocked.Exchange(ref _processWorkingSetBytes, Math.Max(0, snapshot.ProcessWorkingSetBytes));
        _resourceSnapshotError = snapshot.Error;
        _lastRuntimeError = snapshot.LastRuntimeError;
        _lastRuntimeErrorTime = snapshot.LastRuntimeErrorTime;
        _hasResourceSnapshot = true;

        OnPropertyChanged(nameof(DiskFreeBytes));
        OnPropertyChanged(nameof(DiskTotalBytes));
        OnPropertyChanged(nameof(DiskFreePercent));
        OnPropertyChanged(nameof(CurrentSessionLogSizeBytes));
        OnPropertyChanged(nameof(ProcessWorkingSetBytes));
        RefreshStatusBar();
    }

    private static string FormatByteSize(long bytes)
    {
        var value = Math.Max(0, bytes);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unitIndex = 0;
        var displayValue = (double)value;
        while (displayValue >= 1024 && unitIndex < units.Length - 1)
        {
            displayValue /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:N0} {units[unitIndex]}"
            : $"{displayValue:0.#} {units[unitIndex]}";
    }

    private static string TruncateStatusText(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var compact = text.ReplaceLineEndings(" ").Trim();
        return compact.Length <= maxLength
            ? compact
            : compact[..Math.Max(0, maxLength - 3)] + "...";
    }

    private static string NormalizeSelectedSearchText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var compact = text.ReplaceLineEndings(" ").Trim();
        while (compact.Contains("  ", StringComparison.Ordinal))
        {
            compact = compact.Replace("  ", " ", StringComparison.Ordinal);
        }

        return compact.Length <= 200 ? compact : compact[..200];
    }

    private void RefreshStatusBar()
    {
        RefreshHealthSummary();
        var footerStatus = CreateFooterStatus();
        if (!string.Equals(FooterStatusText, footerStatus, StringComparison.Ordinal))
        {
            FooterStatusText = footerStatus;
        }
    }
    private string GetLogFolderPath()
    {
        return LogSaveDirectory;
    }

    private bool RunOnUiThread(Action action)
    {
        try
        {
            if (_dispatcherQueue.HasThreadAccess)
            {
                RunUpdate();
                return true;
            }
            if (_dispatcherQueue.TryEnqueue(RunUpdate)) return true;
            RecordStatusChangedThreadMarshalErrorWithoutUi("DispatcherQueue rejected UI update.");
        }
        catch (Exception ex)
        {
            RecordStatusChangedThreadMarshalErrorWithoutUi($"DispatcherQueue unavailable: {ex.Message}");
        }
        return false;

        void RunUpdate()
        {
            try { action(); }
            catch (Exception ex)
            {
                RecordStatusChangedThreadMarshalError($"UI update failed: {ex.Message}");
            }
        }
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanEditBackgroundPresets));
        SelectBackgroundPresetCommand.NotifyCanExecuteChanged();
        SelectBackgroundAnchorCommand.NotifyCanExecuteChanged();
        ResetCuteBackgroundCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEditSerialParameters));
        RefreshSerialControlLineProperties();
        OnPropertyChanged(nameof(CanManualDisconnect));
        OnPropertyChanged(nameof(CanToggleConnection));
        ConnectCommand.NotifyCanExecuteChanged();
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        SendCommand.NotifyCanExecuteChanged();
        SendSavedCommandCommand.NotifyCanExecuteChanged();
        AddMarkerCommand.NotifyCanExecuteChanged();
        AddDefaultMarkerCommand.NotifyCanExecuteChanged();
        SetSessionCommand.NotifyCanExecuteChanged();
        EndSessionCommand.NotifyCanExecuteChanged();
        SaveProfileCommand.NotifyCanExecuteChanged();
        LoadProfileCommand.NotifyCanExecuteChanged();
        ResetProfileCommand.NotifyCanExecuteChanged();
        SelectLatestEventCommand.NotifyCanExecuteChanged();
        StartMockStressCommand.NotifyCanExecuteChanged();
        StopMockStressCommand.NotifyCanExecuteChanged();
        ResetMockStressCountersCommand.NotifyCanExecuteChanged();
        SendMockCrlfCommand.NotifyCanExecuteChanged();
        RunCommandSequenceCommand.NotifyCanExecuteChanged();
        StopCommandSequenceCommand.NotifyCanExecuteChanged();
        NotifySequenceDebugCommandStates();
        NotifyLogFileActionCommandStates();
        RefreshModbusAvailability();
    }

    private void NotifyLogFileActionCommandStates()
    {
        OpenCurrentSerialLogCommand.NotifyCanExecuteChanged();
        CopySerialLogPathCommand.NotifyCanExecuteChanged();
        ToggleFileLoggingCommand.NotifyCanExecuteChanged();
    }

    private void NotifyFileLoggingStateChanged()
    {
        OnPropertyChanged(nameof(FileLoggingEnabled));
        OnPropertyChanged(nameof(FileLoggingActive));
        OnPropertyChanged(nameof(FileLoggingToggleText));
        OnPropertyChanged(nameof(FileLoggingMainStatusText));
        OnPropertyChanged(nameof(FileLoggingToolTip));
        OnPropertyChanged(nameof(FileLoggingWhileViewPaused));
        OnPropertyChanged(nameof(CanEditLogFileName));
        OnPropertyChanged(nameof(CanEditLogSaveDirectory));
        OnPropertyChanged(nameof(CurrentSerialLogPath));
        SetFooter(CreateFooterStatus());
        RefreshLogFileActionProperties();
        NotifyLogFileActionCommandStates();
        RefreshStatusBar();
    }

    private void NotifySearchCommandStates()
    {
        FindNextCommand.NotifyCanExecuteChanged();
        FindPreviousCommand.NotifyCanExecuteChanged();
        SearchVisibleLogCommand.NotifyCanExecuteChanged();
        RefreshSearchResultsCommand.NotifyCanExecuteChanged();
        PreviousSearchResultsPageCommand.NotifyCanExecuteChanged();
        NextSearchResultsPageCommand.NotifyCanExecuteChanged();
    }

    private enum SearchMove
    {
        None,
        Next,
        Previous
    }
}
