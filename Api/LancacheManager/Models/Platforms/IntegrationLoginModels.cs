// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public sealed record IntegrationCaller(Guid? AccountId, Guid? SessionId, bool AuthenticationEnabled, bool OwnsInstallation = false);

public sealed record IntegrationLogin(
    Guid AttemptId,
    long Generation,
    Guid? AccountId,
    Guid? SessionId,
    DateTime ExpiresAtUtc,
    bool Shared,
    bool Recover);

public sealed record IntegrationAccess(
    bool CanManage,
    bool CanSignIn,
    bool CanLogout,
    bool CanCancel,
    bool CanRecover,
    string? OwnershipReason,
    Guid? AttemptId = null,
    DateTime? LoginExpiresAtUtc = null)
{
    /// <summary>
    /// This access while a sign-in runs that the store no longer counts as pending: nobody can start or take over a
    /// sign-in until it ends. A sign-in that was refused anyway keeps its own reason.
    /// </summary>
    public IntegrationAccess WhileLoginRuns() =>
        CanSignIn || CanRecover
            ? this with { CanSignIn = false, CanRecover = false, OwnershipReason = "login-in-progress" }
            : this;
}

/// <summary>How one sign-in ended, kept by its attempt id for a browser that missed the ending.</summary>
public sealed record IntegrationLoginEnding(
    Guid AttemptId,
    OperationStatus Status,
    string StageKey,
    Dictionary<string, object?>? Context = null);

/// <summary>
/// How one sign-in on a prefill daemon session ended, kept by the session's attempt number for a browser that missed
/// the ending. The prefill counterpart of <see cref="IntegrationLoginEnding"/>: a daemon session numbers its sign-ins
/// instead of giving each one an id.
/// </summary>
public sealed record PrefillLoginEnding(
    long LoginAttempt,
    OperationStatus Status,
    string StageKey,
    IReadOnlyDictionary<string, object?>? Context = null);

public sealed class IntegrationLoginRequest
{
    public Guid? AttemptId { get; set; }
    public bool Recover { get; set; }
}
