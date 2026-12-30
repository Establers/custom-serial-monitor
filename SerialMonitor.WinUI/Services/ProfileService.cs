using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.ObjectModel;
using System.Text;
using System.Security.Cryptography;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed class ProfileService : IProfileService
{
    private const int MinVisibleLogLines = 1_000;
    private const int MaxVisibleLogLines = UiSettings.MaxVisibleLogLinesLimit;
    private const int MinHexGroupTimeoutMs = 1;
    private const int MaxHexGroupTimeoutMs = 5_000;
    private const int MinMockStressLinesPerSecond = 1;
    private const int MaxMockStressLinesPerSecond = 50_000;
    private const int MinMockStressBurstSize = 1;
    private const int MaxMockStressBurstSize = 10_000;
    private const double MinCuteBackgroundOpacity = 0.0;
    private const double MaxCuteBackgroundOpacity = 1.0;
    private const int MaxSequenceDelayAfterMs = SerialMonitor.Core.Sequences.SequenceRunStep.MaxDelayMs;
    private const int MaxCommandHistoryCount = 100;
    private const int CurrentProfileSchemaVersion = 1;
    private const long MinSizeRotationBytes = 1_048_576;
    private const long MaxSizeRotationBytes = 10L * 1024 * 1024 * 1024;

    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly IBackgroundImageStore _backgroundImages = new BackgroundImageStore();
    private readonly Dictionary<string, Dictionary<string, InstanceInputHistory>> _tabHistories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, InstanceInputHistory>> _historyBaselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _sequenceBaselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _sequenceBaselineOrder = [];
    private readonly Dictionary<string, string> _failedLoadDiskHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _loadedProfileHashes = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };

    private long _loadErrorCount;
    private long _saveErrorCount;
    private long _profileNormalizationCount;
    private long _loadCount;
    private long _saveCount;
    private long _invalidRuleColorFallbackCount;
    private DateTimeOffset? _lastLoadTime;
    private DateTimeOffset? _lastSaveTime;
    private bool _hasLoadedProfile;
    private bool _lastCuteBackgroundCustomPathCleared;
    private string _lastCuteBackgroundCustomPathClearReason = "No custom cute background path was cleared.";
    private int _lastSchemaVersion = CurrentProfileSchemaVersion;

    static ProfileService()
    {
        Options.Converters.Add(new JsonStringEnumConverter());
    }

    public string DefaultProfilePath { get; internal init; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SerialMonitor",
            "profiles",
            "default.json");

    public string LastStatus { get; private set; } = "Profile service initialized.";

    public string? LastError { get; private set; }

    public long LoadErrorCount => Interlocked.Read(ref _loadErrorCount);

    public long SaveErrorCount => Interlocked.Read(ref _saveErrorCount);

    public long ProfileNormalizationCount => Interlocked.Read(ref _profileNormalizationCount);

    public bool HasLoadedProfile => _hasLoadedProfile;

    public DateTimeOffset? LastLoadTime => _lastLoadTime;

    public DateTimeOffset? LastSaveTime => _lastSaveTime;

    public long LoadCount => Interlocked.Read(ref _loadCount);

    public long SaveCount => Interlocked.Read(ref _saveCount);

    public int LastSchemaVersion => _lastSchemaVersion;

    public string LastRuleMigrationResult { get; private set; } = "No rule migration has run.";

    public long InvalidRuleColorFallbackCount => Interlocked.Read(ref _invalidRuleColorFallbackCount);

    public bool LastCuteBackgroundCustomPathCleared => _lastCuteBackgroundCustomPathCleared;

    public string LastCuteBackgroundCustomPathClearReason => _lastCuteBackgroundCustomPathClearReason;

    public AppProfile CreateDefaultProfile()
    {
        var serialSettings = new SerialSettings();
        var uiSettings = new UiSettings
        {
            HexGroupTimeoutMs = HexGroupTimingPolicy.GetDefaultTimeoutMilliseconds(serialSettings),
            HexGroupTimeoutUserConfigured = false
        };
        var logSettings = new LogSettings
        {
            SaveDirectory = serialSettings.SaveDirectory
        };

        return new AppProfile
        {
            ProfileSchemaVersion = CurrentProfileSchemaVersion,
            Name = "Default",
            SerialSettings = serialSettings,
            LogSettings = logSettings,
            UiSettings = uiSettings,
            EventContextSettings = new EventContextSettings(),
            BridgeSettings = new BridgeSettings(),
            LogRules = new List<LogRule>
            {
                new()
                {
                    Name = "fault",
                    Keyword = "fault",
                    UseForEvent = true,
                    UseForHighlight = true,
                    UseAsViewFilter = true,
                    ForegroundColor = "Red",
                    Priority = 100,
                    MatchDirection = HighlightMatchDirection.RxOnly
                },
                new()
                {
                    Name = "[E]",
                    Keyword = "[E]",
                    UseForEvent = true,
                    UseForHighlight = true,
                    UseAsViewFilter = true,
                    ForegroundColor = "Red",
                    Priority = 100,
                    MatchDirection = HighlightMatchDirection.RxOnly
                },
                new()
                {
                    Name = "Error",
                    Keyword = "Error",
                    UseForEvent = true,
                    UseForHighlight = true,
                    UseAsViewFilter = true,
                    ForegroundColor = "Red",
                    Priority = 100,
                    MatchDirection = HighlightMatchDirection.RxOnly
                },
                new()
                {
                    Name = "[W]",
                    Keyword = "[W]",
                    UseForEvent = true,
                    UseForHighlight = true,
                    UseAsViewFilter = true,
                    ForegroundColor = "Orange",
                    Priority = 50,
                    MatchDirection = HighlightMatchDirection.RxOnly
                },
                new()
                {
                    Name = "warn",
                    Keyword = "warn",
                    UseForEvent = true,
                    UseForHighlight = true,
                    UseAsViewFilter = true,
                    ForegroundColor = "Orange",
                    Priority = 50,
                    MatchDirection = HighlightMatchDirection.RxOnly
                }
            },
            EventRules = new List<EventRule>
            {
                new() { Name = "fault", Keyword = "fault", HighlightColor = "Red" },
                new() { Name = "[E]", Keyword = "[E]", HighlightColor = "Red" },
                new() { Name = "Error", Keyword = "Error", HighlightColor = "Red" },
                new() { Name = "[W]", Keyword = "[W]", HighlightColor = "Orange" },
                new() { Name = "warn", Keyword = "warn", HighlightColor = "Orange" }
            },
            HighlightRules = new List<HighlightRule>
            {
                new()
                {
                    Name = "fault",
                    Keyword = "fault",
                    UseAsViewFilter = true,
                    ForegroundColor = "Red",
                    Priority = 100,
                    MatchDirection = HighlightMatchDirection.Both
                },
                new()
                {
                    Name = "[E]",
                    Keyword = "[E]",
                    UseAsViewFilter = true,
                    ForegroundColor = "Red",
                    Priority = 100,
                    MatchDirection = HighlightMatchDirection.Both
                },
                new()
                {
                    Name = "Error",
                    Keyword = "Error",
                    UseAsViewFilter = true,
                    ForegroundColor = "Red",
                    Priority = 100,
                    MatchDirection = HighlightMatchDirection.Both
                },
                new()
                {
                    Name = "[W]",
                    Keyword = "[W]",
                    UseAsViewFilter = true,
                    ForegroundColor = "Orange",
                    Priority = 50,
                    MatchDirection = HighlightMatchDirection.Both
                },
                new()
                {
                    Name = "warn",
                    Keyword = "warn",
                    UseAsViewFilter = true,
                    ForegroundColor = "Orange",
                    Priority = 50,
                    MatchDirection = HighlightMatchDirection.Both
                }
            },
            SavedCommands = new List<TxCommand>
            {
                new("ps", "ps") { LibraryId = new("48e908e0-943f-41b1-a4a5-70c06700c101") },
                new("meminfo", "meminfo") { LibraryId = new("48e908e0-943f-41b1-a4a5-70c06700c102") },
                new("top", "top") { LibraryId = new("48e908e0-943f-41b1-a4a5-70c06700c103") },
                new("top off", "top -t 1") { LibraryId = new("48e908e0-943f-41b1-a4a5-70c06700c104") },
                new("reboot", "reboot") { LibraryId = new("48e908e0-943f-41b1-a4a5-70c06700c105") }
            },
            CommandHistory = new List<CommandHistoryEntry>(),
            CommandSequences = new List<CommandSequence>()
        };
    }

    public Task<AppProfile> LoadAsync(string path, CancellationToken cancellationToken) =>
        LoadAsync(path, requireExisting: false, cancellationToken);

    public Task<AppProfile> LoadExistingAsync(string path, CancellationToken cancellationToken) =>
        LoadAsync(path, requireExisting: true, cancellationToken);

    private async Task<AppProfile> LoadAsync(string path, bool requireExisting, CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                path = Path.GetFullPath(path);
                await using var lease = await ProfileFileLease.AcquireAsync(path, cancellationToken);
                _failedLoadDiskHashes.Remove(path);
                var profile = await LoadCoreAsync(path, requireExisting, cancellationToken);
                _loadedProfileHashes[path] = await TryReadProfileHashAsync(path, cancellationToken);
                ProfileInputHistory.Apply(profile);
                NormalizeSerialTabs(profile);
                RememberSequenceBaseline(path, ProfileSequenceMerge.Snapshot(profile.CommandSequences));
                _historyBaselines[path] = ProfileInputHistory.CapturePorts(profile);
                _tabHistories[path] = CaptureTabHistories(profile);
                var imageWarnings = new List<string>();
                var importedImages = await PreserveBackgroundImagesAsync(path, profile.UiSettings, cancellationToken, imageWarnings);
                // Commit a successful legacy-image migration immediately so deleting
                // the original does not depend on a later clean application exit.
                if (importedImages && LastError is null && imageWarnings.Count == 0)
                {
                    try { await SaveCoreAsync(path, profile, cancellationToken, fileLeaseHeld: true); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { imageWarnings.Add($"Background image migration could not be saved: {ex.Message}"); }
                }
                if (imageWarnings.Count > 0)
                {
                    LastError = string.Join(" ", new[] { LastError }.Concat(imageWarnings).Where(message => !string.IsNullOrWhiteSpace(message)));
                    LastStatus = "Profile loaded; some background images could not be preserved.";
                    Interlocked.Increment(ref _loadErrorCount);
                }
                return profile;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (requireExisting)
                {
                    LastError = ex.Message;
                    LastStatus = "Profile restore failed. Current settings were kept.";
                    Interlocked.Increment(ref _loadErrorCount);
                    RuntimeDiagnostics.RecordError("ProfileService.LoadExistingAsync", ex);
                    throw;
                }
                LastError = $"Profile load failed: {ex.Message}. Using in-memory defaults.";
                LastStatus = "Profile load failed; defaults are active.";
                Interlocked.Increment(ref _loadErrorCount);
                RuntimeDiagnostics.RecordError("ProfileService.LoadAsync", ex);
                var defaults = CreateDefaultProfile();
                _historyBaselines.Remove(path);
                RememberSequenceBaseline(path, ProfileSequenceMerge.Snapshot(defaults.CommandSequences));
                return defaults;
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task<AppProfile> LoadCoreAsync(string path, bool requireExisting, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            // Do not create defaults here. A second Load would then treat them as the saved profile.
            if (requireExisting) throw new FileNotFoundException("Saved profile not found. Restore the file and retry.", path);
            var defaultProfile = CreateDefaultProfile();
            try
            {
                await SaveCoreAsync(path, defaultProfile, cancellationToken, fileLeaseHeld: true);
                LastError = null;
                LastStatus = UiText.Format("ProfileStatusCreated", "Default profile created: {0}", Path.GetFileName(path));
                RecordLoadSuccess(defaultProfile);
                return defaultProfile;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastError = $"Default profile could not be created: {ex.Message}. Defaults remain active for this session.";
                LastStatus = "Default profile creation failed; in-memory defaults are active.";
                Interlocked.Increment(ref _loadErrorCount);
                return defaultProfile;
            }
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var profile = JsonSerializer.Deserialize<AppProfile>(json, Options)
                ?? throw new InvalidDataException("Profile JSON was empty.");
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var rootPropertyNames = document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasConfirmBeforeDisconnect =
                json.IndexOf(nameof(UiSettings.ConfirmBeforeDisconnect), StringComparison.OrdinalIgnoreCase) >= 0;
            var hasShowTimestampInLogView =
                json.IndexOf(nameof(UiSettings.ShowTimestampInLogView), StringComparison.OrdinalIgnoreCase) >= 0;
            var hasHexGroupTimeout =
                json.IndexOf(nameof(UiSettings.HexGroupTimeoutMs), StringComparison.OrdinalIgnoreCase) >= 0;
            var hasHexGroupTimeoutUserConfigured =
                json.IndexOf(nameof(UiSettings.HexGroupTimeoutUserConfigured), StringComparison.OrdinalIgnoreCase) >= 0;
            var hasLogRules =
                rootPropertyNames.Contains(nameof(AppProfile.LogRules));
            var hasEventRules =
                rootPropertyNames.Contains(nameof(AppProfile.EventRules));
            var hasHighlightRules =
                rootPropertyNames.Contains(nameof(AppProfile.HighlightRules));
            var hasSavedCommands =
                json.IndexOf(nameof(AppProfile.SavedCommands), StringComparison.OrdinalIgnoreCase) >= 0;

            if (!hasLogRules) profile.LogRules = null!;
            if (!hasEventRules) profile.EventRules = null!;
            if (!hasHighlightRules) profile.HighlightRules = null!;
            if (!hasSavedCommands) profile.SavedCommands = null!;

            // Profiles written before the explicit-default marker existed may
            // contain a timeout chosen by the user. Mark it before normalization
            // so the stored value is not replaced by a baud-derived default.
            if (hasHexGroupTimeout && !hasHexGroupTimeoutUserConfigured && profile.UiSettings is not null)
                profile.UiSettings.HexGroupTimeoutUserConfigured = true;

            var normalized = NormalizeProfile(profile, out var warning);
            if (!hasConfirmBeforeDisconnect)
            {
                normalized.UiSettings.ConfirmBeforeDisconnect = true;
            }

            if (!hasShowTimestampInLogView)
            {
                normalized.UiSettings.ShowTimestampInLogView = true;
            }

            if (!string.IsNullOrWhiteSpace(warning))
            {
                LastError = warning;
                LastStatus = "Profile loaded with defaults for missing or invalid values.";
                Interlocked.Increment(ref _loadErrorCount);
                Interlocked.Increment(ref _profileNormalizationCount);
                RecordLoadSuccess(normalized);
                return normalized;
            }

            LastError = null;
            LastStatus = UiText.Format("ProfileStatusLoaded", "Profile loaded: {0}", Path.GetFileName(path));
            RecordLoadSuccess(normalized);
            return normalized;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (await TryReadProfileHashAsync(path, cancellationToken) is { } failedHash)
                _failedLoadDiskHashes[path] = failedHash;
            if (requireExisting) throw;
            var backupPath = TryBackupBrokenProfile(path);
            LastError = string.IsNullOrWhiteSpace(backupPath)
                ? $"Profile load failed: {ex.Message}. Using defaults."
                : $"Profile load failed: {ex.Message}. Using defaults. Broken profile backup: {backupPath}";
            LastStatus = string.IsNullOrWhiteSpace(backupPath)
                ? "Profile load failed; defaults are active."
                : "Profile load failed; defaults are active and the broken profile was backed up.";
            Interlocked.Increment(ref _loadErrorCount);
            RuntimeDiagnostics.RecordError("ProfileService.LoadAsync", ex);
            return CreateDefaultProfile();
        }
    }

    // The snapshot includes unsaved edits. Publishing a separate file must not
    // modify the active profile, its merge baselines or its save counters.
    internal static async Task<string> BackupBeforeResetAsync(string path, AppProfile snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var backup = $"{path}.before-reset-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json";
        var temporary = backup + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 32 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, Options, token);
                await stream.FlushAsync(token);
            }
            await ProfileFileCommit.MoveNewAsync(temporary, backup, token);
            return backup;
        }
        finally { TryDeleteFile(temporary); }
    }

    public async Task SaveAsync(string path, AppProfile profile, CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken);
        try
        {
            await SaveCoreAsync(path, profile, cancellationToken);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task SaveSequenceChangeAsync(string path, AppProfile profile, string sequenceName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sequenceName);
        await _ioGate.WaitAsync(cancellationToken);
        try { await SaveCoreAsync(path, profile, cancellationToken, requiredSequenceName: sequenceName); }
        finally { _ioGate.Release(); }
    }

    public async Task SaveLibraryChangeAsync(string path, AppProfile profile, CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken);
        try { await SaveCoreAsync(path, profile, cancellationToken, requireUnchangedProfile: true); }
        finally { _ioGate.Release(); }
    }

    private async Task SaveCoreAsync(string path, AppProfile profile, CancellationToken cancellationToken, bool fileLeaseHeld = false,
        string? requiredSequenceName = null, bool requireUnchangedProfile = false)
    {
        string? tempPath = null;
        string? backupPath = null;
        try
        {
            path = Path.GetFullPath(path);
            await using var lease = fileLeaseHeld ? null : await ProfileFileLease.AcquireAsync(path, cancellationToken);
            // Never overwrite another window's newer profile on a library edit.
            if (requireUnchangedProfile && (!_loadedProfileHashes.TryGetValue(path, out var expected) ||
                expected is null || _failedLoadDiskHashes.ContainsKey(path) ||
                expected != await TryReadProfileHashAsync(path, cancellationToken)))
                throw new ProfileConflictException("Profile changed or could not be verified. Reload the saved profile before editing shared items.");
            var normalized = NormalizeProfile(profile, out _);
            await PreserveBackgroundImagesAsync(path, normalized.UiSettings, cancellationToken);
            var localHistories = ProfileInputHistory.CapturePorts(normalized);
            var local = ProfileSequenceMerge.Clone(normalized.CommandSequences);
            var localBaseline = ProfileSequenceMerge.Snapshot(local);
            var diskProfile = await ReadCurrentProfileAsync(path, cancellationToken);
            var needsHistoryBackup = diskProfile is { PortHistoryMigrationVersion: < 1 };
            var migrateTabs = diskProfile is { SerialTabs: null } && normalized.SerialTabs is { Count: > 0 };
            var tabHistories = CaptureTabHistories(normalized);
            var disk = diskProfile?.CommandSequences ?? [];
            var hasBaseline = _sequenceBaselines.TryGetValue(path, out var baseline);
            if (!hasBaseline && File.Exists(path))
            {
                var diskHashes = ProfileSequenceMerge.Snapshot(disk);
                if (localBaseline.Any(entry => !diskHashes.TryGetValue(entry.Key, out var existing) || existing != entry.Value))
                    throw new ProfileConflictException("Load this profile before changing its sequences. This instance has no comparison baseline; no profile changes were written.");
            }
            baseline ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var merged = ProfileSequenceMerge.Merge(baseline, local, disk);
            if (requiredSequenceName is not null)
            {
                localBaseline.TryGetValue(requiredSequenceName, out var intended);
                ProfileSequenceMerge.Snapshot(merged).TryGetValue(requiredSequenceName, out var committed);
                if (intended != committed)
                    throw new ProfileConflictException("Sequence '" + requiredSequenceName + "' changed in another application instance. Reload the profile before explicitly saving it; no profile changes were written.");
            }
            var persisted = ProfileForPersistence(normalized, merged);
            if (persisted.SerialTabs is { Count: > 0 } tabs)
            {
                var histories = ProfileInputHistory.Merge(_tabHistories.GetValueOrDefault(path), tabHistories,
                    CaptureTabHistories(diskProfile));
                persisted.SerialTabs = tabs.Select(t => t with { History = histories[t.Id.ToString("N")] }).ToList();
            }
            if (diskProfile is not null) ProfileInputHistory.Prepare(diskProfile);
            _historyBaselines.TryGetValue(path, out var historyBaseline);
            persisted.PortHistories = ProfileInputHistory.Merge(historyBaseline, localHistories, diskProfile?.PortHistories);
            persisted.PortHistoryMigrationVersion = 1;
            persisted.LegacyInputHistory = diskProfile?.LegacyInputHistory ?? normalized.LegacyInputHistory;
            persisted.InstanceHistories = diskProfile?.InstanceHistories ?? normalized.InstanceHistories;
            persisted.ActiveHistoryPort = normalized.ActiveHistoryPort;
            persisted.UiSettings = persisted.UiSettings.Clone();
            ProfileInputHistory.Apply(persisted);
            NormalizeRuleSequenceTriggers(persisted.LogRules, merged, new List<string>());
            persisted.EventRules = CreateEventRulesFromLogRules(persisted.LogRules);
            var operationId = Guid.NewGuid().ToString("N");
            tempPath = path + "." + operationId + ".tmp";
            backupPath = path + "." + operationId + ".bak";

            await using (var stream = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 32 * 1024,
                             options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(stream, persisted, Options, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (needsHistoryBackup) await BackupBeforeMigrationAsync(path, "port-history", cancellationToken);
            if (migrateTabs) await BackupBeforeMigrationAsync(path, "tabs", cancellationToken);
            await ProfileFileCommit.CommitAsync(tempPath, path, backupPath, cancellationToken);

            // The GUI still owns its submitted local list. Remembering the merged
            // disk list instead would turn the next stale save into a deletion of
            // remote additions (or a resurrection of remote deletions).
            RememberSequenceBaseline(path, localBaseline);
            _loadedProfileHashes[path] = await TryReadProfileHashAsync(path, CancellationToken.None);
            _historyBaselines[path] = localHistories;
            _tabHistories[path] = tabHistories;
            _failedLoadDiskHashes.Remove(path);
            LastError = null;
            LastStatus = UiText.Format("ProfileStatusSaved", "Profile saved: {0}", Path.GetFileName(path));
            Interlocked.Increment(ref _saveCount);
            _lastSaveTime = DateTimeOffset.Now;
            _lastSchemaVersion = normalized.ProfileSchemaVersion;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastError = $"Profile save failed: {ex.Message}";
            LastStatus = "Profile save failed.";
            Interlocked.Increment(ref _saveErrorCount);
            RuntimeDiagnostics.RecordError("ProfileService.SaveAsync", ex);
            throw;
        }
        finally
        {
            if (tempPath is not null) TryDeleteFile(tempPath);
            if (backupPath is not null) TryDeleteFile(backupPath);
        }
    }

    private async Task<AppProfile?> ReadCurrentProfileAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var current = await JsonSerializer.DeserializeAsync<AppProfile>(file, Options, token)
                ?? throw new InvalidDataException("The current profile cannot be read safely; no changes were written.");
            var sequences = current.CommandSequences ?? [];
            NormalizeCommandSequences(sequences, new List<string>());
            current.CommandSequences = sequences;
            return current;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            if (_failedLoadDiskHashes.TryGetValue(path, out var observed) &&
                observed == await TryReadProfileHashAsync(path, token))
            {
                if (string.IsNullOrWhiteSpace(TryBackupBrokenProfile(path)))
                    throw new IOException("The unchanged broken profile could not be backed up; no changes were written.", ex);
                return null;
            }
            throw new ProfileConflictException("The profile changed or became unreadable in another instance. Reload it before saving; no profile changes were written.");
        }
    }

    private void RememberSequenceBaseline(string path, IReadOnlyDictionary<string, string> snapshot)
    {
        _sequenceBaselines[path] = snapshot;
        _sequenceBaselineOrder.RemoveAll(entry => string.Equals(entry, path, StringComparison.OrdinalIgnoreCase));
        _sequenceBaselineOrder.Add(path);
        if (_sequenceBaselineOrder.Count <= 8) return;
        _sequenceBaselines.Remove(_sequenceBaselineOrder[0]);
        _historyBaselines.Remove(_sequenceBaselineOrder[0]);
        _failedLoadDiskHashes.Remove(_sequenceBaselineOrder[0]);
        _loadedProfileHashes.Remove(_sequenceBaselineOrder[0]);
        _sequenceBaselineOrder.RemoveAt(0);
    }

    private static async Task<string?> TryReadProfileHashAsync(string path, CancellationToken token)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Dictionary<string, InstanceInputHistory> CaptureTabHistories(AppProfile? profile)
    {
        var result = new Dictionary<string, InstanceInputHistory>(StringComparer.OrdinalIgnoreCase);
        foreach (var tab in profile?.SerialTabs ?? [])
            if (tab?.History is { } history) result[tab.Id.ToString("N")] = ProfileInputHistory.Snapshot(history);
        return result;
    }

    private static async Task BackupBeforeMigrationAsync(string path, string feature, CancellationToken token)
    {
        var original = await File.ReadAllBytesAsync(path, token);
        var hash = Convert.ToHexString(SHA256.HashData(original));
        var backup = path + ".before-" + feature + "-" + hash[..16] + ".json";
        if (File.Exists(backup)) return;
        var temporary = backup + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, original, token);
            token.ThrowIfCancellationRequested();
            await ProfileFileCommit.MoveNewAsync(temporary, backup, token);
        }
        finally { TryDeleteFile(temporary); }
    }

    private static AppProfile ProfileForPersistence(AppProfile profile, List<CommandSequence> sequences) => new()
    {
        ProfileSchemaVersion = profile.ProfileSchemaVersion, Name = profile.Name,
        SerialTabs = profile.SerialTabs, SelectedSerialTabId = profile.SelectedSerialTabId,
        TabLayout = profile.TabLayout,
        SharedModbusTemplate = profile.SharedModbusTemplate,
        CurrentSessionName = profile.CurrentSessionName, SerialSettings = profile.SerialSettings,
        LastSuccessfulSerialSettings = profile.LastSuccessfulSerialSettings, LogSettings = profile.LogSettings,
        UiSettings = profile.UiSettings, EventContextSettings = profile.EventContextSettings,
        BridgeSettings = profile.BridgeSettings, ModbusSettings = profile.ModbusSettings.Clone(),
        ModbusPolling = profile.ModbusPolling?.Clone(),
        ModbusCommands = profile.ModbusCommands?.Clone(),
        ModbusMonitorProducts = profile.ModbusMonitorProducts is { Count: > 0 } products ? new(products) : null,
        LogRules = profile.LogRules.Select(rule => rule.Clone()).ToList(),
        EventRules = profile.EventRules, HighlightRules = profile.HighlightRules,
        SavedCommands = profile.SavedCommands, CommandHistory = profile.CommandHistory, CommandSequences = sequences
    };

    private void NormalizeSerialTabs(AppProfile profile)
    {
        var keys = new HashSet<Guid>();
        foreach (var rule in profile.LogRules)
            if (rule.TabRuleId == Guid.Empty || !keys.Add(rule.TabRuleId)) keys.Add(rule.TabRuleId = Guid.NewGuid());
        keys.Clear();
        foreach (var command in profile.SavedCommands)
            if (command.LibraryId == Guid.Empty || !keys.Add(command.LibraryId)) keys.Add(command.LibraryId = Guid.NewGuid());
        if (profile.SerialTabs is not { Count: > 0 } tabs) return;
        keys.Clear();
        var result = new List<SerialTabSettings>();
        var tabValidator = new ProfileService();
        foreach (var tab in tabs)
        {
            if (tab is null) continue;
            tab.Normalize();
            if (!keys.Add(tab.Id)) keys.Add(tab.Id = Guid.NewGuid());
            // Reuse the single-session validators, including bridge and Modbus safety defaults.
            var emptyPort = string.IsNullOrWhiteSpace(tab.Serial?.PortName);
            tab.Display ??= new();
            SerialTabSettings.CopyCommonSettings(profile.UiSettings, tab.Display);
            var local = tabValidator.NormalizeProfile(new AppProfile
            {
                SerialSettings = tab.Serial ?? new(), LastSuccessfulSerialSettings = tab.LastConnection,
                UiSettings = tab.Display, LogSettings = tab.Log, CurrentSessionName = tab.FileName,
                EventContextSettings = tab.Context, BridgeSettings = tab.Bridge,
                ModbusMonitorProducts = tab.Products, ModbusSettings = tab.Monitor,
                ModbusPolling = tab.Polling, ModbusCommands = tab.Writes
            }, out _);
            var normalized = SerialTabSettings.Capture(local, tab);
            if (emptyPort) normalized.Serial.PortName = "";
            normalized.History = tab.History;
            normalized.CaptureRuleOptions(tab.Rules(profile.LogRules));
            result.Add(normalized);
        }
        profile.SerialTabs = result;
    }

    private AppProfile NormalizeProfile(AppProfile? profile, out string? warning)
    {
        var defaults = CreateDefaultProfile();
        var warnings = new List<string>();
        _lastCuteBackgroundCustomPathCleared = false;
        _lastCuteBackgroundCustomPathClearReason = "No custom cute background path was cleared.";

        if (profile is null)
        {
            warning = "Profile JSON was empty. Using defaults.";
            return defaults;
        }

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            profile.Name = defaults.Name;
            warnings.Add("Profile name was missing.");
        }

        if (profile.ProfileSchemaVersion <= 0)
        {
            profile.ProfileSchemaVersion = CurrentProfileSchemaVersion;
        }

        profile.CurrentSessionName = string.IsNullOrWhiteSpace(profile.CurrentSessionName)
            ? string.Empty
            : profile.CurrentSessionName;

        profile.ModbusSettings ??= new ModbusMonitorSettings();
        if (!double.IsFinite(profile.ModbusSettings.Scale))
        {
            // Overflowing JSON exponents can deserialize as Infinity. This is
            // display-only; preserve every wire target while keeping the whole
            // profile serializable on ordinary save and shutdown.
            profile.ModbusSettings.Scale = 1;
            warnings.Add("Non-finite Modbus display multiplier was restored to 1.");
        }
        try { profile.ModbusSettings.Validate(); }
        catch (ArgumentException)
        {
            // Keep invalid wire addresses visible for correction; never silently
            // turn an invalid saved target into a different valid device target.
            warnings.Add("Modbus settings are invalid. Correct them before transmitting.");
        }

        if (profile.ModbusPolling is not null)
        {
            try { profile.ModbusPolling.Validate(); }
            catch (ArgumentException)
            {
                // Keep malformed groups and targets visible for explicit
                // correction; loading or saving does not choose another group.
                warnings.Add("Modbus polling settings are invalid. Correct them before transmitting.");
            }
        }

        if (profile.ModbusCommands is not null)
        {
            try { profile.ModbusCommands.Validate(); }
            catch (ArgumentException)
            {
                warnings.Add("Modbus command settings are invalid. Correct them before transmitting.");
            }
        }

        if (profile.SerialSettings is null)
        {
            profile.SerialSettings = defaults.SerialSettings.Clone();
            warnings.Add("Serial settings were missing.");
        }

        NormalizeSerialSettings(profile.SerialSettings, defaults.SerialSettings, warnings);
        if (profile.LastSuccessfulSerialSettings is not null)
        {
            NormalizeSerialSettings(profile.LastSuccessfulSerialSettings, defaults.SerialSettings, warnings);
        }

        if (profile.LogSettings is null)
        {
            profile.LogSettings = defaults.LogSettings.Clone();
            warnings.Add("Log settings were missing.");
        }

        NormalizeLogSettings(profile.LogSettings, profile.SerialSettings, defaults.LogSettings, warnings);
        profile.SerialSettings.SaveDirectory = profile.LogSettings.SaveDirectory;

        if (profile.UiSettings is null)
        {
            profile.UiSettings = defaults.UiSettings.Clone();
            warnings.Add("UI settings were missing.");
        }

        NormalizeUiSettings(profile.UiSettings, defaults.UiSettings, profile.SerialSettings, warnings);

        if (profile.EventContextSettings is null)
        {
            profile.EventContextSettings = defaults.EventContextSettings.Clone();
            warnings.Add("Event context settings were missing.");
        }

        NormalizeEventContextSettings(profile.EventContextSettings, warnings);

        if (profile.BridgeSettings is null)
        {
            profile.BridgeSettings = defaults.BridgeSettings.Clone();
            warnings.Add("Bridge settings were missing.");
        }
        else
        {
            profile.BridgeSettings.VirtualPortName = profile.BridgeSettings.VirtualPortName?.Trim() ?? string.Empty;
            if (profile.BridgeSettings.Enabled)
            {
                profile.BridgeSettings.Enabled = false;
                warnings.Add("Bridge start state is never restored from a profile; bridge remains off until explicitly started.");
            }

            profile.BridgeSettings.MaxQueuedChunks = Math.Clamp(
                profile.BridgeSettings.MaxQueuedChunks,
                1,
                65_536);
            profile.BridgeSettings.MaxQueuedBytes = Math.Clamp(
                profile.BridgeSettings.MaxQueuedBytes,
                64 * 1024,
                256 * 1024 * 1024);
            profile.BridgeSettings.ManualTxIdleGuardMs = Math.Clamp(
                profile.BridgeSettings.ManualTxIdleGuardMs,
                0,
                10_000);
            if (string.Equals(
                    profile.BridgeSettings.VirtualPortName,
                    profile.SerialSettings.PortName,
                    StringComparison.OrdinalIgnoreCase))
            {
                profile.BridgeSettings.Enabled = false;
                warnings.Add("Bridge was disabled because its virtual port matched the device port.");
            }
        }

        var allRulesMissing = profile.LogRules is null && profile.EventRules is null && profile.HighlightRules is null;
        if (profile.EventRules is null)
        {
            profile.EventRules = allRulesMissing ? defaults.EventRules : [];
            warnings.Add("Event rules were missing.");
        }
        else
        {
            profile.EventRules.RemoveAll(rule => rule is null);
            NormalizeEventRules(profile.EventRules, warnings);
        }

        if (profile.HighlightRules is null)
        {
            profile.HighlightRules = allRulesMissing ? defaults.HighlightRules : [];
            warnings.Add("Highlight rules were missing.");
        }
        else
        {
            profile.HighlightRules.RemoveAll(rule => rule is null);
            NormalizeHighlightRules(profile.HighlightRules, warnings);
        }

        if (profile.LogRules is null)
        {
            profile.LogRules = MergeLegacyRules(profile.EventRules, profile.HighlightRules);
            if (allRulesMissing)
            {
                profile.LogRules = defaults.LogRules;
                LastRuleMigrationResult = "Unified log rules were missing; default rules were applied.";
                warnings.Add("Unified log rules were missing.");
            }
            else
            {
                LastRuleMigrationResult =
                    $"Migrated {profile.EventRules.Count:N0} event rules and {profile.HighlightRules.Count:N0} highlight rules into {profile.LogRules.Count:N0} unified log rules.";
                warnings.Add("Unified log rules were missing; legacy event/highlight rules were migrated.");
            }
        }
        else
        {
            profile.LogRules.RemoveAll(rule => rule is null);
            NormalizeLogRules(profile.LogRules, warnings);
            LastRuleMigrationResult = $"Loaded {profile.LogRules.Count:N0} unified log rules.";
        }

        NormalizeLogRules(profile.LogRules, warnings);
        profile.EventRules = CreateEventRulesFromLogRules(profile.LogRules);
        profile.HighlightRules = CreateHighlightRulesFromLogRules(profile.LogRules);

        if (profile.SavedCommands is null)
        {
            profile.SavedCommands = defaults.SavedCommands;
            warnings.Add("Saved commands were missing.");
        }
        else if (profile.SavedCommands is
                 [
                     { Name: "status", CommandText: "status", LineEndingMode: null, OptionalShortcut: null, TxMode: null, Group: null },
                     { Name: "version", CommandText: "version", LineEndingMode: null, OptionalShortcut: null, TxMode: null, Group: null },
                     { Name: "help", CommandText: "help", LineEndingMode: null, OptionalShortcut: null, TxMode: null, Group: null }
                 ])
        {
            // Replace only the untouched example set; preserve user-edited commands.
            profile.SavedCommands = defaults.SavedCommands;
        }
        else
        {
            profile.SavedCommands.RemoveAll(command => command is null || string.IsNullOrWhiteSpace(command.CommandText));
            foreach (var command in profile.SavedCommands)
            {
                if (string.IsNullOrWhiteSpace(command.Name))
                {
                    // Normalize the display label without changing the wire payload.
                    command.Name = command.CommandText.Trim();
                    warnings.Add("A saved command name was missing.");
                }
                else
                {
                    command.Name = command.Name.Trim();
                }

                if (!string.IsNullOrWhiteSpace(command.OptionalShortcut))
                {
                    command.OptionalShortcut = command.OptionalShortcut.Trim();
                }
            }
        }

        if (profile.CommandSequences is null)
        {
            profile.CommandSequences = defaults.CommandSequences;
            warnings.Add("Command sequences were missing.");
        }
        else
        {
            NormalizeCommandSequences(profile.CommandSequences, warnings);
        }

        NormalizeRuleSequenceTriggers(profile.LogRules, profile.CommandSequences, warnings);
        profile.EventRules = CreateEventRulesFromLogRules(profile.LogRules);

        if (profile.CommandHistory is null)
        {
            profile.CommandHistory = defaults.CommandHistory;
        }
        else
        {
            NormalizeCommandHistory(profile.CommandHistory, warnings);
        }

        warning = warnings.Count == 0
            ? null
            : $"Profile had missing or invalid values: {string.Join(" ", warnings)}";
        return profile;
    }

    private static string TryBackupBrokenProfile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return string.Empty;
            }

            var fileName = Path.GetFileName(path);
            var timestamp = DateTimeOffset.Now.LocalDateTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var backupPath = Path.Combine(directory, $"{fileName}.broken_{timestamp}");
            if (File.Exists(backupPath))
            {
                backupPath = Path.Combine(directory, $"{fileName}.broken_{timestamp}_{DateTimeOffset.Now.Ticks}");
            }

            File.Copy(path, backupPath, overwrite: false);
            return backupPath;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private void RecordLoadSuccess(AppProfile profile)
    {
        _hasLoadedProfile = true;
        _lastLoadTime = DateTimeOffset.Now;
        _lastSchemaVersion = profile.ProfileSchemaVersion;
        Interlocked.Increment(ref _loadCount);
    }

    private static void NormalizeSerialSettings(
        SerialSettings settings,
        SerialSettings defaults,
        ICollection<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(settings.PortName))
        {
            settings.PortName = defaults.PortName;
            warnings.Add("Serial port was missing.");
        }

        if (settings.BaudRate is <= 0 or > 10_000_000)
        {
            settings.BaudRate = defaults.BaudRate;
            warnings.Add("Baudrate was invalid.");
        }

        if (settings.DataBits is < 5 or > 8)
        {
            settings.DataBits = defaults.DataBits;
            warnings.Add("Data bits were invalid.");
        }

        if (!Enum.IsDefined(settings.Parity))
        {
            settings.Parity = defaults.Parity;
            warnings.Add("Parity was invalid.");
        }

        if (!Enum.IsDefined(settings.StopBits))
        {
            settings.StopBits = defaults.StopBits;
            warnings.Add("Stop bits were invalid.");
        }

        if (!Enum.IsDefined(settings.Handshake))
        {
            settings.Handshake = defaults.Handshake;
            warnings.Add("Handshake was invalid.");
        }

        if (settings.RtsToggleOnTransmit && SerialControlLinePolicy.UsesRtsHandshake(settings.Handshake))
        {
            settings.RtsToggleOnTransmit = false;
            warnings.Add("RTS TX Toggle was disabled because RTS/CTS handshaking controls the line.");
        }

        if (!Enum.IsDefined(settings.RxLineEnding))
        {
            settings.RxLineEnding = defaults.RxLineEnding;
            warnings.Add("RX line ending was invalid.");
        }

        if (!Enum.IsDefined(settings.TxLineEnding))
        {
            settings.TxLineEnding = defaults.TxLineEnding;
            warnings.Add("TX line ending was invalid.");
        }

        if (!Enum.IsDefined(settings.Encoding))
        {
            settings.Encoding = defaults.Encoding;
            warnings.Add("Encoding mode was invalid.");
        }

        if (string.IsNullOrWhiteSpace(settings.SaveDirectory))
        {
            settings.SaveDirectory = defaults.SaveDirectory;
            warnings.Add("Serial save directory was missing.");
        }
        else if (TryNormalizeDirectory(settings.SaveDirectory, out var normalizedSerialDirectory))
        {
            settings.SaveDirectory = normalizedSerialDirectory;
        }
        else
        {
            settings.SaveDirectory = defaults.SaveDirectory;
            warnings.Add("Serial save directory was invalid.");
        }
    }

    private static void NormalizeLogSettings(
        LogSettings settings,
        SerialSettings serialSettings,
        LogSettings defaults,
        ICollection<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(settings.SaveDirectory))
        {
            settings.SaveDirectory = string.IsNullOrWhiteSpace(serialSettings.SaveDirectory)
                ? defaults.SaveDirectory
                : serialSettings.SaveDirectory;
            warnings.Add("Log save directory was missing.");
        }
        else if (TryNormalizeDirectory(settings.SaveDirectory, out var normalizedLogDirectory))
        {
            settings.SaveDirectory = normalizedLogDirectory;
        }
        else
        {
            settings.SaveDirectory = defaults.SaveDirectory;
            warnings.Add("Log save directory was invalid.");
        }

        if (settings.SizeRotationBytes is null or <= 0)
        {
            settings.SizeRotationBytes = LogSettings.DefaultSizeRotationBytes;
            warnings.Add("Size rotation was missing or invalid and was reset to 10 MB.");
        }
        else if (settings.SizeRotationBytes is < MinSizeRotationBytes or > MaxSizeRotationBytes)
        {
            settings.SizeRotationBytes = LogSettings.DefaultSizeRotationBytes;
            warnings.Add("Size rotation was outside the safe range and was reset to 10 MB.");
        }
        else
        {
            var normalizedBytes = LogSettings.FloorToWholeMegabytes(settings.SizeRotationBytes.Value);
            if (settings.SizeRotationBytes.Value != normalizedBytes)
            {
                settings.SizeRotationBytes = normalizedBytes;
                warnings.Add("Size rotation was rounded down to a whole megabyte so the UI and writer use the same threshold.");
            }
        }
    }

    private void NormalizeUiSettings(
        UiSettings settings,
        UiSettings defaults,
        SerialSettings serialSettings,
        ICollection<string> warnings)
    {
#if !DEBUG
        if (settings.ShowMockTestPort)
        {
            settings.ShowMockTestPort = false;
            warnings.Add("MOCK test port was disabled because this is a Release build.");
        }
#endif

        if (settings.MaxVisibleLogLines is < MinVisibleLogLines or > MaxVisibleLogLines)
        {
            settings.MaxVisibleLogLines = defaults.MaxVisibleLogLines;
            warnings.Add("Max visible log lines was invalid.");
        }

        if (settings.LogMemoryBudgetMiB is < UiSettings.MinLogMemoryBudgetMiB or > UiSettings.MaxLogMemoryBudgetMiB)
        {
            settings.LogMemoryBudgetMiB = defaults.LogMemoryBudgetMiB;
            warnings.Add("Log memory budget was invalid.");
        }

        if (settings.MaxVisibleEventCount != UiSettings.FixedMaxVisibleEventCount)
        {
            settings.MaxVisibleEventCount = UiSettings.FixedMaxVisibleEventCount;
            warnings.Add("Max visible event count was fixed at 100.");
        }

        if (settings.HexGroupTimeoutMs is < MinHexGroupTimeoutMs or > MaxHexGroupTimeoutMs)
        {
            settings.HexGroupTimeoutMs = HexGroupTimingPolicy.GetDefaultTimeoutMilliseconds(serialSettings);
            settings.HexGroupTimeoutUserConfigured = false;
            warnings.Add($"HEX group timeout was invalid and was reset to the automatic {settings.HexGroupTimeoutMs} ms default.");
        }

        if (!settings.HexGroupTimeoutUserConfigured)
        {
            settings.HexGroupTimeoutMs = HexGroupTimingPolicy.GetDefaultTimeoutMilliseconds(serialSettings);
        }

        if (!Enum.IsDefined(settings.TimestampDisplayFormat))
        {
            settings.TimestampDisplayFormat = defaults.TimestampDisplayFormat;
            warnings.Add("Timestamp display format was invalid.");
        }

        if (!Enum.IsDefined(settings.XtermFontFamily))
        {
            settings.XtermFontFamily = defaults.XtermFontFamily;
            warnings.Add("xterm font family was invalid.");
        }

        if (!Enum.IsDefined(settings.TerminalEnter))
        {
            settings.TerminalEnter = defaults.TerminalEnter;
            warnings.Add("Console Enter mode was invalid.");
        }
        if (!Enum.IsDefined(settings.TerminalBackspace))
        {
            settings.TerminalBackspace = defaults.TerminalBackspace;
            warnings.Add("Console Backspace mode was invalid.");
        }
        if (!Enum.IsDefined(settings.TerminalReceiveNewline))
        {
            settings.TerminalReceiveNewline = defaults.TerminalReceiveNewline;
            warnings.Add("Console receive newline mode was invalid.");
        }

        if (!Enum.IsDefined(settings.Theme))
        {
            settings.Theme = defaults.Theme;
            warnings.Add("App theme was invalid.");
        }

        if (settings.XtermFontSize is < UiSettings.MinXtermFontSize or > UiSettings.MaxXtermFontSize)
        {
            settings.XtermFontSize = defaults.XtermFontSize;
            warnings.Add("xterm font size was invalid.");
        }

        settings.LastSearchText ??= string.Empty;
        settings.SearchHistory = ProfileInputHistory.NormalizeSearchHistory(settings.SearchHistory);
        settings.MarkerText = settings.MarkerText?.Trim() ?? string.Empty;
        settings.CuteBackgroundImagePath = NormalizeCuteBackgroundImagePath(
            settings.CuteBackgroundImagePath,
            defaults.CuteBackgroundImagePath,
            warnings);

        if (!Enum.IsDefined(settings.RxDisplayMode))
        {
            settings.RxDisplayMode = defaults.RxDisplayMode;
            warnings.Add("RX display mode was invalid.");
        }
        else if (settings.RxDisplayMode == RxDisplayMode.Escaped)
        {
            settings.RxDisplayMode = RxDisplayMode.Terminal;
            warnings.Add("Legacy RX Escaped mode was migrated to Terminal.");
        }

        if (!Enum.IsDefined(settings.TxSendMode))
        {
            settings.TxSendMode = defaults.TxSendMode;
            warnings.Add("TX send mode was invalid.");
        }
        else if (settings.TxSendMode == TxSendMode.Escaped)
        {
            settings.TxSendMode = TxSendMode.Terminal;
            warnings.Add("Legacy TX Escaped mode was migrated to Terminal.");
        }

        if (double.IsNaN(settings.CuteBackgroundOpacity) ||
            double.IsInfinity(settings.CuteBackgroundOpacity) ||
            settings.CuteBackgroundOpacity is < MinCuteBackgroundOpacity or > MaxCuteBackgroundOpacity)
        {
            settings.CuteBackgroundOpacity = defaults.CuteBackgroundOpacity;
            warnings.Add("Cute background opacity was invalid.");
        }

        if (!double.IsFinite(settings.XtermBackgroundOpacity) || settings.XtermBackgroundOpacity is < 0 or > 1)
        {
            settings.XtermBackgroundOpacity = defaults.XtermBackgroundOpacity;
            warnings.Add("xterm background opacity was invalid.");
        }

        settings.EnsureBackgroundPresets();
        foreach (var preset in settings.BackgroundPresets!)
        {
            preset.ImagePath = NormalizeCuteBackgroundImagePath(preset.ImagePath, string.Empty, warnings);
            if (!double.IsFinite(preset.Opacity) || preset.Opacity is < MinCuteBackgroundOpacity or > MaxCuteBackgroundOpacity)
            {
                preset.Opacity = defaults.CuteBackgroundOpacity;
                warnings.Add("Background preset opacity was invalid.");
            }
            if (!double.IsFinite(preset.XtermOpacity) || preset.XtermOpacity is < 0 or > 1)
            {
                preset.XtermOpacity = defaults.XtermBackgroundOpacity;
                warnings.Add("Background preset xterm opacity was invalid.");
            }
            if (!Enum.IsDefined(preset.Anchor))
            {
                preset.Anchor = BackgroundAnchor.Center;
                warnings.Add("Background preset anchor was invalid.");
            }
            preset.Anchor = BackgroundPreset.NormalizeAnchor(preset.Anchor);
        }
        settings.ApplySelectedBackgroundPreset();

        if (settings.MockStressLinesPerSecond is < MinMockStressLinesPerSecond or > MaxMockStressLinesPerSecond)
        {
            settings.MockStressLinesPerSecond = defaults.MockStressLinesPerSecond;
            warnings.Add("Mock stress lines/sec was invalid.");
        }

        if (settings.MockStressBurstSize is < MinMockStressBurstSize or > MaxMockStressBurstSize)
        {
            settings.MockStressBurstSize = defaults.MockStressBurstSize;
            warnings.Add("Mock stress burst size was invalid.");
        }

        if (!Enum.IsDefined(settings.MockGeneratorPattern))
        {
            settings.MockGeneratorPattern = defaults.MockGeneratorPattern;
            warnings.Add("Mock generator pattern was invalid.");
        }
    }

    private async Task<bool> PreserveBackgroundImagesAsync(string profilePath, UiSettings settings,
        CancellationToken cancellationToken, ICollection<string>? warnings = null)
    {
        settings.EnsureBackgroundPresets();
        var changed = false;
        for (var index = 0; index < UiSettings.BackgroundPresetCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var preset = settings.BackgroundPresets![index];
            if (string.IsNullOrWhiteSpace(preset.ImagePath) || !File.Exists(preset.ImagePath) ||
                _backgroundImages.IsStoredImage(profilePath, index + 1, preset.ImagePath)) continue;
            try
            {
                preset.ImagePath = await _backgroundImages.ImportAsync(profilePath, index + 1, preset.ImagePath, cancellationToken);
                changed = true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (warnings is not null)
            {
                warnings.Add($"Background preset {index + 1} could not be preserved: {ex.Message}");
            }
        }
        settings.ApplySelectedBackgroundPreset();
        return changed;
    }

    private string NormalizeCuteBackgroundImagePath(
        string? path,
        string defaultPath,
        ICollection<string> warnings)
    {
        var trimmed = path?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        if (trimmed.Length > 1024)
        {
            return ClearCuteBackgroundImagePath(
                defaultPath,
                warnings,
                "Custom cute background image path was too long.");
        }

        try
        {
            // Validate the path without requiring the image to be available now.
            // The renderer can fall back temporarily without losing the user's choice.
            _ = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            return ClearCuteBackgroundImagePath(
                defaultPath,
                warnings,
                $"Invalid custom cute background image path was cleared: {ex.Message}");
        }

        return trimmed;
    }

    private string ClearCuteBackgroundImagePath(
        string defaultPath,
        ICollection<string> warnings,
        string reason)
    {
        _lastCuteBackgroundCustomPathCleared = true;
        _lastCuteBackgroundCustomPathClearReason = reason;
        warnings.Add(reason);
        return defaultPath?.Trim() ?? string.Empty;
    }

    private static void NormalizeEventContextSettings(
        EventContextSettings settings,
        ICollection<string> warnings)
    {
        if (settings.BeforeContextLines != EventContextSettings.FixedLineCount)
        {
            settings.BeforeContextLines = EventContextSettings.FixedLineCount;
            warnings.Add("Before event context line count was fixed at 5.");
        }

        if (settings.AfterContextLines != EventContextSettings.FixedLineCount)
        {
            settings.AfterContextLines = EventContextSettings.FixedLineCount;
            warnings.Add("After event context line count was fixed at 5.");
        }
    }

    private static bool TryNormalizeDirectory(string directory, out string normalizedDirectory)
    {
        normalizedDirectory = string.Empty;
        try
        {
            normalizedDirectory = Path.GetFullPath(directory.Trim());
            return !string.IsNullOrWhiteSpace(normalizedDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void NormalizeCommandHistory(IList<CommandHistoryEntry> history, ICollection<string> warnings)
    {
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var entry = history[i];
            if (entry is null || string.IsNullOrWhiteSpace(entry.CommandText))
            {
                history.RemoveAt(i);
                warnings.Add("A command history entry was invalid.");
                continue;
            }

            if (entry.LastSentTime == default)
            {
                entry.LastSentTime = DateTimeOffset.Now;
            }

        }

        var ordered = history
            .OrderByDescending(entry => entry.LastSentTime)
            .ToArray();

        history.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ordered)
        {
            if (!seen.Add(entry.CommandText))
                warnings.Add("Duplicate command history entries were removed.");
            else if (history.Count < MaxCommandHistoryCount)
                history.Add(entry);
        }
    }

    private void NormalizeEventRules(IList<EventRule> rules, ICollection<string> warnings)
    {
        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Name))
            {
                rule.Name = string.IsNullOrWhiteSpace(rule.Keyword) ? "Event" : rule.Keyword.Trim();
                warnings.Add("An event rule name was missing.");
            }
            else
            {
                rule.Name = rule.Name.Trim();
            }

            rule.Keyword = rule.Keyword ?? string.Empty;

            if (!Enum.IsDefined(rule.MatchDirection))
            {
                rule.MatchDirection = EventMatchDirection.RxOnly;
                warnings.Add("An event match direction was invalid.");
            }

            if (!Enum.IsDefined(rule.Mode))
            {
                rule.Mode = LogRuleMatchMode.Terminal;
                warnings.Add("An event rule match mode was invalid.");
            }

            rule.HighlightColor = string.IsNullOrWhiteSpace(rule.HighlightColor) ? null : rule.HighlightColor.Trim();
            rule.BackgroundColor = NormalizeOptionalHighlightColorName(
                rule.BackgroundColor,
                "event rule background",
                warnings);
            rule.NotificationCooldownSeconds = RuleNotificationLimits.ClampCooldown(rule.NotificationCooldownSeconds);
            rule.TriggerSequenceName = string.IsNullOrWhiteSpace(rule.TriggerSequenceName)
                ? null
                : rule.TriggerSequenceName.Trim();
        }
    }

    private void NormalizeHighlightRules(IList<HighlightRule> rules, ICollection<string> warnings)
    {
        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Name))
            {
                rule.Name = string.IsNullOrWhiteSpace(rule.Keyword) ? "Highlight" : rule.Keyword;
                warnings.Add("A highlight rule name was missing.");
            }
            else
            {
                rule.Name = rule.Name.Trim();
            }

            if (!string.IsNullOrWhiteSpace(rule.Keyword))
            {
                rule.Keyword = rule.Mode == LogRuleMatchMode.Hex ? rule.Keyword.Trim() : rule.Keyword;
            }

            rule.ForegroundColor = NormalizeHighlightColorName(rule.ForegroundColor, "highlight rule foreground", warnings);
            rule.BackgroundColor = NormalizeOptionalHighlightColorName(rule.BackgroundColor, "highlight rule background", warnings);

            if (!Enum.IsDefined(rule.MatchDirection))
            {
                rule.MatchDirection = HighlightMatchDirection.Both;
                warnings.Add("A highlight match direction was invalid.");
            }

            if (!Enum.IsDefined(rule.Mode))
            {
                rule.Mode = LogRuleMatchMode.Terminal;
                warnings.Add("A highlight rule match mode was invalid.");
            }
        }
    }

    private void NormalizeLogRules(IList<LogRule> rules, ICollection<string> warnings)
    {
        for (var index = rules.Count - 1; index >= 0; index--)
        {
            var rule = rules[index];
            if (rule is null || string.IsNullOrWhiteSpace(rule.Keyword))
            {
                rules.RemoveAt(index);
                warnings.Add("A log rule was invalid.");
                continue;
            }

            rule.Keyword = rule.Mode == LogRuleMatchMode.Hex ? rule.Keyword.Trim() : rule.Keyword;
            rule.Name = string.IsNullOrWhiteSpace(rule.Name)
                ? rule.Keyword
                : rule.Name.Trim();
            rule.ForegroundColor = NormalizeHighlightColorName(rule.ForegroundColor, "log rule foreground", warnings);
            rule.BackgroundColor = NormalizeOptionalHighlightColorName(rule.BackgroundColor, "log rule background", warnings);

            if (!Enum.IsDefined(rule.MatchDirection))
            {
                rule.MatchDirection = HighlightMatchDirection.Both;
                warnings.Add("A log rule match direction was invalid.");
            }

            if (!Enum.IsDefined(rule.Mode))
            {
                rule.Mode = LogRuleMatchMode.Terminal;
                warnings.Add("A log rule match mode was invalid.");
            }

            if (!LogRuleValidation.TryValidatePattern(rule, out var patternError))
            {
                rule.Enabled = false;
                warnings.Add($"Rule '{rule.Name}' disabled: {patternError}");
            }
            rule.NotificationCooldownSeconds = RuleNotificationLimits.ClampCooldown(rule.NotificationCooldownSeconds);
            rule.TriggerSequenceName = string.IsNullOrWhiteSpace(rule.TriggerSequenceName)
                ? null
                : rule.TriggerSequenceName.Trim();
        }
    }

    private string NormalizeHighlightColorName(
        string? colorName,
        string fieldName,
        ICollection<string> warnings)
    {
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

        var normalized = NormalizeKnownHighlightColor(trimmed);
        if (normalized is not null)
        {
            return normalized;
        }

        Interlocked.Increment(ref _invalidRuleColorFallbackCount);
        warnings.Add($"An invalid {fieldName} color was reset to Default.");
        return "Default";
    }

    private string? NormalizeOptionalHighlightColorName(
        string? colorName,
        string fieldName,
        ICollection<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(colorName) ||
            colorName.Trim().Equals("None", StringComparison.OrdinalIgnoreCase) ||
            colorName.Trim().Equals("(none)", StringComparison.OrdinalIgnoreCase) ||
            colorName.Trim().Equals("Default", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalized = NormalizeKnownHighlightColor(colorName.Trim());
        if (normalized is not null)
        {
            return normalized;
        }

        Interlocked.Increment(ref _invalidRuleColorFallbackCount);
        warnings.Add($"An invalid {fieldName} color was cleared.");
        return null;
    }

    private static string? NormalizeKnownHighlightColor(string colorName)
    {
        if (colorName.Equals("Grey", StringComparison.OrdinalIgnoreCase))
        {
            return "Gray";
        }

        return colorName.ToLowerInvariant() switch
        {
            "default" => "Default",
            "red" => "Red",
            "orange" => "Orange",
            "yellow" => "Yellow",
            "green" => "Green",
            "cyan" => "Cyan",
            "blue" => "Blue",
            "magenta" => "Magenta",
            "white" => "White",
            "gray" => "Gray",
            _ => null
        };
    }

    private static List<LogRule> MergeLegacyRules(
        IReadOnlyList<EventRule> eventRules,
        IReadOnlyList<HighlightRule> highlightRules)
    {
        var merged = new List<LogRule>();

        foreach (var eventRule in eventRules)
        {
            if (string.IsNullOrWhiteSpace(eventRule.Keyword))
            {
                continue;
            }

            merged.Add(new LogRule
            {
                Name = string.IsNullOrWhiteSpace(eventRule.Name) ? eventRule.Keyword.Trim() : eventRule.Name.Trim(),
                Keyword = eventRule.Keyword,
                Enabled = eventRule.Enabled,
                UseForEvent = eventRule.ShowInEventList,
                UseForHighlight = false,
                UseAsViewFilter = false,
                CaseSensitive = eventRule.CaseSensitive,
                UseRegex = eventRule.UseRegex,
                Mode = eventRule.Mode,
                MatchDirection = ConvertDirection(eventRule.MatchDirection),
                ForegroundColor = string.IsNullOrWhiteSpace(eventRule.HighlightColor) ? "Default" : eventRule.HighlightColor.Trim(),
                BackgroundColor = eventRule.BackgroundColor,
                TrayNotificationEnabled = eventRule.TrayNotificationEnabled,
                SoundNotificationEnabled = eventRule.SoundNotificationEnabled,
                PopupNotificationEnabled = eventRule.PopupNotificationEnabled,
                NotificationCooldownSeconds = eventRule.NotificationCooldownSeconds,
                TriggerSequenceName = eventRule.TriggerSequenceName,
                Priority = 0
            });
        }

        foreach (var highlightRule in highlightRules)
        {
            if (string.IsNullOrWhiteSpace(highlightRule.Keyword))
            {
                continue;
            }

            var match = merged.FirstOrDefault(rule => IsSameRuleIdentity(rule, highlightRule));
            if (match is null)
            {
                merged.Add(new LogRule
                {
                    Name = string.IsNullOrWhiteSpace(highlightRule.Name) ? highlightRule.Keyword.Trim() : highlightRule.Name.Trim(),
                    Keyword = highlightRule.Keyword,
                    Enabled = highlightRule.Enabled,
                    UseForEvent = false,
                    UseForHighlight = true,
                    UseAsViewFilter = highlightRule.UseAsViewFilter,
                    CaseSensitive = highlightRule.CaseSensitive,
                    UseRegex = highlightRule.UseRegex,
                    Mode = highlightRule.Mode,
                    MatchDirection = highlightRule.MatchDirection,
                    ForegroundColor = string.IsNullOrWhiteSpace(highlightRule.ForegroundColor) ? "Default" : highlightRule.ForegroundColor.Trim(),
                    BackgroundColor = string.IsNullOrWhiteSpace(highlightRule.BackgroundColor) ? null : highlightRule.BackgroundColor.Trim(),
                    Priority = highlightRule.Priority
                });
                continue;
            }

            match.Enabled = match.Enabled || highlightRule.Enabled;
            match.UseForHighlight = true;
            match.UseAsViewFilter = highlightRule.UseAsViewFilter;
            match.ForegroundColor = string.IsNullOrWhiteSpace(highlightRule.ForegroundColor)
                ? match.ForegroundColor
                : highlightRule.ForegroundColor.Trim();
            match.BackgroundColor = string.IsNullOrWhiteSpace(highlightRule.BackgroundColor)
                ? null
                : highlightRule.BackgroundColor.Trim();
            match.Priority = highlightRule.Priority;
        }

        return merged;
    }

    private static bool IsSameRuleIdentity(LogRule rule, HighlightRule highlightRule)
    {
        return !rule.UseForHighlight &&
            string.Equals(rule.Name?.Trim(), highlightRule.Name?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(rule.Keyword, highlightRule.Keyword,
                rule.Mode == LogRuleMatchMode.Terminal && (rule.CaseSensitive || rule.UseRegex)
                    ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            rule.MatchDirection == highlightRule.MatchDirection &&
            rule.CaseSensitive == highlightRule.CaseSensitive &&
            rule.UseRegex == highlightRule.UseRegex &&
            rule.Mode == highlightRule.Mode &&
            rule.Enabled == highlightRule.Enabled;
    }

    private static List<EventRule> CreateEventRulesFromLogRules(IEnumerable<LogRule> rules)
    {
        return rules
            .Where(rule =>
                rule.RequiresEventDetection &&
                !string.IsNullOrWhiteSpace(rule.Keyword))
            .Select(rule => new EventRule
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
            })
            .ToList();
    }

    private static List<HighlightRule> CreateHighlightRulesFromLogRules(IEnumerable<LogRule> rules)
    {
        return rules
            .Where(rule => rule.UseForHighlight && !string.IsNullOrWhiteSpace(rule.Keyword))
            .Select(rule => new HighlightRule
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
            })
            .ToList();
    }

    private static HighlightMatchDirection ConvertDirection(EventMatchDirection direction)
    {
        return direction switch
        {
            EventMatchDirection.TxOnly => HighlightMatchDirection.TxOnly,
            EventMatchDirection.DeviceRx => HighlightMatchDirection.DeviceRx,
            EventMatchDirection.ExternalTx => HighlightMatchDirection.ExternalTx,
            EventMatchDirection.Both => HighlightMatchDirection.Both,
            _ => HighlightMatchDirection.RxOnly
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

    private static void NormalizeCommandSequences(IList<CommandSequence> sequences, ICollection<string> warnings)
    {
        for (var sequenceIndex = sequences.Count - 1; sequenceIndex >= 0; sequenceIndex--)
        {
            var sequence = sequences[sequenceIndex];
            if (sequence is null)
            {
                sequences.RemoveAt(sequenceIndex);
                warnings.Add("A command sequence was invalid.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(sequence.Name))
            {
                sequence.Name = $"Sequence {sequenceIndex + 1}";
                warnings.Add("A command sequence name was missing.");
            }
            else
            {
                sequence.Name = sequence.Name.Trim();
            }

            if (sequence.RepeatCount is < CommandSequence.MinRepeatCount or > CommandSequence.MaxRepeatCount)
            {
                sequence.RepeatCount = Math.Clamp(
                    sequence.RepeatCount,
                    CommandSequence.MinRepeatCount,
                    CommandSequence.MaxRepeatCount);
                warnings.Add("A command sequence repeat count was outside the safe range.");
            }

            sequence.Steps ??= new ObservableCollection<CommandSequenceStep>();
            for (var stepIndex = sequence.Steps.Count - 1; stepIndex >= 0; stepIndex--)
            {
                var step = sequence.Steps[stepIndex];
                if (step is not null && (!Enum.IsDefined(step.Kind) || (step.Kind == CommandSequenceStepKind.RxCheck && string.IsNullOrEmpty(step.CommandText))))
                    throw new InvalidDataException("Invalid RX Check or unsupported sequence step kind; the definition was not changed.");
                if (step is null || string.IsNullOrEmpty(step.CommandText) ||
                    (step.Kind == CommandSequenceStepKind.Tx && step.TxMode is not (TxSendMode.Terminal or TxSendMode.Hex) && string.IsNullOrWhiteSpace(step.CommandText)))
                {
                    sequence.Steps.RemoveAt(stepIndex);
                    warnings.Add("A command sequence step was missing a command.");
                    continue;
                }

                if (!Enum.IsDefined(step.Kind)) throw new InvalidDataException("Invalid sequence step kind.");
                if (step.Kind == CommandSequenceStepKind.RxCheck && step.CommandText.Length > 4096) throw new InvalidDataException("RX Check pattern exceeds 4096 characters.");
                if (step.Kind == CommandSequenceStepKind.Tx && step.TxMode is not (TxSendMode.Terminal or TxSendMode.Hex)) step.CommandText = step.CommandText.Trim();
                step.Name = string.IsNullOrWhiteSpace(step.Name) ? null : step.Name.Trim();
                step.Comment = string.IsNullOrWhiteSpace(step.Comment) ? null : step.Comment.Trim();
                if (step.DelayAfterMs is < 0 or > MaxSequenceDelayAfterMs)
                {
                    step.DelayAfterMs = Math.Clamp(step.DelayAfterMs, 0, MaxSequenceDelayAfterMs);
                    warnings.Add("A command sequence delay was outside the safe range.");
                }
                if (step.DelayAfterMatchMs.HasValue && (step.Kind != CommandSequenceStepKind.RxCheck ||
                    step.DelayAfterMatchMs is < 0 or > MaxSequenceDelayAfterMs))
                    throw new InvalidDataException("Invalid RX Check post-match delay.");

                if (step.LineEndingMode.HasValue && !Enum.IsDefined(step.LineEndingMode.Value))
                {
                    step.LineEndingMode = null;
                    warnings.Add("A command sequence line ending was invalid.");
                }

                if (step.TxMode.HasValue && step.TxMode is not (TxSendMode.Terminal or TxSendMode.Hex))
                {
                    step.TxMode = null;
                    warnings.Add("A command sequence TX mode was invalid and reset to Global.");
                }
                if (step.CaptureMs is < 0 or > 60000)
                {
                    step.CaptureMs = Math.Clamp(step.CaptureMs, 0, 60000);
                    warnings.Add("A command sequence automation capture duration was outside the safe range.");
                }
                if (step.Expect is not null)
                {
                    try { _ = AutomationSequenceMatcher.PatternBytes(step.Expect, Encoding.UTF8); }
                    catch (AutomationException)
                    {
                        step.Expect = null;
                        warnings.Add("An invalid command sequence response expectation was removed.");
                    }
                }
                // Never silently remove a live condition and send without checking.
                if (step.ResponseCheck is { } responseCheck)
                {
                    try { responseCheck.Validate(); }
                    catch (ArgumentException ex) { throw new InvalidDataException("Invalid sequence ResponseCheck: " + ex.Message, ex); }
                }
            }
            SerialMonitor.WinUI.Infrastructure.CommandSequenceMigration.ExpandResponseChecks(sequence);
        }

        NormalizeDuplicateCommandSequenceNames(sequences, warnings);
    }

    private static void NormalizeDuplicateCommandSequenceNames(
        IEnumerable<CommandSequence> sequences,
        ICollection<string> warnings)
    {
        var sequenceList = sequences.ToArray();
        var reservedNames = sequenceList
            .Select(sequence => sequence.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sequence in sequenceList)
        {
            if (usedNames.Add(sequence.Name))
            {
                continue;
            }

            var originalName = sequence.Name;
            var suffix = 2;
            string uniqueName;
            do
            {
                uniqueName = $"{originalName} ({suffix++})";
            }
            while (reservedNames.Contains(uniqueName) || usedNames.Contains(uniqueName));

            sequence.Name = uniqueName;
            reservedNames.Add(uniqueName);
            usedNames.Add(uniqueName);
            warnings.Add($"Duplicate command sequence '{originalName}' was renamed to '{uniqueName}'.");
        }
    }

    private static void NormalizeRuleSequenceTriggers(
        IEnumerable<LogRule> rules,
        IReadOnlyCollection<CommandSequence> sequences,
        ICollection<string> warnings)
    {
        var triggerableSequences = sequences
            // A temporary all-disabled definition must retain its existing
            // rule links so re-enabling steps restores the same workflow.
            .Where(sequence => sequence.Steps.Count > 0)
            .ToArray();

        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.TriggerSequenceName))
            {
                rule.TriggerSequenceName = null;
                continue;
            }

            if (!CommandSequenceTriggerPolicy.SupportsRxTrigger(rule.MatchDirection))
            {
                rule.TriggerSequenceName = null;
                warnings.Add($"TX-only rule '{rule.Name}' cannot reference an RX trigger sequence.");
                continue;
            }

            var requestedName = rule.TriggerSequenceName.Trim();
            var matchingSequence = triggerableSequences.FirstOrDefault(sequence =>
                string.Equals(sequence.Name, requestedName, StringComparison.OrdinalIgnoreCase));
            if (matchingSequence is null)
            {
                rule.TriggerSequenceName = null;
                var referencedSequenceExists = sequences.Any(sequence =>
                    string.Equals(sequence.Name, requestedName, StringComparison.OrdinalIgnoreCase));
                warnings.Add(referencedSequenceExists
                    ? $"Rule '{rule.Name}' referenced an empty command sequence."
                    : $"Rule '{rule.Name}' referenced a missing command sequence.");
                continue;
            }

            rule.TriggerSequenceName = matchingSequence.Name;
        }
    }

}
