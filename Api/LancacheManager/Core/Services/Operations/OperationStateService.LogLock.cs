// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

public partial class OperationStateService
{
    // Read and written only under _admissionGate, so every grant is decided in one place. A
    // semaphore would grant in arrival order and let an import that arrived first pass a waiting step.
    private LogFileLock? _logHolder;
    private LogFileLock? _reopenHolder;
    private int _logStepWaiters;
    private int _ingestWaiters;
    private int _logReaders;
    private bool _ingestTurnOwed;
    private bool _speedTrackerRunning;
    // Set while an unmapped removal runs. A step stops the download tracker the removal watches,
    // which ends the removal, so a person's log action is refused while this is set.
    private volatile bool _unmappedRemovalRunning;
    // 1 while a person's log position reset runs, from before its wait for a step until it answers.
    private int _logResetRunning;

    /// <summary>False while another log position reset runs; a true answer is ended by <see cref="EndLogReset"/>.</summary>
    public bool TryBeginLogReset() => Interlocked.CompareExchange(ref _logResetRunning, 1, 0) == 0;

    public void EndLogReset()
    {
        _admissionGate.Wait();
        try
        {
            Volatile.Write(ref _logResetRunning, 0);
            SignalWorkChanged();
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    public bool IsLogResetRunning => Volatile.Read(ref _logResetRunning) != 0;

    // Set under the gate that decides every grant, so no person's step waiting at the log lock is
    // granted after the removal starts; the signal hands those waiters their refusal now.
    // A person's Retry claims a repair under the same gate, and a repair's log step would stop
    // the removal, so the removal does not start while a repair runs or waits.
    internal void SetUnmappedRemovalRunning(bool running)
    {
        _admissionGate.Wait();
        try
        {
            if (running && GetBlockingRepair() is not null)
            {
                throw new ConflictException("An interrupted operation is being repaired. Try again once it finishes.")
                {
                    StageKey = "errors.unmappedRemoval.repairRunning"
                };
            }
            _unmappedRemovalRunning = running;
            SignalWorkChanged();
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    /// <summary>Refuses a person's log action while an unmapped removal runs, so the removal finishes.</summary>
    public void EnsureNoUnmappedRemovalRunning()
    {
        if (_unmappedRemovalRunning)
        {
            throw new ConflictException("An unmapped file removal is running. Try again once it finishes.")
            {
                StageKey = "errors.logs.unmappedRemovalRunning"
            };
        }
    }

    /// <summary>
    /// A step waits for the current import pass and every log reader to end and for the speed tracker
    /// to stop; an import may still start while a step waits behind a reader or a reopen (a manual
    /// pass waits behind a reopen), and an import that waited through a step goes next. While a log
    /// position reset runs, no import but the live one gets the logs and no step waits for an owed import
    /// turn, so a manual pass reads the positions the reset writes. The owed turn is kept for after it.
    /// A reopen waits only for a step, and a step waits for a reopen; neither the import nor the speed
    /// tracker waits for a reopen. A person's log action (<paramref name="personLogAction"/>) is
    /// refused at the grant, not only before its wait, while an unmapped removal runs.
    /// </summary>
    public async Task<LogFileLock> LockLogFilesAsync(
        Guid? operationId,
        OperationType operationType,
        LogFileLockKind kind,
        CancellationToken cancellationToken,
        bool personLogAction = false)
    {
        var request = new LogFileLock(this, operationId, operationType, kind);
        var step = kind is LogFileLockKind.Rows or LogFileLockKind.Rewrite;
        // Only the live import's pass may start beside a reopen while a step waits, or while a log
        // position reset runs; any import may start while a step waits behind a reader. A manual pass
        // or batch datasource waits for the reset and behind a reopen.
        var liveIngest = kind == LogFileLockKind.Ingest
            && operationId is { } ingestId
            && _operationTracker.GetOperation(ingestId)?.LiveIngest == true;
        await _admissionGate.WaitAsync(cancellationToken);
        try
        {
            if (step)
            {
                _logStepWaiters++;
            }
            else if (kind == LogFileLockKind.Ingest)
            {
                _ingestWaiters++;
            }
            SignalWorkChanged();
        }
        finally
        {
            _admissionGate.Release();
        }

        var granted = false;
        var waited = false;
        try
        {
            while (true)
            {
                Task workChanged;
                LogFileLock? holder;
                await _admissionGate.WaitAsync(cancellationToken);
                try
                {
                    if (personLogAction)
                    {
                        EnsureNoUnmappedRemovalRunning();
                    }
                    granted = kind == LogFileLockKind.Reopen
                        ? _reopenHolder is null && (_logHolder is null || _logHolder.Kind == LogFileLockKind.Ingest)
                        : kind == LogFileLockKind.Read
                            ? _logStepWaiters == 0 && (_logHolder is null || _logHolder.Kind == LogFileLockKind.Ingest)
                            : _logHolder is null
                                && (step
                                    ? _reopenHolder is null && (!_ingestTurnOwed || IsLogResetRunning) && _logReaders == 0
                                    : (liveIngest || !IsLogResetRunning)
                                        && (_logStepWaiters == 0
                                            || _ingestTurnOwed
                                            || _logReaders > 0
                                            || (_reopenHolder is not null && liveIngest)));
                    if (granted)
                    {
                        if (kind == LogFileLockKind.Reopen)
                        {
                            _reopenHolder = request;
                        }
                        else if (kind == LogFileLockKind.Read)
                        {
                            _logReaders++;
                        }
                        else
                        {
                            _logHolder = request;
                        }
                        if (step)
                        {
                            _logStepWaiters--;
                        }
                        else if (kind == LogFileLockKind.Ingest)
                        {
                            _ingestWaiters--;
                            // A live pass during a reset leaves the turn to the import that waits for the reset.
                            _ingestTurnOwed &= IsLogResetRunning && _ingestWaiters > 0;
                        }
                        // A waiter that re-tested between the release and this grant sleeps on the
                        // signal the release created; without this one it never sees the new holder.
                        SignalWorkChanged();
                        break;
                    }
                    holder = _logHolder ?? (step ? _reopenHolder : null);
                    workChanged = _workChanged.Task;
                }
                finally
                {
                    _admissionGate.Release();
                }

                waited = true;
                // A holder with no operation, or an owed import turn, has no blocker to show, and the
                // previous holder's name, type and target would be false.
                if (operationId.HasValue)
                {
                    var holderOperation = holder?.OperationId is { } holderOperationId
                        ? _operationTracker.GetOperation(holderOperationId)
                        : null;
                    _operationTracker.SetBlockedByName(
                        operationId.Value, holderOperation,
                        holderOperation?.Metadata is CacheClearingRepair { FullRepair: true },
                        waitingForLogLock: holderOperation is null);
                }
                // TaskCompletionSource.Task takes no token
                await workChanged.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            if (!granted)
            {
                await _admissionGate.WaitAsync(CancellationToken.None);
                try
                {
                    if (step)
                    {
                        _logStepWaiters--;
                    }
                    else if (kind == LogFileLockKind.Ingest && --_ingestWaiters == 0)
                    {
                        _ingestTurnOwed = false;
                    }
                    SignalWorkChanged();
                }
                finally
                {
                    _admissionGate.Release();
                }
            }

            // Cleared on a canceled wait too, so a job that gave up stops naming the holder.
            if (waited && operationId.HasValue)
            {
                _operationTracker.SetBlockedByName(operationId.Value, null);
            }
        }

        if (!step)
        {
            return request;
        }

        try
        {
            while (true)
            {
                Task workChanged;
                await _admissionGate.WaitAsync(cancellationToken);
                try
                {
                    if (!_speedTrackerRunning)
                    {
                        return request;
                    }
                    workChanged = _workChanged.Task;
                }
                finally
                {
                    _admissionGate.Release();
                }

                // TaskCompletionSource.Task takes no token
                await workChanged.WaitAsync(cancellationToken);
            }
        }
        catch
        {
            await ReleaseLogFileLockAsync(request);
            throw;
        }
    }

    internal async Task ReleaseLogFileLockAsync(LogFileLock held)
    {
        await _admissionGate.WaitAsync(CancellationToken.None);
        try
        {
            if (held.Kind == LogFileLockKind.Read)
            {
                if (_logReaders > 0)
                {
                    _logReaders--;
                }
                SignalWorkChanged();
                return;
            }
            if (_reopenHolder == held)
            {
                _reopenHolder = null;
                SignalWorkChanged();
                return;
            }
            if (_logHolder != held)
            {
                return;
            }
            _logHolder = null;
            // No new turn is owed while a log position reset runs: only a live pass could use it, and that one
            // would import from the position the person asked to change.
            if (held.Kind != LogFileLockKind.Ingest && _ingestWaiters > 0 && !IsLogResetRunning)
            {
                _ingestTurnOwed = true;
            }
            SignalWorkChanged();
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    /// <summary>Completes once a step holds the logs (<paramref name="active"/> true) or none does.</summary>
    public async Task WaitForLogStepAsync(bool active, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task workChanged;
            await _admissionGate.WaitAsync(cancellationToken);
            try
            {
                if ((_logHolder is { Kind: not LogFileLockKind.Ingest }) == active)
                {
                    return;
                }
                workChanged = _workChanged.Task;
            }
            finally
            {
                _admissionGate.Release();
            }

            // TaskCompletionSource.Task takes no token
            await workChanged.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// True while an import started by hand reads the logs. One that still waits for them does not count, and
    /// neither does a live pass: no page shows it, and whoever needs the logs waits for its end.
    /// </summary>
    internal bool IngestHoldsLogs()
    {
        LogFileLock? holder;
        _admissionGate.Wait();
        try
        {
            holder = _logHolder;
        }
        finally
        {
            _admissionGate.Release();
        }
        return holder is { Kind: LogFileLockKind.Ingest }
            && !(holder.OperationId is { } ingestId && _operationTracker.GetOperation(ingestId)?.LiveIngest == true);
    }

    /// <summary>False while a step holds the logs, so no speed tracker child starts during a step.</summary>
    public bool TryBeginSpeedTrackerRun()
    {
        _admissionGate.Wait();
        try
        {
            if (_logHolder is { Kind: not LogFileLockKind.Ingest })
            {
                return false;
            }
            _speedTrackerRunning = true;
            return true;
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    public void EndSpeedTrackerRun()
    {
        _admissionGate.Wait();
        try
        {
            _speedTrackerRunning = false;
            SignalWorkChanged();
        }
        finally
        {
            _admissionGate.Release();
        }
    }
}
