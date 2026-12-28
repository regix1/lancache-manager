// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics;

namespace LancacheManager.Models;

public class OperationInfo
{
    public required Guid Id { get; set; }
    public Guid? ParentOperationId { get; set; }
    public required OperationType Type { get; set; }
    public required string Name { get; set; }

    /// <summary>The game, service or other target named in <see cref="Name"/>; null when it has none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Target { get; init; }

    /// <summary>The datasource a log removal or a request for one works in, or the one a cache clear was asked for; null for a clear of all datasources and for every other type.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Datasource { get; init; }

    /// <summary>
    /// The scope a waiting request asked for, which names its target while its metadata names none; null once it
    /// leaves the queue and for a request that names no target. The scope it is parked on may differ.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ConflictScope? RequestedScope { get; set; }

    /// <summary>The scan mode of a corruption scan or a request for one; null for a repeated-miss scan and every other type.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public StructuralScanMode? ScanMode { get; init; }

    /// <summary>The scan a game detection or a request for one performs; null for every other type.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DetectionScanType? DetectionScanType { get; init; }

    /// <summary>The miss threshold of a corruption scan or a request for one; null for every other type.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? ScanThreshold { get; init; }

    /// <summary>The lookback window, in days, of a corruption scan or a request for one; null for every other type.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? ScanLookbackDays { get; init; }

    /// <summary>
    /// What the request behind this run asked for beyond its type, scope and target (a table list, removal
    /// limits, a crawl mode). Written by the wait-queue after the run registers, so a later request joins this
    /// run only when it asks for the same work. A run registered without the queue keeps the plain key.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public OperationRequestKey RequestKey { get; set; } = OperationRequestKey.Plain;
    public OperationStatus Status { get; set; } = OperationStatus.Running;
    public string Message { get; set; } = "";
    public double PercentComplete { get; set; }
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }

    /// <summary>The waiting operation this run took over from, when it started from one.</summary>
    public Guid? PreviousOperationId { get; set; }

    /// <summary>Display name of the operation a waiting run is parked behind; null when unknown.</summary>
    public string? BlockedByName { get; set; }

    /// <summary>Operation type of the operation a waiting run is parked behind, so the browser names the blocker in the reader's language; null when unknown.</summary>
    public OperationType? BlockedByType { get; set; }

    /// <summary>The target the blocker works on (a game, service or datasource), shown beside its translated name; null when it has none.</summary>
    public string? BlockedByTarget { get; set; }

    /// <summary>The scope kind of <see cref="BlockedByTarget"/> (<c>steam</c>, <c>epic</c>, <c>named</c> or <c>service</c>), so the browser knows
    /// whether it is a game id or a service key; null when the blocker's scope is bulk.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BlockedByTargetKind { get; set; }

    /// <summary>The datasource the blocker works in when it is a log removal or the clear of one datasource; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BlockedByDatasource { get; set; }

    /// <summary>True when the blocker is a full cache repair, which shares the cache clearing type.</summary>
    public bool BlockedByFullRepair { get; set; }

    /// <summary>True for a waiting run that a download writing to the cache is holding back, so the browser says it waits for downloads even when it cannot name the client.</summary>
    public bool WaitingForDownload { get; set; }

    /// <summary>True when the run is waiting for the log file lock with no tracked operation holding it.</summary>
    public bool WaitingForLogLock { get; set; }

    /// <summary>When a finished cache file count's stored result expires (UTC); null for every other run.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? ResultExpiresAt { get; set; }

    /// <summary>True for a skipped run that a download writing to the cache turned away, so its schedule holds it until downloads stop.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SkippedForDownload { get; set; }

    /// <summary>The notice the run was admitted with, which decides how it is drawn; null draws a full card.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RunNotice? Notice { get; init; }

    /// <summary>True for a live log ingest pass, which has no row until it ends with a kept failure.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LiveIngest { get; init; }

    /// <summary>The auth session that started the run, when only that session's browser draws it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? OwnerSessionId { get; init; }

    /// <summary>Whose browsers may see and hear about this run; null means every account holder may see it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SessionAudience? Audience { get; init; }

    /// <summary>True when the worker publishes its terminal after required reconciliation.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OwnerCompletes { get; internal set; }

    /// <summary>True once irreversible deletes or log rewrites committed, so a force stop acts as a soft cancel.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WorkCommitted { get; internal set; }

    /// <summary>Revision of the last row sent for this operation.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long Revision { get; set; }

    /// <summary>Revision of the operation's first terminal row; 0 while it is live.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long CompletedRevision { get; set; }

    /// <summary>True once a worker runs this operation, so a cancel no longer finishes it as parked.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WorkerStarted { get; set; }

    /// <summary>The least visible this run may be drawn, raised when a more visible waiting run hands
    /// it its work.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RunVisibility VisibilityFloor { get; set; } = RunVisibility.Hidden;

    /// <summary>The visibility frozen at completion, so a later notice change cannot redraw an ended run.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RunVisibility? CompletedVisibility { get; set; }

    /// <summary>The operation doing this run's work at completion, frozen then because the handoff link
    /// is removed once that operation is reaped.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? NextOperationId { get; set; }

    /// <summary>True once someone closed this kept ending; it is reaped right after.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Closed { get; set; }

    /// <summary>True while a repair this operation owes runs; the row is kept until it ends.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Repairing { get; set; }

    /// <summary>Why the operation's repair failed out; the row is kept until someone closes it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RepairError { get; set; }

    /// <summary>The failed repair's key and the values its sentence names; null when the failure carries no key values.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RunWarning? RepairFailureReason { get; set; }

    /// <summary>The error text behind a failed run whose message is a locale key; the run row's error.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ErrorDetail { get; set; }

    /// <summary>The datasource a failed log processing run stopped on; the value its error key's text names.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FailedDatasource { get; set; }

    /// <summary>The database error that stopped that datasource, when there was one.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DatabaseError { get; set; }

    /// <summary>What the run left undone, one per locale key; read and written under the operation's lock.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<RunWarning> Warnings { get; } = new();

    /// <summary>The failure's key and the values its sentence names; set only for a failure whose error is its own stage key.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RunWarning? FailureReason { get; set; }

    /// <summary>Failures in a row for the schedule this kept ending belongs to; written by the schedule registry.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int ConsecutiveFailures { get; set; }

    /// <summary>True when a later run of the same schedule succeeded after this kept ending.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LatestRunSucceeded { get; set; }

    /// <summary>
    /// Indicates if the operation completed successfully.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Indicates if the operation was canceled.
    /// </summary>
    public bool Canceled { get; set; }

    /// <summary>
    /// CancellationTokenSource for canceling the operation.
    /// Not serialized to JSON responses.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationTokenSource? CancellationTokenSource { get; set; }

    /// <summary>
    /// Reference to an associated process for force kill capability.
    /// Not serialized to JSON responses.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Process? AssociatedProcess { get; set; }

    /// <summary>
    /// Indicates if the operation is currently being canceled.
    /// </summary>
    public bool IsCanceling => CancellationTokenSource?.IsCancellationRequested ?? false;

    /// <summary>
    /// Additional metadata specific to the operation type.
    /// Not serialized to JSON responses.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public object? Metadata { get; set; }

    /// <summary>Invoked exactly once when the operation reaches a terminal state, so the owning
    /// service can reset its local state (e.g. null _currentOperationId / _cts) regardless
    /// of which path completed the op (worker finally vs universal force-kill).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action? OnTerminalCleanup { get; set; }

    /// <summary>Invoked EXACTLY ONCE inside <c>UnifiedOperationTracker.CompleteOperation</c>
    /// (CompletedFlag-gated), fire-and-forget, so the owning service emits its terminal SignalR
    /// event from a single place regardless of which path completed the op (worker success,
    /// worker OCE-catch, or universal force-kill). Receives a strongly-typed
    /// <see cref="OperationTerminalInfo"/>. Must not throw (exceptions are swallowed/logged like
    /// <see cref="OnTerminalCleanup"/>). This is the sole source of an operation's terminal SignalR
    /// event on every completion path (worker success, worker OCE-catch, and universal force-kill).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<OperationTerminalInfo, Task>? OnTerminalEmit { get; set; }

    /// <summary>0 = not yet completed, 1 = completed. Guards CompleteOperation against double-fire.
    /// Use Interlocked.CompareExchange.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int CompletedFlag; // plain int field (NOT a property) so Interlocked can take a ref
}
