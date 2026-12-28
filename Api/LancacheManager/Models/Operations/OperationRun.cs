// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace LancacheManager.Models;

/// <summary>
/// How the notification bar draws a run: a full card, a background row, or nothing. Declared from
/// most to least visible, so the smaller value is the more visible one.
/// </summary>
[JsonConverter(typeof(RunVisibilityJsonConverter))]
public enum RunVisibility { Card, Background, Hidden }

/// <summary>
/// Serializes <see cref="RunVisibility"/> as camelCase strings ("card", "background", "hidden"), the
/// same way <see cref="NotificationModeJsonConverter"/> does for its enum.
/// </summary>
internal sealed class RunVisibilityJsonConverter : JsonStringEnumConverter<RunVisibility>
{
    public RunVisibilityJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>
/// One tracked operation as the browser's run list draws it. Sent to account holders on every state
/// change and returned in bulk by the run-list endpoint, so the browser keeps exactly one entry per run.
/// </summary>
/// <param name="Target">The game, service or other target named in <paramref name="Name"/>, so the browser
/// can pair it with the reader's own title; null when the name has none.</param>
/// <param name="ScheduleKey">The schedule whose run this is, read from its type; null for a run no schedule owns.</param>
/// <param name="BlockedByOperationType">Wire type of the operation the waiting run is parked behind, the same form
/// as <paramref name="OperationType"/>; null when unknown.</param>
/// <param name="BlockedByTarget">The target that blocker works on; null when it has none.</param>
/// <param name="BlockedByTargetKind">The scope kind of <paramref name="BlockedByTarget"/>, the same values as
/// <paramref name="TargetKind"/>; null when the blocker's scope is bulk.</param>
/// <param name="BlockedByDatasource">The datasource that blocker works in when it is a log removal or the clear of one
/// datasource; null otherwise.</param>
/// <param name="PreviousOperationId">The waiting operation this run took over from, set on its first row.</param>
/// <param name="NextOperationId">The final operation doing this run's work after it handed it on (the end
/// of the handoff chain), the same meaning as <see cref="OperationStatusResponse.NextOperationId"/>; null
/// when nothing took over.</param>
/// <param name="Warnings">What the run left undone, each a locale key and the values its text names;
/// empty when it did everything. A completed or canceled run with one is drawn as a kept amber card.</param>
/// <param name="Retained">True for an ending that stays until someone closes its card.</param>
/// <param name="Closed">True on the one row sent when a kept ending is closed.</param>
/// <param name="Repairing">True while a repair the run owes is running; the row stays until it ends.</param>
/// <param name="RepairError">Why the run's repair failed out, which keeps the row until it is closed;
/// null when no repair failed.</param>
/// <param name="RepairFailureReason">The failed repair's key and the values its sentence names; null when no repair failed with key values.</param>
/// <param name="FullRepair">True when the run is the one full repair per datasource that a set-aside
/// repair file starts.</param>
/// <param name="LiveIngest">True for a live log ingest pass; the browser keeps only its kept failure.</param>
/// <param name="IntegrationLogin">True for a mapping sign-in run, which belongs to no schedule.</param>
/// <param name="OwnerSessionId">The auth session whose browser alone draws this run; null for everyone.</param>
/// <param name="CompletedRevision">The revision of the run's first terminal row, which orders endings;
/// null while the run is live.</param>
/// <param name="Revision">Rises by exactly one for every row sent, in send order.</param>
/// <param name="ScanMode">Wire form of the scan mode a corruption scan or a game detection runs in; null otherwise.
/// The browser names it beside the waiting line's title.</param>
/// <param name="BlockedByFullRepair">True when the waiting run is parked behind a full cache repair, whose
/// <paramref name="BlockedByOperationType"/> is cache clearing.</param>
/// <param name="ScanThreshold">The miss threshold of a repeated-miss corruption scan; null otherwise, a structural scan included.</param>
/// <param name="ScanLookbackDays">The lookback window, in days, of a repeated-miss corruption scan; null otherwise, a structural scan included.</param>
/// <param name="WaitingForDownload">True when a download writing to the cache holds the waiting run back; the browser
/// then says it waits for downloads unless a blocker is named.</param>
/// <param name="FailedDatasource">The datasource a failed log processing run stopped on, which its error key's text
/// names; null for every other run.</param>
/// <param name="Datasource">The datasource a log removal or a waiting request for one works in, or the one a cache clear
/// was asked for; null for a clear of all datasources and for every other run.</param>
/// <param name="DatabaseError">The database error that stopped that datasource; null when there was none.</param>
/// <param name="FailureReason">A failed run's key and the values its sentence names; null for every other run.</param>
/// <param name="WaitingForLogLock">True while the run waits for the log file lock with no tracked operation holding it.</param>
/// <param name="TargetKind">Typed scope kind for the run's target (<c>steam</c>, <c>epic</c>, <c>named</c>, or <c>service</c>); null for bulk runs and runs without a removal scope.
/// A waiting run sends the scope it asked for, never the scope it is parked on.</param>
/// <param name="TargetKey">Typed scope key paired with <paramref name="TargetKind"/>; null when <paramref name="TargetKind"/> is null.</param>
/// <param name="ResultExpiresAt">UTC time until which a finished cache file count's stored result stays valid; null for every other run.</param>
/// <param name="FilesDeleted">Cache files deleted by a finished removal run carrying <see cref="RemovalMetrics"/>; null while live or when absent.</param>
/// <param name="BytesFreed">Cache bytes freed by a finished removal run carrying <see cref="RemovalMetrics"/>; null while live or when absent.</param>
public sealed record OperationRun(
    Guid OperationId, string OperationType, string Name, string? Target, string? ScheduleKey, string Status,
    RunVisibility Visibility, double PercentComplete, string Message, string? Error, string? BlockedByName,
    string? BlockedByOperationType, string? BlockedByTarget, string? BlockedByTargetKind, string? BlockedByDatasource,
    Guid? PreviousOperationId, Guid? ParentOperationId, Guid? NextOperationId, IReadOnlyList<RunWarning> Warnings,
    bool Retained, bool Closed, bool Repairing, string? RepairError, RunWarning? RepairFailureReason, bool FullRepair, int ConsecutiveFailures,
    bool LatestRunSucceeded, Guid? ScheduleId,
    PrefillPlatform? ServiceId, bool LiveIngest, bool IntegrationLogin, Guid? OwnerSessionId,
    long? CompletedRevision, DateTime StartedAt, long Revision, string? ScanMode, bool BlockedByFullRepair,
    int? ScanThreshold, int? ScanLookbackDays, bool WaitingForDownload, string? FailedDatasource, string? Datasource, string? DatabaseError,
    RunWarning? FailureReason, bool WaitingForLogLock, string? TargetKind, string? TargetKey,
    DateTime? ResultExpiresAt, int? FilesDeleted, long? BytesFreed);

/// <summary>
/// Every tracked run plus the revision read before they were listed, so the browser drops a run
/// missing from the list only when it has seen nothing newer about it.
/// </summary>
public sealed record OperationRunsSnapshot(IReadOnlyList<OperationRun> Runs, long Revision);

/// <summary>
/// One thing a run left undone, as the browser words it: a locale key and the values its text
/// names (a folder, a file count, a list of datasources). It also carries a failed run's reason.
/// </summary>
public sealed record RunWarning(string StageKey, IReadOnlyDictionary<string, object?> Context)
{
    public static RunWarning FromKey(string stageKey) => new(stageKey, new Dictionary<string, object?>());
}
