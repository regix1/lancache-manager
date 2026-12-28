// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;

namespace LancacheManager.Models;

/// <summary>
/// One account as the account-management screen reads it. The password hash is not on it: nothing
/// outside <see cref="UserAccount"/> ever needs to see one.
/// </summary>
public class AccountResponse
{
    public Guid Id { get; set; }

    public string Username { get; set; } = string.Empty;

    public SessionType Role { get; set; }

    public bool IsMainAdmin { get; set; }

    public bool IsDisabled { get; set; }

    /// <summary>
    /// Whether the caller's own account has a password to change. Null on every other account: who signs in
    /// without one is nobody else's business.
    /// </summary>
    public bool? HasPassword { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Null until the account signs in for the first time.</summary>
    public DateTime? LastLoginAtUtc { get; set; }

    /// <summary>
    /// When the name or password was last changed by an edit or by the person. Null until then,
    /// and <see cref="CreatedAtUtc"/> stands in.
    /// </summary>
    public DateTime? UpdatedAtUtc { get; set; }

    /// <summary>
    /// Version text of the stored name and password hash, a SHA-256 that changes with either of them,
    /// also when <see cref="UpdatedAtUtc"/> does not.
    /// </summary>
    public string Fingerprint { get; set; } = string.Empty;
}

/// <summary>Body of <c>POST /api/accounts</c>.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class CreateAccountRequest
{
    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;
}

/// <summary>Body of <c>PUT /api/accounts/{id}</c>.</summary>
public class EditAccountRequest
{
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// Null leaves the stored password alone, which is what renaming an account does. A value
    /// replaces it, which is the only way back in for an account that is not the main administrator:
    /// the recovery endpoint resets that one account and no other. Refused on the caller's own account, whose
    /// password changes through <c>POST /api/auth/password</c>.
    /// </summary>
    public string? Password { get; set; }

    /// <summary>
    /// The time the caller last read (<c>updatedAtUtc</c>, or <c>createdAtUtc</c> when null).
    /// Null writes without a version check so other callers keep working.
    /// </summary>
    public DateTime? ExpectedUpdatedAtUtc { get; set; }

    /// <summary>
    /// The <see cref="AccountResponse.Fingerprint"/> the caller last read. Null leaves the check to
    /// <see cref="ExpectedUpdatedAtUtc"/> alone.
    /// </summary>
    public string? ExpectedFingerprint { get; set; }
}

/// <summary>Body of <c>PUT /api/accounts/{id}/disabled</c>.</summary>
public class SetAccountDisabledRequest
{
    /// <summary>
    /// Required rather than defaulted: false is the zero value of the type, so an omitted field
    /// would read as "enable this account" whichever the caller meant.
    /// </summary>
    public required bool Disabled { get; set; }
}

/// <summary>Response for POST api/accounts/wipe.</summary>
public sealed class AccountWipeResponse : MessageResponse
{
    /// <summary>
    /// i18n key the page shows when every account was deleted but some sessions could not be ended.
    /// Null when every session ended.
    /// </summary>
    public string? StageKey { get; init; }

    /// <summary>
    /// Always-on prefill services whose login was not cleared within the wipe time limit.
    /// Empty when every service with a login was cleared.
    /// </summary>
    public IReadOnlyList<PrefillPlatform> FailedLoginServices { get; init; } = [];
}
