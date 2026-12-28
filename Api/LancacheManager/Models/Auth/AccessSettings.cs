// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Models;

public sealed class AccessSettings
{
    public const int RequiredSetupVersion = 11007;

    public AccountMode? Mode { get; set; }
    public int SetupVersion { get; set; }
    public long Revision { get; set; }
    public List<OidcSettings> Logins { get; set; } = [];
    public OidcSettings? Oidc { get; set; }
    public OidcSettings? PendingOidc { get; set; }
    public AccountMode? PendingMode { get; set; }
}

public sealed class OidcSettings
{
    public string Id { get; set; } = "customOidc";
    public LoginKind Kind { get; set; } = LoginKind.CustomOidc;
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string? ClientSecret { get; set; }
    public string DisplayName { get; set; } = "OpenID Connect";
    public string? Tenant { get; set; }
    public string? TeamId { get; set; }
    public string? KeyId { get; set; }
    public string? PrivateKey { get; set; }
    public List<string> AllowedSubjects { get; set; } = [];

    /// <summary>
    /// The address in force when <see cref="AllowedSubjects"/> and the issuer were saved, also when an
    /// environment variable supplied it and <see cref="Authority"/> stays empty. Null on a row an earlier
    /// version wrote. Empty while a service waits for its test sign-in with a list from such a row that names no
    /// issuer either.
    /// </summary>
    public string? SavedAuthority { get; set; }

    /// <summary>
    /// The issuer this service names in its tokens, stored with the first sign-in that shows it. It can be
    /// set while no <see cref="OwnerSubject"/> is.
    /// </summary>
    public string? OwnerIssuer { get; set; }
    public string? OwnerSubject { get; set; }
    public Guid? OwnerAccountId { get; set; }
    public Dictionary<string, Guid> AccountIds { get; set; } = [];

    /// <summary>
    /// Link keys of deleted accounts whose entry in <see cref="AllowedSubjects"/> could not be found,
    /// because no issuer was stored yet. The next sign-in with such a key is refused and takes its ID off
    /// the list.
    /// </summary>
    public List<string> DeletedAccountKeys { get; set; } = [];
    public int IdentityVersion { get; set; }
    public long Revision { get; set; }

    public OidcSettings Copy() => new()
    {
        Id = Id,
        Kind = Kind,
        Authority = Authority,
        ClientId = ClientId,
        ClientSecret = ClientSecret,
        DisplayName = DisplayName,
        Tenant = Tenant,
        TeamId = TeamId,
        KeyId = KeyId,
        PrivateKey = PrivateKey,
        AllowedSubjects = [.. AllowedSubjects],
        SavedAuthority = SavedAuthority,
        OwnerIssuer = OwnerIssuer,
        OwnerSubject = OwnerSubject,
        OwnerAccountId = OwnerAccountId,
        AccountIds = new Dictionary<string, Guid>(AccountIds, StringComparer.Ordinal),
        DeletedAccountKeys = [.. DeletedAccountKeys],
        IdentityVersion = IdentityVersion,
        Revision = Revision
    };
}
