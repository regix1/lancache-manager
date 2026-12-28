// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services.SteamPrefill;

public sealed class DaemonRun
{
    public required Guid PrefillRunId { get; init; }
    public required string SessionId { get; init; }
    public required string DaemonInstanceId { get; init; }
    public Guid? PrefillScheduleId { get; init; }
    public string? ScheduleName { get; init; }
    public string? NotificationMode { get; init; }
    public Guid? ParentOperationId { get; init; }
    public required DaemonRunOptions Options { get; init; }
    public required DaemonRunSnapshot Snapshot { get; set; }
    public PrefillState PrefillState { get; set; } = PrefillState.Running;
    public PrefillProgress? LastProgress { get; set; }
    public SemaphoreSlim PrefillWork { get; } = new(1, 1);
    /// <summary>A reconcile found the run's work busy; the holder reads the run again when it releases.</summary>
    public bool ReconcileRequested { get; set; }
    public int TerminalCompletedFlag;
    public int TerminalSavePending;
    public long LastProgressTicksUtc;
    public long LastProgressBytes { get; set; }

    /// <summary>
    /// Time elapsed since this run last moved bytes, or null when no progress timestamp is set.
    /// </summary>
    public TimeSpan? SilentFor(DateTime nowUtc)
    {
        var ticks = Volatile.Read(ref LastProgressTicksUtc);
        return ticks == 0 ? null : nowUtc - new DateTime(ticks, DateTimeKind.Utc);
    }
    /// <summary>The snapshot the shown speed was last measured from.</summary>
    public DaemonRunSnapshot? SpeedSample { get; set; }
    public double BytesPerSecond { get; set; }
    public bool Recovering { get; set; }
    public bool CancelRequested { get; set; }
    public string? CancelReason { get; set; }
    /// <summary>The database refused the cancel's save, so the next pass that reads the session's runs saves it.</summary>
    public bool CancelUnsaved { get; set; }
    /// <summary>Set once when the cancel is first recorded; the expiry pass ends a run still running past it.</summary>
    public DateTime? CancelDeadlineUtc { get; set; }
    /// <summary>Set once when the run starts reconnecting: the expiry pass ends it if it is still reconnecting then.</summary>
    public DateTime? ReconnectDeadlineUtc { get; set; }
    /// <summary>Recovery checks in a row that could not read the run while it reconnects; changed only with <see cref="Interlocked"/>.</summary>
    public int FailedRecoveryChecks;
    public bool AdmissionPending { get; set; }
    /// <summary>A cancel arrived while Start waited for the daemon's admission; Start sends it once admission ends.</summary>
    public bool CancelAfterAdmission { get; set; }
    public bool HistoryIncomplete { get; set; }
    /// <summary>
    /// The run was listed from its saved row or from the daemon, not by a Start, so a removal or clear of its files may
    /// have run while no list showed it.
    /// </summary>
    public bool TakenBack { get; init; }
    private readonly HashSet<string> _waitingAppIds = new(StringComparer.Ordinal);
    private string? _waitingGeneration;

    /// <summary>
    /// Keeps the games a read showed waiting. The read began under <paramref name="cacheGeneration"/> while nothing
    /// removed files, so such a game downloads into the cache as it is under that generation. Games read under another
    /// generation are dropped. Called only while <see cref="PrefillWork"/> is held.
    /// </summary>
    public void KeepWaitingGames(string? cacheGeneration, IEnumerable<DaemonRunItem> items)
    {
        if (_waitingGeneration != cacheGeneration) _waitingAppIds.Clear();
        _waitingGeneration = cacheGeneration;
        _waitingAppIds.UnionWith(items.Where(item => item is { State: "queued", Result: null }).Select(item => item.AppId));
    }

    /// <summary>True when a read that began under this generation showed the game waiting.</summary>
    public bool WasReadAsWaiting(string appId, string? cacheGeneration)
        => _waitingGeneration == cacheGeneration && _waitingAppIds.Contains(appId);

    public string? ErrorStageKey { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public bool IsActive => TerminalCompletedFlag != 2;
    /// <summary>
    /// Null for a run on a picked value. For an Auto run, the most it may get: the guest limit, else
    /// <see cref="DaemonStatus.RequestCeiling"/>, never above the session's advertised ceiling.
    /// </summary>
    public int? AutoConcurrencyCap { get; init; }
    /// <summary>
    /// The request count the daemon runs now. Starts at the options' value and changes only after the daemon
    /// accepts a new one; 0 means unknown (after a failed send or a restore), so the next pass sends.
    /// </summary>
    public int CurrentMaxConcurrency { get; set; }
    /// <summary>
    /// The addresses the cache logs for this run. A run on a daemon that advertises <c>addressProbe</c> starts
    /// empty and gets the client address the cache logged for its tagged request; other runs copy the session's
    /// list at start. Written by <c>ApplyMeasuredAddresses</c> and read by the live tracker without a lock, so a
    /// change is one reference write of a new list.
    /// </summary>
    public IReadOnlyList<string> PrefillAddresses { get; set; } = [];
    public Dictionary<string, DaemonRunItem> Items { get; } = new(StringComparer.Ordinal);
    public TaskCompletionSource<DaemonRunStatus> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
