// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Core.Services.Xbox;

/// <summary>
/// Auth-status response for the REST <c>auth-status</c> endpoint. Mirrors <c>EpicMappingAuthStatus</c>.
/// Serialized camelCase over REST + SignalR -&gt; the frontend sees
/// <c>isAuthenticated/displayName/lastCollectionUtc/gamesDiscovered</c>.
/// </summary>
public class XboxMappingAuthStatus
{
    public bool CanManage { get; set; }
    public bool CanSignIn { get; set; }
    public bool CanLogout { get; set; }
    public bool CanCancel { get; set; }
    public bool CanRecover { get; set; }
    public string? OwnershipReason { get; set; }
    public Guid? AttemptId { get; set; }
    public DateTime? LoginExpiresAtUtc { get; set; }
    public bool IsAuthenticated { get; set; }
    /// <summary>
    /// True while a login is saved but the last try to renew it ended for another reason than a refusal, so the app is not
    /// signed in and the next refresh tries again.
    /// </summary>
    public bool LoginUnchecked { get; set; }
    public string? DisplayName { get; set; }
    public DateTime? LastCollectionUtc { get; set; }
    public int GamesDiscovered { get; set; }
    /// <summary>
    /// True while a device-code login attempt is still alive - the approval wait AND the catalog
    /// harvest that follows approval, unlike <c>AwaitingSignIn</c> which covers only the wait.
    /// </summary>
    public bool LoginInProgress { get; set; }
    /// <summary>
    /// The ending of the sign-in the caller asked about by its attempt id, once it ended. A browser that missed the ending
    /// event reads how its own sign-in ended here.
    /// </summary>
    public IntegrationLoginEnding? LoginEnding { get; set; }
    /// <summary>
    /// Approximate expiry of the MSA refresh token: last-auth time + ~90 days.
    /// Slides forward on each auto-renew (startup reconnect and the 12h schedule).
    /// Null when not authenticated.
    /// </summary>
    public DateTime? ExpiresAtUtc { get; set; }
}

/// <summary>
/// Device-code challenge returned by <c>POST auth/login</c>. The frontend renders
/// <see cref="UserCode"/> + <see cref="VerificationUri"/> for the user; completion arrives via SignalR.
/// </summary>
public class XboxDeviceCodeChallenge
{
    public Guid AttemptId { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public string UserCode { get; set; } = string.Empty;
    public string VerificationUri { get; set; } = string.Empty;
    public int Interval { get; set; }
}

/// <summary>
/// Result of a single Xbox catalog refresh pass: CDN patterns newly persisted + downloads re-tagged.
/// </summary>
public class XboxCatalogRefreshResult
{
    public int NewPatterns { get; set; }
    public int Resolved { get; set; }
}
