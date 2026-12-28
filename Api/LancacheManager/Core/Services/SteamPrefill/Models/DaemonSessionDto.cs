// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Core.Services.SteamPrefill;

/// <summary>
/// DTO for daemon session information
/// </summary>
public class DaemonSessionDto
{
    public IReadOnlyList<DaemonRunStatus> Runs { get; set; } = [];
    /// <summary>The negotiated daemon instance. Null before status negotiation or for legacy daemons.</summary>
    public string? DaemonInstanceId { get; set; }
    public IReadOnlyList<string> Features { get; set; } = [];
    /// <summary>The most runs the daemon allows at once. Null before status negotiation or for an outdated daemon.</summary>
    public int? MaxConcurrentRuns { get; set; }
    public int ActiveRunCount { get; set; }
    public bool Recovering { get; set; }
    public string Id { get; set; } = string.Empty;
    public Guid UserId { get; set; }
    public string ContainerName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;

    /// <summary>
    /// The failure reason recorded on the session. Null while the session has not recorded a failure,
    /// which is the normal state for every healthy session.
    /// </summary>
    public string? ErrorMessage { get; set; }

    public string AuthState { get; set; } = string.Empty;

    /// <summary>
    /// How this session's last sign-in ended, by its attempt number, so a browser that missed the auth-state event
    /// reads it on its next subscribe. Null until a sign-in on this session has ended.
    /// </summary>
    public PrefillLoginEnding? LoginEnding { get; set; }

    /// <summary>The session's current sign-in attempt number, so a dialog that starts a new sign-in knows which ending it replaces.</summary>
    public long LoginAttempt { get; set; }

    /// <summary>The i18n key of what a person's Log in waits for before it starts. Null when it waits for nothing.</summary>
    public string? LoginWaitKey { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// True when this is a guest/temporary container whose <see cref="ExpiresAt"/> reflects the
    /// manager-enforced, per-service guest permission duration cap. The UI can use this to render a
    /// lifetime countdown from <see cref="ExpiresAt"/> distinct from the standard session timeout.
    /// </summary>
    public bool IsTemporary { get; set; }

    /// <summary>
    /// True when this is a persistent admin session that the reaper will never tear down. When past
    /// its expiry the session is flagged <see cref="NeedsRelogin"/> instead of being terminated.
    /// </summary>
    public bool IsPersistent { get; set; }

    /// <summary>
    /// True when a persistent session has expired and now requires the admin to re-login.
    /// </summary>
    public bool NeedsRelogin { get; set; }

    /// <summary>
    /// Live health of the container, derived from its current status, stall reading, and sign-in state.
    /// </summary>
    public DaemonSessionHealth Health { get; set; }

    // Client info for admin visibility

    /// <summary>
    /// The client address the session was created from. Null when the request carried no remote
    /// address, which happens for sessions the manager itself starts rather than a browser.
    /// </summary>
    public string? IpAddress { get; set; }

    /// <summary>
    /// Operating system parsed from the creating request's user agent. Null when the request sent no
    /// user agent or the agent could not be recognized.
    /// </summary>
    public string? OperatingSystem { get; set; }

    /// <summary>
    /// Browser parsed from the creating request's user agent. Null when the request sent no user
    /// agent or the agent could not be recognized.
    /// </summary>
    public string? Browser { get; set; }

    public DateTime LastSeenAt { get; set; }

    /// <summary>
    /// The prefill account this session is logged in as. Null before the login completes, and always
    /// null for the anonymous platforms that have no account at all.
    /// </summary>
    public string? AccountUsername { get; set; }

    public string Platform { get; set; } = "Steam";

    /// <summary>
    /// Platform-agnostic display name, falling back to <see cref="AccountUsername"/>. Null for the
    /// same reason that name is null: no login has completed, or the platform has no account.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Network diagnostics results (internet connectivity and DNS resolution tests). Null when the
    /// container's connectivity test did not run or did not finish, so the session was created
    /// without a result to report.
    /// </summary>
    public NetworkDiagnostics? NetworkDiagnostics { get; set; }

    public static DaemonSessionDto FromSession(DaemonSession session)
    {
        var capabilities = session.Capabilities is { SupportsConcurrentPrefill: true } negotiated ? negotiated : null;
        // A stop in progress keeps Failed inside the server so every guard refuses work; it is not a failure.
        var status = session.IsStopping && session.Status == DaemonSessionStatus.Failed
            ? DaemonSessionStatus.Canceled : session.Status;
        return new DaemonSessionDto
        {
            Id = session.Id,
            Runs = session.Runs.Values.OrderBy(run => run.Snapshot.StartedAt).ThenBy(run => run.PrefillRunId)
                .Select(FromRun).ToArray(),
            DaemonInstanceId = session.Capabilities?.DaemonInstanceId,
            Features = capabilities?.Features?.ToArray() ?? [],
            MaxConcurrentRuns = capabilities?.MaxConcurrentRuns,
            ActiveRunCount = session.Runs.Values.Count(run => run.IsActive),
            Recovering = session.Recovering,
            UserId = session.UserId,
            ContainerName = session.ContainerName,
            Status = status.ToString(),
            ErrorMessage = session.ErrorMessage,
            AuthState = session.AuthState.ToString(),
            LoginEnding = session.LastLoginEnding,
            LoginAttempt = session.LoginAttempt,
            LoginWaitKey = session.LoginWaitKey,
            CreatedAt = session.CreatedAt,
            ExpiresAt = session.ExpiresAt,
            IsTemporary = session.IsTemporary,
            IsPersistent = session.IsPersistent,
            NeedsRelogin = session.NeedsRelogin,
            Health = status == DaemonSessionStatus.Failed ? DaemonSessionHealth.Failed
                : session.Stalled ? DaemonSessionHealth.Stalled
                : session.NeedsRelogin || (session.IsPersistent && session.AuthState != DaemonAuthState.Authenticated
                    && session.Platform.ToPrefillPlatform()!.Value.RequiresLogin()) ? DaemonSessionHealth.NeedsSignIn
                : DaemonSessionHealth.Running,
            IpAddress = session.IpAddress,
            OperatingSystem = session.OperatingSystem,
            Browser = session.Browser,
            LastSeenAt = session.LastSeenAt,
            AccountUsername = session.AccountUsername,
            Platform = session.Platform,
            Username = session.Username ?? session.AccountUsername,
            NetworkDiagnostics = session.NetworkDiagnostics
        };
    }

    /// <summary>
    /// Returns a shallow copy with both account name fields cleared, leaving this instance untouched
    /// so later serializers still see the full names.
    /// </summary>
    public DaemonSessionDto WithoutAccount()
    {
        DaemonSessionDto copy = (DaemonSessionDto)MemberwiseClone();
        copy.Username = null;
        copy.AccountUsername = null;
        return copy;
    }

    public static DaemonRunStatus FromRun(DaemonRun run) => new()
    {
        RunId = run.PrefillRunId,
        SessionId = run.SessionId,
        DaemonInstanceId = run.DaemonInstanceId,
        ScheduleId = run.PrefillScheduleId,
        ScheduleName = run.ScheduleName,
        Options = run.Options,
        CurrentMaxConcurrency = run.CurrentMaxConcurrency,
        AutoConcurrencyCap = run.AutoConcurrencyCap,
        NotificationMode = run.NotificationMode,
        ParentOperationId = run.ParentOperationId,
        Snapshot = run.Snapshot,
        Progress = run.LastProgress,
        Recovering = run.Recovering,
        CancelRequested = run.CancelRequested,
        HistoryIncomplete = run.HistoryIncomplete,
        CompletedAtUtc = run.CompletedAtUtc
    };
}
