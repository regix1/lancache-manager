// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Upgrades download history written by older versions. The duplicate-check index gains the byte
/// range key, and the per-pass rows for one download merge into one row. The operation enters through
/// the existing queue as a visible global operation. An empty plan table marks completion. Every
/// transaction uses the database execution strategy, and each batch locks Downloads and LogEntries in
/// that order so writers outside the conflict checker wait for the batch in flight.
/// </summary>
public sealed class DownloadHistoryUpgradeService : BackgroundService
{
    internal const string OperationName = "Upgrading download history";
    internal const string IndexingStageKey = "signalr.downloadHistoryUpgrade.indexing";
    internal const string MergingStageKey = "signalr.downloadHistoryUpgrade.merging";

    private readonly IDbContextFactory<AppDbContext> _contexts;
    private readonly ISignalRNotificationService _notifications;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly IOperationWaitlist _operationQueue;
    private readonly OperationStateService _operationStateService;
    private readonly Task _startupCleanupFinished;
    private readonly ILogger<DownloadHistoryUpgradeService> _logger;
    private readonly IOperationConflictChecker _conflictChecker;
    private CancellationToken _stoppingToken;
    private int _requested;
    private int _replanRequested;
    private Guid? _lastFailedOperationId;

    internal Task StartupRequest { get; private set; } = Task.CompletedTask;
    internal Task? LastRun { get; private set; }

    public DownloadHistoryUpgradeService(
        IDbContextFactory<AppDbContext> contexts,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker,
        IOperationWaitlist operationQueue,
        OperationStateService operationStateService,
        DownloadCleanupService downloadCleanup,
        ILogger<DownloadHistoryUpgradeService> logger,
        IOperationConflictChecker conflictChecker)
        : this(
            contexts,
            notifications,
            operationTracker,
            operationQueue,
            operationStateService,
            downloadCleanup.StartupCleanupFinished,
            logger,
            conflictChecker)
    {
    }

    internal DownloadHistoryUpgradeService(
        IDbContextFactory<AppDbContext> contexts,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker,
        IOperationWaitlist operationQueue,
        OperationStateService operationStateService,
        Task startupCleanupFinished,
        ILogger<DownloadHistoryUpgradeService> logger,
        IOperationConflictChecker conflictChecker)
    {
        _contexts = contexts;
        _notifications = notifications;
        _operationTracker = operationTracker;
        _operationQueue = operationQueue;
        _operationStateService = operationStateService;
        _startupCleanupFinished = startupCleanupFinished;
        _logger = logger;
        _conflictChecker = conflictChecker;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _operationTracker.OperationTerminal += OnOperationTerminal;
        StartupRequest = Task.Run(RequestRunAsync, stoppingToken);

        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        _operationTracker.OperationTerminal -= OnOperationTerminal;
        base.Dispose();
    }

    internal async Task RequestRunAsync()
    {
        if (Interlocked.CompareExchange(ref _requested, 1, 0) != 0)
        {
            return;
        }

        bool readsPlan = false;
        try
        {
            // _startupCleanupFinished is a shared startup task that takes no token.
            await _startupCleanupFinished.WaitAsync(_stoppingToken);
            readsPlan = Volatile.Read(ref _replanRequested) == 0;
            if (readsPlan && !await NeedsWorkAsync(_stoppingToken))
            {
                // A full fence, so the flag read below sees a replan set by a request that lost the exchange above.
                Interlocked.Exchange(ref _requested, 0);
                if (Volatile.Read(ref _replanRequested) == 1
                    && !_stoppingToken.IsCancellationRequested)
                {
                    _ = RequestRunAsync();
                }
                return;
            }

            await _operationQueue.EnqueueAsync(
                OperationType.DownloadHistoryUpgrade,
                ConflictScope.Bulk(),
                OperationName,
                StartUpgradeAsync,
                OperationRequestKey.Plain,
                reportRefusal: false,
                notice: null,
                target: null,
                _stoppingToken);
        }
        catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
        {
            Volatile.Write(ref _requested, 0);
            _logger.LogInformation("Download history upgrade request stopped during shutdown");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not request the download history upgrade");
            Interlocked.Exchange(ref _requested, 0);
            // An import that ended during the failed read set the flag and lost the exchange above.
            if (readsPlan && Volatile.Read(ref _replanRequested) == 1
                && !_stoppingToken.IsCancellationRequested)
            {
                _ = RequestRunAsync();
            }
        }
    }

    // The flag is set before the request, so a request that loses to one still reading the plan is asked again by it.
    internal Task RequestReplanAsync()
    {
        Interlocked.Exchange(ref _replanRequested, 1);
        return RequestRunAsync();
    }

    private Task<Guid?> StartUpgradeAsync()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken);
        var operationId = _operationTracker.RegisterOperation(
            OperationType.DownloadHistoryUpgrade,
            OperationName,
            cts);
        var replan = Interlocked.Exchange(ref _replanRequested, 0) == 1;
        // The upgrade is global: a force stop ends its card at once while its last batch may still be writing, and
        // the hold keeps every job out until the run's own code ends.
        var hold = _conflictChecker.HoldRun(OperationType.DownloadHistoryUpgrade, [ConflictScope.Bulk()], () => operationId);
        LastRun = Task.Run(() => RunUpgradeAsync(operationId, replan, hold, cts.Token));
        return Task.FromResult<Guid?>(operationId);
    }

    private async Task RunUpgradeAsync(Guid operationId, bool replan, IDisposable hold, CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(operationId, DownloadHistoryUpgradeSql.BatchSize, replan, cancellationToken);
            _operationTracker.CompleteOperation(operationId, success: true);
            CloseLastFailure();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _operationTracker.CompleteOperation(operationId, success: false, canceled: true);
            _logger.LogInformation(
                "Download history upgrade stopped; the remaining rows merge at the next start");
        }
        catch (Exception ex)
        {
            var reason = await FailureMessageAsync(ex);
            _logger.LogError(ex, "Download history upgrade stopped ({StageKey}); it tries again at the next start", reason.StageKey);
            CloseLastFailure();
            _operationTracker.CompleteOperation(operationId, success: false, error: reason.StageKey,
                onCompleting: operation => operation.FailureReason = reason);
            _lastFailedOperationId = operationId;
        }
        finally
        {
            Interlocked.Exchange(ref _requested, 0);
            // Before the replan request below, which is a new run and would otherwise wait on this one's hold.
            hold.Dispose();
            if (Volatile.Read(ref _replanRequested) == 1 && !_stoppingToken.IsCancellationRequested)
            {
                _ = RequestRunAsync();
            }
        }
    }

    internal async Task<int> RunAsync(
        Guid operationId,
        int batchSize,
        bool replan,
        CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _contexts.CreateDbContextAsync(cancellationToken);
        _operationTracker.UpdateProgress(operationId, 0, IndexingStageKey);
        _operationTracker.RefreshRun(operationId);

        var indexState = await context.Database
            .SqlQueryRaw<string>(DownloadHistoryUpgradeSql.DuplicateCheckIndexState)
            .SingleAsync(cancellationToken);
        if (indexState == "rebuild")
        {
            context.Database.SetCommandTimeout(0);
            var terminated = await context.Database
                .SqlQueryRaw<int>(DownloadHistoryUpgradeSql.TerminateOrphanIndexBuilds)
                .SingleAsync(cancellationToken);
            if (terminated > 0)
            {
                _logger.LogWarning(
                    "Stopped {Count} orphaned LogEntries index builds before the download history upgrade",
                    terminated);
            }

            var stopwatch = Stopwatch.StartNew();
            await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                await context.Database.ExecuteSqlRawAsync(
                    DownloadHistoryUpgradeSql.DropMd5IndexIfExists,
                    cancellationToken);
                await context.Database.ExecuteSqlRawAsync(
                    DownloadHistoryUpgradeSql.CreateMd5Index,
                    cancellationToken);
                await context.Database.ExecuteSqlRawAsync(
                    DownloadHistoryUpgradeSql.DropOldIndexIfExists,
                    cancellationToken);
                await context.Database.ExecuteSqlRawAsync(
                    DownloadHistoryUpgradeSql.RenameMd5Index,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });
            stopwatch.Stop();

            // The transaction commits the entire swap or leaves the old index intact. A restart
            // after any failure therefore begins the same swap from the same valid state.
            _logger.LogInformation(
                "Download duplicate-check index rebuilt in {ElapsedMs} ms",
                stopwatch.ElapsedMilliseconds);
        }

        _operationTracker.UpdateProgress(operationId, 5, MergingStageKey);
        context.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));

        var batches = 0;
        var mergeCommitAttempted = false;
        bool logLockHeld = false;
        try
        {
            var replanned = replan;
            if (replan)
            {
                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    await context.Database.ExecuteSqlRawAsync(DownloadHistoryUpgradeSql.DropPlan, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                });
            }

            while (true)
            {
                if (!await PlanExistsAsync(context, cancellationToken))
                {
                    await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                    {
                        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                        if (!await PlanExistsAsync(context, cancellationToken))
                        {
                            await context.Database.ExecuteSqlRawAsync(
                                DownloadHistoryUpgradeSql.CreatePlan,
                                cancellationToken);
                        }
                        await transaction.CommitAsync(cancellationToken);
                    });
                }

                var total = await context.Database
                    .SqlQueryRaw<long>(DownloadHistoryUpgradeSql.RemainingPlanRows)
                    .SingleAsync(cancellationToken);
                _logger.LogInformation(
                    "Download history upgrade planned {Count} rows for merging",
                    total);

                long skipped = 0;
                var planBatches = 0;
                while (!await context.Database
                    .SqlQueryRaw<bool>(DownloadHistoryUpgradeSql.PlanIsEmpty)
                    .SingleAsync(cancellationToken))
                {
                    long batchSkipped = 0;
                    // One batch at a time pauses the log import, so the dashboard catches up between
                    // batches. The lock wraps the retried transaction and is taken before its table
                    // locks, which an import that writes rows would otherwise deadlock with.
                    await using (await _operationStateService.LockLogFilesAsync(
                        operationId,
                        OperationType.DownloadHistoryUpgrade,
                        LogFileLockKind.Rows,
                        cancellationToken))
                    {
                        logLockHeld = true;
                        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                        {
                            batchSkipped = 0;
                            await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);

                            // The global slot excludes waiting writers. Stale-row cleanup, scheduled resolvers,
                            // PICS apply, orphan removal, eviction reset, and a live
                            // pass admitted immediately before registration still need the ordered locks.
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"Downloads\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                            await context.Database.ExecuteSqlRawAsync(
                                "LOCK TABLE \"LogEntries\" IN SHARE ROW EXCLUSIVE MODE",
                                cancellationToken);
                            await context.Database.ExecuteSqlRawAsync(
                                DownloadHistoryUpgradeSql.PrepareBatch,
                                new[] { new NpgsqlParameter("batchSize", batchSize) },
                                cancellationToken);
                            batchSkipped = await context.Database
                                .SqlQueryRaw<long>(DownloadHistoryUpgradeSql.SkippedInBatch)
                                .SingleAsync(cancellationToken);
                            await context.Database.ExecuteSqlRawAsync(
                                DownloadHistoryUpgradeSql.FoldBatch,
                                cancellationToken);
                            mergeCommitAttempted = true;
                            await transaction.CommitAsync(cancellationToken);
                        });
                    }

                    skipped += batchSkipped;
                    batches++;
                    planBatches++;
                    var percent = 5 + 95.0
                        * Math.Min(total, (long)batches * batchSize)
                        / Math.Max(total, 1);
                    _operationTracker.UpdateProgress(operationId, percent, MergingStageKey);
                    _operationTracker.RefreshRun(operationId);

                    if (planBatches % 20 == 0)
                    {
                        _logger.LogInformation(
                            "Download history upgrade applied {Batches} batches in the current plan",
                            planBatches);
                    }
                }

                _logger.LogInformation(
                    "Download history upgrade finished a plan with {Batches} batches and {Skipped} skipped rows",
                    planBatches,
                    skipped);

                if (skipped == 0 || replanned)
                {
                    // Rows still skipped after the one re-plan stay as they were; the card counts them.
                    if (skipped > 0)
                    {
                        _operationTracker.SetWarning(operationId, new RunWarning(
                            "common.notifications.warnings.historyRowsNotMerged",
                            new Dictionary<string, object?> { ["rowCount"] = skipped }));
                    }
                    break;
                }

                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    if (await context.Database
                        .SqlQueryRaw<bool>(DownloadHistoryUpgradeSql.PlanIsEmpty)
                        .SingleAsync(cancellationToken))
                    {
                        await context.Database.ExecuteSqlRawAsync(
                            DownloadHistoryUpgradeSql.DropPlan,
                            cancellationToken);
                    }
                    await transaction.CommitAsync(cancellationToken);
                });
                replanned = true;
            }
        }
        finally
        {
            if (mergeCommitAttempted)
            {
                await _notifications.NotifyAllAsync(
                    SignalREvents.DownloadsRefresh,
                    new { source = "download-history-merge" });
                await _notifications.NotifyAllAsync(
                    SignalREvents.DownloadHistoryMergeComplete,
                    new { batches });
            }
            if (logLockHeld)
            {
                await _notifications.NotifyAllAsync(SignalREvents.ServiceCountsChanged);
            }
        }

        return batches;
    }

    private async Task<bool> NeedsWorkAsync(CancellationToken cancellationToken)
    {
        await using AppDbContext context = await _contexts.CreateDbContextAsync(cancellationToken);
        var indexState = await context.Database
            .SqlQueryRaw<string>(DownloadHistoryUpgradeSql.DuplicateCheckIndexState)
            .SingleAsync(cancellationToken);
        if (indexState == "rebuild" || !await PlanExistsAsync(context, cancellationToken))
        {
            return true;
        }

        return !await context.Database
            .SqlQueryRaw<bool>(DownloadHistoryUpgradeSql.PlanIsEmpty)
            .SingleAsync(cancellationToken);
    }

    private static Task<bool> PlanExistsAsync(AppDbContext context, CancellationToken cancellationToken) =>
        context.Database
            .SqlQueryRaw<bool>(DownloadHistoryUpgradeSql.PlanExists)
            .SingleAsync(cancellationToken);

    // The failure's key words the sentence; its values are the bare error and, when known, the rows still waiting.
    private async Task<RunWarning> FailureMessageAsync(Exception exception)
    {
        try
        {
            await using var context = await _contexts.CreateDbContextAsync();
            if (await PlanExistsAsync(context, CancellationToken.None))
            {
                var count = await context.Database
                    .SqlQueryRaw<long>(DownloadHistoryUpgradeSql.RemainingPlanRows)
                    .SingleAsync();
                return new RunWarning(
                    "signalr.downloadHistoryUpgrade.failedWithRemaining",
                    new Dictionary<string, object?> { ["errorDetail"] = exception.Message, ["count"] = count });
            }

            return new RunWarning(
                "signalr.downloadHistoryUpgrade.failedBeforeMerge",
                new Dictionary<string, object?> { ["errorDetail"] = exception.Message });
        }
        catch (Exception readException)
        {
            _logger.LogWarning(
                readException,
                "Could not count remaining rows after the download history upgrade stopped");
            return new RunWarning(
                "signalr.downloadHistoryUpgrade.failed",
                new Dictionary<string, object?> { ["errorDetail"] = exception.Message });
        }
    }

    private void CloseLastFailure()
    {
        if (_lastFailedOperationId is not { } operationId)
        {
            return;
        }

        _operationTracker.CloseRun(operationId);
        _lastFailedOperationId = null;
    }

    private void OnOperationTerminal(OperationInfo operation)
    {
        try
        {
            // A waiting card that ended before any run took its work leaves no run to release the request. It is
            // read from the card itself, which the queue can end before the request gets its id back.
            if (operation.Type == OperationType.DownloadHistoryUpgrade
                && !operation.WorkerStarted
                && operation.NextOperationId == null)
            {
                Volatile.Write(ref _requested, 0);
                return;
            }

            if (operation.Type == OperationType.DataImport
                && operation.Metadata is DataImportMetrics { RecordsImported: > 0 })
            {
                _ = RequestReplanAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not process a terminal operation for the download history upgrade");
        }
    }
}
