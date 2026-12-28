// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Hubs;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Collections.Concurrent;
using System.Data.Common;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Security;
using System.Data;


namespace LancacheManager.Infrastructure.Services;

public class DatabaseService
{
    private readonly AppDbContext _context;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<DatabaseService> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly SteamKit2Service _steamKit2Service;
    private readonly XboxCatalogMappingService _xboxCatalogMappingService;
    private readonly EpicMappingService _epicMappingService;
    private readonly IServiceScopeFactory _scopes;
    private readonly CacheManagementService _cacheManagementService;
    private readonly StateService _stateRepository;
    private readonly IUnifiedOperationTracker _operationTracker;
    private const string CachedCorruptionDetectionsTable = "CachedCorruptionDetections";
    private const string CachedCorruptionScansTable = "CachedCorruptionScans";
    /// <summary>
    /// Every table a reset may empty. It carries one entry per mapped table that a full wipe is
    /// allowed to touch, so a table added to the model later needs an entry here and a switch arm
    /// in <c>DoResetAsync</c> or both reset paths skip it in silence.
    /// </summary>
    private static readonly HashSet<string> _validResetTables =
    [
        "LogEntries",
        "Downloads",
        "SteamDepotMappings",
        "CachedGameDetections",
        "CachedServiceDetections",
        "CachedDetectionSummaries",
        CachedCorruptionDetectionsTable,
        CachedCorruptionScansTable,
        "ClientGroups",
        "ClientGroupMembers",
        "UserSessions",
        "UserPreferences",
        "IdentityAuditEntries",
        "ScheduleExecutions",
        "Events",
        "PrefillSessions",
        "PrefillRuns",
        "PrefillAddressProbes",
        "PrefillHistoryEntries",
        "PrefillCachedDepots",
        "PrefillCachedApps",
        "BannedPrefillUsers",
        "CacheSnapshots",
        "EvictionScanCheckpoints",
        "EpicGameMappings",
        "EpicCdnPatterns",
        "XboxGameMappings",
        "XboxCdnPatterns",
        "GameImages"
    ];

    /// <summary>
    /// The mapped tables a full wipe leaves alone. Deleting the accounts rows locks every user out
    /// of the application permanently, and the migration history is Entity Framework's own
    /// bookkeeping. The corruption scanner's structural_state_version is spared for the same reason
    /// as the migration history, but it is not listed here because it is not a mapped entity.
    /// </summary>
    private static readonly HashSet<string> _fullResetExcludedTables =
    [
        "AccountResets",
        "DeletedAccounts",
        "UserAccounts",
        "__EFMigrationsHistory"
    ];
    private static readonly ConcurrentDictionary<Guid, bool> _activeResetOperations = new();
    private static Guid? _currentResetOperationId;
    private static ResetProgressInfo? _currentResetProgress;
    private long _resetProgressRevision;
    private readonly ProgressEmitGate _resetProgressEmitGate = new();

    public sealed record ResetProgressInfo(
        Guid OperationId,
        bool IsProcessing,
        OperationStatus Status,
        string Message,
        OperationProgressSnapshot Snapshot,
        int? TablesCleared = null,
        int? TotalTables = null,
        int? FilesDeleted = null);

    public static ResetProgressInfo? CurrentResetProgress => Volatile.Read(ref _currentResetProgress);
    public static Guid? CurrentResetOperationId => _currentResetOperationId;

    public DatabaseService(
        AppDbContext context,
        ISignalRNotificationService notifications,
        ILogger<DatabaseService> logger,
        IPathResolver pathResolver,
        IDbContextFactory<AppDbContext> dbContextFactory,
        SteamKit2Service steamKit2Service,
        XboxCatalogMappingService xboxCatalogMappingService,
        EpicMappingService epicMappingService,
        IServiceProvider serviceProvider,
        CacheManagementService cacheManagementService,
        StateService stateRepository,
        DatasourceService datasourceService,
        IUnifiedOperationTracker operationTracker)
    {
        _context = context;
        _notifications = notifications;
        _logger = logger;
        _pathResolver = pathResolver;
        _dbContextFactory = dbContextFactory;
        _steamKit2Service = steamKit2Service;
        _xboxCatalogMappingService = xboxCatalogMappingService;
        _epicMappingService = epicMappingService;
        // The reset outlives the request that started it, and the provider passed in is that request's
        // scope. The scope factory belongs to the root, so the reset can still resolve services after it.
        _scopes = serviceProvider.GetRequiredService<IServiceScopeFactory>();
        _cacheManagementService = cacheManagementService;
        _stateRepository = stateRepository;
        _ = datasourceService;
        _operationTracker = operationTracker;
    }

    public bool IsResetOperationRunning => _activeResetOperations.Any();

    /// <summary>
    /// Gets the count of log entries
    /// </summary>
    public Task<int> GetLogEntriesCountAsync(CancellationToken cancellationToken = default)
    {
        return _context.LogEntries.CountAsync(cancellationToken);
    }

    /// <summary>
    /// Starts a background task to reset selected tables and returns immediately
    /// </summary>
    public Guid StartResetAsync(List<string> tableNames)
    {
        return StartResetAsync(tableNames, fullReset: false);
    }

    /// <summary>
    /// Starts a background task that empties every mapped table except the ones in
    /// <see cref="_fullResetExcludedTables"/>, plus the corruption scanner's structural baseline,
    /// and returns immediately.
    /// </summary>
    public Guid StartFullResetAsync()
    {
        // A waiting reset starts after its request scope, and the request's context, are disposed.
        using var context = _dbContextFactory.CreateDbContext();
        return StartResetAsync(ResolveFullResetTables(context), fullReset: true);
    }

    private Guid StartResetAsync(List<string> tableNames, bool fullReset)
    {
        // Create cancellation support
        var cts = new CancellationTokenSource();

        // Register with unified operation tracker for cancel support.
        // No terminal cleanup: this is an in-process EF worker, so a force stop ends the card while the
        // deletes may still run. The reset's state is released only at the end of its own code
        // (ReleaseResetOperation), and the hold taken below keeps every other job out until then.
        // Declare-then-assign so the emit lambda closes over the variable (it runs after opId is assigned).
        // onTerminalEmit fires the typed DatabaseResetComplete event EXACTLY ONCE (CompletedFlag-gated) for
        // the normal success/error path AND the universal force-kill/cancel path. The legacy
        // All phase progress is routed through ReportProgressAsync below; terminal completion
        // remains centralized in the tracker's onTerminalEmit callback.
        Guid opId = default;
        opId = _operationTracker.RegisterOperation(
            OperationType.DatabaseReset,
            "Database Reset",
            cts,
            onTerminalEmit: info => info.Canceled
                ? _notifications.NotifyAllAsync(
                    SignalREvents.DatabaseResetComplete,
                    new LancacheManager.Infrastructure.Utilities.SignalRNotifications.DatabaseResetComplete(
                        OperationId: opId,
                        Success: false,
                        StageKey: "signalr.dbReset.canceled",
                        Status: OperationStatus.Canceled,
                        Canceled: true,
                        Error: info.Error))
                : info.Success
                    ? _notifications.NotifyAllAsync(
                        SignalREvents.DatabaseResetComplete,
                        new LancacheManager.Infrastructure.Utilities.SignalRNotifications.DatabaseResetComplete(
                            OperationId: opId,
                            Success: true,
                            StageKey: "signalr.dbReset.complete",
                            Status: OperationStatus.Completed))
                    : _notifications.NotifyAllAsync(
                        SignalREvents.DatabaseResetComplete,
                        new LancacheManager.Infrastructure.Utilities.SignalRNotifications.DatabaseResetComplete(
                            OperationId: opId,
                            Success: false,
                            // The error is the ending's key; a thrown failure keeps its text in
                            // FailureReason, set before this emit, which runs inside CompleteOperation.
                            StageKey: info.Error!,
                            Status: OperationStatus.Failed,
                            Error: info.Error,
                            Context: _operationTracker.GetOperation(opId)!.FailureReason is { } reason
                                ? new Dictionary<string, object?>(reason.Context)
                                : null)));
        var operationId = opId;

        if (_activeResetOperations.TryAdd(operationId, true))
        {
            _currentResetOperationId = operationId;
            _resetProgressEmitGate.Reset();
            _logger.LogInformation("Starting background reset operation {OperationId} for tables: {Tables}", operationId, string.Join(", ", tableNames));

            var startingContext = new Dictionary<string, object?> { ["count"] = tableNames.Count };
            var startingSnapshot = OperationProgressSnapshot.Create(
                "signalr.dbReset.startingTables",
                0,
                startingContext,
                Interlocked.Increment(ref _resetProgressRevision));
            Volatile.Write(ref _currentResetProgress, new ResetProgressInfo(
                operationId,
                IsProcessing: true,
                Status: OperationStatus.Running,
                Message: $"Starting reset of {tableNames.Count} table(s)...",
                Snapshot: startingSnapshot,
                TablesCleared: 0,
                TotalTables: tableNames.Count,
                FilesDeleted: 0));
            _operationTracker.UpdateProgress(operationId, 0, startingSnapshot.StageKey);

            // Send started event via SignalR
            _notifications.NotifyAllFireAndForget(SignalREvents.DatabaseResetStarted, new
            {
                OperationId = operationId,
                Message = $"Starting reset of {tableNames.Count} table(s)...",
                startingSnapshot.StageKey,
                startingSnapshot.Context
            });

            // The reset is global: every conflict check reads this hold until the reset's own code ends,
            // so no job starts while a force-stopped reset is still deleting. The checker is a singleton.
            IDisposable hold;
            using (var scope = _scopes.CreateScope())
            {
                hold = scope.ServiceProvider.GetRequiredService<IOperationConflictChecker>().HoldRun(
                    OperationType.DatabaseReset, [ConflictScope.Bulk()], () => operationId);
            }

            // Start background task with cancellation token.
            // A full wipe empties every table at once, so it holds the cache lock for its whole run:
            // a cache or log operation writing rows into a table the wipe already emptied would
            // leave the database half-cleared.
            if (fullReset)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _cacheManagementService.ExecuteWithLockAsync(
                            async () =>
                            {
                                await DoResetAsync(operationId, tableNames, fullReset: true, cts.Token);
                                return true;
                            },
                            cts.Token);
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        // Canceled while a cache operation still held the lock, so DoResetAsync never
                        // ran and never released the operation. Without this the wipe stays in progress
                        // forever and every later reset is refused.
                        await ReportProgressAsync(
                            operationId,
                            false,
                            0,
                            OperationStatus.Canceled,
                            "signalr.dbReset.canceled",
                            new Dictionary<string, object?>(),
                            "Database reset was canceled");

                        _operationTracker.CompleteOperation(operationId, success: false, canceled: true);
                        ReleaseResetOperation(operationId);
                    }
                    finally
                    {
                        hold.Dispose();
                    }
                });
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await DoResetAsync(operationId, tableNames, fullReset: false, cts.Token);
                    }
                    finally
                    {
                        hold.Dispose();
                    }
                });
            }
        }
        else
        {
            _logger.LogWarning("Failed to start reset operation - already running?");
        }

        return operationId;
    }

    /// <summary>
    /// Internal method that performs the actual reset operation
    /// </summary>
    private async Task DoResetAsync(Guid operationId, List<string> tableNames, bool fullReset, CancellationToken cancellationToken)
    {
        var terminalOutcome = OperationStatus.Failed;
        // The sessions whose delete committed; null until it does, so an ending before the commit tells no window.
        IReadOnlyCollection<SessionAudience>? endedSessions = null;
        // The tables this reset clears; null until they are known, so a failure before then names none.
        List<string>? resetTables = null;
        // The sign-outs run before the delete and do not roll back with it, so an unfinished reset names them.
        var clearedSignIns = new List<string>();
        var clearedPrefillSignIns = new List<string>();
        bool logLockHeld = false;
        bool logLockNotified = false;
        using var scope = _scopes.CreateScope();

        try
        {
            // Context acquisition is part of the reset lifecycle: a database outage here must flow
            // through the same failed terminal report/cleanup as an exception during deletion.
            await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            _logger.LogInformation($"Starting selective database reset for tables: {string.Join(", ", tableNames)}");

            // Send initial progress update
            await ReportProgressAsync(
                operationId,
                isProcessing: true,
                percentComplete: 0,
                status: OperationStatus.Running,
                stageKey: "signalr.dbReset.startingTables",
                context: new Dictionary<string, object?> { ["count"] = tableNames.Count },
                message: $"Starting reset of {tableNames.Count} table(s)...",
                tablesCleared: 0,
                totalTables: tableNames.Count,
                filesDeleted: 0);

            // Validate table names to prevent SQL injection. Corruption evidence is one logical
            // snapshot: clearing logs or either physical table must clear both candidate rows and
            // the scan header, including a zero-result header with no candidate rows.
            var tablesToClear = ResolveResetTables(tableNames);

            if (tablesToClear.Count == 0)
            {
                _logger.LogWarning("No valid tables selected for reset");
                terminalOutcome = OperationStatus.Failed;
                await ReportProgressAsync(
                    operationId,
                    isProcessing: false,
                    percentComplete: 0,
                    status: OperationStatus.Failed,
                    stageKey: "signalr.dbReset.noTablesSelected",
                    context: new Dictionary<string, object?>(),
                    message: "No valid tables selected for reset");
                _operationTracker.CompleteOperation(operationId, success: false, error: "signalr.dbReset.noTablesSelected");
                return;
            }

            resetTables = tablesToClear;

            // Count total rows for progress calculation - wrap in transaction for consistent snapshot
            int totalRows = 0;
            var countStrategy = context.Database.CreateExecutionStrategy();
            await countStrategy.ExecuteAsync(async () =>
            {
                totalRows = 0;
                using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
                {
                    try
                    {
                        foreach (var tableName in tablesToClear)
                        {
                            var count = await CountResetTableRowsAsync(
                                context,
                                tableName,
                                cancellationToken);
                            totalRows += count;
                        }

                        await transaction.CommitAsync(cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        // A stop of the reset rolls back the same way, but it is not a failed count.
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex, "Error getting consistent counts, rolling back transaction");
                        }
                        await TryRollbackAsync(transaction);
                        throw;
                    }
                }
            });

            _logger.LogInformation($"Clearing {totalRows:N0} total rows from {tablesToClear.Count} table(s)");

            int deletedRows = 0;
            double progressPerTable = 85.0 / tablesToClear.Count;
            double currentProgress = 0;

            // Track which preference reset event needs to be broadcast AFTER operation completes
            bool shouldBroadcastPreferencesReset = false;

            // Prefill daemons whose persistent login outlived the reset. Carried out of the table
            // loop so the completion report can name them instead of claiming a clean sweep.
            var failedPersistentLogins = new List<string>();

            // Platforms whose sign-in the reset could not clear, and files it could not delete; each is
            // named on the amber completion card.
            var signInsNotReset = new List<string>();
            var notReset = new List<string>();

            // The prefill runs whose rows the reset deleted; only these leave the live sessions' cards.
            var deletedRunIds = new List<Guid>();

            // The sessions the reset deleted, so the prefill each one started stops once the delete commits.
            // Kept across attempts: a retry after a commit that did land finds no rows left to read.
            var clearedSessions = new Dictionary<Guid, SessionAudience>();

            if (tablesToClear.Contains("UserSessions"))
            {
                // SECURITY: Clear Steam, Xbox and Epic auth FIRST, before clearing user sessions
                // This ensures every platform is fully logged out before frontend receives the event.
                // Each clear is best-effort so a failure on one cannot leave the sessions table intact.
                // They run once, outside the retried transaction and before the log lock, so a retry
                // never logs out twice and a slow logout never pauses the log import.
                _logger.LogInformation("Clearing platform authentication data first...");
                // Each sign-out waits on its platform's sign-in lock, which a sign-in can hold for minutes, so
                // the wait takes the reset's token: a stop ends the reset here and the sign-out finishes on its own.
                // So each platform with an active, saved, or unreadable login counts as signed out from before its
                // wait, until its sign-out fails.
                // A sign-out ends the login in force; the copies the accounts saved for their next sign-in go after it.
                bool HasPlatformLogin<TStorage, TAuthData, TPersistedAuthData>(Func<bool> isActive)
                    where TStorage : AuthFileStorageServiceBase<TAuthData, TPersistedAuthData>
                    where TAuthData : class, new()
                    where TPersistedAuthData : class, new()
                {
                    try
                    {
                        if (isActive())
                        {
                            return true;
                        }

                        TStorage storage = scope.ServiceProvider.GetRequiredService<TStorage>();
                        if (storage.HasPendingLogin || storage.ReadHasSavedCredentials())
                        {
                            return true;
                        }

                        string savedDirectory = Path.Combine(storage.GetAuthDirectory(), "saved");
                        try
                        {
                            return Directory.EnumerateFiles(savedDirectory, "*.json").Any();
                        }
                        catch (DirectoryNotFoundException)
                        {
                            return false;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        return true;
                    }
                }

                try
                {
                    if (HasPlatformLogin<SteamAuthStorageService, SteamAuthData, PersistedSteamAuthData>(
                        () => _steamKit2Service.IsSteamAuthenticated))
                    {
                        clearedSignIns.Add("Steam");
                    }
                    // SteamKit2Service.ClearAllSteamAuthAsync takes no token
                    await _steamKit2Service.ClearAllSteamAuthAsync().WaitAsync(cancellationToken);
                    await ClearSavedLoginsAsync("Steam", () => scope.ServiceProvider
                        .GetRequiredService<SteamAuthStorageService>().ClearAccountLoginsAsync(accountIds: null, cancellationToken));
                }
                catch (Exception steamEx) when (steamEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    clearedSignIns.Remove("Steam");
                    signInsNotReset.Add("Steam");
                    _logger.LogWarning(steamEx, "Error clearing Steam auth during session reset");
                }

                try
                {
                    if (HasPlatformLogin<XboxAuthStorageService, XboxAuthData, PersistedXboxAuthData>(
                        () => _xboxCatalogMappingService.IsAuthenticated))
                    {
                        clearedSignIns.Add("Xbox");
                    }
                    // XboxCatalogMappingService.LogoutAsync takes no token
                    await _xboxCatalogMappingService.LogoutAsync().WaitAsync(cancellationToken);
                    await ClearSavedLoginsAsync("Xbox", () => scope.ServiceProvider
                        .GetRequiredService<XboxAuthStorageService>().ClearAccountLoginsAsync(accountIds: null, cancellationToken));
                }
                catch (Exception xboxEx) when (xboxEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    clearedSignIns.Remove("Xbox");
                    signInsNotReset.Add("Xbox");
                    _logger.LogWarning(xboxEx, "Error clearing Xbox auth during session reset");
                }

                try
                {
                    if (HasPlatformLogin<EpicAuthStorageService, EpicAuthData, PersistedEpicAuthData>(
                        () => _epicMappingService.IsAuthenticated))
                    {
                        clearedSignIns.Add("Epic");
                    }
                    // EpicMappingService.LogoutAsync takes no token
                    await _epicMappingService.LogoutAsync().WaitAsync(cancellationToken);
                    await ClearSavedLoginsAsync("Epic", () => scope.ServiceProvider
                        .GetRequiredService<EpicAuthStorageService>().ClearAccountLoginsAsync(accountIds: null, cancellationToken));
                }
                catch (Exception epicEx) when (epicEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    clearedSignIns.Remove("Epic");
                    signInsNotReset.Add("Epic");
                    _logger.LogWarning(epicEx, "Error clearing Epic auth during session reset");
                }

                // The platform is signed out by now, so a clear that fails leaves it among the signed-out ones.
                async Task ClearSavedLoginsAsync(string platform, Func<Task> clear)
                {
                    try
                    {
                        await clear();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        signInsNotReset.Add(platform);
                        _logger.LogWarning(ex, "Error clearing the saved {Platform} logins during session reset", platform);
                    }
                }

                // The prefill daemons keep their own persistent logins in named Docker volumes,
                // outside the database, so clearing sessions has to reach them explicitly.
                PrefillPlatform[] prefillPlatforms = [.. Enum.GetValues<PrefillPlatform>()
                    .Where(platform => platform.RequiresLogin())];
                string[] prefillSignIns = [.. prefillPlatforms.Select(platform => platform.ToString())];
                var signedOutPrefill = new List<PrefillPlatform>();
                var persistentLoginResults = new List<ClearPersistentLoginServiceResultDto>();
                try
                {
                    try
                    {
                        await PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(
                            scope.ServiceProvider, signedOutPrefill, persistentLoginResults, cancellationToken);
                    }
                    finally
                    {
                        clearedPrefillSignIns.AddRange(signedOutPrefill.Select(platform => platform.ToString()));
                    }
                    failedPersistentLogins.AddRange(persistentLoginResults
                        .Where(result => !result.Success)
                        .Select(result => result.Service.ToString()));
                    if (failedPersistentLogins.Count > 0)
                    {
                        _logger.LogWarning("Prefill persistent login survived for: {Services}",
                            string.Join(", ", failedPersistentLogins));
                    }
                }
                catch (Exception prefillEx) when (prefillEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The sweep threw before any daemon reported an outcome, so nothing is
                    // known to be logged out. An empty list here would let the completion
                    // message call the reset clean.
                    clearedPrefillSignIns.Clear();
                    failedPersistentLogins.AddRange(prefillSignIns);
                    _logger.LogWarning(prefillEx, "Error clearing prefill persistent logins during session reset");
                }
            }

            // Deleting Downloads or LogEntries rows must not run beside a log import, and an import
            // must not save positions the clear below drops. The lock is taken before the transaction:
            // its table locks are held to commit, so waiting for an import that writes rows inside the
            // transaction would deadlock.
            await using var logLock = tablesToClear.Contains("Downloads") || tablesToClear.Contains("LogEntries")
                ? await scope.ServiceProvider.GetRequiredService<OperationStateService>().LockLogFilesAsync(
                    operationId,
                    OperationType.DatabaseReset,
                    LogFileLockKind.Rows,
                    cancellationToken)
                : null;
            logLockHeld = logLock is not null;

            // A prefill record whose write failed is kept in memory for a later write, which would put its game back
            // into the cleared list. The drop waits for a write on its way, and never inside the transaction: a clear
            // of the prefill cache holds the same gate while it waits for the reset's table locks.
            PrefillCacheService? prefillCache = null;
            if (tablesToClear.Contains("PrefillCachedApps") || tablesToClear.Contains("PrefillCachedDepots"))
            {
                prefillCache = scope.ServiceProvider.GetRequiredService<PrefillCacheService>();
                await prefillCache.DropKeptRecordsAsync(
                    tablesToClear.Contains("PrefillCachedApps") ? Enum.GetValues<PrefillPlatform>() : [PrefillPlatform.Steam],
                    cancellationToken);
            }

            // Wrap all deletion operations in a transaction for atomicity
            bool deleteCommitted = false;
            try
            {
                var deleteStrategy = context.Database.CreateExecutionStrategy();
                await deleteStrategy.ExecuteAsync(async () =>
                {
                    // The connection is configured with EnableRetryOnFailure, so a transient failure
                    // re-runs this whole lambda. Both accumulators live outside it and would otherwise
                    // carry the abandoned attempt's values into the next one: a doubled row total, a
                    // progress bar that resumes from where the failed attempt stopped instead of restarting,
                    // and the runs the rolled-back attempt deleted.
                    deletedRows = 0;
                    currentProgress = 0;
                    deletedRunIds.Clear();

                    using var deleteTransaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                    // The evicted-game and evicted-service recoveries hold this lock from their read of the Downloads
                    // to their save, so a reset of the Downloads and detection rows commits either after a row that
                    // read saved, which it then deletes, or before the read.
                    await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync(cancellationToken);
                    try
                    {
                        // The PICS import and prefill mapping writes take this key before they write a mapping, so
                        // the reset's delete waits for them instead of interleaving. Taken first, before the table
                        // locks, so a crawl that starts during the reset waits on the reset and never the reverse.
                        if (tablesToClear.Contains("SteamDepotMappings"))
                        {
                            await context.Database.TakeAdvisoryLockAsync(
                                $"SELECT pg_advisory_xact_lock({PrefillCacheService.DepotOwnerLockKey})",
                                cancellationToken);
                        }

                        if (tablesToClear.Contains("Downloads") || tablesToClear.Contains("LogEntries"))
                        {
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"Downloads\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"LogEntries\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                        }

                        // Delete tables based on selection
                    // PRIORITY ORDER:
                    // 1. UserSessions - ALWAYS FIRST to immediately invalidate all sessions
                    // 2. UserPreferences - Must be deleted before UserSessions FK cascade
                    // 3. PrefillHistoryEntries - FK dependency on PrefillSessions
                    // 4. PrefillSessions - Must be after PrefillHistoryEntries
                    // 5. LogEntries - Must be deleted before Downloads FK
                    // 6. Downloads - Has FK dependency on LogEntries
                    // 7. Events
                    // 8. ClientGroupMembers - FK dependency on ClientGroups
                    // 9. ClientGroups - Must be after ClientGroupMembers
                    // 10. All others - No dependencies
                    var orderedTables = tablesToClear.OrderBy(t =>
                        t == "UserSessions" ? 0 :           // HIGHEST PRIORITY - invalidate sessions first
                        t == "UserPreferences" ? 1 :        // Second - FK dependency on UserSessions
                        t == "PrefillHistoryEntries" ? 2 :  // Third - FK dependency on PrefillSessions
                        t == "PrefillSessions" ? 3 :        // Fourth - must be after PrefillHistoryEntries
                        t == "LogEntries" ? 4 :             // Fifth - FK dependency from Downloads
                        t == "Downloads" ? 5 :              // Sixth - depends on LogEntries
                        t == "Events" ? 6 :                 // Seventh
                        t == "ClientGroups" ? 7 :           // Eighth - ClientGroupMembers FK dependency (cascade will handle)
                        8).ToList();

                    var corruptionEvidenceCleared = false;

                    foreach (var tableName in orderedTables)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        _logger.LogInformation($"Clearing table: {tableName}");

                        switch (tableName)
                        {
                            case "LogEntries":
                                // Use batched deletion to avoid locking the database for too long
                                // This allows other operations to proceed between batches
                                var logEntriesTotal = await context.LogEntries.CountAsync(cancellationToken);
                                var logEntriesDeleted = 0;
                                const int batchSize = 10000;

                                _logger.LogInformation($"Starting batched deletion of {logEntriesTotal:N0} log entries (batch size: {batchSize:N0})");

                                while (true)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    // Delete a batch using raw SQL for efficiency
                                    // Use a subquery for batched deletion
                                    var deleted = await context.Database.ExecuteSqlInterpolatedAsync(
                                        $"DELETE FROM \"LogEntries\" WHERE \"Id\" IN (SELECT \"Id\" FROM \"LogEntries\" LIMIT {batchSize})", cancellationToken);

                                    // Check for cancellation immediately after batch completes
                                    // Check for cancellation immediately after batch completes for fastest response
                                    cancellationToken.ThrowIfCancellationRequested();

                                    if (deleted == 0)
                                        break;

                                    logEntriesDeleted += deleted;
                                    var percentDone = logEntriesTotal > 0 ? (double)logEntriesDeleted / logEntriesTotal * 100 : 100;

                                    _logger.LogInformation($"Deleted {logEntriesDeleted:N0}/{logEntriesTotal:N0} log entries ({percentDone:F1}%)");

                                    var progressPercent = Math.Min(currentProgress + progressPerTable * (logEntriesDeleted / (double)Math.Max(logEntriesTotal, 1)), 85.0);
                                    var progressMessage = $"Clearing log entries... {logEntriesDeleted:N0}/{logEntriesTotal:N0} ({percentDone:F1}%)";

                                    await ReportProgressAsync(
                                        operationId,
                                        true,
                                        progressPercent,
                                        OperationStatus.Running,
                                        "signalr.dbReset.clearingLogEntries",
                                        new Dictionary<string, object?>
                                        {
                                            ["deleted"] = logEntriesDeleted,
                                            ["total"] = logEntriesTotal,
                                            ["percent"] = Math.Round(percentDone, 1)
                                        },
                                        progressMessage);

                                    // Small delay to allow other operations to acquire the lock
                                    await Task.Delay(50, cancellationToken);
                                }

                                _logger.LogInformation($"Cleared {logEntriesDeleted:N0} log entries");
                                deletedRows += logEntriesDeleted;

                                await ReportProgressAsync(operationId, true,
                                    Math.Min(currentProgress + progressPerTable, 85.0), OperationStatus.Running,
                                    "signalr.dbReset.clearedLogEntries",
                                    new Dictionary<string, object?> { ["count"] = logEntriesDeleted },
                                    $"Cleared log entries ({logEntriesDeleted:N0} rows)");
                                break;

                            case "Downloads":
                                // Use ExecuteDeleteAsync for direct deletion (much faster than batched deletion)
                                var downloadsCount = await context.Downloads.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {downloadsCount:N0} downloads");
                                deletedRows += downloadsCount;

                                await ReportProgressAsync(operationId, true,
                                    Math.Min(currentProgress + progressPerTable, 85.0), OperationStatus.Running,
                                    "signalr.dbReset.clearedDownloads",
                                    new Dictionary<string, object?> { ["count"] = downloadsCount },
                                    $"Cleared downloads ({downloadsCount:N0} rows)");
                                break;

                            case "SteamDepotMappings":
                                // Use ExecuteDeleteAsync for direct deletion (more efficient for this table)
                                var mappingCount = await context.SteamDepotMappings.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {mappingCount:N0} depot mappings");
                                deletedRows += mappingCount;

                                // Also clear game information from the Steam downloads (since depot mappings are gone).
                                // Only Steam traffic carries a DepotId, and Xbox, Blizzard, Riot and Epic rows keep
                                // their identity in GameName, so wiping them here leaves those games unnamed for good.
                                _logger.LogInformation("Clearing game information from Steam downloads (GameName, GameImageUrl, SteamAppId)");
                                await context.Downloads
                                    .Where(d => d.DepotId != null)
                                    .ExecuteUpdateAsync(s => s
                                        .SetProperty(d => d.GameName, (string?)null)
                                        .SetProperty(d => d.GameImageUrl, (string?)null)
                                        .SetProperty(d => d.SteamAppId, (uint?)null), cancellationToken);
                                _logger.LogInformation("Cleared game information from Steam downloads");

                                await ReportProgressAsync(operationId, true,
                                    Math.Min(currentProgress + progressPerTable, 85.0), OperationStatus.Running,
                                    "signalr.dbReset.clearedDepotMappings",
                                    new Dictionary<string, object?> { ["count"] = mappingCount },
                                    $"Cleared depot mappings ({mappingCount:N0} rows)");
                                break;

                            case "CachedGameDetections":
                                // Direct ExecuteDeleteAsync is deliberate: database reset clears the whole table, not the load/upsert flow GameCacheDetectionDataService owns.
                                var gameDetectionCount = await context.CachedGameDetections.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {gameDetectionCount:N0} cached game detections");
                                deletedRows += gameDetectionCount;

                                await ReportProgressAsync(operationId, true,
                                    Math.Min(currentProgress + progressPerTable, 85.0), OperationStatus.Running,
                                    "signalr.dbReset.clearedGameDetections",
                                    new Dictionary<string, object?> { ["count"] = gameDetectionCount },
                                    $"Cleared cached game detections ({gameDetectionCount:N0} rows)");
                                break;

                            case "UserPreferences":
                                // Use ExecuteDeleteAsync for direct deletion
                                var userPreferencesCount = await context.UserPreferences.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {userPreferencesCount:N0} user preferences");
                                deletedRows += userPreferencesCount;

                                await ReportProgressAsync(operationId, true,
                                    Math.Min(currentProgress + progressPerTable, 85.0), OperationStatus.Running,
                                    "signalr.dbReset.clearedUserPreferences",
                                    new Dictionary<string, object?> { ["count"] = userPreferencesCount },
                                    $"Cleared user preferences ({userPreferencesCount:N0} rows)");

                                // Mark that we need to broadcast preferences reset event after operation completes
                                shouldBroadcastPreferencesReset = true;
                                break;

                            case "UserSessions":
                                // CRITICAL: UserSessions is always processed FIRST (priority 0)
                                // This ends every session before any other table is cleared; the windows are told after the commit.
                                // The platform logouts already ran before the transaction.
                                _logger.LogInformation($"[PRIORITY] Clearing UserSessions table to invalidate all active sessions");
                                // One statement deletes the rows and names them, so the windows are told about exactly the
                                // sessions it ended, a sign-in that landed just before it included.
                                var deletedSessions = await SessionService.DeleteAllSessionRowsAsync(context, cancellationToken);
                                Guid? mainAdminId = await context.UserAccounts
                                    .Where(account => account.IsMainAdmin)
                                    .Select(account => (Guid?)account.Id)
                                    .FirstOrDefaultAsync(cancellationToken);
                                foreach (var cleared in deletedSessions)
                                {
                                    clearedSessions.TryAdd(cleared.Id, new SessionAudience(
                                        cleared.Id,
                                        MainAdminOnly: cleared.AccountId is not null && cleared.AccountId == mainAdminId,
                                        OwnGroup: cleared.SessionType == SessionType.Guest,
                                        UserAccountId: cleared.SessionType == SessionType.User ? cleared.AccountId : null));
                                }
                                var userSessionsCount = deletedSessions.Count;
                                _logger.LogInformation($"Cleared {userSessionsCount:N0} user sessions");
                                deletedRows += userSessionsCount;

                                // CRITICAL: Clear in-memory caches for both guest sessions and device registrations
                                // Without this, the services would still serve cached sessions from memory
                                await ReportProgressAsync(operationId, true,
                                    Math.Min(currentProgress + progressPerTable, 85.0), OperationStatus.Running,
                                    "signalr.dbReset.clearedUserSessions",
                                    new Dictionary<string, object?>
                                    {
                                        ["count"] = userSessionsCount,
                                        ["persistentLoginFailures"] = failedPersistentLogins
                                    },
                                    $"Cleared user sessions ({userSessionsCount:N0} rows)");

                                // The windows are told only after the commit: a cancel or a later table's failure
                                // rolls this delete back, and a window that had signed out would sit on the sign-in
                                // screen with a session that still works.
                                _logger.LogInformation("User sessions deleted. Continuing with the remaining tables...");
                                break;

                            case "Events":
                                // Use ExecuteDeleteAsync for direct deletion
                                var eventsCount = await context.Events.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {eventsCount:N0} events");
                                deletedRows += eventsCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "Events", eventsCount, $"Cleared events ({eventsCount:N0} rows)");
                                break;

                            case CachedCorruptionDetectionsTable:
                            case CachedCorruptionScansTable:
                                if (corruptionEvidenceCleared)
                                {
                                    break;
                                }

                                var (corruptionDetectionCount, corruptionScanCount) =
                                    await DeleteCachedCorruptionEvidenceAsync(context, cancellationToken);
                                corruptionEvidenceCleared = true;
                                _logger.LogInformation(
                                    "Cleared {Candidates:N0} cached corruption candidates and {Scans:N0} scan headers",
                                    corruptionDetectionCount,
                                    corruptionScanCount);
                                deletedRows += corruptionDetectionCount + corruptionScanCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "CorruptionEvidence", corruptionDetectionCount + corruptionScanCount,
                                    $"Cleared corruption detection cache ({corruptionDetectionCount + corruptionScanCount:N0} rows)");
                                break;

                            case "ClientGroups":
                                // Use ExecuteDeleteAsync for direct deletion
                                // Note: ClientGroupMembers will be cascade deleted due to FK constraint
                                var clientGroupsCount = await context.ClientGroups.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {clientGroupsCount:N0} client groups (and associated members via cascade)");
                                deletedRows += clientGroupsCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "ClientGroups", clientGroupsCount,
                                    $"Cleared client groups ({clientGroupsCount:N0} rows)");
                                break;

                            case "PrefillSessions":
                                // Use ExecuteDeleteAsync for direct deletion
                                // Note: PrefillHistoryEntries will be cascade deleted due to FK constraint
                                // A live session's row holds its person's cancel mark, which a reconnect reads back.
                                // Each platform's newest persistent row stays too: a person's Stop that left its
                                // container running is read back from that row at the next start, which removes the container.
                                var prefillSessionsCount = await context.PrefillSessions
                                    .Where(row => row.Status != PrefillSessionStatus.Active
                                        && !(row.IsPersistent && !context.PrefillSessions.Any(newer =>
                                            newer.IsPersistent && newer.Platform == row.Platform && newer.CreatedAtUtc > row.CreatedAtUtc)))
                                    .ExecuteDeleteAsync(cancellationToken);
                                // A live session keeps its row, so its finished history goes on its own: finished runs
                                // take their entries by cascade, and run-less entries go unless a prefill still writes them.
                                // The delete takes exactly the runs read here, so a run that finishes after the read
                                // keeps its row and stays on its card.
                                deletedRunIds.AddRange(await context.PrefillRuns
                                    .Where(run => run.CompletedAtUtc != null)
                                    .Select(run => run.Id)
                                    .ToListAsync(cancellationToken));
                                var finishedRunsCount = await context.PrefillRuns
                                    .Where(run => deletedRunIds.Contains(run.Id))
                                    .ExecuteDeleteAsync(cancellationToken);
                                var runlessEntriesCount = await context.PrefillHistoryEntries
                                    .Where(entry => entry.RunId == null && entry.Status != PrefillHistoryEntryStatus.Running)
                                    .ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {prefillSessionsCount:N0} prefill sessions, {finishedRunsCount:N0} finished runs and {runlessEntriesCount:N0} run-less history entries (and associated history via cascade)");
                                deletedRows += prefillSessionsCount + finishedRunsCount + runlessEntriesCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "PrefillSessions", prefillSessionsCount,
                                    $"Cleared prefill sessions ({prefillSessionsCount:N0} rows)");

                                break;

                            case "PrefillHistoryEntries":
                                // Use ExecuteDeleteAsync for direct deletion
                                var prefillHistoryCount = await context.PrefillHistoryEntries.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {prefillHistoryCount:N0} prefill history entries");
                                deletedRows += prefillHistoryCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "PrefillHistoryEntries", prefillHistoryCount,
                                    $"Cleared prefill history ({prefillHistoryCount:N0} rows)");
                                break;

                            case "BannedPrefillUsers":
                                // Use ExecuteDeleteAsync for direct deletion
                                var bannedUsersCount = await context.BannedPrefillUsers.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {bannedUsersCount:N0} banned prefill users");
                                deletedRows += bannedUsersCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "BannedPrefillUsers", bannedUsersCount,
                                    $"Cleared banned prefill users ({bannedUsersCount:N0} rows)");

                                break;

                            case "CachedServiceDetections":
                                // Direct ExecuteDeleteAsync is deliberate: database reset clears the whole table, not the load/upsert flow GameCacheDetectionDataService owns.
                                var serviceDetectionsCount = await context.CachedServiceDetections.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {serviceDetectionsCount:N0} cached service detections");
                                deletedRows += serviceDetectionsCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "CachedServiceDetections", serviceDetectionsCount,
                                    $"Cleared service detection cache ({serviceDetectionsCount:N0} rows)");
                                break;

                            case "PrefillCachedDepots":
                                // A prefill writes the app row before its depot rows, so its save waits here until the reset
                                // has committed, and no record keeps only one of its two rows.
                                await context.Database.ExecuteSqlRawAsync(
                                    "LOCK TABLE \"PrefillCachedApps\" IN SHARE ROW EXCLUSIVE MODE",
                                    cancellationToken);
                                // Use ExecuteDeleteAsync for direct deletion
                                var prefillCachedDepotsCount = await context.PrefillCachedDepots.ExecuteDeleteAsync(cancellationToken);
                                prefillCachedDepotsCount += await context.PrefillCachedApps
                                    .Where(a => a.Platform == PrefillPlatform.Steam).ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {prefillCachedDepotsCount:N0} prefill cached depots");
                                deletedRows += prefillCachedDepotsCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "PrefillCachedDepots", prefillCachedDepotsCount,
                                    $"Cleared prefill cache status ({prefillCachedDepotsCount:N0} rows)");
                                break;

                            case "PrefillCachedApps":
                                var prefillCachedAppsCount = await context.PrefillCachedApps.ExecuteDeleteAsync(cancellationToken);
                                deletedRows += prefillCachedAppsCount;
                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "PrefillCachedApps", prefillCachedAppsCount,
                                    $"Cleared prefill cached apps ({prefillCachedAppsCount:N0} rows)");
                                break;

                            case "PrefillAddressProbes":
                                var prefillAddressProbesCount = await context.PrefillAddressProbes.ExecuteDeleteAsync(cancellationToken);
                                deletedRows += prefillAddressProbesCount;
                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "PrefillAddressProbes", prefillAddressProbesCount,
                                    $"Cleared prefill address probes ({prefillAddressProbesCount:N0} rows)");
                                break;

                            case "CacheSnapshots":
                                // Use ExecuteDeleteAsync for direct deletion
                                var cacheSnapshotsCount = await context.CacheSnapshots.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {cacheSnapshotsCount:N0} cache snapshots");
                                deletedRows += cacheSnapshotsCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "CacheSnapshots", cacheSnapshotsCount,
                                    $"Cleared cache size history ({cacheSnapshotsCount:N0} rows)");
                                break;

                            case "EvictionScanCheckpoints":
                                var evictionScanCheckpointsCount = await context.EvictionScanCheckpoints
                                    .ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation(
                                    "Cleared {Count:N0} eviction scan checkpoints",
                                    evictionScanCheckpointsCount);
                                deletedRows += evictionScanCheckpointsCount;

                                await ReportClearedTableAsync(
                                    operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "EvictionScanCheckpoints",
                                    evictionScanCheckpointsCount,
                                    $"Cleared eviction scan checkpoints ({evictionScanCheckpointsCount:N0} rows)");
                                break;

                            case "EpicGameMappings":
                                var epicMappingCount = await context.EpicGameMappings.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {epicMappingCount:N0} Epic game mappings");
                                deletedRows += epicMappingCount;

                                _logger.LogInformation("Clearing Epic app ID from Downloads table");
                                await context.Downloads
                                    .Where(d => d.EpicAppId != null)
                                    .ExecuteUpdateAsync(s => s
                                        .SetProperty(d => d.EpicAppId, (string?)null), cancellationToken);
                                _logger.LogInformation("Cleared Epic app ID from all downloads");

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "EpicGameMappings", epicMappingCount,
                                    $"Cleared Epic game mappings ({epicMappingCount:N0} rows) and unmapped all Epic downloads");
                                break;

                            case "EpicCdnPatterns":
                                var epicCdnCount = await context.EpicCdnPatterns.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {epicCdnCount:N0} Epic CDN patterns");
                                deletedRows += epicCdnCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "EpicCdnPatterns", epicCdnCount,
                                    $"Cleared Epic CDN patterns ({epicCdnCount:N0} rows)");
                                break;

                            case "XboxGameMappings":
                                var xboxMappingCount = await context.XboxGameMappings.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {xboxMappingCount:N0} Xbox game mappings");
                                deletedRows += xboxMappingCount;

                                _logger.LogInformation("Clearing Xbox product ID from Downloads table");
                                await context.Downloads
                                    .Where(d => d.XboxAppId != null)
                                    .ExecuteUpdateAsync(s => s
                                        .SetProperty(d => d.XboxAppId, (string?)null), cancellationToken);
                                _logger.LogInformation("Cleared Xbox product ID from all downloads");

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "XboxGameMappings", xboxMappingCount,
                                    $"Cleared Xbox game mappings ({xboxMappingCount:N0} rows) and unmapped all Xbox downloads");
                                break;

                            case "XboxCdnPatterns":
                                var xboxCdnCount = await context.XboxCdnPatterns.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {xboxCdnCount:N0} Xbox CDN patterns");
                                deletedRows += xboxCdnCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "XboxCdnPatterns", xboxCdnCount,
                                    $"Cleared Xbox CDN patterns ({xboxCdnCount:N0} rows)");
                                break;

                            case "CachedDetectionSummaries":
                                var detectionSummaryCount = await context.CachedDetectionSummaries.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {detectionSummaryCount:N0} cached detection summaries");
                                deletedRows += detectionSummaryCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "CachedDetectionSummaries", detectionSummaryCount,
                                    $"Cleared detection summary headers ({detectionSummaryCount:N0} rows)");
                                break;

                            case "GameImages":
                                var gameImageCount = await context.GameImages.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {gameImageCount:N0} cached game images");
                                deletedRows += gameImageCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "GameImages", gameImageCount,
                                    $"Cleared cached game artwork ({gameImageCount:N0} rows)");
                                break;

                            case "IdentityAuditEntries":
                                var identityAuditCount = await context.IdentityAuditEntries.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {identityAuditCount:N0} identity audit entries");
                                deletedRows += identityAuditCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "IdentityAuditEntries", identityAuditCount,
                                    $"Cleared account audit records ({identityAuditCount:N0} rows)");
                                break;

                            case "ScheduleExecutions":
                                var scheduleExecutionsCount = await context.ScheduleExecutions.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {scheduleExecutionsCount:N0} schedule executions");
                                deletedRows += scheduleExecutionsCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "ScheduleExecutions", scheduleExecutionsCount,
                                    $"Cleared schedule run history ({scheduleExecutionsCount:N0} rows)");
                                break;

                            case "ClientGroupMembers":
                                // Clearing ClientGroups first already removed its members by cascade; this
                                // delete covers members cleared without their groups.
                                var clientGroupMembersCount = await context.ClientGroupMembers.ExecuteDeleteAsync(cancellationToken);
                                _logger.LogInformation($"Cleared {clientGroupMembersCount:N0} client group members");
                                deletedRows += clientGroupMembersCount;

                                await ReportClearedTableAsync(operationId,
                                    Math.Min(currentProgress + progressPerTable, 85.0),
                                    "ClientGroupMembers", clientGroupMembersCount,
                                    $"Cleared client group members ({clientGroupMembersCount:N0} rows)");
                                break;
                        }

                        currentProgress += progressPerTable;
                    }

                    // A full wipe reaches the corruption scanner's baseline too. Leaving it behind makes
                    // the next Incremental scan skip every file it considers unchanged, so the Cache tab
                    // stays empty until someone forces a Full scan. The scanner creates these tables with
                    // raw SQL on its first run, so on an install that has never scanned they do not exist
                    // and the wipe still has to succeed.
                    // The three deletes run child-first, so none of them waits on the ON DELETE CASCADE
                    // from structural_namespaces down through structural_runs into structural_file_state.
                    // structural_state_version records the scanner's schema version rather than data, so
                    // it stays, like the migration history.
                    if (fullReset)
                    {
                        var structuralStateExists = await context.Database
                            .SqlQueryRaw<bool>(
                                "SELECT to_regclass('structural_file_state') IS NOT NULL " +
                                "AND to_regclass('structural_runs') IS NOT NULL " +
                                "AND to_regclass('structural_namespaces') IS NOT NULL AS \"Value\"")
                            .SingleAsync(cancellationToken);
                        if (structuralStateExists)
                        {
                            await context.Database.ExecuteSqlRawAsync(
                                "DELETE FROM structural_file_state", cancellationToken);
                            await context.Database.ExecuteSqlRawAsync(
                                "DELETE FROM structural_runs", cancellationToken);
                            var structuralNamespacesDeleted = await context.Database.ExecuteSqlRawAsync(
                                "DELETE FROM structural_namespaces", cancellationToken);
                            _logger.LogInformation(
                                "Cleared {Count:N0} structural corruption baseline namespace(s) and their runs and file state",
                                structuralNamespacesDeleted);
                        }
                    }

                    // Cleared log entries were the evidence behind the current Repeated-MISS scan:
                    // revoke its currentness so it can no longer gate removals, but keep completed
                    // snapshots as view-only history. An explicit corruption-table reset above
                    // already deleted everything, so there is nothing left to demote in that case.
                    if (tablesToClear.Contains("LogEntries") && !corruptionEvidenceCleared)
                    {
                        var demotedScans = await DemoteCachedCorruptionEvidenceAsync(
                            context,
                            cancellationToken,
                            CorruptionDetectionMode.RepeatedMiss);
                        if (demotedScans > 0)
                        {
                            _logger.LogInformation(
                                "Demoted {Scans:N0} current Repeated-MISS corruption scan(s) to history after log clear",
                                demotedScans);
                        }
                    }

                    _logger.LogInformation($"Selective database reset completed successfully. Cleared {tablesToClear.Count} table(s)");

                    // Final cancellation check before committing - don't commit if user canceled. The commit
                    // itself takes no token: a cancel while its answer is out cannot tell whether the server
                    // committed, and a committed delete has to be reported as done.
                    cancellationToken.ThrowIfCancellationRequested();
                    await deleteTransaction.CommitAsync(CancellationToken.None);

                }
                catch
                {
                    // Rollback transaction on any error during deletion
                    _logger.LogWarning("Error during deletion operations, rolling back transaction");
                    await TryRollbackAsync(deleteTransaction);
                    throw;
                }
                finally
                {
                    GameCacheDetectionDataService.DetectionRowWriteLock.Release();
                }
                }); // end deleteStrategy.ExecuteAsync
                deleteCommitted = true;
            }
            finally
            {
                if (prefillCache is not null)
                {
                    await prefillCache.EndResetAsync(deleteCommitted);
                }
            }

            if (tablesToClear.Contains("UserSessions"))
            {
                endedSessions = clearedSessions.Values;
            }

            var logPositionsNotReset = false;
            var prefillMarkingNotReset = false;

            try
            {
                // Delete files only after the delete transaction commits so a canceled or rolled-back
                // reset never removes files whose rows stay in the database.
                if (tablesToClear.Contains("SteamDepotMappings"))
                {
                    var picsJsonPath = Path.Combine(_pathResolver.GetPicsDirectory(), "pics_depot_mappings.json");
                    if (File.Exists(picsJsonPath))
                    {
                        try
                        {
                            File.Delete(picsJsonPath);
                            _logger.LogInformation("Deleted PICS JSON file: {Path}", picsJsonPath);
                        }
                        catch (Exception ex)
                        {
                            notReset.Add(Path.GetFileName(picsJsonPath));
                            _logger.LogWarning(ex, "Failed to delete PICS JSON file: {Path}", picsJsonPath);
                        }
                    }
                }

                if (tablesToClear.Contains("LogEntries") || tablesToClear.Contains("Downloads"))
                {
                    await ReportProgressAsync(
                        operationId,
                        true,
                        90.0,
                        OperationStatus.Running,
                        "signalr.dbReset.cleanup",
                        new Dictionary<string, object?>(),
                        "Cleaning up files...");

                    var dataDirectory = _pathResolver.GetDataDirectory();
                    if (Directory.Exists(dataDirectory))
                    {
                        var filesToDelete = new[] { "position.txt", "performance_data.json", "processing.marker", "rust_progress.json" };
                        foreach (var file in filesToDelete)
                        {
                            var filePath = Path.Combine(dataDirectory, file);
                            if (File.Exists(filePath))
                            {
                                try
                                {
                                    File.Delete(filePath);
                                    _logger.LogInformation($"Deleted file: {file}");
                                }
                                catch (Exception ex)
                                {
                                    notReset.Add(file);
                                    _logger.LogWarning(ex, $"Failed to delete file: {file}");
                                }
                            }
                        }
                    }
                }

                if (tablesToClear.Contains("LogEntries"))
                {
                    try
                    {
                        _stateRepository.ClearLogProcessingPositions();
                    }
                    catch (ServiceUnavailableException ex)
                    {
                        logPositionsNotReset = true;
                        _logger.LogWarning(ex, "Database reset committed, but saved log processing positions could not be reset");
                    }

                    // The import starts again from the first line and brings back rows of runs that
                    // ended long ago, so the next marking pass reads the whole window.
                    try
                    {
                        scope.ServiceProvider.GetRequiredService<PrefillSessionService>().ResetMarkingPass(_stateRepository);
                    }
                    catch (ServiceUnavailableException ex)
                    {
                        prefillMarkingNotReset = true;
                        _logger.LogWarning(ex, "Database reset committed, but prefill marking cursors could not be reset");
                    }
                }
            }
            finally
            {
                // The delete is committed, so the steps below run even when the state file could not be
                // written above: the rows are gone either way, and a deleted guest's prefill would otherwise
                // keep running with no page that can reach it.

                // The open pages refetch on these, so they go out only now: sent before the commit, a refetch
                // reads the rows back, and a cancel or failure rolls the delete back after the pages dropped them.
                if (tablesToClear.Contains("Events"))
                {
                    await _notifications.NotifyAllAsync(SignalREvents.EventsCleared, new
                    {
                        message = "All events have been cleared",
                        timestamp = DateTime.UtcNow
                    });
                }

                // Started under the group write lock, so a group write stored before the delete has started its
                // push first and every window ends on the cleared list.
                if (tablesToClear.Contains("ClientGroups"))
                {
                    await ClientGroupsController._stampedWriteLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.ClientGroupsCleared, new
                        {
                            message = "All client groups have been cleared",
                            timestamp = DateTime.UtcNow
                        }));
                    }
                    finally
                    {
                        ClientGroupsController._stampedWriteLock.Release();
                    }
                }

                // Open game pickers are holding the cached app ids these tables produced.
                if (tablesToClear.Contains("PrefillCachedDepots") || tablesToClear.Contains("PrefillCachedApps"))
                {
                    await _notifications.NotifyAllAsync(SignalREvents.PrefillCacheChanged);
                }

                // Banner routes read from the image service's memory cache, so evict it only after the delete commits.
                if (tablesToClear.Contains("GameImages"))
                {
                    scope.ServiceProvider.GetRequiredService<IImageCacheService>().EvictMemoryCache();
                }

                // The rows and positions are settled and nothing below touches them, so the import resumes
                // before the waits on run sweeps and container kills; the using declaration still releases
                // the lock on every early exit.
                if (logLock is not null)
                {
                    await logLock.DisposeAsync();
                    logLockNotified = true;
                    await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
                }

                // Live sessions also hold their finished runs in memory. This waits for each session's run
                // sweep, so it runs after the commit: inside the delete transaction a sweep could be waiting on it.
                if (tablesToClear.Contains("PrefillSessions"))
                {
                    foreach (var daemon in PrefillDaemonServiceBase.ResolveAllDaemons(scope.ServiceProvider))
                    {
                        // The delete is committed, so this wait does not take the reset's token: a cancel here
                        // would report a reset whose tables are already empty as canceled.
                        await daemon.ForgetFinishedRunsAsync(deletedRunIds);
                    }
                }

                // No page can reach the prefill of a deleted session, so it stops with it, as when a new API key
                // clears every session. After the commit, so a prefill start still finishing for one of these
                // sessions finds it gone and ends itself, and a reset that rolls back cancels no guest's start. The
                // delete is committed, so the stop does not take the reset's token.
                List<Guid> clearedGuestIds = clearedSessions.Where(cleared => cleared.Value.OwnGroup).Select(cleared => cleared.Key).ToList();
                foreach (var guestId in clearedGuestIds)
                    PrefillDaemonServiceBase.GuestGate.EnterStop(guestId);
                try
                {
                    var daemons = PrefillDaemonServiceBase.ResolveAllDaemons(scope.ServiceProvider).ToArray();
                    var stops = await Task.WhenAll(clearedSessions.Keys.Select(sessionId => PrefillDaemonServiceBase.TerminateGuestSessionsAsync(daemons,
                        sessionId, "User sessions reset", PrefillDaemonServiceBase.AccessEndedReasonKey, sessionId.ToString())));
                    foreach (var (sessionId, stopped) in clearedSessions.Keys.Zip(stops))
                    {
                        if (!stopped.Success)
                            _logger.LogWarning("Session {SessionId} was deleted by the reset, but prefill cleanup is incomplete: {FailedSessions} sessions and {PendingStarts} starts remain",
                                sessionId, stopped.FailedSessions, stopped.PendingStarts);
                    }
                }
                finally
                {
                    foreach (var guestId in clearedGuestIds)
                        PrefillDaemonServiceBase.GuestGate.ExitStop(guestId);
                }

                // Broadcast preference reset event AFTER all database operations complete, under the preference
                // lock, so a save stored before the delete has started its push first.
                if (shouldBroadcastPreferencesReset)
                {
                    _logger.LogInformation("Broadcasting UserPreferencesReset event to all clients");
                    await UserPreferencesController.PreferencesWriteLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.UserPreferencesReset, new
                        {
                            message = "User preferences have been reset to defaults",
                            timestamp = DateTime.UtcNow
                        }));
                    }
                    finally
                    {
                        UserPreferencesController.PreferencesWriteLock.Release();
                    }
                }
            }

            // Publish the success terminal only after the execution-strategy callback returned, so a
            // failure inside it is never reported as a completed reset.
            terminalOutcome = OperationStatus.Completed;
            await ReportProgressAsync(
                operationId,
                false,
                100.0,
                OperationStatus.Completed,
                "signalr.dbReset.complete",
                new Dictionary<string, object?> { ["persistentLoginFailures"] = failedPersistentLogins },
                failedPersistentLogins.Count == 0
                    ? $"Successfully cleared {tablesToClear.Count} table(s): {string.Join(", ", tablesToClear)}"
                    : $"Cleared {tablesToClear.Count} table(s): {string.Join(", ", tablesToClear)}. Prefill login still active for: {string.Join(", ", failedPersistentLogins)}",
                tablesCleared: tablesToClear.Count,
                totalTables: tablesToClear.Count);

            // The tables were cleared; each sign-in or file it could not reset makes the reset amber.
            // A retry starts the file list again, so a file is named once.
            if (signInsNotReset.Count > 0)
            {
                _operationTracker.SetWarning(operationId, new RunWarning(
                    "common.notifications.warnings.signInsNotReset",
                    new Dictionary<string, object?> { ["platforms"] = string.Join(", ", signInsNotReset) }));
            }

            if (failedPersistentLogins.Count > 0)
            {
                _operationTracker.SetWarning(operationId, new RunWarning(
                    "common.notifications.warnings.prefillSignInsNotReset",
                    new Dictionary<string, object?> { ["platforms"] = string.Join(", ", failedPersistentLogins) }));
            }

            if (notReset.Count > 0)
            {
                _operationTracker.SetWarning(operationId, new RunWarning(
                    "common.notifications.warnings.resetLeftovers",
                    new Dictionary<string, object?> { ["items"] = string.Join(", ", notReset) }));
            }

            if (logPositionsNotReset)
            {
                _operationTracker.SetWarning(operationId, new RunWarning(
                    "common.notifications.warnings.logPositionsNotReset",
                    new Dictionary<string, object?>()));
            }

            if (prefillMarkingNotReset)
            {
                _operationTracker.SetWarning(operationId, new RunWarning(
                    "common.notifications.warnings.prefillMarkingNotReset",
                    new Dictionary<string, object?>()));
            }

            _operationTracker.CompleteOperation(operationId, success: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            terminalOutcome = OperationStatus.Canceled;
            _logger.LogInformation("Database reset operation {OperationId} was canceled", operationId);

            var current = Volatile.Read(ref _currentResetProgress);
            await ReportProgressAsync(
                operationId,
                false,
                current?.Snapshot.PercentComplete ?? 0,
                OperationStatus.Canceled,
                "signalr.dbReset.canceled",
                new Dictionary<string, object?>(),
                "Database reset was canceled");

            WarnAboutClearedSignIns(operationId, clearedSignIns, clearedPrefillSignIns);
            _operationTracker.CompleteOperation(operationId, success: false, canceled: true);
        }
        catch (Exception ex)
        {
            terminalOutcome = OperationStatus.Failed;
            _logger.LogError(ex, "Error during selective database reset");

            // A held lock is a known reason with its own line in every language; any other failure
            // carries the exception text.
            var busy = ex is LockBusyException;
            var failureKey = busy ? "signalr.dbReset.writeBusy" : "signalr.dbReset.failed";
            var failureContext = busy
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?> { ["errorDetail"] = ex.Message };

            var current = Volatile.Read(ref _currentResetProgress);
            await ReportProgressAsync(
                operationId,
                false,
                current?.Snapshot.PercentComplete ?? 0,
                OperationStatus.Failed,
                failureKey,
                failureContext,
                $"Database reset failed: {ex.Message}",
                resetTables: resetTables);

            WarnAboutClearedSignIns(operationId, clearedSignIns, clearedPrefillSignIns);
            _operationTracker.CompleteOperation(operationId, success: false, error: failureKey,
                onCompleting: operation => operation.FailureReason = new RunWarning(
                    failureKey,
                    new Dictionary<string, object?>(failureContext)));
        }
        finally
        {
            if (logLockHeld && !logLockNotified)
            {
                await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
            }

            ReleaseResetOperation(operationId);

            _logger.LogInformation("Reset operation {OperationId} ended with {Outcome}", operationId, terminalOutcome);

            // Once the delete is committed the sessions are gone however the reset ends, so every ending tells
            // the windows. With sign-in on, each window whose session this event names signs out, and each
            // deleted session's open windows lose their connection and their presence, as when every session is
            // cleared for a new API key. After the terminal report, because the window that started the reset
            // holds one of these sessions and would otherwise miss its ending. Each window hears only of the sessions
            // it may see: a guest of its own, each user-role account of its own, an account holder of all but the main administrator's.
            if (endedSessions is not null)
            {
                _logger.LogInformation("Telling the open windows which sessions the reset ended");
                await SendEndedAsync(DownloadHub.MainAdminGroup, endedSessions);
                await SendEndedAsync(DownloadHub.OtherAdminGroup, endedSessions.Where(session => !session.MainAdminOnly));
                foreach (IGrouping<Guid, SessionAudience> account in endedSessions
                    .Where(session => session.UserAccountId is not null)
                    .GroupBy(session => session.UserAccountId!.Value))
                {
                    await SendEndedAsync(DownloadHub.AccountGroup(account.Key), account);
                }
                foreach (SessionAudience guest in endedSessions.Where(session => session.OwnGroup))
                {
                    await SendEndedAsync(DownloadHub.SessionGroup(guest.SessionId), [guest]);
                }

                Task SendEndedAsync(string group, IEnumerable<SessionAudience> named)
                    => _notifications.NotifyGroupAsync(group, SignalREvents.UserSessionsCleared, new
                    {
                        stageKey = "signalr.dbReset.sessionsCleared.logout",
                        context = new Dictionary<string, object?>(),
                        clearCookies = true, // Signal frontend to clear all auth cookies
                        sessionIds = named.Select(session => session.SessionId.ToString()).ToList(),
                        timestamp = DateTime.UtcNow
                    });

                var connections = scope.ServiceProvider.GetService<ConnectionTrackingService>();
                var activity = scope.ServiceProvider.GetService<IActivityRegistry>();
                foreach (Guid sessionId in endedSessions.Select(session => session.SessionId))
                {
                    connections?.DisconnectSession(sessionId);
                    if (activity is not null)
                        await activity.ReportAsync(ActivityDomains.UserSession, sessionId.ToString(), ActivityAspects.Present, false);
                }
            }
        }
    }

    /// <summary>
    /// Names on the card of an unfinished reset the sign-ins it had already cleared. A rollback brings the
    /// rows back, never these logins.
    /// </summary>
    private void WarnAboutClearedSignIns(Guid operationId, List<string> signIns, List<string> prefillSignIns)
    {
        if (signIns.Count > 0)
        {
            _operationTracker.SetWarning(operationId, new RunWarning(
                "common.notifications.warnings.signInsCleared",
                new Dictionary<string, object?> { ["platforms"] = string.Join(", ", signIns) }));
        }

        if (prefillSignIns.Count > 0)
        {
            _operationTracker.SetWarning(operationId, new RunWarning(
                "common.notifications.warnings.prefillSignInsCleared",
                new Dictionary<string, object?> { ["platforms"] = string.Join(", ", prefillSignIns) }));
        }
    }

    /// <summary>
    /// Drops the operation's tracking state so the next reset can start.
    /// </summary>
    private void ReleaseResetOperation(Guid operationId)
    {
        _activeResetOperations.TryRemove(operationId, out _);
        if (_currentResetOperationId == operationId)
        {
            _currentResetOperationId = null;
        }

        var progress = Volatile.Read(ref _currentResetProgress);
        if (progress?.OperationId == operationId)
        {
            Volatile.Write(ref _currentResetProgress, null);
        }
    }

    private Task ReportClearedTableAsync(
        Guid operationId,
        double percentComplete,
        string tableName,
        int count,
        string message) =>
        ReportProgressAsync(
            operationId,
            true,
            percentComplete,
            OperationStatus.Running,
            "signalr.dbReset.clearedTable",
            new Dictionary<string, object?>
            {
                ["tableName"] = tableName,
                ["count"] = count
            },
            message);

    private async Task ReportProgressAsync(
        Guid operationId,
        bool isProcessing,
        double percentComplete,
        OperationStatus status,
        string stageKey,
        IReadOnlyDictionary<string, object?> context,
        string message,
        int? tablesCleared = null,
        int? totalTables = null,
        int? filesDeleted = null,
        IReadOnlyList<string>? resetTables = null)
    {
        var snapshot = OperationProgressSnapshot.Create(
            stageKey,
            percentComplete,
            context,
            Interlocked.Increment(ref _resetProgressRevision));
        var progress = new ResetProgressInfo(
            operationId,
            isProcessing,
            status,
            message,
            snapshot,
            tablesCleared,
            totalTables,
            filesDeleted);
        var accepted = false;
        _operationTracker.UpdateProgress(operationId, snapshot.PercentComplete, snapshot.StageKey, _ =>
        {
            Volatile.Write(ref _currentResetProgress, progress);
            accepted = true;
        });
        if (!accepted)
        {
            return;
        }

        Func<Task> send = () => _notifications.NotifyAllAsync(
            SignalREvents.DatabaseResetProgress,
            new DatabaseResetProgress(
                OperationId: operationId,
                IsProcessing: isProcessing,
                PercentComplete: snapshot.PercentComplete,
                Status: status,
                StageKey: snapshot.StageKey,
                Message: message,
                TablesCleared: tablesCleared,
                TotalTables: totalTables,
                FilesDeleted: filesDeleted,
                Timestamp: DateTime.UtcNow,
                Context: snapshot.Context,
                ResetTables: resetTables));

        if (isProcessing)
        {
            await _resetProgressEmitGate.EmitAsync(snapshot.StageKey, snapshot.Revision, async () =>
            {
                // A held report goes out up to one interval later, and a force stop can end the run from outside in
                // between. The gate outlives a reset, so the check reads this report's own run.
                if (_operationTracker.GetOperation(operationId) is not { CompletedFlag: 0 } run
                    || run.Status.IsTerminal())
                {
                    return;
                }

                await send();
            });
            return;
        }

        // The held report goes out before the reset's ending.
        await _resetProgressEmitGate.FlushAsync();
        await send();
    }

    /// <summary>
    /// Validates reset-table input and expands an explicit corruption-table selection to the
    /// candidate/header pair (the rows are only meaningful together), and a game or service
    /// detection selection to its summary header, which would otherwise keep reporting a last
    /// detection time for detections that are gone. Log entries and downloads go together too: with
    /// one of them kept, reading the logs again counts every byte twice or builds no download at all.
    /// Clearing log entries no
    /// longer deletes corruption snapshots: retained scans are view-only history, so a log
    /// clear merely demotes the current Repeated-MISS scan after the table loop.
    /// </summary>
    internal static List<string> ResolveResetTables(IEnumerable<string> tableNames)
    {
        var tables = tableNames
            .Where(_validResetTables.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (tables.Contains(CachedCorruptionDetectionsTable, StringComparer.Ordinal) ||
            tables.Contains(CachedCorruptionScansTable, StringComparer.Ordinal))
        {
            if (!tables.Contains(CachedCorruptionDetectionsTable, StringComparer.Ordinal))
            {
                tables.Add(CachedCorruptionDetectionsTable);
            }

            if (!tables.Contains(CachedCorruptionScansTable, StringComparer.Ordinal))
            {
                tables.Add(CachedCorruptionScansTable);
            }
        }

        if (tables.Contains("CachedGameDetections", StringComparer.Ordinal) ||
            tables.Contains("CachedServiceDetections", StringComparer.Ordinal))
        {
            if (!tables.Contains("CachedDetectionSummaries", StringComparer.Ordinal))
            {
                tables.Add("CachedDetectionSummaries");
            }
        }

        if (tables.Contains("LogEntries", StringComparer.Ordinal) ||
            tables.Contains("Downloads", StringComparer.Ordinal))
        {
            if (!tables.Contains("LogEntries", StringComparer.Ordinal))
            {
                tables.Add("LogEntries");
            }

            if (!tables.Contains("Downloads", StringComparer.Ordinal))
            {
                tables.Add("Downloads");
            }
        }

        return tables;
    }

    /// <summary>
    /// Builds the full-wipe table list from the mapped model. That list is not the last word:
    /// <c>DoResetAsync</c> intersects it with <c>_validResetTables</c> and empties each survivor
    /// through the table switch, so a newly mapped entity that is not added to both is dropped from
    /// the wipe silently. Adding a <c>DbSet</c> is therefore three edits, not one. The Rust-owned
    /// structural tables are not mapped entities and never appear here.
    /// </summary>
    internal static List<string> ResolveFullResetTables(AppDbContext context)
    {
        return context.Model.GetEntityTypes()
            .Select(entityType => entityType.GetTableName())
            .Where(tableName => !string.IsNullOrEmpty(tableName) && !_fullResetExcludedTables.Contains(tableName))
            .Select(tableName => tableName!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Rolls a transaction back after one of its steps failed, without hiding why it failed. A commit the server
    /// refused has already ended the transaction, and a dropped connection cannot roll back either; then the
    /// rollback's own error is dropped so the caller rethrows the step's error, which the log, the run's card and
    /// a retrying execution strategy all need.
    /// </summary>
    internal static async Task TryRollbackAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception rollbackError) when (rollbackError is InvalidOperationException or DbException)
        {
            // The server already ended the transaction with the error the caller rethrows.
        }
    }

    /// <summary>
    /// Returns the row count used by selective-reset progress. Kept as an internal seam so every
    /// allowlisted table, including the corruption scan header, has direct relational-provider
    /// coverage.
    /// </summary>
    internal static async Task<int> CountResetTableRowsAsync(
        AppDbContext context,
        string tableName,
        CancellationToken cancellationToken)
    {
        return tableName switch
        {
            "LogEntries" => await context.LogEntries.CountAsync(cancellationToken),
            "Downloads" => await context.Downloads.CountAsync(cancellationToken),
            "SteamDepotMappings" => await context.SteamDepotMappings.CountAsync(cancellationToken),
            "CachedGameDetections" => await context.CachedGameDetections.CountAsync(cancellationToken),
            "CachedServiceDetections" => await context.CachedServiceDetections.CountAsync(cancellationToken),
            "CachedDetectionSummaries" => await context.CachedDetectionSummaries.CountAsync(cancellationToken),
            CachedCorruptionDetectionsTable => await context.CachedCorruptionDetections.CountAsync(cancellationToken),
            CachedCorruptionScansTable => await context.CachedCorruptionScans.CountAsync(cancellationToken),
            "ClientGroups" => await context.ClientGroups.CountAsync(cancellationToken),
            "ClientGroupMembers" => await context.ClientGroupMembers.CountAsync(cancellationToken),
            "UserSessions" => await context.UserSessions.CountAsync(cancellationToken),
            "UserPreferences" => await context.UserPreferences.CountAsync(cancellationToken),
            "IdentityAuditEntries" => await context.IdentityAuditEntries.CountAsync(cancellationToken),
            "ScheduleExecutions" => await context.ScheduleExecutions.CountAsync(cancellationToken),
            "Events" => await context.Events.CountAsync(cancellationToken),
            "PrefillSessions" => await context.PrefillSessions.CountAsync(cancellationToken),
            "PrefillHistoryEntries" => await context.PrefillHistoryEntries.CountAsync(cancellationToken),
            "PrefillCachedDepots" => await context.PrefillCachedDepots.CountAsync(cancellationToken),
            "PrefillCachedApps" => await context.PrefillCachedApps.CountAsync(cancellationToken),
            "PrefillAddressProbes" => await context.PrefillAddressProbes.CountAsync(cancellationToken),
            "BannedPrefillUsers" => await context.BannedPrefillUsers.CountAsync(cancellationToken),
            "CacheSnapshots" => await context.CacheSnapshots.CountAsync(cancellationToken),
            "EvictionScanCheckpoints" => await context.EvictionScanCheckpoints.CountAsync(cancellationToken),
            "EpicGameMappings" => await context.EpicGameMappings.CountAsync(cancellationToken),
            "EpicCdnPatterns" => await context.EpicCdnPatterns.CountAsync(cancellationToken),
            "XboxGameMappings" => await context.XboxGameMappings.CountAsync(cancellationToken),
            "XboxCdnPatterns" => await context.XboxCdnPatterns.CountAsync(cancellationToken),
            "GameImages" => await context.GameImages.CountAsync(cancellationToken),
            _ => 0
        };
    }

    /// <summary>
    /// Revokes currentness on stored corruption scans after cache or log evidence changed,
    /// optionally scoped to one detection method. Completed snapshots and their candidate rows
    /// are retained: history is view-only (it can never authorize a removal), so demotion keeps
    /// the reference trail while <c>GetDetectionAsync</c>/removal gates stop honoring the scan.
    /// The single UPDATE is atomic, so failure or cancellation retains the prior current scan.
    /// </summary>
    internal static async Task<int> DemoteCachedCorruptionEvidenceAsync(
        AppDbContext context,
        CancellationToken cancellationToken,
        CorruptionDetectionMode? detectionMode = null)
    {
        var currentScans = context.CachedCorruptionScans.Where(scan => scan.IsCurrent);
        if (detectionMode is { } mode)
        {
            currentScans = currentScans.Where(scan => scan.DetectionMode == mode);
        }

        return await currentScans.ExecuteUpdateAsync(
            setters => setters.SetProperty(scan => scan.IsCurrent, false),
            cancellationToken);
    }

    /// <summary>
    /// Deletes all current and historical corruption snapshots in FK-safe order. The caller owns the
    /// transaction so this composes with the reset's other deletes.
    /// </summary>
    internal static async Task<(int Candidates, int Scans)> DeleteCachedCorruptionEvidenceAsync(
        AppDbContext context,
        CancellationToken cancellationToken)
    {
        var candidates = await context.CachedCorruptionDetections.ExecuteDeleteAsync(cancellationToken);
        var scans = await context.CachedCorruptionScans.ExecuteDeleteAsync(cancellationToken);
        return (candidates, scans);
    }

}
