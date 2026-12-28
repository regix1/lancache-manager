// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Service for managing consolidated operational state in state.json
/// Replaces individual files: logposition.txt, cache_clear_status.json, setup_completed.txt,
/// last_pics_crawl.txt, operation_states.json
/// </summary>
public class StateService : IStateService
{
    private readonly ILogger<StateService> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly SecureStateEncryptionService _encryption;
    private readonly SteamAuthStorageService _steamAuthStorage;
    private readonly string _stateFilePath;
    private readonly string _operationHistoryFilePath;
    private readonly string _cacheOperationsFilePath;
    private readonly string _operationRepairsFilePath;
    private readonly object _lock = new object();
    private readonly object _operationLock = new object();
    private readonly object _cacheClearLock = new object();
    private readonly object _repairLock = new object();
    private readonly object _signalLock = new object();
    // Async because a holder awaits a daemon's answer while it holds the generation it sent.
    private readonly SemaphoreSlim _cacheGenerationLock = new(1, 1);
    // Reader exit takes only this lock so active readers never block behind a waiting bump holding _cacheGenerationLock.
    private readonly object _cacheGenerationReadersLock = new();
    private int _cacheGenerationReaders;
    private TaskCompletionSource<bool>? _cacheGenerationReadersDone;
    private TaskCompletionSource<bool> _setupCompletedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool> _logsProcessedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AppState? _cachedState;
    // The copy an update works on, until its updater returns.
    private AppState? _updating;
    private List<OperationState>? _cachedOperationStates;
    private List<CacheClearOperation>? _cachedCacheClearOperations;
    private List<OperationRepair>? _cachedOperationRepairs;
    private int _consecutiveFailures = 0;
    private bool _migrationAttempted = false;
    private bool _stateLoadFailed;
    private bool _cacheOperationsLoadFailed;
    private bool _operationHistoryLoadFailed;
    private bool _setAsideOperationRepairsOnWrite;
    private string? _lastSetAsideOperationRepairsPath;
    private DateTime? _firstLogSeedTryUtc;

    // Retention windows for the two persisted operation lists. Both prune on the same
    // condition - the record reached a terminal state and has aged past its window - but the
    // windows and the timestamp they measure differ on purpose. Cache clear rows carry an
    // explicit EndTime and only need to outlive a restart, while operation history rows have
    // no end timestamp (UpdatedAt stands in) and back the longer-lived history view.
    private static readonly TimeSpan _cacheClearOperationRetention = TimeSpan.FromHours(24);
    private static readonly TimeSpan _operationStateRetention = TimeSpan.FromHours(48);

    // What a save failure says to whoever asked for the change, and the i18n key that says it in
    // their language. One sentence for both the write that failed and the write that was refused
    // after repeated failures: from the caller's side those are the same outcome, and the server
    // log is where the difference between them is recorded.
    private const string SaveFailedMessage =
        "The state file could not be written, so your change was not saved. Check the server logs and the permissions on the data directory.";
    private const string SaveFailedStageKey = "errors.state.saveFailed";

    public StateService(
        ILogger<StateService> logger,
        IPathResolver pathResolver,
        SecureStateEncryptionService encryption,
        SteamAuthStorageService steamAuthStorage)
    {
        _logger = logger;
        _pathResolver = pathResolver;
        _encryption = encryption;
        _steamAuthStorage = steamAuthStorage;
        _stateFilePath = Path.Combine(_pathResolver.GetStateDirectory(), "state.json");
        _operationHistoryFilePath = Path.Combine(_pathResolver.GetOperationsDirectory(), "operation_history.json");
        _cacheOperationsFilePath = Path.Combine(_pathResolver.GetOperationsDirectory(), "cache_operations.json");
        _operationRepairsFilePath = Path.Combine(_pathResolver.GetOperationsDirectory(), "operation_repairs.json");

        var stateDir = Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrEmpty(stateDir) && !Directory.Exists(stateDir))
        {
            Directory.CreateDirectory(stateDir);
        }
    }

    /// <summary>
    /// Gets the current application state (with decrypted sensitive fields)
    /// </summary>
    public AppState GetState()
    {
        lock (_lock)
        {
            if (_cachedState != null)
            {
                return _cachedState;
            }

            // A whole-file load failure leaves state.json untouched during GetState() and stays armed until the
            // first explicit save moves that unreadable file aside after writing its replacement temp file.
            _stateLoadFailed = false;

            // True when a corrupt SECTION was recovered per-section below. A recovery load must not rewrite
            // state.json (neither the one-time Steam-auth migration save nor the anchor-seed save) so the
            // original file survives untouched for manual repair until an explicit later mutation saves it.
            var loadedWithSectionRecovery = false;

            try
            {
                string? json = AtomicFile.ReadIfPresent(_stateFilePath);
                if (json is not null)
                {
                    AppState persisted;
                    try
                    {
                        persisted = JsonSerializer.Deserialize<AppState>(json) ?? new AppState();
                    }
                    catch (JsonException ex)
                    {
                        // A single corrupt section (e.g. an out-of-range enum rejected by a strict converter)
                        // must not discard every OTHER persisted setting. Re-parse and bind each top-level
                        // section independently so only the offending block degrades; a genuinely unparseable
                        // file re-throws from the helper to the outer fallback (today's whole-state default).
                        persisted = DeserializePersistedStateWithSectionIsolation(json, ex);
                        loadedWithSectionRecovery = true;
                    }

                    // Repair legacy/null blocks and decrypt sensitive fields on the loaded state
                    _cachedState = NormalizeLoadedState(persisted);
                    CleanupStaleOperations(_cachedState);

                    // Migrate Steam auth data to separate file (one-time migration)
                    if (!_migrationAttempted)
                    {
                        _steamAuthStorage.MigrateFromStateJson(_cachedState.SteamAuth);
                        _migrationAttempted = true;

                        // Always clear Steam auth from main state after migration attempt
                        // (Steam auth now lives in separate file: data/security/steam_auth/credentials.json)
                        // Setting to null will exclude it from JSON serialization
                        var hadSteamAuth = _cachedState.SteamAuth != null &&
                                          (_cachedState.SteamAuth.RefreshToken != null ||
                                           _cachedState.SteamAuth.Mode != SteamAuthMode.Anonymous ||
                                           !string.IsNullOrEmpty(_cachedState.SteamAuth.Username));

                        if (hadSteamAuth)
                        {
                            _logger.LogInformation("Clearing Steam auth from state.json after migration to separate file");
                        }

                        _cachedState.SteamAuth = null;

                        // Don't rewrite the file on a section-recovery load: persisting here would overwrite
                        // the still-hand-repairable original with the recovered-and-defaulted state.
                        if (!loadedWithSectionRecovery)
                        {
                            SaveLoadedState(_cachedState);
                        }
                    }

                }
                else
                {
                    _cachedState = MigrateFromLegacyFiles();
                    SaveLoadedState(_cachedState);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A read the file system refused is not a broken file and can succeed on the next call, so nothing
                // is cached and the file is not marked unreadable: a default kept here would be written over the
                // saved settings by the next save. The refused file is state.json or one of the files it
                // replaced, and the error's own message holds its path.
                _logger.LogError(ex, "Failed to read saved state; the next read tries it again: {Reason}", ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load state, using default");
                _cachedState = new AppState();
                _stateLoadFailed = true;
            }

            // Fix 2: seed first-run anchors for enabled positive-interval services that have no last-run key
            // yet, so the default config, a v1->v2 migration, and a fresh install wait one full interval
            // instead of instant-running on the next poll. Seeds only MISSING keys, so a normal restart
            // (keys already persisted and reloaded) is a no-op and the schedule never shifts. (AppState
            // defaults ScheduledPrefill to a non-null CreateDefault(), so no null-normalization is needed.)
            // The in-memory state is always seeded; persist only when it seeded, the load succeeded, and no
            // section recovery ran, so a corrupt-load fallback still avoids an instant run without clobbering
            // a recoverable state.json.
            var loadedState = _cachedState!;
            var anchorsSeeded = SeedInitialFirstRunAnchors(loadedState, DateTime.UtcNow);
            var notificationModeMigrated = MigrateEvictionNotificationsToServiceMode(loadedState);
            var utcTimeFormatMigrated = MigrateAllowedTimeFormatsForUtc(loadedState);
            var guestThreadLimitsSeeded = SeedGuestThreadLimitsFromSteam(loadedState);
            var prefillRulesMigrated = MigratePrefillRulesToOneSetting(loadedState);
            if ((anchorsSeeded || notificationModeMigrated || utcTimeFormatMigrated || guestThreadLimitsSeeded || prefillRulesMigrated) && !_stateLoadFailed && !loadedWithSectionRecovery)
            {
                SaveLoadedState(loadedState);
            }

            // Every start without a state.json takes the old files over, so an old log position left beside a
            // stored state would bring back lines someone reset. While the state could not be written, the
            // file is still the only place that holds the moment, so it stays for the next start.
            if (File.Exists(_stateFilePath) && Path.Exists(LegacyLogPositionPath))
            {
                try
                {
                    File.Delete(LegacyLogPositionPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not delete the old log position file {Path}; the next start tries it again", LegacyLogPositionPath);
                }
            }

            return loadedState;
        }
    }

    /// <summary>
    /// Saves the application state (encrypts sensitive fields before storage).
    /// Throws <see cref="ServiceUnavailableException"/> when the state did not reach disk, so a
    /// request that asked for the change is answered 503 instead of 200 for a setting that is gone
    /// after the next restart. The load path calls <see cref="SaveLoadedState"/> instead, because it
    /// must not fail every read in the app over a write it did not ask for.
    /// </summary>
    public void SaveState(AppState state)
    {
        lock (_lock)
        {
            try
            {
                state.LastUpdated = DateTime.UtcNow;

                // Serialize a copy whose sensitive/derived fields are in their wire form
                var persisted = PrepareWireState(state);

                var json = JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });

                WriteState(json);

                _cachedState = state;
                _consecutiveFailures = 0; // Reset on success
                _logger.LogTrace("State saved successfully with encrypted sensitive data");
            }
            catch (Exception ex)
            {
                _consecutiveFailures++;

                // Only log first few failures to avoid spam
                if (_consecutiveFailures <= 3)
                {
                    _logger.LogWarning(ex, "Failed to save state (failure #{Count})", _consecutiveFailures);
                }
                else if (_consecutiveFailures == 6)
                {
                    _logger.LogError("Too many consecutive save failures ({Count}); every later save still tries the write", _consecutiveFailures);
                }

                throw new ServiceUnavailableException(SaveFailedMessage) { StageKey = SaveFailedStageKey };
            }
        }
    }

    protected virtual void WriteState(string contents)
    {
        var tempFile = _stateFilePath + ".tmp";
        File.WriteAllText(tempFile, contents);
        using (var stream = File.OpenWrite(tempFile))
        {
            stream.Flush(true);
        }
        MoveIntoPlace(tempFile, _stateFilePath, ref _stateLoadFailed);
    }

    /// <summary>
    /// Moves a written temp file into <paramref name="filePath"/> with one overwriting rename. When
    /// <paramref name="loadFailed"/> is set and <paramref name="filePath"/> exists, copies the unreadable
    /// file's original bytes to <c>&lt;filePath&gt;.unreadable-&lt;UTC&gt;</c> first so <paramref name="filePath"/>
    /// is never absent on disk, then logs one warning naming both paths, clears <paramref name="loadFailed"/>,
    /// and returns the backup path (or null when nothing was copied). The backup name does not end in ".json",
    /// so operation-file cleanup leaves it in place.
    /// </summary>
    private string? MoveIntoPlace(string tempFile, string filePath, ref bool loadFailed)
    {
        if (loadFailed && File.Exists(filePath))
        {
            string movedTo = $"{filePath}.unreadable-{DateTime.UtcNow:yyyyMMddTHHmmssZ}";
            File.Copy(filePath, movedTo, overwrite: true);
            File.Move(tempFile, filePath, overwrite: true);
            _logger.LogWarning("Moved unreadable state file {FilePath} aside to {MovedTo}", filePath, movedTo);
            loadFailed = false;
            return movedTo;
        }

        File.Move(tempFile, filePath, overwrite: true);
        loadFailed = false;
        return null;
    }

    /// <summary>
    /// Saves state the load path produced itself - the legacy-file migration, the one-time state
    /// migrations, the first-run anchors and the stale-operation cleanup - and logs a write failure
    /// instead of throwing it. <see cref="GetState"/> backs every read in the application, so letting
    /// a failed write out of it would turn an unwritable data directory into a failed startup and a
    /// failure of every request, which is worse than running on state that is correct in memory and
    /// stale on disk. Nobody asked for these writes, so there is nobody to tell.
    /// </summary>
    private void SaveLoadedState(AppState state)
    {
        try
        {
            SaveState(state);
        }
        catch (ServiceUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not persist state while loading it; continuing with the in-memory state");
        }
    }

    /// <summary>
    /// Updates a specific part of the state. An update made inside <paramref name="updater"/> joins this one, so both
    /// are saved in one write or not at all.
    /// </summary>
    public void UpdateState(Action<AppState> updater)
    {
        lock (_lock)
        {
            if (_updating is not null)
            {
                updater(_updating);
                return;
            }

            // A full copy, so an updater that edits a nested collection leaves the cached state as it was
            // when the save below fails.
            var state = JsonSerializer.Deserialize<AppState>(JsonSerializer.Serialize(GetState()))!;
            _updating = state;
            try
            {
                updater(state);
            }
            finally
            {
                _updating = null;
            }
            SaveState(state);
        }
    }

    public void UpdateAccess(Action<AccessSettings> updater)
    {
        lock (_lock)
        {
            var current = GetState();
            var next = current.ShallowClone();
            next.Access = new AccessSettings
            {
                Mode = current.Access.Mode,
                SetupVersion = current.Access.SetupVersion,
                Revision = current.Access.Revision,
                Logins = current.Access.Logins.Select(settings => settings.Copy()).ToList(),
                Oidc = current.Access.Oidc?.Copy(),
                PendingOidc = current.Access.PendingOidc?.Copy(),
                PendingMode = current.Access.PendingMode
            };
            updater(next.Access);
            SaveState(next);
        }
    }

    // Log Processing Methods

    /// <summary>
    /// Gets the legacy single log position (for backward compatibility).
    /// Use GetLogPosition(datasourceName) for multi-datasource support.
    /// </summary>
    public long GetLogPosition()
    {
        return GetState().LogProcessing.Position;
    }

    /// <summary>
    /// Sets the legacy single log position (for backward compatibility).
    /// Use SetLogPosition(datasourceName, position) for multi-datasource support.
    /// </summary>
    public void SetLogPosition(long position)
    {
        UpdateState(state =>
        {
            state.LogProcessing.Position = position;
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
        });
    }

    /// <summary>
    /// Gets the log position for a specific datasource.
    /// Falls back to legacy Position if datasource is "default" and no specific position exists.
    /// </summary>
    public long GetLogPosition(string datasourceName)
    {
        var state = GetState();

        // Try to get datasource-specific position
        if (state.LogProcessing.DatasourcePositions.TryGetValue(datasourceName, out var position))
        {
            return position;
        }

        // Fall back to legacy position for "default" datasource
        if (datasourceName == "default")
        {
            return state.LogProcessing.Position;
        }

        return 0;
    }

    /// <summary>
    /// Sets the log position for a specific datasource.
    /// </summary>
    public void SetLogPosition(string datasourceName, long position)
    {
        UpdateState(state =>
        {
            state.LogProcessing.DatasourcePositions[datasourceName] = position;
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
            // Only a reset writes this position, and it settles the first-start seed even when it found no log.
            state.LogProcessing.SeedPendingDatasources?.Remove(datasourceName);

            // Also update legacy Position if this is the "default" datasource
            if (datasourceName == "default")
            {
                state.LogProcessing.Position = position;
            }
        });
    }

    /// <summary>
    /// Gets the total line count for a specific datasource.
    /// Returns 0 if not set (caller should count files as fallback).
    /// </summary>
    public long GetLogTotalLines(string datasourceName)
    {
        var state = GetState();

        if (state.LogProcessing.DatasourceTotalLines.TryGetValue(datasourceName, out var totalLines))
        {
            return totalLines;
        }

        return 0;
    }

    /// <summary>
    /// Sets the total line count for a specific datasource.
    /// Called by Rust processor after counting all log files.
    /// </summary>
    public void SetLogTotalLines(string datasourceName, long totalLines)
    {
        UpdateState(state =>
        {
            state.LogProcessing.DatasourceTotalLines[datasourceName] = totalLines;
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
        });
    }

    /// <summary>
    /// Gets the per-source-stem series offsets for a datasource (a copy). Empty when no
    /// per-source checkpoint has ever been persisted (pre-upgrade state or fresh install).
    /// </summary>
    public Dictionary<string, long> GetLogSourcePositions(string datasourceName)
    {
        // Copy under the state lock: ClearLogSourcePositions mutates the inner map in
        // place under the same lock, and enumerating it unlocked can throw mid-copy.
        lock (_lock)
        {
            var state = GetState();
            return state.LogProcessing.DatasourceSourcePositions.TryGetValue(datasourceName, out var positions)
                ? new Dictionary<string, long>(positions)
                : new Dictionary<string, long>();
        }
    }

    /// <summary>
    /// Atomically replaces the per-source-stem series offsets for a datasource and keeps
    /// the legacy aggregate position in sync (aggregate = sum of stems, presentation only).
    /// </summary>
    public void SetLogSourcePositions(string datasourceName, Dictionary<string, long> positions)
    {
        UpdateState(state =>
        {
            state.LogProcessing.DatasourceSourcePositions[datasourceName] =
                new Dictionary<string, long>(positions);
            state.LogProcessing.DatasourcePositions[datasourceName] = positions.Values.Sum();
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
            // A saved starting line settles the first-start seed: this datasource is never seeded later. An empty
            // list saves none, so a datasource still to seed stays pending and its old lines are not imported.
            if (positions.Count > 0)
            {
                state.LogProcessing.SeedPendingDatasources?.Remove(datasourceName);
            }
            if (datasourceName == "default")
            {
                state.LogProcessing.Position = positions.Values.Sum();
            }
        });
    }

    public bool IsLogSeedPending(string datasourceName)
    {
        lock (_lock)
        {
            return GetState().LogProcessing.SeedPendingDatasources?.Contains(datasourceName) == true;
        }
    }

    /// <summary>
    /// Whether the first-start seed still has to give the datasource its start position. A pass that starts now
    /// would read the old log from line 1.
    /// </summary>
    public bool IsLogStartUnset(string datasourceName)
    {
        lock (_lock)
        {
            return IsLogSeedPending(datasourceName)
                && GetLogSourcePositions(datasourceName).Count == 0
                && GetLogPosition(datasourceName) == 0;
        }
    }

    public DateTime? GetSeedPendingSinceUtc()
    {
        lock (_lock)
        {
            return GetState().LogProcessing.SeedPendingSinceUtc;
        }
    }

    /// <summary>
    /// The spelling under which this install already keeps the datasource's log lines, or the given name when it
    /// keeps none. Of two spellings, the one with a saved line that was read last holds the current line.
    /// </summary>
    public string SavedDatasourceName(string datasourceName)
    {
        lock (_lock)
        {
            LogProcessingState stored = GetState().LogProcessing;
            // A name can wait for its first line, and a database reset leaves only the line totals.
            return stored.DatasourcePositions.Keys
                .Union(stored.SeedPendingDatasources ?? [])
                .Union(stored.SeedListedDatasources ?? [])
                .Union(stored.DatasourceTotalLines.Keys)
                .Where(name => string.Equals(name, datasourceName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(name => stored.DatasourcePositions.ContainsKey(name))
                .ThenByDescending(name => stored.DatasourceDiagnostics.GetValueOrDefault(name)?.LastRunUtc)
                .ThenByDescending(name => name == datasourceName)
                .FirstOrDefault(datasourceName);
        }
    }

    /// <summary>
    /// Lists the datasources the install's first start seeds and stores the UTC time of that first try.
    /// Once a list is stored, even an empty one, later calls change nothing, unless a search of the folders found the
    /// first names: a later search then adds each name it finds for the first time, seeded from that first try.
    /// A list that 1.10.7 stored has no time; while a name still waits on it, the first try of this version is stored.
    /// </summary>
    public void StartLogSeed(IEnumerable<string> datasourceNames, bool foundBySearch = false)
    {
        lock (_lock)
        {
            LogProcessingState stored = GetState().LogProcessing;
            HashSet<string>? waiting = stored.SeedPendingDatasources;
            bool listStored = waiting != null;
            if (listStored && (!foundBySearch || !IsLogSeedListOpen()))
            {
                if (waiting is { Count: > 0 } && GetSeedPendingSinceUtc() == null)
                {
                    StoreFirstTryTime();
                }
                return;
            }
            List<string> added = datasourceNames
                .Where(name => stored.SeedListedDatasources?.Contains(name) != true)
                .ToList();
            if (listStored && added.Count == 0)
            {
                return;
            }
            bool listOpen = listStored || (foundBySearch && !HasProcessedLogs());
            DateTime sinceUtc = _firstLogSeedTryUtc ??= DateTime.UtcNow;
            UpdateState(state =>
            {
                LogProcessingState logProcessing = state.LogProcessing;
                logProcessing.SeedPendingSinceUtc ??= sinceUtc;
                (logProcessing.SeedPendingDatasources ??= new HashSet<string>()).UnionWith(added);
                if (listOpen)
                {
                    (logProcessing.SeedListedDatasources ??= new HashSet<string>()).UnionWith(added);
                }
            });
        }
    }

    /// <summary>
    /// Stores the UTC time of a first start that has no datasource, and no list: an empty list would end the first
    /// start. The next start with a datasource lists it and seeds it from this time.
    /// </summary>
    public void StoreFirstStartTime()
    {
        lock (_lock)
        {
            // Every start without a datasource asks; one that has nothing to store must not rewrite the state file.
            if (HasProcessedLogs() || GetSeedPendingSinceUtc() != null)
            {
                return;
            }
            StoreFirstTryTime();
        }
    }

    private void StoreFirstTryTime()
    {
        DateTime sinceUtc = _firstLogSeedTryUtc ??= DateTime.UtcNow;
        UpdateState(state => state.LogProcessing.SeedPendingSinceUtc ??= sinceUtc);
    }

    private static void MoveEntry<TValue>(Dictionary<string, TValue> entries, string formerKey, string key)
    {
        if (entries.Remove(formerKey, out TValue? value))
        {
            // An entry already under the new key was saved after the key changed, so it is newer than the one moved
            // here and stays.
            entries.TryAdd(key, value);
        }
    }

    /// <summary>Whether a later search of the folders still adds the datasources it finds to the seed list.</summary>
    public bool IsLogSeedListOpen()
    {
        lock (_lock)
        {
            return GetState().LogProcessing.SeedListedDatasources != null;
        }
    }

    public void RemoveLogSeedPending(string datasourceName)
    {
        lock (_lock)
        {
            // Every start releases every datasource it reaches; one that is not pending must not
            // rewrite the state file.
            if (!IsLogSeedPending(datasourceName))
            {
                return;
            }
            UpdateState(state => state.LogProcessing.SeedPendingDatasources?.Remove(datasourceName));
        }
    }

    /// <summary>
    /// Drops the saved positions of a datasource the first start seeded, so it is seeded again from the stored start
    /// moment. A position of 0 stays: it skips no line, and a reset to the beginning stores it. An install that never
    /// listed a datasource to seed keeps its position, since nothing would count the log again.
    /// </summary>
    public void UnsetLogStart(string datasourceName)
    {
        lock (_lock)
        {
            if (GetLogPosition(datasourceName) == 0 || GetState().LogProcessing.SeedPendingDatasources == null)
            {
                return;
            }
            UpdateState(state =>
            {
                state.LogProcessing.DatasourceSourcePositions.Remove(datasourceName);
                state.LogProcessing.DatasourcePositions.Remove(datasourceName);
                if (datasourceName == "default")
                {
                    state.LogProcessing.Position = 0;
                }
                state.LogProcessing.SeedPendingDatasources?.Add(datasourceName);
                state.LogProcessing.LastUpdated = DateTime.UtcNow;
            });
        }
    }

    /// <summary>
    /// Subtracts purge-removed line counts (per source stem) from a datasource's saved log
    /// positions and total-line count. A log purge rewrites the access log in place, so every
    /// line index past the removed lines shifts down by the removed count; left unadjusted,
    /// the position points that many lines into never-ingested content and the next
    /// incremental run silently skips it - the skipped lines' cache files then surface as
    /// permanently unmapped. Clamped at zero: over-subtraction merely replays lines, which
    /// ingestion dedupe absorbs, while under-reading loses data forever.
    /// </summary>
    public void ReduceLogPositionsAfterPurge(
        string datasourceName,
        IReadOnlyDictionary<string, long> linesRemovedBeforePositionByStem,
        IReadOnlyDictionary<string, long> linesRemovedByStem)
    {
        // The position comes back only by lines removed BELOW it (lines it had read); the
        // on-disk total-line count comes down by ALL removed lines. Lines purged ahead of
        // the position were never read, so moving the position for them would replay
        // already-ingested lines (harmless via dedupe, but imprecise).
        long positionReduction = 0;
        foreach (var removed in linesRemovedBeforePositionByStem.Values)
        {
            if (removed > 0)
            {
                positionReduction += removed;
            }
        }

        long totalReduction = 0;
        foreach (var removed in linesRemovedByStem.Values)
        {
            if (removed > 0)
            {
                totalReduction += removed;
            }
        }

        if (positionReduction == 0 && totalReduction == 0)
        {
            return;
        }

        // One UpdateState so a concurrent reducer (a cache removal and the eviction purge
        // run under different locks) subtracts from the value the other one wrote instead
        // of overwriting it - the read and the write must sit under the same lock hold.
        UpdateState(state =>
        {
            var logProcessing = state.LogProcessing;

            if (logProcessing.DatasourceSourcePositions.TryGetValue(datasourceName, out var positions))
            {
                foreach (var (stem, removed) in linesRemovedBeforePositionByStem)
                {
                    if (removed <= 0)
                    {
                        continue;
                    }

                    if (positions.TryGetValue(stem, out var current))
                    {
                        positions[stem] = Math.Max(0, current - removed);
                    }
                }

                logProcessing.DatasourcePositions[datasourceName] = positions.Values.Sum();
                if (datasourceName == "default")
                {
                    logProcessing.Position = positions.Values.Sum();
                }
            }

            if (totalReduction > 0 &&
                logProcessing.DatasourceTotalLines.TryGetValue(datasourceName, out var totalLines))
            {
                logProcessing.DatasourceTotalLines[datasourceName] = Math.Max(0, totalLines - totalReduction);
            }

            logProcessing.LastUpdated = DateTime.UtcNow;
        });

        _logger.LogInformation(
            "Reduced log positions for datasource '{Datasource}' by {PositionReduction} already-read purged line(s) ({TotalReduction} removed in total)",
            datasourceName, positionReduction, totalReduction);
    }

    /// <summary>
    /// Snapshots a datasource's per-stem positions into a temp JSON file for a Rust log
    /// purge's <c>--stem-positions</c> argument, so the purge can split removed lines at
    /// each stem's read position. Null when no positions exist (the purge then treats every
    /// removed line as already read, the replay-safe fallback). Caller deletes the file.
    /// </summary>
    public async Task<string?> WriteStemPositionsTempFileAsync(string datasourceName)
    {
        var positions = GetLogSourcePositions(datasourceName);
        if (positions.Count == 0)
        {
            return null;
        }

        var path = Path.Combine(Path.GetTempPath(), $"stem-positions-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(positions));
        return path;
    }

    /// <summary>
    /// Clears the checkpoints for specific stems of a datasource (after a per-service
    /// log removal deletes those file series). Missing stems are ignored.
    /// </summary>
    public void ClearLogSourcePositions(string datasourceName, IEnumerable<string> stems)
    {
        UpdateState(state =>
        {
            if (!state.LogProcessing.DatasourceSourcePositions.TryGetValue(datasourceName, out var positions))
            {
                return;
            }
            // With no starting line saved yet, the logs that are left still have to be seeded.
            if (positions.Count > 0)
            {
                state.LogProcessing.SeedPendingDatasources?.Remove(datasourceName);
            }
            foreach (var stem in stems)
            {
                positions.Remove(stem);
            }
            state.LogProcessing.DatasourcePositions[datasourceName] = positions.Values.Sum();
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
            if (datasourceName == "default")
            {
                state.LogProcessing.Position = positions.Values.Sum();
            }
        });
    }

    /// <summary>
    /// Clears every saved log-processing checkpoint after the LogEntries table is reset.
    /// Disabled and retired datasource keys are included because they are not present in the
    /// active configuration list.
    /// </summary>
    public void ClearLogProcessingPositions()
    {
        UpdateState(state =>
        {
            state.LogProcessing.Position = 0;
            state.LogProcessing.DatasourcePositions.Clear();
            state.LogProcessing.DatasourceSourcePositions.Clear();
            // A reset reads every datasource from the start. Cleared, not set to null: null would make
            // the next start list and seed them again.
            state.LogProcessing.SeedPendingDatasources?.Clear();
            state.LogProcessing.SeedListedDatasources = null;
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
        });
    }

    /// <summary>
    /// Gets the persisted ingestion diagnostics for a datasource, or null.
    /// </summary>
    public LogIngestDiagnostics? GetLogIngestDiagnostics(string datasourceName)
    {
        // Returned as a copy taken under the state lock: the stored object is mutated in
        // place by SetLogMissingSourcesWarning, and callers must never see a torn read.
        lock (_lock)
        {
            var state = GetState();
            if (!state.LogProcessing.DatasourceDiagnostics.TryGetValue(datasourceName, out var diagnostics))
            {
                return null;
            }
            return new LogIngestDiagnostics
            {
                Layout = diagnostics.Layout,
                TerminalStatus = diagnostics.TerminalStatus,
                UnparsedLines = diagnostics.UnparsedLines,
                HintlessHttpDetailedLines = diagnostics.HintlessHttpDetailedLines,
                SkippedFallbackLines = diagnostics.SkippedFallbackLines,
                InvalidEncodingLines = diagnostics.InvalidEncodingLines,
                RecognizedIgnoredLines = diagnostics.RecognizedIgnoredLines,
                IncompleteFinalRecords = diagnostics.IncompleteFinalRecords,
                FilesWithErrors = new List<string>(diagnostics.FilesWithErrors),
                MissingSourcesMessage = diagnostics.MissingSourcesMessage,
                LastRunUtc = diagnostics.LastRunUtc
            };
        }
    }

    /// <summary>
    /// Persists ingestion diagnostics for a datasource, preserving any live
    /// missing-sources warning (that flag is owned by the live monitor).
    /// </summary>
    public void SetLogIngestDiagnostics(string datasourceName, LogIngestDiagnostics diagnostics)
    {
        UpdateState(state =>
        {
            if (state.LogProcessing.DatasourceDiagnostics.TryGetValue(datasourceName, out var existing))
            {
                diagnostics.MissingSourcesMessage = existing.MissingSourcesMessage;
            }
            state.LogProcessing.DatasourceDiagnostics[datasourceName] = diagnostics;
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
        });
    }

    /// <summary>
    /// Records what one finished ingest pass changed in a single state write, and skips the
    /// write when nothing changed and the previous write reached disk.
    /// </summary>
    public void RecordLogIngestPass(
        string datasourceName,
        Dictionary<string, long>? positions,
        long? totalLines,
        LogIngestDiagnostics? diagnostics)
    {
        lock (_lock)
        {
            var current = GetState();
            var positionsChanged = positions != null
                && (!current.LogProcessing.DatasourceSourcePositions.TryGetValue(datasourceName, out var currentPositions)
                    || currentPositions.Count != positions.Count
                    || positions.Any(pair => !currentPositions.TryGetValue(pair.Key, out var offset)
                        || offset != pair.Value));
            var totalChanged = totalLines.HasValue
                && (!current.LogProcessing.DatasourceTotalLines.TryGetValue(datasourceName, out var currentTotal)
                    || currentTotal != totalLines.Value);
            var processedChanged = !current.HasProcessedLogs;

            if (!positionsChanged
                && !totalChanged
                && !processedChanged
                && diagnostics == null
                && _consecutiveFailures == 0)
            {
                return;
            }

            // A failed save leaves the cached state as it was, so the retry above sees the change again.
            // The failure count matters when the startup save failed: the app then runs on state that never
            // reached disk, so a pass with no change must still write it.
            UpdateState(state =>
            {
                if (positions != null)
                {
                    state.LogProcessing.DatasourceSourcePositions[datasourceName] =
                        new Dictionary<string, long>(positions);
                    state.LogProcessing.DatasourcePositions[datasourceName] = positions.Values.Sum();
                    state.LogProcessing.LastUpdated = DateTime.UtcNow;
                    if (datasourceName == "default")
                    {
                        state.LogProcessing.Position = positions.Values.Sum();
                    }
                }

                if (totalLines.HasValue)
                {
                    state.LogProcessing.DatasourceTotalLines[datasourceName] = totalLines.Value;
                    state.LogProcessing.LastUpdated = DateTime.UtcNow;
                }

                if (diagnostics != null)
                {
                    if (state.LogProcessing.DatasourceDiagnostics.TryGetValue(datasourceName, out var existing))
                    {
                        diagnostics.MissingSourcesMessage = existing.MissingSourcesMessage;
                    }
                    state.LogProcessing.DatasourceDiagnostics[datasourceName] = diagnostics;
                    state.LogProcessing.LastUpdated = DateTime.UtcNow;
                }

                state.HasProcessedLogs = true;
            });
        }

        lock (_signalLock)
        {
            _logsProcessedSignal.TrySetResult(true);
        }
    }

    /// <summary>
    /// Sets or clears the live monitor's missing-sources warning for a datasource without
    /// touching the run counters.
    /// </summary>
    public void SetLogMissingSourcesWarning(string datasourceName, string? message)
    {
        UpdateState(state =>
        {
            if (!state.LogProcessing.DatasourceDiagnostics.TryGetValue(datasourceName, out var diagnostics))
            {
                diagnostics = new LogIngestDiagnostics();
                state.LogProcessing.DatasourceDiagnostics[datasourceName] = diagnostics;
            }
            diagnostics.MissingSourcesMessage = message;
            state.LogProcessing.LastUpdated = DateTime.UtcNow;
        });
    }

    /// <summary>
    /// Generic load-from-JSON helper shared by both operation-list getters.
    /// Must be called <em>inside</em> the caller's lock — it does not acquire any lock itself.
    /// Returns the cached list (populating it on first call) and invokes <paramref name="cleanup"/>
    /// after a successful deserialization.
    /// When the whole-list deserialize fails, the rows are re-bound one at a time and only the invalid
    /// ones are dropped, so a single unreadable record no longer discards the caller's whole history.
    /// <paramref name="cleanup"/> still runs on that path: the salvaged list is a complete load of every
    /// readable row, and skipping the retention prune would leave the two getters behaving differently
    /// for the rest of the process lifetime.
    /// </summary>
    private List<T> LoadOperationList<T>(ref List<T>? cache, string filePath, Action cleanup, ref bool loadFailed)
    {
        if (cache != null)
        {
            return cache;
        }

        loadFailed = false;
        try
        {
            string? json = AtomicFile.ReadIfPresent(filePath);
            if (json is null)
            {
                cache = new List<T>();
            }
            else
            {
                try
                {
                    cache = JsonSerializer.Deserialize<List<T>>(json) ?? new List<T>();
                }
                catch (JsonException ex)
                {
                    cache = SalvageOperationRows<T>(json, filePath, ex);
                }
            }

            cleanup();

            return cache;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Same rule as the state file: a refused read leaves nothing cached and the flag clear, so the next
            // call reads the file again instead of a later save writing an empty list over it.
            _logger.LogError(ex, "Failed to read operation list {Path}; the next read tries it again", filePath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load operation list from {Path}", filePath);
            cache = new List<T>();
            loadFailed = true;
            return cache;
        }
    }

    /// <summary>
    /// Re-binds an operation list row by row after its whole-list deserialize failed, keeping every row
    /// that binds and dropping only the invalid ones (logged by their persisted id). Uses the same bind
    /// kernel as the persisted-state salvage, so the rows that survive hold exactly the values a clean
    /// load would have produced, in file order. A file whose root is not a JSON array is not recoverable
    /// row by row, so the original failure is re-thrown for the caller's existing fallback.
    /// </summary>
    private List<T> SalvageOperationRows<T>(string json, string filePath, JsonException originalError)
    {
        if (JsonNode.Parse(json) is not JsonArray rows)
        {
            throw originalError;
        }

        var salvaged = new List<T>(rows.Count);
        var droppedIds = new List<string>();
        foreach (var row in rows)
        {
            if (TryBindJsonValue(row, typeof(T), out var value, out _) == JsonBindOutcome.Bound && value is T bound)
            {
                salvaged.Add(bound);
                continue;
            }

            // Written by SaveOperationStates / SaveCacheClearOperations, so the id is PascalCase when present.
            droppedIds.Add((row as JsonObject)?["Id"]?.ToString() ?? $"index {rows.IndexOf(row)}");
        }

        _logger.LogWarning(
            originalError,
            "Operation list {Path} dropped {DroppedCount} unreadable rows ({DroppedIds}); {KeptCount} preserved",
            filePath,
            droppedIds.Count,
            string.Join(", ", droppedIds),
            salvaged.Count);

        return salvaged;
    }

    // Cache Clear Operations Methods - now use separate file (data/operations/cache_operations.json)
    public List<CacheClearOperation> GetCacheClearOperations()
    {
        lock (_cacheClearLock)
        {
            return LoadOperationList(ref _cachedCacheClearOperations, _cacheOperationsFilePath, PruneCacheClearOperations, ref _cacheOperationsLoadFailed);
        }
    }

    public void RemoveCacheClearOperation(Guid id)
    {
        lock (_cacheClearLock)
        {
            var operations = GetCacheClearOperations();
            var removed = operations.RemoveAll(o => o.Id == id);
            if (removed > 0)
            {
                SaveCacheClearOperations();
            }
        }
    }

    /// <summary>
    /// Updates the cache clear operations list with the provided updater action
    /// </summary>
    public void UpdateCacheClearOperations(Action<List<CacheClearOperation>> updater)
    {
        lock (_cacheClearLock)
        {
            var operations = GetCacheClearOperations();
            updater(operations);
            SaveCacheClearOperations();
        }
    }

    private void SaveCacheClearOperations()
    {
        try
        {
            if (_cachedCacheClearOperations == null)
            {
                return;
            }

            var json = JsonSerializer.Serialize(_cachedCacheClearOperations, new JsonSerializerOptions { WriteIndented = true });
            var tempFile = _cacheOperationsFilePath + ".tmp";
            File.WriteAllText(tempFile, json);
            using (var stream = new FileStream(tempFile, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.Flush(true);
            }
            MoveIntoPlace(tempFile, _cacheOperationsFilePath, ref _cacheOperationsLoadFailed);
            _logger.LogTrace("Cache clear operations saved to {Path}", _cacheOperationsFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save cache clear operations to {Path}", _cacheOperationsFilePath);
        }
    }

    /// <summary>
    /// Drops cache clear operations that finished (completed, failed or canceled) longer ago
    /// than <see cref="_cacheClearOperationRetention"/>. Rows that have not reached a terminal
    /// state are kept regardless of age: they are either still running or waiting to be
    /// reconciled on the next startup, and they have no end time to measure against.
    /// </summary>
    private void PruneCacheClearOperations()
    {
        if (_cachedCacheClearOperations == null || _cachedCacheClearOperations.Count == 0)
        {
            return;
        }

        var cutoff = DateTime.UtcNow - _cacheClearOperationRetention;
        var oldOps = _cachedCacheClearOperations
            .Where(o => o.Status.IsTerminal() && o.EndTime.HasValue && o.EndTime.Value < cutoff)
            .ToList();

        if (oldOps.Count > 0)
        {
            foreach (var op in oldOps)
            {
                _cachedCacheClearOperations.Remove(op);
            }
            SaveCacheClearOperations();
            _logger.LogInformation("Cleaned up {Count} old cache clear operations", oldOps.Count);
        }
    }

    // Operation States Methods - now use separate file (data/operations/operation_history.json)
    public List<OperationState> GetOperationStates()
    {
        lock (_operationLock)
        {
            return LoadOperationList(ref _cachedOperationStates, _operationHistoryFilePath, PruneOperationStates, ref _operationHistoryLoadFailed);
        }
    }

    public void RemoveOperationState(string id)
    {
        if (!Guid.TryParse(id, out var parsedId))
        {
            return;
        }

        lock (_operationLock)
        {
            var states = GetOperationStates();
            var removed = states.RemoveAll(o => o.Id == parsedId);
            if (removed > 0)
            {
                SaveOperationStates();
            }
        }
    }

    /// <summary>
    /// Updates the operation states list with the provided updater action
    /// </summary>
    public void UpdateOperationStates(Action<List<OperationState>> updater)
    {
        lock (_operationLock)
        {
            var states = GetOperationStates();
            updater(states);
            SaveOperationStates();
        }
    }

    private void SaveOperationStates()
    {
        try
        {
            if (_cachedOperationStates == null)
            {
                return;
            }

            var json = JsonSerializer.Serialize(_cachedOperationStates, new JsonSerializerOptions { WriteIndented = true });
            var tempFile = _operationHistoryFilePath + ".tmp";
            File.WriteAllText(tempFile, json);
            using (var stream = new FileStream(tempFile, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.Flush(true);
            }
            MoveIntoPlace(tempFile, _operationHistoryFilePath, ref _operationHistoryLoadFailed);
            _logger.LogTrace("Operation states saved to {Path}", _operationHistoryFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save operation states to {Path}", _operationHistoryFilePath);
        }
    }

    public IReadOnlyList<OperationRepair> LoadOperationRepairs()
    {
        lock (_repairLock)
        {
            if (_cachedOperationRepairs is null)
            {
                string? json = AtomicFile.ReadIfPresent(_operationRepairsFilePath);
                if (json is null)
                {
                    _cachedOperationRepairs = [];
                }
                else
                {
                    ValidateRepairVersions(json);
                    // Finished rows of an older version are dropped here and leave the file at the next save.
                    var repairs = (JsonSerializer.Deserialize<List<OperationRepair>>(json)
                        ?? throw new InvalidDataException("The operation repair file must contain a JSON array."))
                        .Where(repair => repair.Version == OperationRepair.CurrentVersion)
                        .ToList();
                    ValidateOperationRepairs(repairs);
                    _cachedOperationRepairs = repairs;
                }
            }

            return CopyOperationRepairs(_cachedOperationRepairs);
        }
    }

    public void SaveOperationRepairs(IReadOnlyList<OperationRepair> repairs)
    {
        SaveOperationRepairs(repairs, setAsideUnreadable: false);
    }

    /// <summary>
    /// Writes <paramref name="repairs"/> atomically. When <paramref name="setAsideUnreadable"/> is set,
    /// any existing unreadable repair file is moved aside with its original bytes only after the replacement
    /// temp file has been written and flushed to disk, and its new path is returned.
    /// </summary>
    internal string? SaveOperationRepairs(IReadOnlyList<OperationRepair> repairs, bool setAsideUnreadable)
    {
        lock (_repairLock)
        {
            ValidateOperationRepairs(repairs);
            List<OperationRepair> replacement = CopyOperationRepairs(repairs);
            string json = JsonSerializer.Serialize(replacement, new JsonSerializerOptions { WriteIndented = true });

            _setAsideOperationRepairsOnWrite = setAsideUnreadable;
            _lastSetAsideOperationRepairsPath = null;
            try
            {
                WriteOperationRepairs(json);
            }
            finally
            {
                _setAsideOperationRepairsOnWrite = false;
            }

            _cachedOperationRepairs = replacement;
            return _lastSetAsideOperationRepairsPath;
        }
    }

    protected virtual void WriteOperationRepairs(string contents)
    {
        string? directory = Path.GetDirectoryName(_operationRepairsFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempFile = _operationRepairsFilePath + ".tmp";
        File.WriteAllText(tempFile, contents);
        using (var stream = new FileStream(tempFile, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.Flush(true);
        }

        _lastSetAsideOperationRepairsPath = MoveIntoPlace(tempFile, _operationRepairsFilePath, ref _setAsideOperationRepairsOnWrite);
    }

    private static List<OperationRepair> CopyOperationRepairs(IReadOnlyList<OperationRepair> repairs)
    {
        var json = JsonSerializer.Serialize(repairs);
        return JsonSerializer.Deserialize<List<OperationRepair>>(json)
            ?? throw new InvalidDataException("The operation repair snapshot could not be copied.");
    }

    private static void ValidateRepairVersions(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The operation repair file must contain a JSON array.");
        }

        foreach (var row in document.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object
                || !row.TryGetProperty(nameof(OperationRepair.Version), out var version)
                || !version.TryGetInt32(out var versionNumber))
            {
                throw new InvalidDataException("Every operation repair must contain a numeric Version.");
            }
            if (versionNumber != OperationRepair.CurrentVersion
                && !(versionNumber < OperationRepair.CurrentVersion
                    && row.TryGetProperty(nameof(OperationRepair.Phase), out var phase)
                    && phase.ValueKind == JsonValueKind.String
                    && phase.ValueEquals(nameof(OperationRepairPhase.Completed))))
            {
                throw new InvalidDataException($"Unsupported operation repair version {versionNumber}.");
            }
        }
    }

    private static void ValidateOperationRepairs(IReadOnlyList<OperationRepair> repairs)
    {
        var ids = new HashSet<Guid>();
        foreach (var repair in repairs)
        {
            ValidateOperationRepair(repair);
            if (!ids.Add(repair.Id))
            {
                throw new InvalidDataException("Operation repair IDs must be present and unique.");
            }
        }
    }

    internal static void ValidateOperationRepair(OperationRepair repair)
    {
        if (repair.Version != OperationRepair.CurrentVersion)
        {
            throw new InvalidDataException(
                $"Operation repair {repair.Id} has unsupported version {repair.Version}.");
        }
        if (repair.Id == Guid.Empty
            || !Enum.IsDefined(repair.Type)
            || !Enum.IsDefined(repair.Phase)
            || string.IsNullOrWhiteSpace(repair.Name)
            || repair.StartedAt == default
            || repair.Sources is null)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} is missing required identity fields.");
        }
        if (repair.Outcome.HasValue
            && (!Enum.IsDefined(repair.Outcome.Value) || !repair.Outcome.Value.IsTerminal()))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has an unsupported outcome.");
        }
        if (repair.Phase is OperationRepairPhase.Prepared or OperationRepairPhase.Running
            && repair.Outcome.HasValue)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} records an outcome before repair.");
        }
        if (repair.Phase is OperationRepairPhase.Repairing or OperationRepairPhase.Completed
            && !repair.Outcome.HasValue)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has no original outcome.");
        }
        if ((repair.Phase == OperationRepairPhase.Completed) != repair.CompletedAt.HasValue)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has an invalid completion time.");
        }
        if (repair.RetryAtUtc.HasValue && repair.Phase != OperationRepairPhase.Repairing)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has a retry time outside repair.");
        }

        ValidateRepairMetrics(repair);
        if (repair.Phase == OperationRepairPhase.Prepared && HasConfirmedRepairCounters(repair))
        {
            throw new InvalidDataException($"Prepared operation repair {repair.Id} has confirmed counters.");
        }
        ValidateRepairTarget(repair);
        ValidateCorruptionRepair(repair);
        ValidateRepairSources(repair);
    }

    internal static bool HasConfirmedRepairCounters(OperationRepair repair)
    {
        return repair.CacheClearing is { } clearing
                && (clearing.DirectoriesProcessed != 0
                    || clearing.TotalDirectories != 0
                    || clearing.BytesDeleted != 0
                    || clearing.FilesDeleted != 0
                    || clearing.DatasourcesCleared != 0
                    || clearing.Duration.HasValue)
            || repair.LogProcessing is { } processing
                && (processing.EntriesProcessed != 0
                    || processing.LinesProcessed != 0
                    || processing.Elapsed.HasValue)
            || repair.LogRemoval is { } logRemoval
                && (logRemoval.FilesProcessed != 0
                    || logRemoval.LinesProcessed != 0
                    || logRemoval.LinesRemoved != 0
                    || logRemoval.DatabaseRecordsDeleted != 0)
            || repair.Removal is { } removal
                && (removal.FilesDeleted != 0
                    || removal.BytesFreed != 0
                    || removal.FilesProcessed != 0
                    || removal.TotalFiles != 0
                    || removal.LogEntriesRemoved != 0)
            || repair.GameDetection is { } detection
                && (detection.Games.Count != 0
                    || detection.Services.Count != 0
                    || detection.TotalGamesDetected != 0
                    || detection.TotalServicesDetected != 0)
            || repair.EvictionScan is { } scan
                && (scan.Processed != 0 || scan.Evicted != 0 || scan.UnEvicted != 0)
            || repair.EvictionRemoval is { } evictionRemoval
                && (evictionRemoval.DownloadsRemoved != 0 || evictionRemoval.LogEntriesRemoved != 0);
    }

    private static void ValidateRepairMetrics(OperationRepair repair)
    {
        var familyCount = Convert.ToInt32(repair.CacheClearing is not null)
            + Convert.ToInt32(repair.LogProcessing is not null)
            + Convert.ToInt32(repair.LogRemoval is not null)
            + Convert.ToInt32(repair.Removal is not null)
            + Convert.ToInt32(repair.GameDetection is not null)
            + Convert.ToInt32(repair.EvictionScan is not null)
            + Convert.ToInt32(repair.EvictionRemoval is not null);
        var familyMatches = repair.Type switch
        {
            OperationType.CacheClearing => repair.CacheClearing is not null,
            OperationType.LogProcessing => repair.LogProcessing is not null,
            OperationType.LogRemoval => repair.LogRemoval is not null,
            OperationType.GameRemoval or OperationType.ServiceRemoval or OperationType.CorruptionRemoval =>
                repair.Removal is not null,
            OperationType.GameDetection => repair.GameDetection is not null,
            OperationType.EvictionScan => repair.EvictionScan is not null,
            OperationType.EvictionRemoval => repair.EvictionRemoval is not null,
            _ => false
        };
        if (familyCount != 1 || !familyMatches)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has the wrong metrics family.");
        }

        if (repair.CacheClearing is { } clearing
            && (string.IsNullOrWhiteSpace(clearing.EntityKey)
                || clearing.DirectoriesProcessed < 0
                || clearing.TotalDirectories < 0
                || clearing.BytesDeleted < 0
                || clearing.FilesDeleted < 0
                || clearing.DatasourcesCleared < 0
                || clearing.Duration < 0))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid cache-clearing counters.");
        }
        if (repair.LogProcessing is { } processing
            && (processing.EntriesProcessed < 0
                || processing.LinesProcessed < 0
                || processing.Elapsed < 0))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid log-processing counters.");
        }
        if (repair.LogRemoval is { } logRemoval
            && (string.IsNullOrWhiteSpace(logRemoval.Service)
                || logRemoval.FilesProcessed < 0
                || logRemoval.LinesProcessed < 0
                || logRemoval.LinesRemoved < 0
                || logRemoval.DatabaseRecordsDeleted < 0))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid log-removal metrics.");
        }
        if (repair.Removal is { } removal
            && (string.IsNullOrWhiteSpace(removal.EntityKey)
                || string.IsNullOrWhiteSpace(removal.EntityName)
                || string.IsNullOrWhiteSpace(removal.EntityKind)
                || removal.FilesDeleted < 0
                || removal.BytesFreed < 0
                || removal.FilesProcessed < 0
                || removal.TotalFiles < 0))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid removal counters.");
        }
        if (repair.GameDetection is { } detection
            && (detection.Games is null
                || detection.Services is null
                || !Enum.IsDefined(detection.ScanType)
                || detection.StartTime == default
                || detection.TotalGamesDetected < 0
                || detection.TotalServicesDetected < 0))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid game-detection counters.");
        }
        if (repair.EvictionScan is { } scan
            && (scan.Processed < 0 || scan.Evicted < 0 || scan.UnEvicted < 0))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid eviction-scan counters.");
        }
        if (repair.EvictionRemoval is { } evictionRemoval
            && (evictionRemoval.Selection is null
                || string.IsNullOrWhiteSpace(evictionRemoval.StageKey)
                || evictionRemoval.DownloadsRemoved < 0
                || evictionRemoval.LogEntriesRemoved < 0))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid eviction-removal metrics.");
        }
    }

    private static void ValidateRepairTarget(OperationRepair repair)
    {
        var target = repair.Target;
        if (target is null)
        {
            if (repair.Type is OperationType.GameRemoval or OperationType.ServiceRemoval or OperationType.CorruptionRemoval)
            {
                throw new InvalidDataException($"Operation repair {repair.Id} has no removal target.");
            }
            return;
        }
        if (target.SteamDepotIds is null)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has no Steam depot list.");
        }

        var steam = target.SteamAppId.HasValue
            && target.EpicGame is null
            && target.GameName is null
            && target.Service is null;
        var epic = !string.IsNullOrWhiteSpace(target.EpicGame)
            && !target.SteamAppId.HasValue
            && target.SteamDepotIds.Count == 0
            && target.GameName is null
            && target.Service is null;
        var named = !string.IsNullOrWhiteSpace(target.GameName)
            && !string.IsNullOrWhiteSpace(target.Service)
            && !target.SteamAppId.HasValue
            && target.SteamDepotIds.Count == 0
            && target.EpicGame is null;
        var service = !string.IsNullOrWhiteSpace(target.Service)
            && target.GameName is null
            && !target.SteamAppId.HasValue
            && target.SteamDepotIds.Count == 0
            && target.EpicGame is null;
        if (Convert.ToInt32(steam) + Convert.ToInt32(epic) + Convert.ToInt32(named) + Convert.ToInt32(service) != 1
            || target.SteamDepotIds.Distinct().Count() != target.SteamDepotIds.Count)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has an invalid or mixed target.");
        }
        if (repair.Type == OperationType.GameRemoval && !(steam || epic || named)
            || repair.Type is OperationType.ServiceRemoval or OperationType.CorruptionRemoval && !service
            || repair.Type is not (OperationType.GameRemoval
                or OperationType.ServiceRemoval
                or OperationType.CorruptionRemoval))
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has a target for the wrong operation type.");
        }
    }

    private static void ValidateCorruptionRepair(OperationRepair repair)
    {
        if (repair.Type == OperationType.CorruptionRemoval)
        {
            if (repair.Corruption is not { } corruption
                || corruption.ScanId == Guid.Empty
                || corruption.ContractVersion <= 0
                || !Enum.IsDefined(corruption.DetectionMethod)
                || string.IsNullOrWhiteSpace(corruption.Service)
                || !string.Equals(corruption.Service, repair.Target?.Service, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Operation repair {repair.Id} has invalid corruption identity.");
            }
        }
        else if (repair.Corruption is not null)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has corruption identity for another family.");
        }

        if (repair.EvictionScanId == Guid.Empty
            || repair.Type is not (OperationType.CacheClearing
                    or OperationType.GameRemoval
                    or OperationType.ServiceRemoval
                    or OperationType.CorruptionRemoval
                    or OperationType.EvictionScan
                    or OperationType.EvictionRemoval)
                && repair.EvictionScanId.HasValue)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid eviction scan identity.");
        }
    }

    private static void ValidateRepairSources(OperationRepair repair)
    {
        if (repair.Sources.Any(source => source is null || string.IsNullOrWhiteSpace(source.Datasource))
            || repair.Sources.Select(source => source.Datasource)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != repair.Sources.Count)
        {
            throw new InvalidDataException($"Operation repair {repair.Id} has invalid or duplicate datasources.");
        }

        foreach (var source in repair.Sources)
        {
            if (source.CorruptionCandidateIds is null
                || source.CorruptionCandidateIds.Any(string.IsNullOrWhiteSpace)
                || source.CorruptionCandidateIds.Distinct(StringComparer.Ordinal).Count()
                    != source.CorruptionCandidateIds.Count
                || !source.NativeCompletionAccepted && source.CorruptionCandidateIds.Count > 0
                || source.NativeCompletionAccepted && !source.NativeLaunchAuthorized)
            {
                throw new InvalidDataException($"Operation repair {repair.Id} has an invalid source checkpoint.");
            }

            if (!ReceiptPathValid(repair.Id, source))
            {
                throw new InvalidDataException($"Operation repair {repair.Id} has an invalid root receipt path.");
            }

            if (repair.Type == OperationType.CorruptionRemoval)
            {
                if (source.NativeCompletionAccepted != (source.CorruptionCounts is not null))
                {
                    throw new InvalidDataException(
                        $"Operation repair {repair.Id} separates accepted corruption counts from completion.");
                }
                if (source.CorruptionCounts is { } counts
                    && (counts.UrlsRemoved < 0
                        || counts.FilesDeleted < 0
                        || counts.LogLinesRemoved < 0
                        || counts.DownloadsDeleted < 0
                        || counts.LogEntriesDeleted < 0
                        || counts.AlreadyMissing < 0
                        || counts.Healed < 0
                        || counts.BytesFreed < 0))
                {
                    throw new InvalidDataException($"Operation repair {repair.Id} has invalid corruption counters.");
                }
            }
            else if (source.CorruptionCounts is not null || source.CorruptionCandidateIds.Count > 0)
            {
                throw new InvalidDataException(
                    $"Operation repair {repair.Id} has corruption evidence for another family.");
            }
        }
    }

    private static bool ReceiptPathValid(Guid operationId, OperationRepairSource source)
    {
        if (source.ReceiptPath is null)
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(source.CacheRoot)
            || string.IsNullOrWhiteSpace(source.ReceiptPath))
        {
            return false;
        }

        try
        {
            var expected = Path.GetFullPath(Path.Combine(
                source.CacheRoot,
                $".lancache-repair-{operationId:N}.json"));
            var actual = Path.GetFullPath(source.ReceiptPath);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(expected, actual, comparison);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Drops operation history rows that reached a terminal state (completed, failed or
    /// canceled) longer ago than <see cref="_operationStateRetention"/>. This record has no end
    /// timestamp, so UpdatedAt stands in for when the operation finished. Non-terminal rows are
    /// kept regardless of age so an operation interrupted by a restart can still be resumed.
    /// This is a backstop only: <c>OperationStateService</c> expires its in-memory states after
    /// 24 hours and rewrites this list from what remains, so most rows never reach the window.
    /// </summary>
    private void PruneOperationStates()
    {
        if (_cachedOperationStates == null || _cachedOperationStates.Count == 0)
        {
            return;
        }

        var cutoff = DateTime.UtcNow - _operationStateRetention;
        var oldStates = _cachedOperationStates
            .Where(s => s.Status.IsTerminal() && s.UpdatedAt < cutoff)
            .ToList();

        if (oldStates.Count > 0)
        {
            foreach (var state in oldStates)
            {
                _cachedOperationStates.Remove(state);
            }
            SaveOperationStates();
            _logger.LogInformation("Cleaned up {Count} old finished operation states", oldStates.Count);
        }
    }

    // Setup Completed Methods
    public bool GetSetupCompleted()
    {
        return GetState().SetupCompleted;
    }

    public void SetSetupCompleted(bool completed)
    {
        UpdateState(state => state.SetupCompleted = completed);
        lock (_signalLock)
        {
            if (completed)
                _setupCompletedSignal.TrySetResult(true);
            else if (_setupCompletedSignal.Task.IsCompleted)
                _setupCompletedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public async Task WaitForSetupCompletedAsync(CancellationToken cancellationToken)
    {
        if (GetSetupCompleted()) return;

        Task signal;
        lock (_signalLock) { signal = _setupCompletedSignal.Task; }

        // Re-check after capturing signal to avoid TOCTOU race
        if (GetSetupCompleted()) return;

        // TaskCompletionSource.Task (_setupCompletedSignal.Task) takes no token
        await signal.WaitAsync(cancellationToken);
    }

    // Data Availability Methods
    public bool HasDataLoaded()
    {
        return GetState().HasDataLoaded;
    }

    // Has Processed Logs Methods
    public bool HasProcessedLogs()
    {
        return GetState().HasProcessedLogs;
    }

    public void SetHasProcessedLogs(bool processed)
    {
        UpdateState(state => state.HasProcessedLogs = processed);
        lock (_signalLock)
        {
            if (processed)
                _logsProcessedSignal.TrySetResult(true);
            else if (_logsProcessedSignal.Task.IsCompleted)
                _logsProcessedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public async Task WaitForLogsProcessedAsync(CancellationToken cancellationToken)
    {
        if (HasProcessedLogs()) return;

        Task signal;
        lock (_signalLock) { signal = _logsProcessedSignal.Task; }

        // Re-check after capturing signal to avoid TOCTOU race
        if (HasProcessedLogs()) return;

        // TaskCompletionSource.Task (_logsProcessedSignal.Task) takes no token
        await signal.WaitAsync(cancellationToken);
    }

    // Last PICS Crawl Methods
    public DateTime? GetLastPicsCrawl()
    {
        return GetState().LastPicsCrawl;
    }

    public DateTime? GetLastFullPicsCrawl()
    {
        return GetState().LastFullPicsCrawl;
    }

    public void SetLastFullPicsCrawl(DateTime crawlTime)
    {
        UpdateState(state => state.LastFullPicsCrawl = crawlTime);
    }

    // Status Check (DNS diagnostics) Methods
    public StatusCheckResult? GetStatusCheckResult()
    {
        return GetState().StatusCheckResult;
    }

    public void SetStatusCheckResult(StatusCheckResult result)
    {
        UpdateState(state => state.StatusCheckResult = result);
    }

    public string GetStatusCheckResolverMode()
    {
        return GetState().StatusCheckResolverMode;
    }

    public void SetStatusCheckResolverMode(string mode)
    {
        UpdateState(state => state.StatusCheckResolverMode = mode);
    }

    // Epic Mapping Last-Collection Methods
    public DateTime? GetEpicMappingCollectedAt()
    {
        return GetState().EpicMappingLastCollection;
    }

    public void SetEpicMappingLastCollection(DateTime? collectionTime)
    {
        UpdateState(state => state.EpicMappingLastCollection = collectionTime);
    }

    // Per-Game Metric Cap Methods
    public int GetTopGameCount()
    {
        return GetState().TopGameCount;
    }

    public void SetTopGameCount(int count)
    {
        UpdateState(state => state.TopGameCount = count);
    }

    // Metrics Update Interval Methods
    public int GetMetricsUpdateInterval()
    {
        return GetState().MetricsUpdateIntervalSeconds;
    }

    public void SetMetricsUpdateInterval(int seconds)
    {
        UpdateState(state => state.MetricsUpdateIntervalSeconds = seconds);
    }

    // Crawl Mode Methods
    public object GetCrawlIncrementalMode()
    {
        return GetState().CrawlIncrementalMode;
    }

    public void SetCrawlIncrementalMode(object mode)
    {
        UpdateState(state => state.CrawlIncrementalMode = mode);
    }

    // Service Interval Methods
    public double? GetServiceInterval(string serviceKey)
    {
        var intervals = GetState().ServiceIntervals;
        return intervals.TryGetValue(serviceKey, out var value) ? value : null;
    }

    public void SetServiceInterval(string serviceKey, double hours)
    {
        UpdateState(state =>
        {
            state.ServiceIntervals[serviceKey] = hours;
        });
    }

    public void ClearServiceInterval(string serviceKey)
    {
        UpdateState(state =>
        {
            state.ServiceIntervals.Remove(serviceKey);
        });
    }

    // Service Custom Schedule Methods (absent key = the service runs on its interval)
    public CustomSchedule? GetServiceCustomSchedule(string serviceKey)
    {
        var schedules = GetState().ServiceCustomSchedule;
        return schedules.TryGetValue(serviceKey, out var value) ? value : null;
    }

    public void SetServiceCustomSchedule(string serviceKey, CustomSchedule schedule)
    {
        UpdateState(state =>
        {
            state.ServiceCustomSchedule[serviceKey] = schedule;
        });
    }

    public void ClearServiceCustomSchedule(string serviceKey)
    {
        UpdateState(state =>
        {
            state.ServiceCustomSchedule.Remove(serviceKey);
        });
    }

    // Datasource Cache Size Override Methods
    public Dictionary<string, long> GetDatasourceCacheSizeOverrides()
    {
        return NormalizeDatasourceCacheSizeOverrides(GetState().DatasourceCacheSizeOverrides);
    }

    public void SetDatasourceCacheSizeOverride(string datasourceName, long? bytes)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Cache-size override cannot be negative.");
        }

        UpdateState(state =>
        {
            state.DatasourceCacheSizeOverrides ??= new Dictionary<string, long>();
            var existingKeys = state.DatasourceCacheSizeOverrides.Keys
                .Where(key => key.Equals(datasourceName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var existingKey in existingKeys)
            {
                state.DatasourceCacheSizeOverrides.Remove(existingKey);
            }

            if (bytes is > 0)
            {
                state.DatasourceCacheSizeOverrides[datasourceName] = bytes.Value;
            }
        });
    }

    // Service RunOnStartup Methods
    public bool? GetServiceRunOnStartup(string serviceKey)
    {
        var values = GetState().ServiceRunOnStartup;
        return values.TryGetValue(serviceKey, out var value) ? value : null;
    }

    public void SetServiceRunOnStartup(string serviceKey, bool runOnStartup)
    {
        UpdateState(state =>
        {
            state.ServiceRunOnStartup[serviceKey] = runOnStartup;
        });
    }

    public void ClearServiceRunOnStartup(string serviceKey)
    {
        UpdateState(state =>
        {
            state.ServiceRunOnStartup.Remove(serviceKey);
        });
    }

    // Service NotificationMode Methods
    public NotificationMode? GetServiceNotificationMode(string serviceKey)
    {
        var values = GetState().ServiceNotificationMode;
        return values.TryGetValue(serviceKey, out var value) ? value : null;
    }

    public void SetServiceNotificationMode(string serviceKey, NotificationMode mode)
    {
        UpdateState(state =>
        {
            state.ServiceNotificationMode[serviceKey] = mode;
        });
    }

    public void ClearServiceNotificationMode(string serviceKey)
    {
        UpdateState(state =>
        {
            state.ServiceNotificationMode.Remove(serviceKey);
        });
    }

    // Service NotificationDisplayMode Methods
    public NotificationDisplayMode? GetServiceNotificationDisplayMode(string serviceKey)
    {
        var values = GetState().ServiceNotificationDisplayMode;
        return values.TryGetValue(serviceKey, out var value) ? value : null;
    }

    public void SetServiceNotificationDisplayMode(string serviceKey, NotificationDisplayMode mode)
    {
        UpdateState(state =>
        {
            state.ServiceNotificationDisplayMode[serviceKey] = mode;
        });
    }

    public void ClearServiceNotificationDisplayMode(string serviceKey)
    {
        UpdateState(state =>
        {
            state.ServiceNotificationDisplayMode.Remove(serviceKey);
        });
    }

    // Global Notification Display Mode Methods
    public NotificationDisplayMode GetGlobalNotificationDisplayMode()
    {
        return GetState().GlobalNotificationDisplayMode;
    }

    public void SetGlobalNotificationDisplayMode(NotificationDisplayMode mode)
    {
        UpdateState(state => state.GlobalNotificationDisplayMode = mode);
    }

    // Game Detection Scan Mode Methods
    public GameDetectionScanMode GetGameDetectionScanMode()
    {
        return GetState().GameDetectionScanMode;
    }

    public void SetGameDetectionScanMode(GameDetectionScanMode mode)
    {
        UpdateState(state => state.GameDetectionScanMode = mode);
    }

    public DateTime? GetGameDetectionLastFullScan()
    {
        return GetState().GameDetectionLastFullScanUtc;
    }

    public void SetGameDetectionLastFullScan(DateTime scanTime)
    {
        UpdateState(state => state.GameDetectionLastFullScanUtc = scanTime);
    }

    public CacheClearRate? GetCacheClearRate(CacheDeleteMode mode)
    {
        // A hand-edited entry with no files or no seconds would put a division by zero into the
        // size response, and NaN does not serialize; it reads as "never measured" instead.
        var rate = GetState().CacheClearRates.GetValueOrDefault(mode.ToWireString());
        return rate is { FilesDeleted: > 0, DurationSeconds: > 0 } ? rate : null;
    }

    public void SetCacheClearRate(CacheDeleteMode mode, CacheClearRate rate)
    {
        UpdateState(state => state.CacheClearRates[mode.ToWireString()] = rate);
    }

    // Scheduled Prefill Config Methods
    public ScheduledPrefillConfigDto GetScheduledPrefillConfig()
    {
        // AppState.ScheduledPrefill is a non-nullable property defaulted to CreateDefault() (StateModels.cs),
        // and every load path resolves it via ResolveScheduledPrefillConfig, so it is never null here.
        // Revalidate so callers always receive a known-good object.
        lock (_lock)
        {
            return CopyConfig(ScheduledPrefillConfigFactory.Validate(GetState().ScheduledPrefill));
        }
    }

    public void SetScheduledPrefillConfig(ScheduledPrefillConfigDto config)
    {
        UpdateScheduledPrefillConfig(_ => config);
    }

    private static ScheduledPrefillConfigDto CopyConfig(ScheduledPrefillConfigDto config)
        => JsonSerializer.Deserialize<ScheduledPrefillConfigDto>(JsonSerializer.Serialize(config))!;

    public ScheduledPrefillConfigDto UpdateScheduledPrefillConfig(
        Func<ScheduledPrefillConfigDto, ScheduledPrefillConfigDto> update,
        Action<IReadOnlySet<Guid>>? guard = null)
    {
        lock (_lock)
        {
            var current = GetState();
            var state = current.ShallowClone();
            state.ScheduledPrefillServiceLastRunUtc = new(current.ScheduledPrefillServiceLastRunUtc,
                current.ScheduledPrefillServiceLastRunUtc.Comparer);
            state.ScheduledPrefillServiceLastActualRunUtc = new(current.ScheduledPrefillServiceLastActualRunUtc,
                current.ScheduledPrefillServiceLastActualRunUtc.Comparer);
            Dictionary<string, ScheduledPrefillServiceConfigDto> previousSchedules = current.ScheduledPrefill
                .GetSchedulesInRunOrder()
                .ToDictionary(schedule => schedule.ScheduleId.ToString("N"));
            var validated = CopyConfig(ScheduledPrefillConfigFactory.Validate(update(CopyConfig(current.ScheduledPrefill))));
            var retainedIds = validated.GetSchedulesInRunOrder()
                .Select(schedule => schedule.ScheduleId)
                .ToHashSet();
            var removedIds = current.ScheduledPrefill.GetSchedulesInRunOrder()
                .Select(schedule => schedule.ScheduleId).Where(id => !retainedIds.Contains(id)).ToHashSet();
            guard?.Invoke(removedIds);

            state.ScheduledPrefill = validated;
            foreach (var removedKey in state.ScheduledPrefillServiceLastRunUtc.Keys
                         .Where(key => Guid.TryParse(key, out var id) && removedIds.Contains(id))
                         .ToList())
            {
                state.ScheduledPrefillServiceLastRunUtc.Remove(removedKey);
            }

            foreach (var removedKey in state.ScheduledPrefillServiceLastActualRunUtc.Keys
                         .Where(key => Guid.TryParse(key, out var id) && removedIds.Contains(id))
                         .ToList())
            {
                state.ScheduledPrefillServiceLastActualRunUtc.Remove(removedKey);
            }

            var anchoredAt = DateTime.UtcNow;
            foreach (var schedule in validated.GetSchedulesInRunOrder())
            {
                var key = schedule.ScheduleId.ToString("N");
                var hasExistingLastRun = state.ScheduledPrefillServiceLastRunUtc.ContainsKey(key);
                ScheduledPrefillServiceConfigDto? previous = previousSchedules.GetValueOrDefault(key);
                bool timingChanged = schedule.CustomSchedule is not null
                    ? StoredVersion.Of(schedule.CustomSchedule) != StoredVersion.Of(previous?.CustomSchedule)
                    : previous?.CustomSchedule is not null || previous?.IntervalHours != schedule.IntervalHours;

                if (ScheduledPrefillRunGates.ShouldAnchorFirstRunOnSave(
                        schedule.Enabled,
                        schedule.IntervalHours,
                        hasExistingLastRun,
                        wasEnabledBefore: previous?.Enabled == true,
                        schedule.CustomSchedule,
                        timingChanged))
                {
                    state.ScheduledPrefillServiceLastRunUtc[key] = anchoredAt;
                }
            }
            SaveState(state);
            return CopyConfig(validated);
        }
    }

    // Scheduled Prefill Per-Service Last-Run Methods (durable, keyed by PrefillPlatform name)
    public DateTime? GetScheduledPrefillServiceLastRun(string platform)
    {
        // Read under _lock: the backing dictionary is mutated by the save / reset / post-run stamp writers
        // (all under _lock), so an unlocked TryGetValue on the poll thread can tear or throw
        // InvalidOperationException if it races a concurrent resize. Match the write discipline.
        lock (_lock)
        {
            return GetState().ScheduledPrefillServiceLastRunUtc.TryGetValue(platform, out var value)
                ? value
                : null;
        }
    }

    public void SetScheduledPrefillServiceLastRun(string platform, DateTime lastRunUtc)
    {
        UpdateState(state =>
        {
            if (Guid.TryParse(platform, out var id)
                && !state.ScheduledPrefill.GetSchedulesInRunOrder().Any(schedule => schedule.ScheduleId == id))
                return;
            state.ScheduledPrefillServiceLastRunUtc = new(state.ScheduledPrefillServiceLastRunUtc,
                state.ScheduledPrefillServiceLastRunUtc.Comparer);
            state.ScheduledPrefillServiceLastRunUtc[platform] = lastRunUtc;
        });
    }

    // Actual last-run (the honest "Last run" the schedule view shows): stamped ONLY when a service
    // genuinely runs, distinct from the anchor / advance-on-attempt semantics of the schedule-basis map.
    public DateTime? GetScheduledPrefillServiceLastActualRun(string platform)
    {
        // Match the locked read discipline of GetScheduledPrefillServiceLastRun (concurrent writers).
        lock (_lock)
        {
            return GetState().ScheduledPrefillServiceLastActualRunUtc.TryGetValue(platform, out var value)
                ? value
                : null;
        }
    }

    public void SetScheduledPrefillServiceLastActualRun(string platform, DateTime lastRunUtc)
    {
        UpdateState(state =>
        {
            if (Guid.TryParse(platform, out var id)
                && !state.ScheduledPrefill.GetSchedulesInRunOrder().Any(schedule => schedule.ScheduleId == id))
                return;
            state.ScheduledPrefillServiceLastActualRunUtc = new(state.ScheduledPrefillServiceLastActualRunUtc,
                state.ScheduledPrefillServiceLastActualRunUtc.Comparer);
            if (!state.ScheduledPrefillServiceLastActualRunUtc.TryGetValue(platform, out var previous)
                || lastRunUtc > previous)
                state.ScheduledPrefillServiceLastActualRunUtc[platform] = lastRunUtc;
        });
    }

    /// <summary>
    /// Clears every persisted per-service last-run timestamp and immediately re-anchors the currently
    /// enabled, positive-interval services to now (the same initial-seed rule the load path applies via
    /// <see cref="SeedInitialFirstRunAnchors"/>). A bare clear would leave those services with a null
    /// last-run, which the next poll treats as never-run and instant-runs; reseeding returns the schedule
    /// to a "wait one full interval" baseline. Clear-and-reseed happens in a single <see cref="UpdateState"/>
    /// so the poll thread never observes the momentarily-empty map. Used by the Schedules reset-to-defaults path.
    /// </summary>
    public void ClearScheduledPrefillServiceLastRun()
    {
        UpdateState(state =>
        {
            state.ScheduledPrefillServiceLastRunUtc.Clear();
            SeedInitialFirstRunAnchors(state, DateTime.UtcNow);
            // The genuine-run history is NOT reseeded: after a reset nothing has actually run, so the
            // schedule view must read "Never" for every service until its next real run.
            state.ScheduledPrefillServiceLastActualRunUtc.Clear();
        });
    }

    /// <summary>
    /// One-time migration: seed the per-service notification mode for the cache-reconciliation
    /// (eviction) schedule from the legacy global <c>EvictionScanNotifications</c> flag. Seeds only
    /// when the legacy flag was explicitly turned on (true -> All): a user who once opted in keeps
    /// that choice. When the flag is false - the legacy default, indistinguishable from "never
    /// touched" - nothing is seeded, so the schedule falls back to its own hardcoded default (Silent)
    /// instead of pinning every existing install to Manual.
    /// Gated on <see cref="AppState.EvictionNotificationsMigrated"/>, NOT on the per-service key's
    /// presence - Reset to Defaults removes the key to restore the hardcoded default, and re-running
    /// this migration on the next load (key absent again) would silently undo that reset by
    /// resurrecting the legacy flag's value. Returns true when the state changed, so the caller can
    /// persist the marker (and any seeded entry).
    /// </summary>
    private static bool MigrateEvictionNotificationsToServiceMode(AppState state)
    {
        if (state.EvictionNotificationsMigrated)
        {
            return false;
        }

        // Must match the ServiceKey the cache-reconciliation schedule registers under (see
        // ServiceScheduleRegistry's allowlist), so the seeded value is the one that service loads.
        const string cacheReconciliationKey = "cacheReconciliation";

        if (state.EvictionScanNotifications)
        {
            state.ServiceNotificationMode[cacheReconciliationKey] = NotificationMode.All;
        }

        state.EvictionNotificationsMigrated = true;
        return true;
    }

    /// <summary>
    /// The clock formats an install could hold before the UTC clock existed. Written out rather than
    /// derived from <see cref="TimeFormats.All"/> because it is a historical value, not a second copy of
    /// the current list: deriving it would quietly change what counts as an untouched install the next
    /// time a format is added.
    /// </summary>
    private static readonly string[] _timeFormatsBeforeUtc =
        { "server-24h", "server-12h", "local-24h", "local-12h" };

    /// <summary>
    /// One-time migration: offer "utc" to an install that predates it. The allowed list is written back on
    /// every save, so an install created before the UTC clock keeps its four-item list forever and the load
    /// path's default never applies - no guest there can pick UTC until an admin re-saves the list by hand.
    /// Acts only when the stored list is exactly those four, the one value an install that never narrowed
    /// the choice can hold; an admin who picked a shorter list is left alone, because a stored list cannot
    /// say whether UTC was excluded deliberately.
    /// Gated on <see cref="AppState.UtcTimeFormatMigrated"/> rather than on the list's contents, so an admin
    /// who later removes "utc" on purpose does not find it back after the next restart. Returns true when
    /// the state changed, so the caller can persist the marker (and any added format).
    /// </summary>
    private static bool MigrateAllowedTimeFormatsForUtc(AppState state)
    {
        if (state.UtcTimeFormatMigrated)
        {
            return false;
        }

        if (state.AllowedTimeFormats.Count == _timeFormatsBeforeUtc.Length &&
            _timeFormatsBeforeUtc.All(format => state.AllowedTimeFormats.Contains(format)))
        {
            state.AllowedTimeFormats.Add("utc");
        }

        state.UtcTimeFormatMigrated = true;
        return true;
    }

    /// <summary>
    /// One-time migration: Battle.net and Riot guests were capped by the Steam guest thread default until
    /// each got its own. Copy that default into both new fields once, so an install keeps the cap it had.
    /// Gated on <see cref="AppState.GuestThreadLimitsSeeded"/> rather than on the fields being null, because
    /// null is also the "no limit" an admin may choose later. Returns true when the state changed.
    /// </summary>
    private static bool SeedGuestThreadLimitsFromSteam(AppState state)
    {
        if (state.GuestThreadLimitsSeeded)
        {
            return false;
        }

        state.BattleNetDefaultGuestMaxThreadCount = state.DefaultGuestMaxThreadCount;
        state.RiotDefaultGuestMaxThreadCount = state.DefaultGuestMaxThreadCount;
        state.GuestThreadLimitsSeeded = true;
        return true;
    }

    /// <summary>
    /// One-time migration: prefill traffic is one setting for every address (Count, Stats only or Hidden),
    /// stored as at most one prefill rule with no address and no services. Rules saved before that, for one
    /// address, for some services, or read from the old separate-prefill switch, are not that setting, so
    /// every prefill rule is removed and the setting starts at Count; whole-client rules stay.
    /// Gated on <see cref="AppState.PrefillRulesMigrated"/> rather than on the rules, so the setting an admin
    /// picks afterwards survives a restart. Returns true when the state changed.
    /// </summary>
    private static bool MigratePrefillRulesToOneSetting(AppState state)
    {
        if (state.PrefillRulesMigrated)
        {
            return false;
        }

        // Built from the list before the removal: with no rule left, the next load reads the legacy list
        // as whole-client rules, so it must hold only whole-client addresses.
        state.ExcludedClientIps = BuildExcludedIpList(state.ExcludedClientRules, state.ExcludedClientIps);
        state.ExcludedClientRules = state.ExcludedClientRules
            .Where(rule => rule.Traffic != ClientExclusionTraffic.Prefill)
            .ToList();
        state.SeparatePrefillTraffic = false;
        state.PrefillRulesMigrated = true;
        return true;
    }

    /// <summary>
    /// Anchors the initial first-run for each enabled service that has no last-run key yet and runs on
    /// either a positive interval or a custom schedule, stamping it to <paramref name="nowUtc"/> so the
    /// next poll schedules it one interval (or one occurrence) out instead of running it immediately.
    /// Only seeds MISSING keys via
    /// <see cref="ScheduledPrefillRunGates.ShouldAnchorFirstRunOnLoad"/> — a genuine persisted last-run is
    /// never clobbered, so a normal restart (whose last-run map already round-tripped) never shifts its
    /// schedule. Shared by the load path and the reset path; the explicit-save path keeps its own
    /// transition-aware anchor (<see cref="ScheduledPrefillRunGates.ShouldAnchorFirstRunOnSave"/>).
    /// Returns true when it added at least one anchor, so the caller can persist the change.
    /// </summary>
    private static bool SeedInitialFirstRunAnchors(AppState state, DateTime nowUtc)
    {
        var seeded = false;
        foreach (var schedule in state.ScheduledPrefill.GetSchedulesInRunOrder())
        {
            var key = schedule.ScheduleId.ToString("N");
            if (ScheduledPrefillRunGates.ShouldAnchorFirstRunOnLoad(
                    schedule.Enabled,
                    schedule.IntervalHours,
                    state.ScheduledPrefillServiceLastRunUtc.ContainsKey(key),
                    schedule.CustomSchedule))
            {
                state.ScheduledPrefillServiceLastRunUtc[key] = nowUtc;
                seeded = true;
            }
        }

        return seeded;
    }

    /// <summary>The file in which versions before state.json kept their place in access.log.</summary>
    private string LegacyLogPositionPath => Path.Combine(_pathResolver.GetDataDirectory(), "logposition.txt");

    /// <summary>
    /// Migrates from legacy individual files to consolidated state. A file that is there and cannot be read
    /// ends the load, because a state.json saved without its value would lose that value for good. Damaged
    /// content loses only the value of its own file.
    /// </summary>
    private AppState MigrateFromLegacyFiles()
    {
        var state = new AppState();

        // Migrate logposition.txt. Its number is a byte offset and today's position counts lines, so the time it
        // was last written is taken as the moment the first start imports from. A 0 asked for the whole log.
        string? positionText = AtomicFile.ReadIfPresent(LegacyLogPositionPath)?.Trim();
        if (long.TryParse(positionText, out long position) && position > 0)
        {
            state.LogProcessing.SeedPendingSinceUtc = File.GetLastWriteTimeUtc(LegacyLogPositionPath);
            _logger.LogInformation("Migrated log position: the import starts at the lines since {SinceUtc}", state.LogProcessing.SeedPendingSinceUtc);
        }

        // Migrate cache_clear_status.json
        string? cacheClearJson = AtomicFile.ReadIfPresent(Path.Combine(_pathResolver.GetDataDirectory(), "cache_clear_status.json"));
        if (!string.IsNullOrWhiteSpace(cacheClearJson))
        {
            try
            {
                List<CacheClearOperation>? operations = JsonSerializer.Deserialize<List<CacheClearOperation>>(cacheClearJson);
                if (operations != null)
                {
                    state.CacheClearOperations = operations;
                }
                _logger.LogInformation("Migrated cache clear operations: {Count}", state.CacheClearOperations.Count);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Error during migration from legacy files");
            }
        }

        // Note: operation_states.json migration removed - states are temporary and don't need migration

        // Migrate setup_completed.txt
        string? setupCompleted = AtomicFile.ReadIfPresent(Path.Combine(_pathResolver.GetDataDirectory(), "setup_completed.txt"))?.Trim();
        if (setupCompleted != null)
        {
            state.SetupCompleted = setupCompleted == "1" || string.Equals(setupCompleted, "true", StringComparison.OrdinalIgnoreCase);
            _logger.LogInformation("Migrated setup completed status: {SetupCompleted}", state.SetupCompleted);
        }

        // Migrate last_pics_crawl.txt
        string? lastPicsCrawl = AtomicFile.ReadIfPresent(Path.Combine(_pathResolver.GetDataDirectory(), "last_pics_crawl.txt"))?.Trim();
        if (DateTime.TryParse(lastPicsCrawl, out DateTime lastCrawl))
        {
            state.LastPicsCrawl = lastCrawl;
            _logger.LogInformation("Migrated last PICS crawl time: {LastPicsCrawl}", state.LastPicsCrawl);
        }

        _logger.LogInformation("Migration from legacy files completed");

        return state;
    }

    /// <summary>
    /// Normalizes a persisted scheduled prefill config: default-constructs when missing (migration
    /// from a pre-feature state.json) and falls back to defaults when an existing config fails
    /// validation, so a corrupt block never blocks state load. All rules live in
    /// <see cref="ScheduledPrefillConfigFactory"/>.
    /// </summary>
    private ScheduledPrefillConfigDto ResolveScheduledPrefillConfig(
        ScheduledPrefillConfigDto? config,
        double? legacyGlobalIntervalHours)
    {
        if (config is null)
        {
            return ScheduledPrefillConfigFactory.CreateDefault();
        }

        try
        {
            // Migrate an older-versioned config up to the current schema (e.g. v1 had no per-service
            // IntervalHours) BEFORE validation, seeding each service's interval from the legacy global
            // ServiceIntervals["scheduledPrefill"] value. A current-version config passes through.
            var migrated = ScheduledPrefillConfigFactory.Migrate(config, legacyGlobalIntervalHours);
            return ScheduledPrefillConfigFactory.Validate(migrated);
        }
        catch (ScheduledPrefillConfigValidationException ex)
        {
            _logger.LogWarning(ex, "Invalid scheduled prefill config in state; reverting to defaults");
            return ScheduledPrefillConfigFactory.CreateDefault();
        }
    }

    // The persisted sections the JSON serializer binds, resolved once from serializer metadata (not raw CLR
    // reflection) so the corrupt-load recovery path uses the SAME effective JSON names and setters as the
    // main deserialize. A future [JsonPropertyName] or naming-policy change can't silently desync the two
    // paths, and a newly added persisted field is bound automatically rather than dropped.
    private static readonly JsonPropertyInfo[] _persistedStateSections =
        JsonSerializerOptions.Default.GetTypeInfo(typeof(AppState)).Properties
            .Where(section => section.Set is not null)
            .ToArray();

    /// <summary>The result of binding one JSON node to a target type via <see cref="TryBindJsonValue"/>.</summary>
    private enum JsonBindOutcome
    {
        /// <summary>A value was produced (null only for an explicit JSON null on a nullable/reference target).</summary>
        Bound,

        /// <summary>An explicit JSON null on a non-nullable value type: not a usable value.</summary>
        NullRejected,

        /// <summary>The node did not deserialize into the target type (see the out error).</summary>
        Failed
    }

    /// <summary>
    /// Binds one TOP-LEVEL section through a single-property wrapper deserialize of
    /// <see cref="AppState"/>, so property-level attributes (the enum wire converters,
    /// most importantly) apply exactly as they do on a whole-file deserialize. The nested
    /// dictionary-entry and compound-member salvage keep binding bare types via
    /// <see cref="TryBindJsonValue"/>, where no property attributes exist.
    /// </summary>
    private static JsonBindOutcome TryBindSectionValue(JsonPropertyInfo section, JsonNode? node, out object? value, out JsonException? error)
    {
        value = null;
        error = null;

        if (node is null)
        {
            // Explicit JSON null: valid only for a nullable/reference target; a null on a non-nullable value
            // type is itself an invalid value. (The enum wire converters accept null on a whole-file
            // deserialize and fall back to their defaults, which is also what the NullRejected path keeps.)
            return !section.PropertyType.IsValueType || Nullable.GetUnderlyingType(section.PropertyType) is not null
                ? JsonBindOutcome.Bound
                : JsonBindOutcome.NullRejected;
        }

        try
        {
            var wrapper = new JsonObject { [section.Name] = node.DeepClone() };
            var probe = wrapper.Deserialize<AppState>(JsonSerializerOptions.Default)!;
            value = section.Get!(probe);
            return JsonBindOutcome.Bound;
        }
        catch (JsonException ex)
        {
            error = ex;
            return JsonBindOutcome.Failed;
        }
    }

    /// <summary>
    /// Binds a single JSON node to <paramref name="targetType"/> using the SAME options and null semantics as
    /// the main deserialize, without storing anything. The bare-type bind kernel behind the compound-member
    /// salvage and the dictionary-entry salvage; each caller maps the outcome to its own failure accounting
    /// (dropped-member count, dropped-entry count). On <see cref="JsonBindOutcome.Bound"/>,
    /// <paramref name="value"/> is the result to store (null only for an explicit JSON null on a
    /// nullable/reference target).
    /// </summary>
    private static JsonBindOutcome TryBindJsonValue(JsonNode? node, Type targetType, out object? value, out JsonException? error)
    {
        value = null;
        error = null;

        if (node is null)
        {
            // Explicit JSON null: valid only for a nullable/reference target; a null on a non-nullable value
            // type is itself an invalid value.
            return !targetType.IsValueType || Nullable.GetUnderlyingType(targetType) is not null
                ? JsonBindOutcome.Bound
                : JsonBindOutcome.NullRejected;
        }

        try
        {
            value = node.Deserialize(targetType, JsonSerializerOptions.Default);
            return JsonBindOutcome.Bound;
        }
        catch (JsonException ex)
        {
            error = ex;
            return JsonBindOutcome.Failed;
        }
    }

    /// <summary>
    /// Recovers as much persisted state as possible when a whole-file deserialize fails because ONE section
    /// holds an invalid value (e.g. an out-of-range enum rejected by a strict converter). Parses the file
    /// once into a <see cref="JsonObject"/> and binds each top-level section independently, so a single
    /// corrupt block degrades to its own default (its existing downstream repair path, such as
    /// <see cref="ResolveScheduledPrefillConfig"/> for the scheduled-prefill block) while every other
    /// persisted setting is preserved. Keyed maps salvage their valid entries (see
    /// <see cref="TrySalvageDictionarySection"/>) instead of resetting wholesale. Each reset is logged with
    /// the section name and the underlying cause. A truly unparseable file, or a non-object root, is not
    /// recoverable per-section, so <paramref name="originalError"/> (the whole-file deserialize failure) is
    /// re-thrown to let the caller's outer fallback handle it exactly as before.
    /// </summary>
    private AppState DeserializePersistedStateWithSectionIsolation(string json, JsonException originalError)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject
                ?? throw new JsonException("Persisted state root is not a JSON object.");
        }
        catch (JsonException)
        {
            // Unparseable file or non-object root: there are no sections to isolate. Re-throw the ORIGINAL
            // whole-file deserialize error (not the re-parse error) so the outer catch reports today's cause
            // and falls back to a default state exactly as it did before section isolation existed.
            throw originalError;
        }

        // Only warn about per-section recovery once we know the file is structurally recoverable.
        _logger.LogWarning(originalError, "State file has an invalid section; recovering per-section so only the corrupt block(s) reset");

        var result = new AppState();
        foreach (var section in _persistedStateSections)
        {
            if (!root.TryGetPropertyValue(section.Name, out var node))
            {
                // Absent key: keep the DTO default, matching a normal deserialize of a missing property.
                continue;
            }

            switch (TryBindSectionValue(section, node, out var value, out var error))
            {
                case JsonBindOutcome.Bound:
                    // Store an explicit null (nullable target) and any deserialized value. A non-null node
                    // never yields a null value here, preserving the original `if (value is not null)` guard.
                    if (node is null || value is not null)
                    {
                        section.Set!(result, value);
                    }

                    break;

                case JsonBindOutcome.NullRejected:
                    _logger.LogWarning(
                        "Persisted state section '{Section}' was null where a value is required; reset to its default, other settings preserved",
                        section.Name);
                    break;

                default:
                    // Recover as much of the section as is safe before falling back to its bare initializer:
                    //  - keyed maps keep the entries that bind (a reset schedule-basis/last-run map silently
                    //    re-anchors runs to "now" or erases genuine-run history, which is real data loss);
                    //  - durable-cursor compounds keep the members that bind (one bad field must not discard the
                    //    whole log/depot checkpoint);
                    //  - a security-sensitive value degrades fail-closed rather than to a weaker fail-open default.
                    // node is non-null on Failed (the null cases return above), so the salvage calls are safe.
                    if (TrySalvageDictionarySection(section, node!, result, error!)
                        || TrySalvageCompoundSection(section, node!, result, error!)
                        || TryApplyFailClosedSecurityDefault(section, result, error!))
                    {
                        break;
                    }

                    _logger.LogWarning(
                        error,
                        "Persisted state section '{Section}' could not be read (invalid value) and was reset to its default; other settings preserved",
                        section.Name);
                    break;
            }
        }

        return result;
    }

    /// <summary>
    /// Attempts per-entry recovery of a <c>Dictionary&lt;string, T&gt;</c> section whose whole-section
    /// deserialize failed: keeps every entry that binds and drops only the invalid ones (logged), so one bad
    /// entry never discards the rest of the map. Returns false for a non-dictionary (or non-object) section
    /// so the caller applies the bare-default degrade instead.
    /// </summary>
    private bool TrySalvageDictionarySection(JsonPropertyInfo section, JsonNode node, AppState target, JsonException originalError)
    {
        if (node is not JsonObject map)
        {
            return false;
        }

        var sectionType = section.PropertyType;
        if (!sectionType.IsGenericType
            || sectionType.GetGenericTypeDefinition() != typeof(Dictionary<,>)
            || sectionType.GetGenericArguments()[0] != typeof(string))
        {
            return false;
        }

        var valueType = sectionType.GetGenericArguments()[1];
        var salvaged = (IDictionary)Activator.CreateInstance(sectionType)!;
        var droppedCount = 0;
        foreach (var entry in map)
        {
            switch (TryBindJsonValue(entry.Value, valueType, out var value, out _))
            {
                case JsonBindOutcome.Bound:
                    salvaged[entry.Key] = value;
                    break;

                default:
                    // Invalid, or a JSON null on a non-nullable value entry: drop just this entry.
                    droppedCount++;
                    break;
            }
        }

        section.Set!(target, salvaged);
        _logger.LogWarning(
            originalError,
            "Persisted state section '{Section}' had {DroppedCount} invalid entries dropped; {KeptCount} preserved",
            section.Name,
            droppedCount,
            salvaged.Count);
        return true;
    }

    /// <summary>
    /// Attempts member-by-member recovery of a durable-cursor COMPOUND section (the log/depot processing
    /// checkpoints) whose whole-section deserialize failed: keeps every member that binds and defaults only
    /// the invalid one(s), so a single malformed field can't discard the entire cursor (e.g. every log
    /// position). Scoped to those durable cursors; any other object section keeps the bare-default degrade.
    /// </summary>
    private bool TrySalvageCompoundSection(JsonPropertyInfo section, JsonNode node, AppState target, JsonException originalError)
    {
        if (section.PropertyType != typeof(LogProcessingState) && section.PropertyType != typeof(DepotProcessingState))
        {
            return false;
        }

        if (node is not JsonObject memberObject)
        {
            return false;
        }

        var salvaged = Activator.CreateInstance(section.PropertyType)!;
        var droppedCount = 0;
        foreach (var member in JsonSerializerOptions.Default.GetTypeInfo(section.PropertyType).Properties)
        {
            if (member.Set is null || !memberObject.TryGetPropertyValue(member.Name, out var memberNode))
            {
                continue;
            }

            switch (TryBindJsonValue(memberNode, member.PropertyType, out var value, out _))
            {
                case JsonBindOutcome.Bound:
                    // Store an explicit null (nullable member) and any deserialized value; a non-null node
                    // never yields a null value here, matching the original per-member guard.
                    if (memberNode is null || value is not null)
                    {
                        member.Set(salvaged, value);
                    }

                    break;

                default:
                    // Invalid, or a JSON null on a non-nullable member: leave it at the compound's default.
                    droppedCount++;
                    break;
            }
        }

        section.Set!(target, salvaged);
        _logger.LogWarning(
            originalError,
            "Persisted state section '{Section}' had {DroppedCount} invalid member(s) reset to default; the rest were preserved",
            section.Name,
            droppedCount);
        return true;
    }

    /// <summary>
    /// Applies a conservative fail-closed default when a SECURITY-sensitive section is present but invalid,
    /// instead of the bare initializer. An invalid metrics-auth value degrades to "authentication required"
    /// (true) so a corrupt value can never silently weaken the policy to the fail-open configuration default.
    /// </summary>
    private bool TryApplyFailClosedSecurityDefault(JsonPropertyInfo section, AppState target, JsonException originalError)
    {
        // Identifies the metrics-auth toggle by its (attribute-free) persisted name.
        if (section.Name != nameof(AppState.RequireAuthForMetrics))
        {
            return false;
        }

        section.Set!(target, true);
        _logger.LogWarning(
            originalError,
            "Persisted state section '{Section}' had an invalid value; failing closed (metrics authentication required) instead of the fail-open default",
            section.Name);
        return true;
    }

    private static Dictionary<string, long> NormalizeDatasourceCacheSizeOverrides(
        Dictionary<string, long>? overrides)
    {
        var normalized = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (overrides == null)
        {
            return normalized;
        }

        foreach (var (datasourceName, bytes) in overrides)
        {
            if (!string.IsNullOrWhiteSpace(datasourceName) && bytes > 0)
            {
                normalized[datasourceName] = bytes;
            }
        }

        return normalized;
    }

    /// <summary>
    /// Extracts the legacy single scheduled-prefill schedule interval (hours) from the per-service
    /// interval map. Pre-v2 state.json stored one global cadence under "scheduledPrefill"; it is the
    /// migration seed for every service's new per-service <c>IntervalHours</c>.
    /// </summary>
    private static double? GetLegacyScheduledPrefillInterval(Dictionary<string, double>? intervals)
    {
        if (intervals is not null && intervals.TryGetValue("scheduledPrefill", out var hours))
        {
            return hours;
        }

        return null;
    }

    /// <summary>
    /// Repairs a freshly deserialized state in place: null-coalesces list/map blocks a hand-edited
    /// or ancient state.json may carry as JSON null, folds legacy exclusion IPs into rules,
    /// validates the scheduled-prefill block, and decrypts the legacy SteamAuth token. The enum
    /// wire formats are handled by the converters on <see cref="AppState"/> itself.
    /// </summary>
    private AppState NormalizeLoadedState(AppState state)
    {
        state.Access ??= new AccessSettings();
        state.Access.Oidc = NormalizeOidcSettings(state.Access.Oidc);
        state.Access.PendingOidc = NormalizeOidcSettings(state.Access.PendingOidc);
        state.Access.Logins = (state.Access.Logins ?? [])
            .Select(NormalizeOidcSettings)
            .OfType<OidcSettings>()
            .GroupBy(settings => settings.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        if (state.Access.Oidc is { } legacy
            && state.Access.Logins.All(settings => settings.Kind != LoginKind.CustomOidc))
        {
            legacy.Id = "customOidc";
            legacy.Kind = LoginKind.CustomOidc;
            state.Access.Logins.Add(legacy);
        }
        state.DefaultGuestTheme ??= AppState.DefaultThemeId;
        state.AllowedTimeFormats ??= new List<string>(TimeFormats.All);
        state.DefaultPrefillOperatingSystems ??= new List<string> { "windows", "linux", "macos" };
        state.DefaultPrefillMaxConcurrency ??= "default";
        // A missing or unknown stored mode reads as the full download.
        state.DefaultPrefillMode = state.DefaultPrefillMode is "incremental" ? "incremental" : "full";
        state.DefaultPrefillLanguages = RiotLanguages.Normalize(state.DefaultPrefillLanguages);
        state.ExcludedClientIps ??= new List<string>();
        state.ExcludedClientRules = ResolveExcludedClientRules(state);
        state.DatasourceCacheSizeOverrides = NormalizeDatasourceCacheSizeOverrides(state.DatasourceCacheSizeOverrides);
        state.ServiceIntervals ??= new Dictionary<string, double>();
        state.ServiceRunOnStartup ??= new Dictionary<string, bool>();
        state.ServiceNotificationMode ??= new Dictionary<string, NotificationMode>();
        state.ServiceCustomSchedule ??= new Dictionary<string, CustomSchedule>();
        state.ServiceNotificationDisplayMode ??= new Dictionary<string, NotificationDisplayMode>();
        state.ScheduledPrefill = ResolveScheduledPrefillConfig(
            state.ScheduledPrefill,
            GetLegacyScheduledPrefillInterval(state.ServiceIntervals));
        state.ScheduledPrefillServiceLastRunUtc ??= new Dictionary<string, DateTime>();
        state.ScheduledPrefillServiceLastActualRunUtc ??= new Dictionary<string, DateTime>();
        state.PrefillMarkingCursorsUtc ??= new Dictionary<string, DateTime>();
        state.PersistentPrefillVolumes ??= new Dictionary<string, string>();
        state.PersistentLoginClearsOwed ??= new Dictionary<string, PersistentLoginClearOrder>();
        MigrateScheduledPrefillKeys(state);

        // LEGACY: decrypt the migrated-away Steam auth token (present only in a pre-migration file)
        if (state.SteamAuth != null)
        {
            state.SteamAuth.RefreshToken = _encryption.Decrypt(state.SteamAuth.RefreshToken);
        }

        return state;
    }

    private static void MigrateScheduledPrefillKeys(AppState state)
    {
        foreach (var service in state.ScheduledPrefill.GetServicesInRunOrder())
        {
            var legacyKey = service.ServiceId.ToString();
            var scheduleKey = ScheduledPrefillConfigFactory
                .GetDefaultScheduleId(service.ServiceId)
                .ToString("N");

            MoveEntry(state.ScheduledPrefillServiceLastRunUtc, legacyKey, scheduleKey);
            MoveEntry(state.ScheduledPrefillServiceLastActualRunUtc, legacyKey, scheduleKey);
        }
    }

    /// <summary>
    /// Builds the copy of <paramref name="state"/> that goes to disk: the legacy IP list rebuilt
    /// from the rules, overrides normalized, the scheduled-prefill block validated, and the legacy
    /// SteamAuth token encrypted. Works on a shallow clone so the cached in-memory state (decrypted
    /// token included) is never mutated by a save.
    /// </summary>
    private AppState PrepareWireState(AppState state)
    {
        var wire = state.ShallowClone();
        wire.Access = new AccessSettings
        {
            Mode = state.Access.Mode,
            SetupVersion = state.Access.SetupVersion,
            Revision = state.Access.Revision,
            Logins = state.Access.Logins.Select(settings => ProtectOidcSettings(settings)!).ToList(),
            Oidc = ProtectOidcSettings(state.Access.Oidc),
            PendingOidc = ProtectOidcSettings(state.Access.PendingOidc),
            PendingMode = state.Access.PendingMode
        };
        wire.DefaultPrefillOperatingSystems = state.DefaultPrefillOperatingSystems ?? new List<string> { "windows", "linux", "macos" };
        wire.DefaultPrefillMaxConcurrency = state.DefaultPrefillMaxConcurrency ?? "default";
        wire.ExcludedClientIps = BuildExcludedIpList(state.ExcludedClientRules, state.ExcludedClientIps);
        wire.ExcludedClientRules = state.ExcludedClientRules ?? new List<ClientExclusionRule>();
        wire.DatasourceCacheSizeOverrides = NormalizeDatasourceCacheSizeOverrides(state.DatasourceCacheSizeOverrides);
        wire.ServiceIntervals = state.ServiceIntervals ?? new Dictionary<string, double>();
        wire.ServiceRunOnStartup = state.ServiceRunOnStartup ?? new Dictionary<string, bool>();
        wire.ServiceNotificationMode = state.ServiceNotificationMode ?? new Dictionary<string, NotificationMode>();
        wire.ServiceCustomSchedule = state.ServiceCustomSchedule ?? new Dictionary<string, CustomSchedule>();
        wire.ServiceNotificationDisplayMode = state.ServiceNotificationDisplayMode ?? new Dictionary<string, NotificationDisplayMode>();
        // The in-memory config is already current-version, so Migrate is a no-op here.
        wire.ScheduledPrefill = ResolveScheduledPrefillConfig(
            state.ScheduledPrefill,
            GetLegacyScheduledPrefillInterval(state.ServiceIntervals));
        wire.ScheduledPrefillServiceLastRunUtc = state.ScheduledPrefillServiceLastRunUtc ?? new Dictionary<string, DateTime>();
        wire.ScheduledPrefillServiceLastActualRunUtc = state.ScheduledPrefillServiceLastActualRunUtc ?? new Dictionary<string, DateTime>();
        // LEGACY: encrypt the token on a fresh object so the cached state keeps the decrypted one.
        // JsonIgnore(WhenWritingNull) on the property excludes it from JSON once migrated away.
        wire.SteamAuth = state.SteamAuth != null
            ? new SteamAuthState
            {
                Mode = state.SteamAuth.Mode,
                Username = state.SteamAuth.Username,
                RefreshToken = _encryption.Encrypt(state.SteamAuth.RefreshToken),
                LastAuthenticated = state.SteamAuth.LastAuthenticated
            }
            : null;
        return wire;
    }

    private OidcSettings? NormalizeOidcSettings(OidcSettings? settings)
    {
        if (settings is null)
        {
            return null;
        }

        settings.ClientSecret = _encryption.Decrypt(settings.ClientSecret);
        settings.PrivateKey = _encryption.Decrypt(settings.PrivateKey);
        settings.AllowedSubjects ??= [];
        settings.AccountIds ??= [];
        if (settings.AccountIds.Count == 0 || !string.IsNullOrWhiteSpace(settings.OwnerIssuer))
        {
            AccessService.KeyAccountLinks(settings, settings.OwnerIssuer ?? settings.Authority);
        }
        return settings;
    }

    private OidcSettings? ProtectOidcSettings(OidcSettings? settings)
    {
        if (settings is null)
        {
            return null;
        }

        var protectedSettings = settings.Copy();
        protectedSettings.ClientSecret = _encryption.Encrypt(settings.ClientSecret);
        protectedSettings.PrivateKey = _encryption.Encrypt(settings.PrivateKey);
        return protectedSettings;
    }

    /// <summary>
    /// Cleans up stale operations that were left in processing state
    /// </summary>
    private void CleanupStaleOperations(AppState state)
    {
        var staleOperations = state.OperationStates
            .Where(o => o.Type == OperationType.LogProcessing && o.Status == OperationStatus.Running)
            .ToList();

        if (staleOperations.Any())
        {
            foreach (var operation in staleOperations)
            {
                _logger.LogWarning("Removing stale log processing operation: {Id} from {UpdatedAt}",
                    operation.Id, operation.UpdatedAt);
                state.OperationStates.Remove(operation);
            }

            SaveLoadedState(state);
            _logger.LogInformation("Cleaned up {Count} stale operations", staleOperations.Count);
        }
    }

    // Steam Authentication Methods - now delegate to SteamAuthStorageService
    public SteamAuthMode? GetSteamAuthMode()
    {
        var raw = _steamAuthStorage.GetAuthData().Mode;
        return SteamAuthModeExtensions.TryParseWire(raw);
    }

    public void SetSteamAuthMode(SteamAuthMode mode)
    {
        var wire = mode.ToWireString();
        _steamAuthStorage.UpdateAuthData(data => data.Mode = wire);
    }

    public string? GetSteamUsername()
    {
        return _steamAuthStorage.GetAuthData().Username;
    }

    public string? GetSteamRefreshToken()
    {
        return _steamAuthStorage.GetAuthData().RefreshToken;
    }

    // NOTE: GuardData methods removed - modern Steam auth uses refresh tokens only
    // GetSteamGuardData() and SetSteamGuardData() are no longer needed

    // Guest Session Duration Methods
    public int? GetGuestSessionDurationHours()
    {
        return GetState().GuestSessionDurationHours;
    }

    public void SetGuestSessionDurationHours(int? hours)
    {
        UpdateState(state => state.GuestSessionDurationHours = hours);
    }

    // Guest Mode Lock Methods
    public bool GetGuestModeLocked()
    {
        return GetState().GuestModeLocked;
    }

    public void SetGuestModeLocked(bool locked)
    {
        UpdateState(state => state.GuestModeLocked = locked);
    }

    // Default Guest Theme Methods
    public string? GetDefaultGuestTheme()
    {
        return GetState().DefaultGuestTheme ?? AppState.DefaultThemeId;
    }

    public void SetDefaultGuestTheme(string? themeId)
    {
        UpdateState(state => state.DefaultGuestTheme = themeId ?? AppState.DefaultThemeId);
    }

    // Refresh Rate Methods
    public string GetRefreshRate()
    {
        return GetState().RefreshRate.ToWireString();
    }

    public void SetRefreshRate(string rate)
    {
        // Validate the rate is a valid option; fall back to STANDARD when unrecognized.
        var parsed = RefreshRateExtensions.TryParseWire(rate) ?? RefreshRate.Standard;
        UpdateState(state => state.RefreshRate = parsed);
    }

    // Shared Auth-Disabled Session Methods
    public Guid? GetSharedAdminSessionId()
    {
        return GetState().SharedAdminSessionId;
    }

    public void SetSharedAdminSessionId(Guid? sessionId)
    {
        UpdateState(state => state.SharedAdminSessionId = sessionId);
    }

    // Default Guest Refresh Rate Methods
    public string GetDefaultGuestRefreshRate()
    {
        return GetState().DefaultGuestRefreshRate.ToWireString();
    }

    public void SetDefaultGuestRefreshRate(string rate)
    {
        // Validate the rate is a valid option; fall back to STANDARD when unrecognized.
        var parsed = RefreshRateExtensions.TryParseWire(rate) ?? RefreshRate.Standard;
        UpdateState(state => state.DefaultGuestRefreshRate = parsed);
    }

    // Guest Refresh Rate Lock Methods
    public bool GetGuestRefreshRateLocked()
    {
        return GetState().GuestRefreshRateLocked;
    }

    public void SetGuestRefreshRateLocked(bool locked)
    {
        UpdateState(state => state.GuestRefreshRateLocked = locked);
    }

    // Metrics Authentication Toggle Methods
    public bool? GetRequireAuthForMetrics()
    {
        return GetState().RequireAuthForMetrics;
    }

    public void SetRequireAuthForMetrics(bool? value)
    {
        UpdateState(state => state.RequireAuthForMetrics = value);
    }

    // Stats Exclusion Methods

    /// <summary>
    /// Gets IPs that should be excluded from calculations but NOT hidden (exclude mode only).
    /// These IPs should be included in queries but excluded from SUM/COUNT aggregations.
    /// </summary>
    public List<string> GetStatsExcludedOnlyClientIps()
    {
        var state = GetState();
        var rules = ResolveExcludedClientRules(state);
        return rules
            .Where(rule => rule.Traffic == ClientExclusionTraffic.All)
            .Where(rule => NormalizeMode(rule.Mode) == ClientExclusionModes.Exclude)
            .Select(rule => rule.Ip)
            .Distinct()
            .ToList();
    }

    public void SetExcludedClientIps(List<string> ips)
    {
        UpdateState(state =>
        {
            var normalizedIps = ips ?? new List<string>();
            var existingHiddenRules = ResolveExcludedClientRules(state)
                .Where(rule => rule.Traffic == ClientExclusionTraffic.Prefill
                    || (NormalizeMode(rule.Mode) == ClientExclusionModes.Hide && !normalizedIps.Contains(rule.Ip)))
                .ToList();

            state.ExcludedClientRules = existingHiddenRules
                .Concat(normalizedIps.Select(ip => new ClientExclusionRule
                {
                    Ip = ip,
                    Mode = ClientExclusionModes.Exclude
                }))
                .ToList();
            state.ExcludedClientIps = BuildExcludedIpList(state.ExcludedClientRules, normalizedIps);
        });
    }

    public List<ClientExclusionRule> GetExcludedClientRules()
    {
        var state = GetState();
        return ResolveExcludedClientRules(state)
            .Select(rule => new ClientExclusionRule
            {
                Ip = rule.Ip,
                Mode = NormalizeMode(rule.Mode),
                Traffic = rule.Traffic,
                Services = rule.Services.ToList()
            })
            .ToList();
    }

    public void SetExcludedClientRules(List<ClientExclusionRule> rules)
    {
        UpdateState(state =>
        {
            // The incoming list is stored as sent: an empty list stays empty instead of falling back to
            // the legacy address list, which would put back the rules the user just removed.
            var normalized = rules.Count == 0
                ? new List<ClientExclusionRule>()
                : NormalizeRules(rules, state.ExcludedClientIps);
            state.ExcludedClientRules = normalized;
            state.ExcludedClientIps = normalized.Select(rule => rule.Ip).ToList();
            state.SeparatePrefillTraffic = false;
        });
    }

    public List<string> GetHiddenClientIps()
    {
        var state = GetState();
        var rules = ResolveExcludedClientRules(state);
        return rules
            .Where(rule => rule.Traffic == ClientExclusionTraffic.All)
            .Where(rule => NormalizeMode(rule.Mode) == ClientExclusionModes.Hide)
            .Select(rule => rule.Ip)
            .Distinct()
            .ToList();
    }

    public List<ClientExclusionRule> GetHiddenPrefillRules()
    {
        return GetPrefillRules()
            .Where(rule => rule.Mode == ClientExclusionModes.Hide)
            .ToList();
    }

    public List<ClientExclusionRule> GetPrefillRules()
    {
        return ResolveExcludedClientRules(GetState())
            .Where(rule => rule.Traffic == ClientExclusionTraffic.Prefill)
            .ToList();
    }

    public DateTime? GetPrefillMarkingCursorUtc(string datasource)
    {
        // Read under _lock like the scheduled-prefill last-run map: its writers replace it under _lock.
        lock (_lock)
        {
            return GetState().PrefillMarkingCursorsUtc.TryGetValue(datasource, out var value)
                ? value
                : null;
        }
    }

    public void SetPrefillMarkingCursorUtc(string datasource, DateTime value)
    {
        UpdateState(state =>
        {
            state.PrefillMarkingCursorsUtc = new(state.PrefillMarkingCursorsUtc, state.PrefillMarkingCursorsUtc.Comparer);
            state.PrefillMarkingCursorsUtc[datasource] = value;
        });
    }

    public void ClearPrefillMarkingCursors()
    {
        UpdateState(state => state.PrefillMarkingCursorsUtc = new());
    }

    public string GetEvictedDataMode()
    {
        return GetState().EvictedDataMode.ToWireString();
    }

    public void SetEvictedDataMode(string mode)
    {
        var parsed = EvictedDataModeExtensions.TryParseWire(mode) ?? EvictedDataMode.Show;
        UpdateState(state => state.EvictedDataMode = parsed);
    }

    public bool GetClientHostnameLookup()
    {
        return GetState().ClientHostnameLookup;
    }

    public void SetClientHostnameLookup(bool enabled)
    {
        UpdateState(state => state.ClientHostnameLookup = enabled);
    }

    public long? GetCacheSliceSizeBytes()
    {
        return GetState().CacheSliceSizeBytes;
    }

    public void SetCacheSliceSizeBytes(long? bytes)
    {
        UpdateState(state => state.CacheSliceSizeBytes = bytes);
    }

    public CacheRemovalMode GetCacheRemovalMode()
    {
        return GetState().CacheRemovalMode;
    }

    public void SetCacheRemovalMode(CacheRemovalMode mode)
    {
        UpdateState(state => state.CacheRemovalMode = mode);
    }

    // Cache Delete Mode Methods
    public CacheDeleteMode GetCacheDeleteMode()
    {
        return GetState().CacheDeleteMode;
    }

    public void SetCacheDeleteMode(CacheDeleteMode mode)
    {
        UpdateState(state => state.CacheDeleteMode = mode);
    }

    public string? GetClientHostnameResolver()
    {
        return GetState().ClientHostnameResolver;
    }

    public bool GetClientHostnameGuestAccess()
    {
        return GetState().ClientHostnameGuestAccess;
    }

    public bool GetClientHostnameRouterLookup()
    {
        return GetState().ClientHostnameRouterLookup;
    }

    public bool GetClientHostnameDockerLookup()
    {
        return GetState().ClientHostnameDockerLookup;
    }

    public void SetClientHostnameSettings(ClientHostnameSettings settings)
    {
        UpdateState(state =>
        {
            state.ClientHostnameResolver = settings.Resolver;
            state.ClientHostnameGuestAccess = settings.GuestAccess;
            state.ClientHostnameRouterLookup = settings.RouterLookup;
            state.ClientHostnameDockerLookup = settings.DockerLookup;
        });
    }

    private static List<ClientExclusionRule> ResolveExcludedClientRules(AppState state)
    {
        return state.ExcludedClientRules != null && state.ExcludedClientRules.Count > 0
            ? NormalizeRules(state.ExcludedClientRules, state.ExcludedClientIps)
            : NormalizeRules(null, state.ExcludedClientIps);
    }

    private static List<string> BuildExcludedIpList(List<ClientExclusionRule>? rules, List<string>? fallback)
    {
        if (rules != null && rules.Count > 0)
        {
            // The legacy list means "this client's whole traffic"; a prefill rule's address there
            // would come back as an All-traffic rule through the legacy fallback.
            return rules
                .Where(rule => rule.Traffic == ClientExclusionTraffic.All)
                .Select(rule => rule.Ip)
                .Distinct()
                .ToList();
        }

        return fallback ?? new List<string>();
    }

    private static List<ClientExclusionRule> NormalizeRules(List<ClientExclusionRule>? rules, List<string>? fallbackIps)
    {
        var normalized = new List<ClientExclusionRule>();
        if (rules != null && rules.Count > 0)
        {
            foreach (var rule in rules)
            {
                var ip = rule.Ip?.Trim() ?? string.Empty;
                var traffic = string.Equals(rule.Traffic, ClientExclusionTraffic.Prefill, StringComparison.OrdinalIgnoreCase)
                    ? ClientExclusionTraffic.Prefill
                    : ClientExclusionTraffic.All;
                // An empty address means "every address", which only a prefill rule may say.
                if (ip.Length == 0 && traffic == ClientExclusionTraffic.All)
                {
                    continue;
                }

                var candidate = new ClientExclusionRule
                {
                    Ip = ip,
                    Mode = NormalizeMode(rule.Mode),
                    Traffic = traffic,
                    Services = (rule.Services ?? []).ToList()
                };
                if (normalized.Any(r => r.RuleKey == candidate.RuleKey))
                {
                    continue;
                }

                normalized.Add(candidate);
            }

            return normalized;
        }

        if (fallbackIps != null && fallbackIps.Count > 0)
        {
            foreach (var ip in fallbackIps)
            {
                var trimmed = ip?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    continue;
                }

                if (normalized.Any(r => r.Ip == trimmed))
                {
                    continue;
                }

                // Legacy ExcludedClientIps predates the Hide/Exclude split and meant
                // "hide everywhere + exclude from stats", so migrate them to Hide to
                // preserve the original behavior for existing installs.
                normalized.Add(new ClientExclusionRule { Ip = trimmed, Mode = ClientExclusionModes.Hide });
            }
        }

        return normalized;
    }

    private static string NormalizeMode(string? mode)
    {
        if (string.Equals(mode, ClientExclusionModes.Exclude, StringComparison.OrdinalIgnoreCase))
            return ClientExclusionModes.Exclude;
        return ClientExclusionModes.Hide;
    }

    // Guest Prefill Permission Methods
    public bool GetGuestPrefillEnabledByDefault()
    {
        return GetState().GuestPrefillEnabledByDefault;
    }

    public void SetGuestPrefillEnabledByDefault(bool enabled)
    {
        UpdateState(state => state.GuestPrefillEnabledByDefault = enabled);
    }

    public int GetGuestPrefillDurationHours()
    {
        return GetState().GuestPrefillDurationHours;
    }

    public void SetGuestPrefillDurationHours(int hours)
    {
        if (hours is < 1 or > 3)
        {
            hours = 2;
        }
        UpdateState(state => state.GuestPrefillDurationHours = hours);
    }

    /// <summary>
    /// Validity window (in days) for a persistent admin login before re-authentication is required.
    /// </summary>
    public int GetAdminPersistentLoginValidityDays()
    {
        var days = GetState().AdminPersistentLoginValidityDays;
        // Clamp on read so a legacy/out-of-range persisted value (e.g. 0 from an older state.json
        // that predates this field) can never produce a zero/negative validity. Range 1-365.
        if (days < 1)
        {
            return 1;
        }
        if (days > 365)
        {
            return 365;
        }
        return days;
    }

    /// <summary>
    /// Persists the admin persistent login validity. Validates the allowed range 1-365 (inclusive);
    /// out-of-range values are clamped (no ||/?? defaulting).
    /// </summary>
    public void SetAdminPersistentLoginValidityDays(int days)
    {
        if (days < 1)
        {
            days = 1;
        }
        else if (days > 365)
        {
            days = 365;
        }
        UpdateState(state => state.AdminPersistentLoginValidityDays = days);
    }

    // Prefill Panel Default Settings
    public List<string> GetDefaultPrefillOperatingSystems()
    {
        return GetState().DefaultPrefillOperatingSystems ?? new List<string> { "windows", "linux", "macos" };
    }

    public void SetDefaultPrefillOperatingSystems(List<string> operatingSystems)
    {
        var valid = new[] { "windows", "linux", "macos" };
        var filtered = operatingSystems?.Where(os => valid.Contains(os.ToLowerInvariant())).ToList()
                       ?? new List<string> { "windows", "linux", "macos" };
        if (filtered.Count == 0) filtered = new List<string> { "windows", "linux", "macos" };
        UpdateState(state => state.DefaultPrefillOperatingSystems = filtered);
    }

    public string GetDefaultPrefillMaxConcurrency()
    {
        var value = GetState().DefaultPrefillMaxConcurrency ?? "auto";
        // Backwards compat: migrate saved "default" to "auto"
        return value.Equals("default", StringComparison.OrdinalIgnoreCase) ? "auto" : value;
    }

    public void SetDefaultPrefillMaxConcurrency(string maxConcurrency)
    {
        var normalized = maxConcurrency?.Trim().ToLowerInvariant() ?? "auto";

        // Migrate legacy "default" to "auto"
        if (normalized == "default") normalized = "auto";

        if (normalized == "auto" || normalized == "max")
        {
            UpdateState(state => state.DefaultPrefillMaxConcurrency = normalized);
            return;
        }

        if (int.TryParse(normalized, out var numericValue) && numericValue > 0)
        {
            // Cap at the request ceiling (these are HTTP connections, not CPU threads); every daemon
            // refuses more than DaemonStatus.RequestCeiling, so every thread limit in this file uses it.
            var capped = Math.Min(numericValue, DaemonStatus.RequestCeiling);
            UpdateState(state => state.DefaultPrefillMaxConcurrency = capped.ToString());
            return;
        }

        // Invalid value - fall back to auto
        UpdateState(state => state.DefaultPrefillMaxConcurrency = "auto");
    }

    public string GetDefaultPrefillMode() => GetState().DefaultPrefillMode;

    public void SetDefaultPrefillMode(string mode) => UpdateState(state => state.DefaultPrefillMode = mode);

    public List<string> GetDefaultPrefillLanguages() => GetState().DefaultPrefillLanguages;

    public void SetDefaultPrefillLanguages(List<string> languages) => UpdateState(state => state.DefaultPrefillLanguages = RiotLanguages.Normalize(languages));

    public string? GetCacheGeneration() => GetState().CacheGeneration;

    public DateTime? GetCacheGenerationChangedAtUtc() => GetState().CacheGenerationChangedAtUtc;

    public string? GetPrefillInstallId() => GetState().PrefillInstallId;

    public string GetOrCreatePrefillInstallId()
    {
        lock (_lock)
        {
            var current = GetState().PrefillInstallId;
            if (!string.IsNullOrWhiteSpace(current))
            {
                return current;
            }

            var created = Guid.NewGuid().ToString("N")[..12];
            UpdateState(state => state.PrefillInstallId = created);
            return created;
        }
    }

    public string? GetPersistentPrefillVolume(PrefillPlatform platform)
    {
        lock (_lock)
        {
            return GetState().PersistentPrefillVolumes.TryGetValue(platform.ToString(), out var volumeName)
                && !string.IsNullOrWhiteSpace(volumeName)
                ? volumeName
                : null;
        }
    }

    public void SetPersistentPrefillVolume(PrefillPlatform platform, string volumeName)
    {
        UpdateState(state =>
        {
            state.PersistentPrefillVolumes = new Dictionary<string, string>(
                state.PersistentPrefillVolumes,
                state.PersistentPrefillVolumes.Comparer);
            state.PersistentPrefillVolumes[platform.ToString()] = volumeName;
        });
    }

    public bool IsPersistentLoginClearOwed(PrefillPlatform platform)
    {
        lock (_lock)
        {
            return GetState().PersistentLoginClearsOwed.ContainsKey(platform.ToString());
        }
    }

    public void SetPersistentLoginClearOwed(PrefillPlatform platform, bool owed)
    {
        lock (_lock)
        {
            string platformKey = platform.ToString();
            if (!owed && !GetState().PersistentLoginClearsOwed.ContainsKey(platformKey))
            {
                return;
            }

            UpdateState(state =>
            {
                if (owed)
                {
                    state.PersistentLoginClearsOwed[platformKey] = new PersistentLoginClearOrder(DateTime.UtcNow);
                }
                else
                {
                    state.PersistentLoginClearsOwed.Remove(platformKey);
                }
            });
        }
    }

    public PersistentLoginClearOrder? GetPersistentLoginClearOrder(PrefillPlatform platform)
    {
        lock (_lock)
        {
            return GetState().PersistentLoginClearsOwed.TryGetValue(platform.ToString(), out PersistentLoginClearOrder? order)
                ? order
                : null;
        }
    }

    public void SetPersistentLoginClearOrder(PrefillPlatform platform, PersistentLoginClearOrder order)
    {
        lock (_lock)
        {
            UpdateState(state => state.PersistentLoginClearsOwed[platform.ToString()] = order);
        }
    }

    public async Task BumpCacheGenerationAsync(CancellationToken cancellationToken = default)
    {
        await _cacheGenerationLock.WaitAsync(cancellationToken);
        try
        {
            Task? readersDone = null;
            lock (_cacheGenerationReadersLock)
            {
                if (_cacheGenerationReaders > 0)
                {
                    var waitingReaders = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _cacheGenerationReadersDone = waitingReaders;
                    readersDone = waitingReaders.Task;
                }
            }

            if (readersDone != null)
            {
                // TaskCompletionSource.Task (_cacheGenerationReadersDone.Task) takes no token
                await readersDone.WaitAsync(cancellationToken);
            }

            UpdateState(state =>
            {
                state.CacheGeneration = Guid.NewGuid().ToString("N");
                state.CacheGenerationChangedAtUtc = DateTime.UtcNow;
            });
        }
        finally
        {
            lock (_cacheGenerationReadersLock)
            {
                _cacheGenerationReadersDone = null;
            }

            _cacheGenerationLock.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="operation"/> with the current cache generation. Concurrent callers share that generation
    /// and run together, while a bump waits for active callers to finish before replacing it.
    /// </summary>
    public async Task<T> RunWithCacheGenerationAsync<T>(Func<string?, Task<T>> operation, CancellationToken cancellationToken = default)
    {
        await _cacheGenerationLock.WaitAsync(cancellationToken);
        string? generation;
        try
        {
            generation = GetCacheGeneration();
            lock (_cacheGenerationReadersLock)
            {
                _cacheGenerationReaders++;
            }
        }
        finally
        {
            _cacheGenerationLock.Release();
        }

        try
        {
            return await operation(generation);
        }
        finally
        {
            TaskCompletionSource<bool>? finished = null;
            lock (_cacheGenerationReadersLock)
            {
                _cacheGenerationReaders--;
                if (_cacheGenerationReaders == 0)
                {
                    finished = _cacheGenerationReadersDone;
                    _cacheGenerationReadersDone = null;
                }
            }

            finished?.TrySetResult(true);
        }
    }

    // Default Guest Max Thread Count Methods
    public int? GetDefaultGuestMaxThreadCount()
    {
        return GetState().DefaultGuestMaxThreadCount;
    }

    public void SetDefaultGuestMaxThreadCount(int? value)
    {
        if (value.HasValue)
        {
            if (value.Value < 1) value = 1;
            value = Math.Min(value.Value, DaemonStatus.RequestCeiling);
        }
        UpdateState(state => state.DefaultGuestMaxThreadCount = value);
    }

    // Epic Guest Prefill Permission Methods
    public bool GetEpicGuestPrefillEnabledByDefault()
    {
        return GetState().EpicGuestPrefillEnabledByDefault;
    }

    public void SetEpicGuestPrefillEnabledByDefault(bool enabled)
    {
        UpdateState(state => state.EpicGuestPrefillEnabledByDefault = enabled);
    }

    public int GetEpicGuestPrefillDurationHours()
    {
        return GetState().EpicGuestPrefillDurationHours;
    }

    public void SetEpicGuestPrefillDurationHours(int hours)
    {
        if (hours is < 1 or > 3)
        {
            hours = 2;
        }
        UpdateState(state => state.EpicGuestPrefillDurationHours = hours);
    }

    // Battle.net Guest Prefill Permission Methods
    public bool GetBattleNetGuestPrefillEnabledByDefault()
    {
        return GetState().BattleNetGuestPrefillEnabledByDefault;
    }

    public void SetBattleNetGuestPrefillEnabledByDefault(bool enabled)
    {
        UpdateState(state => state.BattleNetGuestPrefillEnabledByDefault = enabled);
    }

    public int GetBattleNetGuestPrefillDurationHours()
    {
        return GetState().BattleNetGuestPrefillDurationHours;
    }

    public void SetBattleNetGuestPrefillDurationHours(int hours)
    {
        if (hours is < 1 or > 3)
        {
            hours = 2;
        }
        UpdateState(state => state.BattleNetGuestPrefillDurationHours = hours);
    }

    // Riot Guest Prefill Permission Methods
    public bool GetRiotGuestPrefillEnabledByDefault()
    {
        return GetState().RiotGuestPrefillEnabledByDefault;
    }

    public void SetRiotGuestPrefillEnabledByDefault(bool enabled)
    {
        UpdateState(state => state.RiotGuestPrefillEnabledByDefault = enabled);
    }

    public int GetRiotGuestPrefillDurationHours()
    {
        return GetState().RiotGuestPrefillDurationHours;
    }

    public void SetRiotGuestPrefillDurationHours(int hours)
    {
        if (hours is < 1 or > 3)
        {
            hours = 2;
        }
        UpdateState(state => state.RiotGuestPrefillDurationHours = hours);
    }

    // Xbox Guest Prefill Permission Methods (login-required - mirrors Epic, has a thread limit)
    public bool GetXboxGuestPrefillEnabledByDefault()
    {
        return GetState().XboxGuestPrefillEnabledByDefault;
    }

    public void SetXboxGuestPrefillEnabledByDefault(bool enabled)
    {
        UpdateState(state => state.XboxGuestPrefillEnabledByDefault = enabled);
    }

    public int GetXboxGuestPrefillDurationHours()
    {
        return GetState().XboxGuestPrefillDurationHours;
    }

    public void SetXboxGuestPrefillDurationHours(int hours)
    {
        if (hours is < 1 or > 3)
        {
            hours = 2;
        }
        UpdateState(state => state.XboxGuestPrefillDurationHours = hours);
    }

    public int? GetXboxDefaultGuestMaxThreadCount()
    {
        return GetState().XboxDefaultGuestMaxThreadCount;
    }

    public void SetXboxDefaultGuestMaxThreadCount(int? value)
    {
        if (value.HasValue)
        {
            if (value.Value < 1) value = 1;
            value = Math.Min(value.Value, DaemonStatus.RequestCeiling);
        }
        UpdateState(state => state.XboxDefaultGuestMaxThreadCount = value);
    }

    public int? GetBattleNetDefaultGuestMaxThreadCount()
    {
        return GetState().BattleNetDefaultGuestMaxThreadCount;
    }

    public void SetBattleNetDefaultGuestMaxThreadCount(int? value)
    {
        if (value.HasValue)
        {
            if (value.Value < 1) value = 1;
            value = Math.Min(value.Value, DaemonStatus.RequestCeiling);
        }
        UpdateState(state => state.BattleNetDefaultGuestMaxThreadCount = value);
    }

    public int? GetRiotDefaultGuestMaxThreadCount()
    {
        return GetState().RiotDefaultGuestMaxThreadCount;
    }

    public void SetRiotDefaultGuestMaxThreadCount(int? value)
    {
        if (value.HasValue)
        {
            if (value.Value < 1) value = 1;
            value = Math.Min(value.Value, DaemonStatus.RequestCeiling);
        }
        UpdateState(state => state.RiotDefaultGuestMaxThreadCount = value);
    }

    public int? GetEpicDefaultGuestMaxThreadCount()
    {
        return GetState().EpicDefaultGuestMaxThreadCount;
    }

    public void SetEpicDefaultGuestMaxThreadCount(int? value)
    {
        if (value.HasValue)
        {
            if (value.Value < 1) value = 1;
            value = Math.Min(value.Value, DaemonStatus.RequestCeiling);
        }
        UpdateState(state => state.EpicDefaultGuestMaxThreadCount = value);
    }
}
