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
    // Nullable because a terminal that always carries its own sentence has nothing for a key to
    // say: the reader's message resolver prefers the sentence, so a key sent beside one can never
    // render, and one that can never render still costs a translated entry in every locale.
    string? StageKey,
    int Processed,
    int Evicted,
    int UnEvicted,
    string? Error = null,
    Dictionary<string, object?>? Context = null,
    bool Canceled = false,
    bool Skipped = false) : IOperationComplete
{
    Guid? IOperationComplete.OperationId => OperationId;

    // A failed scan sends no Error, because the card prints it as it is; the failure log line reads
    // this instead, so it names the child's text or the ending key. Explicit, so it is not serialized.
    string? IOperationComplete.Error => Error is not null || Success
        ? Error
        : Context?.GetValueOrDefault("errorDetail") is string detail ? detail : StageKey;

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
