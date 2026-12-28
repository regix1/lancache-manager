// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics;
using LancacheManager.Models;
using LancacheManager.Security;

namespace LancacheManager.Core.Interfaces;

public interface IUnifiedOperationTracker
{
    /// <summary>
    /// Registers a new operation and returns its unique ID.
    /// </summary>
    /// <remarks>
    /// CTS OWNERSHIP: once a <see cref="CancellationTokenSource"/> is handed to the tracker it is
    /// owned by the tracker. The tracker is the SINGLE disposer — it disposes the CTS exactly once
    /// inside <see cref="CompleteOperation"/>. Callers MUST NOT dispose a CTS they have passed to a
    /// successfully-registered operation. The lone exception is when <see cref="TryRestoreOperation"/>
    /// returns <c>false</c> (the ID was already in use and the just-created CTS was never adopted):
    /// the caller still owns that CTS and must dispose it itself.
    /// </remarks>
    /// <param name="onTerminalCleanup">Optional synchronous callback invoked exactly once when the
    /// operation reaches a terminal state, letting the owning service reset its local state
    /// (e.g. null out its <c>_currentOperationId</c>/<c>_cts</c>) regardless of which path completed
    /// the op (worker <c>finally</c> vs universal force-kill). Must not throw or block.</param>
    /// <param name="onTerminalEmit">Optional callback invoked EXACTLY ONCE inside
    /// <see cref="CompleteOperation"/> (CompletedFlag-gated), fire-and-forget, so the owning service
    /// emits its terminal SignalR event from a single place regardless of which path completed the op
    /// (worker success, worker OCE-catch, or universal force-kill). Receives a strongly-typed
    /// <see cref="OperationTerminalInfo"/>. Must not throw (exceptions are swallowed/logged).</param>
    /// <param name="initialStatus">Initial status for the registered operation. Defaults to
    /// <see cref="OperationStatus.Running"/>; the operation wait-queue registers parked ops as
    /// <see cref="OperationStatus.Queued"/> (excluded from <see cref="GetActiveOperations"/>).</param>
    /// <param name="blockedBy">The operation a waiting registration is parked behind; its run row carries the
    /// blocker's name, type, target, target kind and datasource. Null when unknown.</param>
    /// <param name="notice">The run's notice, the only input to how its row is drawn; null draws a
    /// full card.</param>
    /// <param name="liveIngest">True for a live log ingest pass: no row until it ends with a kept
    /// failure, and a newer kept failure closes the older one.</param>
    /// <param name="ownerSessionId">The auth session whose browser alone draws this run.</param>
    /// <param name="target">The game, service or other target named in <paramref name="name"/>, sent
    /// on its own so the browser can pair it with the reader's own title; null when the name has none.</param>
    /// <param name="scanMode">The scan mode of a corruption scan, so the queue can tell scans with different
    /// settings apart; null otherwise.</param>
    /// <param name="scanThreshold">The miss threshold of a corruption scan, so the queue can tell scans with
    /// different settings apart; null otherwise.</param>
    /// <param name="scanLookbackDays">The lookback days of a corruption scan, so the queue can tell scans with
    /// different settings apart; null otherwise.</param>
    /// <param name="blockedByFullRepair">True when the blocker is a full cache repair, which shares the cache
    /// clearing type.</param>
    /// <param name="detectionScanType">The scan a game detection performs, so a full scan is never answered by an
    /// incremental one; null for every other type.</param>
    /// <param name="waitingForDownload">True when a waiting registration is held back by a download writing to
    /// the cache, so the browser names the downloads as what it waits for.</param>
    /// <param name="datasource">The datasource a log removal or a request for one works in; null for every other type.</param>
    /// <param name="requestedScope">The scope a waiting request names its target by, which its row sends until it
    /// leaves the queue; null for a request that names no target.</param>
    Guid RegisterOperation(OperationType type, string name, CancellationTokenSource cts,
                           object? metadata = null, Action? onTerminalCleanup = null,
                           Func<OperationTerminalInfo, Task>? onTerminalEmit = null,
                           OperationStatus initialStatus = OperationStatus.Running,
                           Guid? parentOperationId = null, DateTime? startedAt = null,
                           OperationInfo? blockedBy = null, RunNotice? notice = null,
                           bool liveIngest = false, Guid? ownerSessionId = null,
                           bool ownerCompletes = false, string? target = null,
                           StructuralScanMode? scanMode = null, int? scanThreshold = null,
                           int? scanLookbackDays = null, bool blockedByFullRepair = false,
                           DetectionScanType? detectionScanType = null, bool waitingForDownload = false,
                           string? datasource = null, ConflictScope? requestedScope = null);

    /// <summary>
    /// Re-registers a previously-persisted operation by its original ID (recovery after restart).
    /// Returns true if the operation was registered; false if the ID is already in use
    /// (caller should treat as benign - the operation is already tracked).
    /// </summary>
    /// <remarks>
    /// CTS OWNERSHIP: see <see cref="RegisterOperation"/>. When this returns <c>false</c> the tracker
    /// did NOT adopt the supplied CTS, so the caller retains ownership and must dispose it.
    /// </remarks>
    /// <param name="onTerminalCleanup">See <see cref="RegisterOperation"/>.</param>
    /// <param name="onTerminalEmit">See <see cref="RegisterOperation"/>.</param>
    /// <param name="notice">See <see cref="RegisterOperation"/>.</param>
    /// <param name="liveIngest">See <see cref="RegisterOperation"/>.</param>
    /// <param name="target">See <see cref="RegisterOperation"/>.</param>
    /// <param name="datasource">See <see cref="RegisterOperation"/>.</param>
    bool TryRestoreOperation(Guid operationId, OperationType type, string name, CancellationTokenSource cts,
                             object? metadata = null, Action? onTerminalCleanup = null,
                             Func<OperationTerminalInfo, Task>? onTerminalEmit = null,
                             Guid? parentOperationId = null, DateTime? startedAt = null,
                             RunNotice? notice = null, bool ownerCompletes = false,
                             bool liveIngest = false, DetectionScanType? detectionScanType = null,
                             string? target = null, string? datasource = null);

    /// <summary>
    /// Aggressively cancels an operation: terminates any associated process tree immediately,
    /// then cancels the operation's <see cref="CancellationTokenSource"/>. An operation marked
    /// with <see cref="MarkWorkCommitted"/> keeps its child, which its own token stops, so a log
    /// child that has published its rewrite is left to finish.
    /// Idempotent — repeated calls re-attempt the termination of an uncommitted operation's process.
    /// The result says whether anything was actually stopped, so a caller can tell a live
    /// operation being canceled from a request that arrived after it finished.
    /// A cancel aimed at an operation that has handed its work on (see
    /// <see cref="RecordHandoff"/>) is forwarded to whichever operation is actually running.
    /// </summary>
    OperationCancelResult CancelOperation(Guid operationId, bool followHandoff = true);

    /// <summary>
    /// Records that <paramref name="fromOperationId"/> handed its work to
    /// <paramref name="toOperationId"/>, so a cancel or force-kill aimed at the old id reaches the
    /// operation now doing the work.
    ///
    /// The wait-queue needs this because a parked operation and the operation it is promoted into
    /// are two different tracker registrations with two different tokens. The user's card still
    /// carries the parked id while the promotion runs, so without the handoff a cancel clicked
    /// during that window is answered with a success the code cannot honor: the parked operation
    /// ends as canceled while the work it started runs to completion.
    /// </summary>
    void RecordHandoff(Guid fromOperationId, Guid toOperationId);

    /// <summary>
    /// Marks <paramref name="operationId"/> as a step whose run will register another step after it. Until
    /// <see cref="HandOffStep"/> names that step, a cancel that reaches this one after it ended is kept for the next
    /// step, and its row is not reaped.
    /// </summary>
    void ExpectNextStep(Guid operationId);

    /// <summary>
    /// Records that the run's next step <paramref name="toOperationId"/> took over from the step
    /// <paramref name="fromOperationId"/>, so a cancel aimed at the old id reaches it (see <see cref="RecordHandoff"/>),
    /// or, with null, that the run has no next step. The step must have been marked by <see cref="ExpectNextStep"/>.
    /// True when a cancel reached the old step after it ended and before this call: the caller must cancel the next step.
    /// </summary>
    bool HandOffStep(Guid fromOperationId, Guid? toOperationId);

    /// <summary>
    /// Ends a waiting card as joined to a run that does its work, so a cancel aimed at the card stops at
    /// the card and answers that it already finished. False, changing nothing, when the run is unknown,
    /// ending or being canceled, or the card is not waiting, was canceled or already has a link.
    /// </summary>
    bool TryCloseInto(Guid waitingId, Guid runId);

    /// <summary>
    /// Makes a parked operation the running one. Its id and cancellation token stay the same, so
    /// the card that was waiting is the card that runs. Returns false when that operation is
    /// missing or no longer waiting.
    /// </summary>
    bool BeginWaitingOperation(
        Guid operationId,
        object? state,
        Action? onTerminalCleanup,
        Func<OperationTerminalInfo, Task>? onTerminalEmit,
        bool ownerCompletes = false);

    /// <summary>
    /// Completes a parked operation as canceled, because a waiting operation has no worker to
    /// unwind it. Does nothing once it runs under its own id: from that point its worker reports
    /// the terminal itself. Returns whether this call completed it.
    /// </summary>
    bool CancelParkedOperation(Guid operationId);

    /// <summary>
    /// Associates a running OS process with an operation so cancel/force-kill can terminate it.
    /// </summary>
    void AssociateProcess(Guid operationId, Process process);

    /// <summary>
    /// Clears the associated process reference when it has exited or been superseded.
    /// </summary>
    void DisassociateProcess(Guid operationId, Process process);

    /// <summary>
    /// Force kills the associated process for an operation (if any) and cancels its token.
    /// Returns true when the operation was found (even if no process was running).
    /// </summary>
    bool ForceKillOperation(Guid operationId, bool followHandoff = true);

    /// <summary>
    /// Gets information about a specific operation.
    /// Returns null if the operation is not found.
    /// </summary>
    OperationInfo? GetOperation(Guid operationId, bool followHandoff = false);

    /// <summary>
    /// How a run that is no longer tracked ended, for at least 5 minutes after it was dropped. Null for a run never
    /// tracked or dropped longer ago.
    /// </summary>
    OperationStatus? GetReapedStatus(Guid operationId);

    /// <summary>
    /// Who may read the kept ending of a dropped run, for at least 5 minutes after it was dropped. Null when the
    /// ending carries no audience, was never tracked, or was dropped longer ago.
    /// </summary>
    SessionAudience? GetReapedAudience(Guid operationId);

    /// <summary>
    /// Gets all active operations, optionally filtered by type.
    /// Excludes <see cref="OperationStatus.Queued"/> operations: waiting ops have not started
    /// any work, must not block conflict checks, and must stay invisible to the per-type
    /// recovery/status endpoints that treat "active" as "actually running".
    /// </summary>
    IEnumerable<OperationInfo> GetActiveOperations(OperationType? filterType = null);

    /// <summary>
    /// Gets all operations currently parked in <see cref="OperationStatus.Queued"/> state
    /// (the operation wait-queue). Used by the waiting-card recovery endpoint.
    /// </summary>
    IEnumerable<OperationInfo> GetWaitingOperations();

    /// <summary>
    /// Every tracked run the browser draws, including kept endings, and the revision read before
    /// they were listed. Each row is read under its operation's lock, so no row is half-updated.
    /// Only runs with no audience or whose audience <paramref name="visible"/> includes are returned.
    /// </summary>
    OperationRunsSnapshot GetRuns(VisibleAccounts visible = default);

    /// <summary>
    /// Records the name, type, target, target kind, full-repair flag and unnamed log-lock wait flag of the
    /// operation a run is now blocked behind and sends its row. Does nothing for an ended run or when all six
    /// are unchanged; a null blocker clears the blocker's four.
    /// </summary>
    void SetBlockedByName(Guid operationId, OperationInfo? blocker, bool fullRepair = false,
        bool waitingForLogLock = false);

    /// <summary>
    /// Sends a live run's row again, for callers that changed a <see cref="RunNotice"/> the row
    /// reads (a waiting run's trigger raised to manual).
    /// </summary>
    void RefreshRun(Guid operationId);

    /// <summary>
    /// Raises a live operation's visibility to <see cref="RunVisibility.Card"/> and publishes its
    /// row when its visibility changed. Returns <c>true</c> while the operation is still live and
    /// not canceling or canceled, or <c>false</c> without changing or publishing anything for an
    /// unknown, already-ended, canceling, or canceled operation.
    /// </summary>
    bool ShowCard(Guid operationId);

    /// <summary>
    /// Records the schedule's failure streak on a kept ending and sends its row when either value
    /// changed. Does nothing for a live, closed or not-kept run. The schedule registry is the only
    /// writer and serializes its calls.
    /// </summary>
    void UpdateKeptEnding(Guid operationId, int consecutiveFailures, bool latestRunSucceeded);

    /// <summary>
    /// Closes a kept ending for every admin: sends one row with <c>closed: true</c> and removes the
    /// run. Returns false when the run is unknown, still live, not kept, or already closed.
    /// </summary>
    bool CloseRun(Guid operationId);

    /// <summary>
    /// Marks the operation's row as repairing and sends it; a terminal row is then not reaped until
    /// <see cref="EndRepair"/>. Also clears an earlier repair failure, so a retried repair draws as
    /// repairing again. Does nothing for an unknown operation.
    /// </summary>
    void BeginRepair(Guid operationId);

    /// <summary>
    /// Marks that the operation's irreversible database or log work has committed, so a later force stop
    /// degrades to a soft cancel instead of ending a finished removal as canceled.
    /// </summary>
    void MarkWorkCommitted(Guid operationId);

    /// <summary>
    /// Ends the repair <see cref="BeginRepair"/> started and sends the row: a null
    /// <paramref name="error"/> lets an ended, not-kept run be reaped as usual, a non-null one keeps
    /// the row until someone closes it. <paramref name="reason"/> carries the failure's key and values
    /// when a refusal ended the repair. Always raises <see cref="BlockerCleared"/>, also for an
    /// unknown operation, because the queue may be parked on that repair.
    /// </summary>
    void EndRepair(Guid operationId, string? error, RunWarning? reason = null);

    /// <summary>
    /// Records what the run left undone and sends its row. A completed or canceled run that carries a
    /// warning ends as an amber card kept until someone closes it, also when the warning comes from its
    /// repair after it ended. A later warning with the same locale key replaces the earlier one. Does
    /// nothing for an unknown operation.
    /// </summary>
    void SetWarning(Guid operationId, RunWarning warning);

    /// <summary>
    /// Records when a cache file count's stored result expires (UTC) and sends its row.
    /// Does nothing for an unknown operation.
    /// </summary>
    void SetResultExpiry(Guid operationId, DateTime expiresAt);

    /// <summary>
    /// Raises <see cref="BlockerCleared"/> for something other than an operation ending that may let
    /// a waiting operation start.
    /// </summary>
    void NotifyBlockerCleared();

    /// <summary>
    /// Raised when something other than an operation ending may let a waiting operation start (a
    /// repair ended, or a saved repair outcome landed). Fired off the caller's stack,
    /// fire-and-forget; handler faults are logged and contained.
    /// </summary>
    event Action? BlockerCleared;

    /// <summary>
    /// Marks the start delegate the caller awaits next as the promotion of
    /// <paramref name="waitingOperationId"/>, so the run of <paramref name="type"/> it registers in
    /// that async flow names the waiting run as its predecessor. Dispose the scope when the
    /// delegate returns.
    /// </summary>
    IDisposable BeginPromotion(Guid waitingOperationId, OperationType type);

    /// <summary>
    /// Raised synchronously once per operation by <see cref="CompleteOperation"/> after claiming
    /// the completion slot (<c>CompletedFlag</c>) and releasing the operation's lock, while the
    /// operation's status is still non-terminal and it remains listed by
    /// <see cref="GetActiveOperations"/>. Duplicate completion calls do not re-fire the event.
    /// Handlers must not throw or block; invocation is wrapped defensively.
    /// </summary>
    event Action<OperationInfo>? OperationCompleting;

    /// <summary>
    /// Raised exactly once per operation when it reaches a terminal state (fired from
    /// <see cref="CompleteOperation"/> after the CompletedFlag gate, fire-and-forget).
    /// The operation wait-queue subscribes to promote the next eligible waiting operation.
    /// Handlers must not throw; invocation is wrapped defensively.
    /// </summary>
    event Action<OperationInfo>? OperationTerminal;

    /// <summary>
    /// Raised when <see cref="SetWarning"/> turns a run that had already ended into one kept until
    /// someone closes it, after the <see cref="OperationTerminal"/> handlers read it as not kept. Fired
    /// off the caller's stack, fire-and-forget; handler faults are logged and contained.
    /// </summary>
    event Action<OperationInfo>? EndingKept;

    /// <summary>
    /// Marks an operation as complete and cleans up resources.
    /// </summary>
    /// <param name="onCompleting">Publishes prepared terminal metrics only for the first completion,
    /// under the operation's synchronization. Must not change identity, status or timestamps, perform
    /// I/O, cancel/dispose resources, or reenter completion. Emission and cleanup run outside the lock.</param>
    /// <param name="skipped">True when the run started, found nothing to do, and stopped. The
    /// operation becomes <see cref="OperationStatus.Skipped"/>, which is terminal: it raises
    /// <see cref="OperationTerminal"/> and promotes the wait-queue exactly like a completion.
    /// Pass it together with <paramref name="success"/> <c>true</c>, because a skipped run did
    /// not fail and must stay out of the failure funnel.</param>
    /// <param name="commit">Optional final synchronous checkpoint for successful work. Runs before
    /// terminal ownership is claimed, serialized with cancellation. May save final state, but must
    /// not await, emit, cancel, reenter operation APIs, or perform catalog/database/download work.
    /// Exceptions propagate and leave completion available for the failure path.</param>
    void CompleteOperation(
        Guid operationId,
        bool success,
        string? error = null,
        bool canceled = false,
        bool skipped = false,
        Action<OperationInfo>? onCompleting = null,
        Action? commit = null);

    /// <summary>
    /// Updates the progress of an operation.
    /// </summary>
    /// <param name="onProgress">Publishes prepared progress state under the operation's synchronization
    /// only while live. Must not perform I/O or reenter completion. Rejected updates invoke nothing.</param>
    void UpdateProgress(Guid operationId, double percent, string message, Action<OperationInfo>? onProgress = null);

    /// <summary>
    /// Update the metadata object on an existing operation.
    /// Used by removal operations to push FilesDeleted/BytesFreed into the tracker.
    /// </summary>
    void UpdateMetadata(Guid operationId, Action<object> updater);
}
