// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

/// <summary>
/// Refusal body for creating the account that owns the installation. <see cref="StageKey"/> is the
/// i18n key the browser renders; <see cref="Error"/> is the English sentence a client that does not
/// localize falls back to, so both travel on every refusal.
/// </summary>
public class AccountSetupRefusalResponse
{
    /// <summary>No API key was sent, or the one that was sent does not match this installation.</summary>
    public const string ApiKeyRequired = "errors.accountSetup.apiKeyRequired";

    /// <summary>The window the application opens at startup has already passed.</summary>
    public const string ClaimWindowClosed = "errors.accountSetup.claimWindowClosed";

    /// <summary>
    /// Same window, refused for password recovery rather than first-account creation. Its own key
    /// because the sentence names a different action, and an operator reading "the first account"
    /// while trying to recover a password would think they had the wrong endpoint.
    /// </summary>
    public const string RecoveryWindowClosed = "errors.accountSetup.recoveryWindowClosed";

    /// <summary>
    /// Somebody already owns this installation. The same refusal whether the count read it or the
    /// insert ran into it, so both paths name it with this key rather than two that drift apart.
    /// </summary>
    public const string AccountExists = "errors.accountSetup.accountExists";

    /// <summary>
    /// The name a password recovery was asked for does not belong to the main administrator, or the
    /// installation has no main administrator yet. One key for both, because recovery resets exactly
    /// one account and everything else is the same refusal from the caller's side.
    /// </summary>
    public const string MainAdminNotFound = "errors.accountSetup.mainAdminNotFound";

    /// <summary>
    /// Sign-in is turned off on a finished setup, and that mode keeps no accounts. The first
    /// administrator is created after sign-in is turned back on.
    /// </summary>
    public const string SignInOff = "errors.accountSetup.signInOff";

    public string StageKey { get; set; } = string.Empty;

    public string Error { get; set; } = string.Empty;

    /// <summary>The refusal once the hour for creating the first account is over.</summary>
    public static AccountSetupRefusalResponse AfterClaimWindow() => new()
    {
        StageKey = ClaimWindowClosed,
        Error = "The window for creating the first account has closed. Restart the application to reopen it."
    };
}
