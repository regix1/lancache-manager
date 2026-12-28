// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Thin mapping-specific facade over <see cref="ScheduledRunReporter"/>. It binds a producer to one
/// canonical mapping definition and supplies the standard starting/completed stage keys.
/// </summary>
public sealed class MappingOperationReporter : IAsyncDisposable
{
    private readonly MappingOperationDefinition _definition;
    private readonly ScheduledRunReporter _inner;
    private bool _progressSuppressed;

    public MappingOperationReporter(
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker tracker,
        MappingOperationDefinition definition,
        RunNotice notice,
        ILogger logger,
        ScheduledRunPayloadFactories? payloadFactories = null,
        Action? onTerminalCleanup = null,
        CancellationToken cancellationToken = default)
    {
        _definition = definition;
        _inner = new ScheduledRunReporter(
            notifications,
            tracker,
            definition.ServiceKey,
            definition.OperationType,
            definition.Events,
            $"{definition.StageKeyPrefix}.completed",
            notice,
            cancellationToken,
            payloadFactories,
            onTerminalCleanup,
            logger,
            info =>
                $"{definition.StageKeyPrefix}.{GetTerminalSuffix(info.Success, info.Canceled)}");
    }

    public Guid OperationId => _inner.OperationId;

    public bool IsStarted => _inner.IsStarted;

    public CancellationToken Token => _inner.Token;

    public Task StartAsync(Dictionary<string, object?>? context = null, string? stageKey = null, IntegrationLogin? login = null) =>
        _inner.StartAsync(stageKey ?? $"{_definition.StageKeyPrefix}.starting", context, login);

    /// <summary>
    /// Stops <see cref="ReportAsync"/> emitting anything for the rest of the run. Call it as soon as
    /// the pass knows it may finish as skipped: a run that ends up reporting it did nothing must not
    /// have claimed progress on the way there, or the card shows a bar climbing to 90% and then says
    /// the run changed nothing. One-way on purpose - a pass that has already gone quiet has nothing
    /// truthful to say about progress later.
    /// </summary>
    public void SuppressProgress() => _progressSuppressed = true;

    public Task ReportAsync(
        double percent,
        string stageKey,
        Dictionary<string, object?>? context = null,
        OperationStatus status = OperationStatus.Running) =>
        _progressSuppressed
            ? Task.CompletedTask
            : _inner.ReportAsync(percent, stageKey, context, status);

    // Reports at most 20 times per loop, spread from fromPercent to toPercent, and always on the last item.
    public Func<int, int, Task> ProgressReport(
        string stageKey, double fromPercent, double toPercent, Func<Dictionary<string, object?>> context)
    {
        var lastReportedBucket = -1;
        return async (done, total) =>
        {
            var bucket = done * 20 / total;
            if (bucket <= lastReportedBucket && done != total) return;

            lastReportedBucket = bucket;
            var reported = context();
            reported["done"] = done;
            reported["total"] = total;
            await ReportAsync(fromPercent + (toPercent - fromPercent) * done / total, stageKey, reported);
        };
    }

    /// <summary>
    /// Terminal for a run that did nothing. Reports success (nothing went wrong) with the skipped
    /// flag the wait queue and the notification card read, so the run says it changed nothing instead
    /// of claiming a completed pass. Every mapping service that can decline work ends this way.
    /// </summary>
    public Task CompleteSkippedAsync(string stageKey, Dictionary<string, object?>? context = null) =>
        CompleteAsync(success: true, stageKey: stageKey, context: context, skipped: true);

    /// <summary>
    /// Terminal for a run that failed on a keyed reason. Merges the reason's context values into a
    /// copy of <paramref name="context"/> and sends the stage key as both error and stage key so the
    /// run records the structured failure reason.
    /// </summary>
    public Task CompleteFailedAsync(RunWarning reason, Dictionary<string, object?> context)
    {
        var merged = new Dictionary<string, object?>(context);
        foreach (KeyValuePair<string, object?> pair in reason.Context)
        {
            merged[pair.Key] = pair.Value;
        }

        return CompleteAsync(
            success: false,
            error: reason.StageKey,
            stageKey: reason.StageKey,
            context: merged);
    }

    public Task CompleteAsync(
        bool success,
        string? error = null,
        bool canceled = false,
        string? stageKey = null,
        Dictionary<string, object?>? context = null,
        bool skipped = false,
        Action? commit = null) =>
        _inner.CompleteAsync(
            success,
            error,
            canceled,
            stageKey ?? $"{_definition.StageKeyPrefix}.{GetTerminalSuffix(success, canceled)}",
            context,
            skipped,
            commit);

    public void SetWarning(RunWarning warning) => _inner.SetWarning(warning);

    public bool RequestCancellation() => _inner.RequestCancellation();

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    private static string GetTerminalSuffix(bool success, bool canceled) =>
        canceled ? "canceled" : success ? "completed" : "failed";
}
