// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public sealed class AccessSetupRequest
{
    public required AccountMode Mode { get; set; }
    public string ApiKey { get; set; } = string.Empty;
    public bool Recovery { get; set; }
    public bool AcknowledgeUnauthenticated { get; set; }

    /// <summary>
    /// The account count the person confirmed deleting when switching to unauthenticated access, which
    /// deletes every account. Left out, or different from the count at the time of the save, the switch
    /// is answered with an <see cref="AccountRefusalResponse"/> whose stage key is
    /// <see cref="AccountRefusalResponse.WipeConfirmRequired"/> and whose context holds the current
    /// count, and nothing is saved.
    /// </summary>
    public int? ConfirmedAccountCount { get; set; }
    public LoginSetupRequest? Login { get; set; }
    public OidcSetupRequest? Oidc { get; set; }
}

public sealed class LoginSetupRequest
{
    public required LoginKind Kind { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    /// <summary>Left out, the stored name stays; empty, the service's own name is used.</summary>
    public string? DisplayName { get; set; }
    public string? Tenant { get; set; }
    public string? Authority { get; set; }
    public string? TeamId { get; set; }
    public string? KeyId { get; set; }
    public string? PrivateKey { get; set; }
    /// <summary>
    /// The account IDs allowed to sign in. Left out, the stored list stays while the issuer is the
    /// same; an empty list allows only the owner.
    /// </summary>
    public List<string>? AllowedSubjects { get; set; }
}

public sealed class OidcSetupRequest
{
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    /// <summary>Left out, the stored name stays; empty, the service's own name is used.</summary>
    public string? DisplayName { get; set; }
    /// <summary>
    /// The account IDs allowed to sign in. Left out, the stored list stays while the issuer is the
    /// same; an empty list allows only the owner.
    /// </summary>
    public List<string>? AllowedSubjects { get; set; }
}

public sealed class AccessSetupResponse
{
    public bool Success { get; set; }
    public bool RequiresOidcTest { get; set; }
    public bool RequiresLoginTest { get; set; }
    public string? PendingLoginId { get; set; }
    public List<string> CallbackUrls { get; set; } = [];

    /// <summary>
    /// i18n key the setup shows when sign-in was switched off but an account or some sessions could
    /// not be removed. Null when the switch finished cleanly.
    /// </summary>
    public string? StageKey { get; set; }
}

public sealed class OidcStartRequest
{
    public string ApiKey { get; set; } = string.Empty;
    public bool Setup { get; set; }
    public bool Recovery { get; set; }
    public bool Owner { get; set; }
}

public sealed class LoginStartRequest
{
    public string LoginId { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public bool Setup { get; set; }
    public bool Recovery { get; set; }
    public bool Owner { get; set; }
}

public sealed class RemoveLoginRequest
{
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class LoginServiceResponse
{
    public required string Id { get; set; }
    public required LoginKind Kind { get; set; }
    public required string DisplayName { get; set; }
    /// <summary>
    /// The settings of this login that environment variables supply; names only, never values.
    /// Empty for a caller who is neither an account holder nor completing setup.
    /// </summary>
    public List<EnvironmentField> EnvironmentFields { get; set; } = [];

    /// <summary>
    /// The account IDs allowed to sign in. Sent to the main administrator, or to everybody while
    /// sign-in is off and no account exists; null for others, and when an environment variable sets
    /// the list.
    /// </summary>
    public List<string>? AllowedSubjects { get; set; }

    /// <summary>
    /// True when a list is stored and <see cref="AllowedSubjects"/> leaves it out. Told to whoever may set
    /// sign-in up: the main administrator, or everybody while no account exists or the server cannot tell
    /// whether one does. A form then says so instead of showing an empty list. Also true for the main
    /// administrator while the list was saved for another service than the one in use, or for one that a
    /// sign-in still has to show; <see cref="AllowedSubjects"/> is empty then.
    /// </summary>
    public bool AllowedSubjectsHidden { get; set; }
}

public sealed class OidcStartResponse
{
    public required string Url { get; set; }
}
