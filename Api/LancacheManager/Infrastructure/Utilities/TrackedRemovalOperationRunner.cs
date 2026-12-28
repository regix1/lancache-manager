// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Utilities;

internal static class TrackedRemovalOperationRunner
{
    internal static async Task<Guid> StartAsync<TReport>(
        IUnifiedOperationTracker operationTracker,
        ISignalRNotificationService notifications,
        RemovalOperationConfig<TReport> config)
    {
        var cancellationTokenSource = new CancellationTokenSource();
        var cancellationToken = cancellationTokenSource.Token;

        // Only the winning terminal claim publishes the report used by this run's emitter.
        Guid operationId = Guid.Empty;
        TReport? capturedReport = default;
        Exception? capturedException = null;

        operationId = operationTracker.RegisterOperation(
            config.OperationType,
            config.OperationLabel,
            cancellationTokenSource,
            config.Metrics,
            onTerminalEmit: info => info.Canceled
                ? notifications.NotifyAllAsync(
                    config.CompleteEventName,
                    config.BuildCanceled(operationId))
                : info.Success
                    ? notifications.NotifyAllAsync(
                        config.CompleteEventName,
                        config.BuildSuccess(operationId, capturedReport!))
                    // Genuine failure (not cancel/success) → the uniform failure broadcast: central
                    // LogWarning + guaranteed IOperationComplete shape, still through the one send path.
                    : notifications.NotifyOperationFailedAsync(
                        config.CompleteEventName,
                        config.BuildErrorComplete(
                            operationId,
                            GetTerminalError(capturedException, info.Error))),
            ownerCompletes: true,
            target: config.Target);

        await notifications.NotifyAllAsync(config.StartedEventName, config.BuildStarted(operationId));

        _ = Task.Run(async () =>
        {
            var repairPrepared = false;
            var finishingRepair = false;
            var workSucceeded = false;
            TReport? succeededReport = default;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var repair = config.BuildRepair(operationId);
                await config.PrepareRepairAsync(repair, cancellationToken);
                repairPrepared = true;

                var initialAccepted = false;
                operationTracker.UpdateProgress(operationId, 0, config.InitialStageKey,
                    onProgress: _ => initialAccepted = true);
                if (initialAccepted)
                {
                    await notifications.NotifyAllAsync(
                        config.ProgressEventName,
                        config.BuildInitialProgress(operationId));
                }

                cancellationToken.ThrowIfCancellationRequested();

                // The removal binaries report every few files for the whole run, and every browser gets
                // each send, so the tracker takes every update while the broadcast goes out on a stage
                // change or at most every 250 ms; an update held by the interval goes out when it ends.
                // The finalizing send below carries the final counts.
                var progressEmitGate = new ProgressEmitGate();
                long progressRevision = 0;
                TReport report;
                try
                {
                    report = await config.ExecuteAsync(
                        operationId,
                        cancellationToken,
                        async update =>
                        {
                            var captured = update with
                            {
                                Context = update.Context == null ? null : new(update.Context)
                            };
                            var accepted = false;
                            operationTracker.UpdateProgress(operationId, captured.PercentComplete, captured.StageKey,
                                onProgress: _ =>
                                {
                                    config.ApplyProgressMetrics?.Invoke(config.Metrics, captured);
                                    accepted = true;
                                });
                            if (accepted)
                            {
                                await progressEmitGate.EmitAsync(captured.StageKey, ++progressRevision, async () =>
                                {
                                    // A held update goes out up to one interval later, and a force stop can end
                                    // the run from outside in between.
                                    if (operationTracker.GetOperation(operationId) is not { CompletedFlag: 0 } run
                                        || run.Status.IsTerminal())
                                    {
                                        return;
                                    }

                                    await notifications.NotifyAllAsync(
                                        config.ProgressEventName,
                                        config.BuildProgress(operationId, captured));
                                });
                            }
                        });
                }
                finally
                {
                    // The held update goes out before the finalizing, error or ending send.
                    await progressEmitGate.FlushAsync();
                }

                // No cancel check here: the work returned its report only after its last delete committed, so
                // a cancel that lands now would report a removal that already happened as canceled.
                operationTracker.MarkWorkCommitted(operationId);
                succeededReport = report;
                workSucceeded = true;
                var finalizingAccepted = false;
                operationTracker.UpdateProgress(operationId, 100.0, config.FinalizingStageKey,
                    onProgress: _ => finalizingAccepted = true);
                if (finalizingAccepted)
                {
                    await notifications.NotifyAllAsync(
                        config.ProgressEventName,
                        config.BuildFinalizingProgress(operationId, report));
                }

                if (config.OnSuccessAsync != null)
                {
                    try
                    {
                        await config.OnSuccessAsync(report);
                    }
                    catch (Exception ex)
                    {
                        // The removal's files and log rows are already committed; a post-commit cleanup
                        // fault must not report the removal as failed or skip finishing the repair.
                        config.LogFailure?.Invoke(operationId, ex);
                    }
                }

                var current = operationTracker.GetOperation(operationId);
                if (current?.Status.IsTerminal() == true)
                {
                    finishingRepair = true;
                    await config.FinishRepairAsync(
                        operationId,
                        current.Status == OperationStatus.Completed,
                        current.Status == OperationStatus.Canceled,
                        current.Status == OperationStatus.Failed ? current.Message : null,
                        current.Status == OperationStatus.Failed ? current.FailureReason : null);
                    finishingRepair = false;
                    return;
                }

                finishingRepair = true;
                await config.FinishRepairAsync(
                    operationId,
                    true,
                    false,
                    null,
                    null);
                finishingRepair = false;

                config.LogSuccess?.Invoke(operationId, report);

                // Capture the report BY VALUE before completing so the onTerminalEmit closure
                // (fired inside CompleteOperation) can build the success payload. The runner no
                // longer emits the Complete event directly — that happens exactly once in the tracker.
                operationTracker.CompleteOperation(operationId, success: true, onCompleting: _ =>
                {
                    capturedReport = report;
                    config.ApplyFinalMetrics?.Invoke(config.Metrics, report);
                });
            }
            catch (OperationCanceledException) when (finishingRepair)
            {
                // Application shutdown owns the unfinished retained repair. A later startup restores it.
            }
            catch (OperationCanceledException)
            {
                if (repairPrepared)
                {
                    try
                    {
                        finishingRepair = true;
                        await config.FinishRepairAsync(
                            operationId,
                            false,
                            true,
                            null,
                            null);
                        finishingRepair = false;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        config.LogFailure?.Invoke(operationId, ex);
                    }
                }

                config.LogCanceled?.Invoke(operationId);
                // onTerminalEmit sends the canceled Complete event (info.Canceled) — no direct emit here.
                operationTracker.CompleteOperation(operationId, success: false, canceled: true);
            }
            catch (Exception ex) when (finishingRepair)
            {
                config.LogFailure?.Invoke(operationId, ex);
                if (workSucceeded)
                {
                    operationTracker.CompleteOperation(operationId, success: true, onCompleting: _ =>
                    {
                        capturedReport = succeededReport;
                        config.ApplyFinalMetrics?.Invoke(config.Metrics, succeededReport!);
                    });
                }
            }
            catch (Exception ex)
            {
                // A refusal names its reason by key, so a card drawn from the run after a reload
                // shows that reason in the reader's language. Any other error ends on the generic key,
                // whose sentence names the server log, and the text goes along as errorDetail. The run
                // and its repair keep the key with its values (the refusal's own, or the text as
                // errorDetail), so the ending, live or restored, words the failure with them.
                var keyed = ex is ApiException { StageKey: not null };
                var reason = ex is ApiException { StageKey: { } refusalKey } ? refusalKey : "signalr.generic.failedWithDetail";
                var failureReason = ex switch
                {
                    ApiException { StageKey: { } key, Context: { } context } => new RunWarning(key, context),
                    ApiException { StageKey: not null } => null,
                    _ => new RunWarning(reason, new Dictionary<string, object?> { ["errorDetail"] = ex.Message })
                };
                if (repairPrepared)
                {
                    try
                    {
                        finishingRepair = true;
                        await config.FinishRepairAsync(
                            operationId,
                            false,
                            false,
                            reason,
                            failureReason);
                        finishingRepair = false;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception repairError)
                    {
                        config.LogFailure?.Invoke(operationId, repairError);
                    }
                }

                config.LogFailure?.Invoke(operationId, ex);

                var errorAccepted = false;
                operationTracker.UpdateProgress(operationId,
                    operationTracker.GetOperation(operationId)?.PercentComplete ?? 0, reason,
                    onProgress: _ => errorAccepted = true);
                if (errorAccepted)
                {
                    await notifications.NotifyAllAsync(
                        config.ProgressEventName,
                        config.BuildErrorProgress(operationId, ex));
                }

                // Capture the exception so the onTerminalEmit closure can build the error Complete payload.
                operationTracker.CompleteOperation(operationId, success: false, error: reason,
                    onCompleting: operation =>
                    {
                        capturedException = ex;
                        if (!keyed) operation.ErrorDetail = ex.Message;
                        if (failureReason is not null) operation.FailureReason = failureReason;
                    });
            }
            // The tracker owns cancellation-source disposal.
        }, CancellationToken.None);

        return operationId;
    }

    private static Exception GetTerminalError(Exception? current, string? error)
    {
        if (current is not null)
        {
            return current;
        }
        if (error is null)
        {
            throw new InvalidDataException("Failed removal terminal has no error.");
        }
        return new Exception(error);
    }
}
