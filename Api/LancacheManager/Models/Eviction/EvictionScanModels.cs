// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;
using LancacheManager.Core.Interfaces;
namespace LancacheManager.Models;

/// <summary>
/// SignalR event payload emitted when an eviction scan operation starts.
/// </summary>
public record EvictionScanStarted(
    string StageKey,
    Guid OperationId,
    Dictionary<string, object?>? Context = null);

/// <summary>
/// SignalR event payload emitted after each batch during an eviction scan.
/// When the preliminary detection failed, Context carries detectionStageKey (the detection's own ending key)
/// or, for a failure with no key of its own, detectionError (its error text); the scan can continue.
/// </summary>
public record EvictionScanProgress(
    Guid OperationId,
    string Status,
    string StageKey,
    double PercentComplete,
    int Processed,
    int TotalEstimate,
    int Evicted,
    int UnEvicted,
    Dictionary<string, object?>? Context = null);

/// <summary>
/// SignalR event payload emitted when an eviction scan operation completes.
/// A scan can be canceled from its card, so <c>Canceled</c> travels on the wire: without it the
/// frontend reads the run as a failure and paints the card red. <c>Status</c> is derived from it.
/// </summary>
public record EvictionScanComplete(
    bool Success,
    Guid OperationId,
    // Every terminal names its key; a skipped scan sends the generic skip key.
    string StageKey,
    int Processed,
    int Evicted,
    int UnEvicted,
    string? Error = null,
    Dictionary<string, object?>? Context = null,
    bool Canceled = false,
    bool Skipped = false) : IOperationComplete
{
    Guid? IOperationComplete.OperationId => OperationId;

    /// <summary>
    /// Failure detail kept only for the failure log line; omitted from JSON so the card reads
    /// <c>StageKey</c> and <c>Context</c> instead of printing raw error text.
    /// </summary>
    [JsonIgnore]
    public string? ErrorDetail { get; init; }

    // A failed scan sends no Error, because the card prints it as it is; the failure log line reads
    // ErrorDetail or the ending key instead. Explicit, so it is not serialized.
    string? IOperationComplete.Error => Error is not null || Success
        ? Error
        : ErrorDetail ?? StageKey;

    /// <summary>
    /// Declared public rather than as an explicit interface implementation so it is serialized:
    /// an explicit implementation is invisible to System.Text.Json, which left the frontend
    /// reading no status at all and falling back to the success wording.
    /// </summary>
    public OperationStatus Status => Canceled
        ? OperationStatus.Canceled
        : Skipped
            ? OperationStatus.Skipped
            : (Success ? OperationStatus.Completed : OperationStatus.Failed);
}

/// <summary>
/// SignalR event payload emitted when an eviction removal operation starts.
/// </summary>
public record EvictionRemovalStarted(string StageKey, Guid OperationId, Dictionary<string, object?>? Context = null, string? GameName = null, string? SteamAppId = null, string? EpicAppId = null, string? GameKey = null);

/// <summary>
/// SignalR event payload emitted during an eviction removal operation.
/// </summary>
public record EvictionRemovalProgress(
    Guid OperationId,
    string Status,
    string StageKey,
    double PercentComplete,
    int DownloadsRemoved,
    int LogEntriesRemoved,
    Dictionary<string, object?>? Context = null);

/// <summary>
/// SignalR event payload emitted when an eviction removal operation completes.
/// Implements <see cref="IOperationComplete"/>; <c>Status</c> is derived from
/// <c>Success</c>/<c>Canceled</c> via explicit interface implementation, so the wire shape is unchanged.
/// </summary>
public record EvictionRemovalComplete(
    bool Success,
    Guid OperationId,
    string StageKey,
    int DownloadsRemoved,
    int LogEntriesRemoved,
    string? Error = null,
    bool Canceled = false,
    Dictionary<string, object?>? Context = null) : IOperationComplete
{
    Guid? IOperationComplete.OperationId => OperationId;
    OperationStatus IOperationComplete.Status =>
        Canceled ? OperationStatus.Canceled : Success ? OperationStatus.Completed : OperationStatus.Failed;
}
