// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Security;

public sealed class AccessService
{
    public const string OidcScheme = "Oidc";
    public const string OidcSetupScheme = "OidcSetup";
    public const string GoogleScheme = "Google";
    public const string GoogleSetupScheme = "GoogleSetup";
    public const string GitHubScheme = "GitHub";
    public const string GitHubSetupScheme = "GitHubSetup";
    public const string MicrosoftScheme = "Microsoft";
    public const string MicrosoftSetupScheme = "MicrosoftSetup";
    public const string AppleScheme = "Apple";
    public const string AppleSetupScheme = "AppleSetup";
    public const string OidcCookieScheme = "OidcTemporary";
    public const string AppleCookieScheme = "AppleTemporary";

    private readonly StateService _stateService;
    private readonly IConfiguration _configuration;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly SignInEnvironment _environment;
    private readonly ILogger _logger;

    public AccessService(
        StateService stateService,
        IConfiguration configuration,
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<AccessService>? logger = null)
    {
        _stateService = stateService;
        _configuration = configuration;
        _dbContextFactory = dbContextFactory;
        var log = (ILogger?)logger ?? NullLogger.Instance;
        _logger = log;
        _environment = new SignInEnvironment(configuration, log);
        if (_environment.Logins.Count == 0 && _environment.Mode is null)
        {
            return;
        }

        var access = _stateService.GetState().Access;
        foreach (var (loginId, login) in _environment.Logins)
        {
            try
            {
                var stored = access.Logins.FirstOrDefault(settings =>
                        string.Equals(settings.Id, loginId, StringComparison.Ordinal))
                    ?? (string.Equals(access.Oidc?.Id, loginId, StringComparison.Ordinal) ? access.Oidc : null);
                // The row sign-ins use, and the service that waits for its test sign-in, whose list is not in force
                // either. An older second copy of the row can name another service and is not asked.
                OidcSettings? outOfForce = CopiesOf(access, loginId).FirstOrDefault(copy =>
                    (ReferenceEquals(copy, stored) || ReferenceEquals(copy, access.PendingOidc)) && ListOutOfForce(copy));
                if (outOfForce is not null && !AddressUnknown(outOfForce))
                {
                    log.LogWarning(
                        "The list of allowed users of the {LoginId} sign-in service was saved for another address than Security__Oidc__Authority names, so nobody on it can sign in. Save the list again for the new address",
                        loginId);
                }
                else if (outOfForce is { OwnerIssuer: not null })
                {
                    log.LogWarning(
                        "It is not known for which address the list of allowed users of the {LoginId} sign-in service was saved, so nobody on it can sign in. A sign-in at the service it was saved for brings the list back; otherwise save the list again",
                        loginId);
                }
                else if (outOfForce is not null)
                {
                    log.LogWarning(
                        "It is not known for which service the list of allowed users of the {LoginId} sign-in service was saved, so nobody on it can sign in. Save the list again",
                        loginId);
                }
                Validated(Merge(stored, login, _environment.Fields[loginId]));
            }
            catch (ValidationException ex)
            {
                log.LogError(
                    "The {LoginId} sign-in service set by Security__ environment variables is incomplete and is not used: {Reason}",
                    loginId,
                    ex.Message);
            }
        }
        if (_environment.Mode is AccountMode.Oidc or AccountMode.ApiKeyOidc && ActiveSettings(access).Count == 0)
        {
            log.LogError(
                "Security__SignInMode is {Mode} but no sign-in service is complete; running as ApiKeyPassword",
                _environment.Mode);
        }
    }

    public AccountMode GetMode()
        => GetMode(_stateService.GetState().Access);

    /// <summary>
    /// The account mode, the setup flag and whether <c>Security__SignInMode</c> decides the mode, all
    /// computed from one state read. The environment flag is false when that variable is unset, unknown,
    /// or an external sign-in mode that fell back to API key + password.
    /// </summary>
    public AccessModeState GetModeState()
    {
        var access = _stateService.GetState().Access;
        var mode = GetMode(access);
        return new AccessModeState(
            mode,
            IsSetupRequired(access),
            _environment.Mode is { } environmentMode && mode == environmentMode);
    }

    private AccountMode GetMode(AccessSettings access)
    {
        if (_environment.Mode is { } environmentMode)
        {
            // An external sign-in mode with no usable sign-in service would lock everyone out, and
            // turning sign-in off instead would open the server, so it runs as API key + password.
            return environmentMode is AccountMode.Oidc or AccountMode.ApiKeyOidc
                && ActiveSettings(access).Count == 0
                    ? AccountMode.ApiKeyPassword
                    : environmentMode;
        }

        if (access.Mode.HasValue)
        {
            return access.Mode.Value;
        }

        return _configuration.GetValue<bool>("Security:EnableAuthentication", true)
            ? AccountMode.ApiKeyPassword
            : AccountMode.Unauthenticated;
    }

    public bool IsSetupRequired()
        => IsSetupRequired(_stateService.GetState().Access);

    private bool IsSetupRequired(AccessSettings access)
    {
        var mode = GetMode(access);
        return !(_environment.Mode is { } environmentMode && mode == environmentMode
                && mode is AccountMode.Password or AccountMode.ApiKeyPassword or AccountMode.Unauthenticated)
            && access.SetupVersion < AccessSettings.RequiredSetupVersion;
    }

    public bool IsAuthenticationEnabled()
        => GetMode() != AccountMode.Unauthenticated;

    public bool RejectAccountlessAdminSession()
        => !IsSetupRequired() && GetMode() != AccountMode.Unauthenticated;

    public bool RequiresApiKeyForPassword()
        => GetMode() == AccountMode.ApiKeyPassword;

    public bool RequiresApiKeyForOidc()
        => GetMode() == AccountMode.ApiKeyOidc;

    public bool UsesPassword()
        => GetMode() is AccountMode.Password or AccountMode.ApiKeyPassword;

    public bool UsesOidc()
        => GetMode() is AccountMode.Oidc or AccountMode.ApiKeyOidc;

    public bool AllowsKeyRecovery()
        => !IsSetupRequired() && GetMode() == AccountMode.Unauthenticated;

    public bool AllowsOwnerPassword(UserAccount? account)
        => GetMode() is AccountMode.Unauthenticated or AccountMode.Oidc or AccountMode.ApiKeyOidc
            && account?.IsMainAdmin == true;

    public bool HasPendingOidc()
        => _stateService.GetState().Access.PendingOidc is not null;

    public LoginKind? GetPendingLoginKind()
        => _stateService.GetState().Access.PendingOidc?.Kind;

    public string? GetOidcDisplayName()
    {
        var access = _stateService.GetState().Access;
        return access.PendingOidc?.DisplayName
            ?? ActiveSettings(access).FirstOrDefault()?.DisplayName;
    }

    public bool HasOidcOwner()
        => ActiveSettings(_stateService.GetState().Access).Any(settings => settings.OwnerSubject is not null);

    public bool HasOwnerAccount(Guid accountId)
        => ActiveSettings(_stateService.GetState().Access)
            .Any(settings => settings.OwnerAccountId == accountId);

    public async Task<bool> HasOwnerPasswordAsync()
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var passwordHash = await context.UserAccounts
            .Where(account => account.IsMainAdmin)
            .Select(account => account.PasswordHash)
            .SingleOrDefaultAsync();
        return !string.IsNullOrEmpty(passwordHash);
    }

    public async Task<bool> CanUsePasswordAsync()
    {
        if (_configuration.GetValue<bool>("Runtime:DatabaseSetupPending"))
        {
            return true;
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();
        var owner = await context.UserAccounts
            .Where(account => account.IsMainAdmin)
            .Select(account => new { account.PasswordHash })
            .SingleOrDefaultAsync();
        return owner is null || !string.IsNullOrEmpty(owner.PasswordHash);
    }

    /// <summary>The logins that are complete enough to use, stored or set by the environment.</summary>
    /// <param name="includeAllowedSubjects">Whether the caller may read who is allowed to sign in.</param>
    /// <param name="mayConfigure">
    /// Whether the caller may set sign-in up, so a list that is not named to them is said to exist.
    /// </param>
    public List<LoginServiceResponse> GetLoginServices(bool includeAllowedSubjects = false, bool mayConfigure = false)
        => ActiveSettings(_stateService.GetState().Access)
            .Select(settings => LoginServiceOf(settings, includeAllowedSubjects, mayConfigure))
            .ToList();

    /// <summary>
    /// The logins environment variables set that are not complete enough to use. The setup screen
    /// still shows their environment-set fields read-only, because a save fills those from the
    /// environment whatever the screen sends. A caller who may set sign-in up also gets the stored
    /// logins that are not complete and have no variable, such as after one was removed.
    /// </summary>
    /// <param name="includeAllowedSubjects">Whether the caller may read who is allowed to sign in.</param>
    /// <param name="mayConfigure">Whether the caller may set sign-in up.</param>
    /// <param name="showsEnvironment">Whether the caller may know which logins only variables name.</param>
    public List<LoginServiceResponse> GetIncompleteLoginServices(
        bool includeAllowedSubjects = false,
        bool mayConfigure = false,
        bool showsEnvironment = true)
    {
        AccessSettings access = _stateService.GetState().Access;
        List<OidcSettings> active = ActiveSettings(access);
        List<OidcSettings> stored = StoredSettings(access);
        return _environment.Logins.Values
            .Where(login => showsEnvironment
                && stored.All(settings => !string.Equals(settings.Id, login.Id, StringComparison.Ordinal)))
            .Concat(stored.Where(settings =>
                mayConfigure || (showsEnvironment && _environment.Logins.ContainsKey(settings.Id))))
            .Where(settings => active.All(complete => !string.Equals(complete.Id, settings.Id, StringComparison.Ordinal)))
            .Select(settings => LoginServiceOf(settings, includeAllowedSubjects, mayConfigure))
            .ToList();
    }

    private LoginServiceResponse LoginServiceOf(OidcSettings settings, bool includeAllowedSubjects, bool mayConfigure)
    {
        List<EnvironmentField> fields = _environment.Fields.TryGetValue(settings.Id, out IReadOnlySet<EnvironmentField>? set)
            ? set.Order().ToList()
            : [];
        bool listStored = !fields.Contains(EnvironmentField.AllowedSubjects);
        OidcSettings? outOfForce = StoredRow(_stateService.GetState().Access, settings.Id) is { } stored && ListOutOfForce(stored)
            ? stored
            : null;
        // No sign-in can show that this list belongs to the service, so the next save has to name it again.
        bool namedAgain = includeAllowedSubjects
            && outOfForce is not null
            && AddressUnknown(outOfForce)
            && string.IsNullOrWhiteSpace(outOfForce.OwnerIssuer);
        return new LoginServiceResponse
        {
            Id = settings.Id,
            Kind = settings.Kind,
            DisplayName = settings.DisplayName,
            EnvironmentFields = fields,
            AllowedSubjects = includeAllowedSubjects && listStored
                ? [.. namedAgain ? outOfForce!.AllowedSubjects : settings.AllowedSubjects]
                : null,
            AllowedSubjectsHidden = mayConfigure
                && !namedAgain
                && (outOfForce is not null || (!includeAllowedSubjects && listStored && settings.AllowedSubjects.Count > 0))
        };
    }

    public List<string> GetOwnerLoginServices()
        => ActiveSettings(_stateService.GetState().Access)
            .Where(settings => settings.OwnerSubject is not null)
            .Select(settings => settings.Id)
            .ToList();

    public OidcSettings? GetLoginSettings(string loginId, bool setup)
    {
        var access = _stateService.GetState().Access;
        if (setup)
        {
            if (access.PendingOidc is { } pending
                && string.Equals(pending.Id, loginId, StringComparison.Ordinal))
            {
                return _environment.Logins.TryGetValue(loginId, out var login)
                    ? Usable(Merge(pending, login, _environment.Fields[loginId]))
                    : pending.Copy();
            }

            // With no pending login, the access step signs the owner in through a login the
            // environment completes on its own.
            return _environment.Logins.ContainsKey(loginId)
                ? ActiveSettings(access)
                    .FirstOrDefault(settings => string.Equals(settings.Id, loginId, StringComparison.Ordinal))
                    ?.Copy()
                : null;
        }

        return ActiveSettings(access)
            .FirstOrDefault(settings => string.Equals(settings.Id, loginId, StringComparison.Ordinal))
            ?.Copy();
    }

    public string? GetCompatibleLoginId(bool setup)
    {
        var access = _stateService.GetState().Access;
        if (setup)
        {
            if (access.PendingOidc is { } pending)
            {
                return pending.Id;
            }

            var environmentLogins = ActiveSettings(access)
                .Where(settings => _environment.Logins.ContainsKey(settings.Id))
                .ToList();
            return environmentLogins.Count == 1 ? environmentLogins[0].Id : null;
        }

        var active = ActiveSettings(access);
        return active.FirstOrDefault(settings => settings.Kind == LoginKind.CustomOidc)?.Id
            ?? (active.Count == 1 ? active[0].Id : null);
    }

    public static string GetScheme(LoginKind kind, bool setup)
        => (kind, setup) switch
        {
            (LoginKind.CustomOidc, false) => OidcScheme,
            (LoginKind.CustomOidc, true) => OidcSetupScheme,
            (LoginKind.Google, false) => GoogleScheme,
            (LoginKind.Google, true) => GoogleSetupScheme,
            (LoginKind.GitHub, false) => GitHubScheme,
            (LoginKind.GitHub, true) => GitHubSetupScheme,
            (LoginKind.Microsoft, false) => MicrosoftScheme,
            (LoginKind.Microsoft, true) => MicrosoftSetupScheme,
            (LoginKind.Apple, false) => AppleScheme,
            (LoginKind.Apple, true) => AppleSetupScheme,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    public static string GetCallbackPath(LoginKind kind, bool setup)
        => (kind, setup) switch
        {
            (LoginKind.CustomOidc, false) => "/api/auth/oidc/callback",
            (LoginKind.CustomOidc, true) => "/api/auth/oidc/setup-callback",
            (LoginKind.Google, false) => "/api/auth/login/google/callback",
            (LoginKind.Google, true) => "/api/auth/login/google/setup-callback",
            (LoginKind.GitHub, false) => "/api/auth/login/github/callback",
            (LoginKind.GitHub, true) => "/api/auth/login/github/setup-callback",
            (LoginKind.Microsoft, false) => "/api/auth/login/microsoft/callback",
            (LoginKind.Microsoft, true) => "/api/auth/login/microsoft/setup-callback",
            (LoginKind.Apple, false) => "/api/auth/login/apple/callback",
            (LoginKind.Apple, true) => "/api/auth/login/apple/setup-callback",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    public static bool TryReadScheme(string? scheme, out LoginKind kind, out bool setup)
    {
        (kind, setup) = scheme switch
        {
            OidcScheme => (LoginKind.CustomOidc, false),
            OidcSetupScheme => (LoginKind.CustomOidc, true),
            GoogleScheme => (LoginKind.Google, false),
            GoogleSetupScheme => (LoginKind.Google, true),
            GitHubScheme => (LoginKind.GitHub, false),
            GitHubSetupScheme => (LoginKind.GitHub, true),
            MicrosoftScheme => (LoginKind.Microsoft, false),
            MicrosoftSetupScheme => (LoginKind.Microsoft, true),
            AppleScheme => (LoginKind.Apple, false),
            AppleSetupScheme => (LoginKind.Apple, true),
            _ => default
        };
        return scheme is OidcScheme or OidcSetupScheme
            or GoogleScheme or GoogleSetupScheme
            or GitHubScheme or GitHubSetupScheme
            or MicrosoftScheme or MicrosoftSetupScheme
            or AppleScheme or AppleSetupScheme;
    }

    public async Task<bool> RequiresMainAdminAsync()
    {
        if (_configuration.GetValue<bool>("Runtime:DatabaseSetupPending"))
        {
            return false;
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();
        return await context.UserAccounts.AnyAsync();
    }

    public bool CanDeferOidcAccount(string loginId, long revision)
    {
        var state = _stateService.GetState();
        if (state.SetupCompleted || !_configuration.GetValue<bool>("Runtime:DatabaseSetupPending"))
        {
            return false;
        }

        if (state.Access.PendingOidc is { } pending)
        {
            return pending.OwnerAccountId is null && pending.Revision == revision;
        }

        // With no pending login the owner signs in through a login the environment completes, and
        // that sign-in waits for the database the same way.
        return GetLoginSettings(loginId, setup: true) is { OwnerAccountId: null } login
            && login.Revision == revision;
    }

    public async Task<bool> IsMainAdminAsync(UserSession? session)
    {
        if (session?.AccountId is not { } accountId)
        {
            return false;
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();
        return await MainAdminVisibility.OwnsInstallationAsync(context, accountId);
    }

    /// <summary>
    /// The refusals <see cref="Apply(AccessSetupRequest, Guid?)"/> makes from the request alone, before it saves anything. The
    /// switch to unauthenticated access runs them before it deletes the accounts, so a request that
    /// would be refused deletes nothing.
    /// </summary>
    public void ValidateSetupRequest(AccessSetupRequest request)
    {
        // With no complete login the server runs API key + password until a login completes the
        // environment mode, so only those two modes can be saved.
        if (_environment.Mode is { } environmentMode && request.Mode != environmentMode && request.Mode != GetMode())
        {
            throw new ValidationException("Sign-in mode is set by environment variable");
        }
        if (request.Mode == AccountMode.Unauthenticated && !request.AcknowledgeUnauthenticated)
        {
            throw new ValidationException("Unauthenticated access must be explicitly acknowledged");
        }
        if ((request.Login ?? FromLegacy(request.Oidc)) is not null
            && request.Mode is not (AccountMode.Oidc or AccountMode.ApiKeyOidc))
        {
            throw new ValidationException("Login service settings are only valid for an external sign-in mode");
        }
    }

    /// <summary>The id of every account, read for the switch to unauthenticated access and at the start.</summary>
    public async Task<List<Guid>> AccountIdsAsync()
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        return await context.UserAccounts.Select(account => account.Id).ToListAsync();
    }

    /// <summary>
    /// Deletes every account, with its sign-in links, its saved game logins and every session, and
    /// opens the first-admin claim again so a new administrator can be created. Used by the switch to
    /// unauthenticated access, by a start that finds sign-in off and by the delete-every-account action.
    /// An account an environment login allows goes too: with sign-in off nobody can sign in to it, and
    /// once sign-in is back on that login's next sign-in creates it again. Returns how many accounts
    /// were deleted and whether some sessions could not be ended.
    /// </summary>
    /// <remarks>
    /// The audit rows are written in the same save as the delete, so the record cannot be lost after
    /// the rows are gone. A null performer is a start-up deletion that no person asked for.
    /// </remarks>
    public async Task<AccountWipeResult> DeleteEveryAccountAsync(
        Guid? performedByAccountId, Guid? performedBySessionId, IServiceProvider services, Action? deleted = null)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        HashSet<Guid> ids = await DeleteAccountsAsync(
            context, lateOnly: false, performedByAccountId, performedBySessionId, services, CancellationToken.None);
        deleted?.Invoke();
        // An account that a first sign-in or a create saved after the load above still found the main administrator.
        // It goes before the first-admin claim opens, or it would be the only account and block that claim. Its
        // person had no account before, so they stay on the list and sign in once there is a main administrator.
        try
        {
            await DeleteAccountsAsync(
                context, lateOnly: true, performedByAccountId, performedBySessionId, services, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An account saved while every account was deleted could not be deleted");
        }
        // The accounts are already gone. Open the hour before the session clear or the sign-in link
        // removal can throw, or first-admin stays refused until a restart.
        services.GetRequiredService<AccountClaimWindow>().Reopen();
        var sessionsKept = false;
        try
        {
            // After the delete is saved, so a failed save leaves every account its sign-in links.
            await ForgetDeletedAccountsAsync(ids);

            // The delete is saved, so a clear that fails must not report it as failed or skip the push below;
            // the caller is told the sessions were kept.
            // A removed account's sessions are refused anyway, because their account is gone.
            try
            {
                await services.GetRequiredService<SessionService>().ClearAllSessionsAsync(services);
            }
            catch (Exception ex)
            {
                sessionsKept = true;
                _logger.LogError(ex, "Sessions were not all ended after every account was deleted");
            }
        }
        finally
        {
            // Until its session ended an account could still store a game login after the clear above, also
            // when the removal of the sign-in links throws.
            try
            {
                await ClearGameLoginsAsync(services, accountIds: null, accountsGone: true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Game logins were not all cleared after every account was deleted");
            }
        }

        // One broadcast for the whole table rather than one per removed row: the list is reloaded
        // whole, and the rows all went in a single write.
        await services.GetRequiredService<ISignalRNotificationService>().NotifyAllAsync(SignalREvents.AccountsChanged);
        return new AccountWipeResult(ids.Count, sessionsKept);
    }

    /// <summary>
    /// Deletes the accounts with their audit rows in one save and returns their ids. <paramref name="lateOnly"/> is
    /// the second look after every account went: it leaves a main administrator made since then, and the game logins,
    /// which the caller clears again at its end.
    /// </summary>
    private static async Task<HashSet<Guid>> DeleteAccountsAsync(
        AppDbContext context,
        bool lateOnly,
        Guid? performedByAccountId,
        Guid? performedBySessionId,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        // A conflict means another request changed or deleted an account between this attempt's load and
        // its save. Three attempts clear the case seen, one other request deleting an account, with room
        // for a second.
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            // A failed attempt leaves its deletes and audit rows tracked. Sent again, they would delete an
            // account that is already gone, fail the same way, and audit each account twice.
            context.ChangeTracker.Clear();
            List<UserAccount> accounts = await context.UserAccounts
                .Where(account => !lateOnly || !account.IsMainAdmin)
                .ToListAsync(cancellationToken);
            if (!lateOnly)
            {
                // Before the rows go, as the account reset does: a clear that fails deletes no account and can
                // be retried, while a clear after the delete would leave files no later wipe reaches.
                await ClearGameLoginsAsync(services, accountIds: null, cancellationToken);
            }
            DateTime now = DateTime.UtcNow;
            context.UserAccounts.RemoveRange(accounts);
            context.IdentityAuditEntries.AddRange(accounts.Select(account => new IdentityAuditEntry
            {
                Event = IdentityAuditEvent.AccountDeleted,
                PerformedByAccountId = performedByAccountId,
                PerformedBySessionId = performedBySessionId,
                TargetAccountId = account.Id,
                PerformedAtUtc = now
            }));
            if (!lateOnly)
            {
                context.DeletedAccounts.AddRange(accounts.Select(account => new DeletedAccount
                {
                    AccountId = account.Id
                }));
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return accounts.Select(account => account.Id).ToHashSet();
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
            {
                // The save rolled back whole, so the next attempt loads the accounts that remain.
            }
        }
    }

    /// <summary>
    /// Removes the Steam, Epic and Xbox logins the accounts stored and ends a game sign-in they have open. Null
    /// stands for every account, also one whose row is gone, and takes the damaged login files too.
    /// Every store is cleared even when another one fails; the failure is thrown afterwards.
    /// </summary>
    internal static Task ClearGameLoginsAsync(
        IServiceProvider services, IReadOnlySet<Guid>? accountIds, CancellationToken cancellationToken)
        => ClearGameLoginsAsync(services, accountIds, accountsGone: false, cancellationToken);

    /// <summary>
    /// With <paramref name="accountsGone"/>, for a clear after the delete is saved, a login whose file cannot be removed is
    /// not used anymore either.
    /// </summary>
    internal static Task ClearGameLoginsAsync(
        IServiceProvider services, IReadOnlySet<Guid>? accountIds, bool accountsGone, CancellationToken cancellationToken)
        => Task.WhenAll(
            services.GetRequiredService<SteamAuthStorageService>().ClearAccountLoginsAsync(accountIds, accountsGone, cancellationToken),
            services.GetRequiredService<EpicAuthStorageService>().ClearAccountLoginsAsync(accountIds, accountsGone, cancellationToken),
            services.GetRequiredService<XboxAuthStorageService>().ClearAccountLoginsAsync(accountIds, accountsGone, cancellationToken));

    /// <summary>
    /// Removes the Steam, Epic and Xbox logins whose account the database does not hold, left by a delete that could not
    /// remove their files. Runs at the start, before anything uses a login. A database that does not answer throws here
    /// and removes nothing.
    /// </summary>
    internal async Task ClearMissingAccountLoginsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        HashSet<Guid> existing = [.. await AccountIdsAsync()];
        await Task.WhenAll(
            services.GetRequiredService<SteamAuthStorageService>().ClearMissingAccountLoginsAsync(existing, cancellationToken),
            services.GetRequiredService<EpicAuthStorageService>().ClearMissingAccountLoginsAsync(existing, cancellationToken),
            services.GetRequiredService<XboxAuthStorageService>().ClearMissingAccountLoginsAsync(existing, cancellationToken));
    }

    public AccessSetupResponse Apply(AccessSetupRequest request, Guid? ownerAccountId)
        => Apply(request, ownerAccountId, () => true)!;

    /// <summary>
    /// Saves a request. <paramref name="stillAllowed"/> is asked inside the save, before anything changes; null when it
    /// answers no.
    /// </summary>
    public AccessSetupResponse? Apply(AccessSetupRequest request, Guid? ownerAccountId, Func<bool> stillAllowed)
    {
        ValidateSetupRequest(request);

        var loginRequest = request.Login ?? FromLegacy(request.Oidc);
        OidcSettings? pending = null;
        string authority = string.Empty;
        if (loginRequest is not null)
        {
            var loginId = LoginId(loginRequest.Kind);
            if (_environment.Logins.TryGetValue(loginId, out var login))
            {
                // Validated with the environment's values in place, stored without them: the
                // environment fills them again on every read, and its secrets never reach disk.
                var fields = _environment.Fields[loginId];
                pending = Validated(Merge(new OidcSettings
                {
                    // The list in this request is typed for the address the environment names now.
                    SavedAuthority = NormalizedAuthority(login.Authority),
                    Id = loginId,
                    Kind = loginRequest.Kind,
                    Authority = loginRequest.Authority ?? string.Empty,
                    ClientId = loginRequest.ClientId,
                    ClientSecret = loginRequest.ClientSecret,
                    DisplayName = loginRequest.DisplayName ?? string.Empty,
                    Tenant = loginRequest.Tenant,
                    TeamId = loginRequest.TeamId,
                    KeyId = loginRequest.KeyId,
                    PrivateKey = loginRequest.PrivateKey,
                    AllowedSubjects = loginRequest.AllowedSubjects ?? [],
                    OwnerAccountId = ownerAccountId
                }, login, fields));
                authority = pending.Authority;
                pending.OwnerIssuer = null;
                pending.OwnerSubject = null;
                foreach (var field in fields)
                {
                    switch (field)
                    {
                        case EnvironmentField.ClientId: pending.ClientId = string.Empty; break;
                        case EnvironmentField.ClientSecret: pending.ClientSecret = null; break;
                        case EnvironmentField.Authority: pending.Authority = string.Empty; break;
                        case EnvironmentField.DisplayName: pending.DisplayName = string.Empty; break;
                        case EnvironmentField.AllowedSubjects: pending.AllowedSubjects = []; break;
                        case EnvironmentField.Tenant: pending.Tenant = null; break;
                        case EnvironmentField.TeamId: pending.TeamId = null; break;
                        case EnvironmentField.KeyId: pending.KeyId = null; break;
                        case EnvironmentField.PrivateKey: pending.PrivateKey = null; break;
                    }
                }
            }
            else
            {
                pending = ValidateLogin(loginRequest, ownerAccountId);
                authority = pending.Authority;
            }
        }

        if (pending is not null)
        {
            pending.SavedAuthority = authority;
        }
        var requiresLoginTest = pending is not null;
        bool listDropped = false;
        bool allowed = false;
        _stateService.UpdateAccess(access =>
        {
            allowed = stillAllowed();
            if (!allowed)
            {
                return;
            }

            // Counted under the same state lock as the mode write, so a login removed in another
            // request cannot leave an external sign-in mode with no login service.
            if (pending is null
                && request.Mode is AccountMode.Oidc or AccountMode.ApiKeyOidc
                && ActiveSettings(access).Count == 0)
            {
                throw new ValidationException("At least one tested login service is required for this account mode");
            }

            var nextRevision = checked(access.Revision + 1);
            access.Revision = nextRevision;

            if (pending is not null)
            {
                OidcSettings? complete = ActiveSettings(access).FirstOrDefault(settings =>
                    string.Equals(settings.Id, pending.Id, StringComparison.Ordinal));
                // A stored service that lacks a setting is replaced by this save too.
                OidcSettings? existing = complete
                    ?? StoredSettings(access).FirstOrDefault(settings =>
                        string.Equals(settings.Id, pending.Id, StringComparison.Ordinal));
                if (existing is not null)
                {
                    pending.AccountIds = new Dictionary<string, Guid>(existing.AccountIds, StringComparer.Ordinal);
                    pending.DeletedAccountKeys = [.. existing.DeletedAccountKeys];
                    _environment.Fields.TryGetValue(pending.Id, out IReadOnlySet<EnvironmentField>? environmentFields);
                    // The row of a service that lacks a setting can hold an empty name.
                    if (loginRequest?.DisplayName is null
                        && environmentFields?.Contains(EnvironmentField.DisplayName) != true
                        && !string.IsNullOrWhiteSpace(existing.DisplayName))
                    {
                        pending.DisplayName = existing.DisplayName;
                    }
                    // Without a list in the request the stored one stays, but only at the same issuer:
                    // the same ID elsewhere can be another person. The address of an incomplete service may
                    // have come from a variable that is gone, so the one it was saved with is compared.
                    if (loginRequest?.AllowedSubjects is null
                        && environmentFields?.Contains(EnvironmentField.AllowedSubjects) != true)
                    {
                        if (StoredRow(access, pending.Id) is { } stored
                            && (ListOutOfForce(stored)
                                || (AddressUnknown(stored) && !SameIssuer(stored.OwnerIssuer, authority))))
                        {
                            // Taken along with the service it was saved for, so it is not in force. The test sign-in
                            // shows whether this is still that service.
                            pending.AllowedSubjects = [.. stored.AllowedSubjects];
                            pending.SavedAuthority = SavedAddress(stored) ?? string.Empty;
                            pending.OwnerIssuer = stored.OwnerIssuer;
                        }
                        else if (SameIssuer(complete is null ? SavedAddress(existing) : complete.Authority, authority))
                        {
                            pending.AllowedSubjects = [.. existing.AllowedSubjects];
                        }
                        else
                        {
                            listDropped = existing.AllowedSubjects.Count > 0;
                        }
                    }
                }
                pending.Revision = nextRevision;
                access.PendingOidc = pending;
                access.PendingMode = request.Mode;
                return;
            }

            access.Mode = request.Mode;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.PendingOidc = null;
            access.PendingMode = null;
        });
        if (!allowed)
        {
            return null;
        }
        if (listDropped)
        {
            _logger.LogWarning(
                "The new settings of the {LoginId} sign-in service name another address than the stored list of allowed users was saved for, so the list does not go along. Save it again for the new address",
                pending!.Id);
        }

        return new AccessSetupResponse
        {
            Success = true,
            RequiresOidcTest = requiresLoginTest,
            RequiresLoginTest = requiresLoginTest,
            PendingLoginId = pending?.Id,
            CallbackUrls = pending is null
                ? []
                : [GetCallbackPath(pending.Kind, false), GetCallbackPath(pending.Kind, true)]
        };
    }

    public bool IdentityAllowed(
        string loginId,
        long revision,
        bool setup,
        bool ownerOnly,
        string issuer,
        string subject)
    {
        var settings = GetLoginSettings(loginId, setup);
        if (settings is null || settings.Revision != revision)
        {
            return false;
        }

        bool owner = IsOwner(settings, issuer, subject);
        bool environmentKnown = _environment.Fields.TryGetValue(loginId, out IReadOnlySet<EnvironmentField>? fields);
        if (setup)
        {
            // An environment that names the owner has decided who that is. With sign-in off the setup goes on,
            // because it is how somebody locked out gets back in.
            return owner
                || !environmentKnown
                || !fields!.Contains(EnvironmentField.OwnerSubject)
                || !IsAuthenticationEnabled();
        }

        if (owner || ownerOnly)
        {
            return owner;
        }

        if (!settings.AllowedSubjects.Contains(subject, StringComparer.Ordinal))
        {
            return false;
        }
        if ((!environmentKnown || !fields!.Contains(EnvironmentField.AllowedSubjects))
            && LinkKeys(issuer, subject).Any(key => settings.DeletedAccountKeys.Contains(key, StringComparer.Ordinal)))
        {
            ForgetDeletedPerson(loginId, issuer, subject);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Whether a sign-in that began under <paramref name="started"/> may still end signed in to this account:
    /// the service is still in force at the same address, and the identity is its owner or is on the list with
    /// its link to the account. The revision is not compared, because deleting somebody else's account moves it.
    /// </summary>
    public bool IdentityStillAllowed(OidcSettings started, string issuer, string subject, Guid accountId)
        => GetLoginSettings(started.Id, setup: false) is { } current
            && current.Kind == started.Kind
            && SameIssuer(current.Authority, started.Authority)
            && (IsOwner(current, issuer, subject)
                || (current.AllowedSubjects.Contains(subject, StringComparer.Ordinal)
                    && current.AccountIds.TryGetValue(IdentityKey(issuer, subject), out Guid linked)
                    && linked == accountId));

    /// <summary>
    /// Whether an account signed in through single sign-on may stay signed in: the mode uses single sign-on, and
    /// a service in force still lists the identity the account is linked to. The primary administrator keeps the
    /// rule that lets the owner start single sign-on in a password mode.
    /// </summary>
    public bool AllowsExternalSession(UserAccount account)
    {
        AccessSettings access = _stateService.GetState().Access;
        // The mode the environment asks for counts, also while a secret file that cannot be read makes the server
        // run in another one: nobody was taken off a list by that.
        bool usesOidc = (_environment.Mode ?? GetMode(access)) is AccountMode.Oidc or AccountMode.ApiKeyOidc;
        List<OidcSettings> active = ActiveSettings(access);
        if (account.IsMainAdmin)
        {
            return usesOidc || active.Any(settings => settings.OwnerSubject is not null);
        }

        // A service that only lacks a setting keeps its people when its list names somebody and the issuer is
        // unknown; otherwise only those still on the list stay signed in (an empty list signs them all out). One
        // that had every setting in the environment has no client ID left once the variables are gone, so it
        // counts as removed.
        return usesOidc
            && (active.Any(settings => IsLinked(settings, settings.AllowedSubjects, account.Id))
                || StoredSettings(access).Any(settings =>
                    settings.AccountIds.ContainsValue(account.Id)
                    && active.All(complete => !string.Equals(complete.Id, settings.Id, StringComparison.Ordinal))
                    && (_environment.Logins.ContainsKey(settings.Id) || !string.IsNullOrWhiteSpace(settings.ClientId))
                    && settings.AllowedSubjects.Count > 0
                    && (KnownIssuer(settings) is null
                        || IsLinked(settings, settings.AllowedSubjects, account.Id))));
    }

    public bool PromotePendingLogin(
        string loginId,
        long revision,
        string issuer,
        string subject,
        Guid? ownerAccountId = null)
    {
        var promoted = false;
        bool listDropped = false;
        _stateService.UpdateAccess(access =>
        {
            var pending = access.PendingOidc;
            if (pending is null
                && ActiveSettings(access).FirstOrDefault(settings =>
                    string.Equals(settings.Id, loginId, StringComparison.Ordinal)
                    && _environment.Logins.ContainsKey(settings.Id)) is { } environmentLogin
                && environmentLogin.Revision == revision)
            {
                // The owner signed in through a login the environment completes. Only the owner
                // and the account links are stored; every setting stays in the environment.
                var stored = access.Logins.FirstOrDefault(settings =>
                    string.Equals(settings.Id, loginId, StringComparison.Ordinal));
                if (stored is null)
                {
                    stored = SecretFreeLogin(environmentLogin);
                    access.Logins.Add(stored);
                }
                listDropped = SaveService(stored, environmentLogin.Authority, issuer);
                stored.OwnerSubject = subject;
                stored.OwnerAccountId = ownerAccountId;
                access.Mode = access.PendingMode ?? _environment.Mode ?? AccountMode.Oidc;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
                access.PendingMode = null;
                promoted = true;
                return;
            }
            if (pending is null
                || pending.Revision != revision
                || !string.Equals(pending.Id, loginId, StringComparison.Ordinal)
                || (_environment.Logins.TryGetValue(loginId, out OidcSettings? login)
                    ? Usable(Merge(pending, login, _environment.Fields[loginId]))
                    : pending)?.Authority is not { } address)
            {
                return;
            }

            // An earlier version left the address out. The list was typed for this very test sign-in.
            pending.SavedAuthority ??= address;
            listDropped = SaveService(pending, address, issuer);
            pending.OwnerSubject = subject;
            pending.OwnerAccountId = ownerAccountId;
            var existing = access.Logins.FirstOrDefault(settings =>
                string.Equals(settings.Id, loginId, StringComparison.Ordinal));
            if (existing is not null)
            {
                foreach (var (identity, accountId) in existing.AccountIds)
                {
                    pending.AccountIds.TryAdd(identity, accountId);
                }
                pending.DeletedAccountKeys = [.. pending.DeletedAccountKeys.Union(existing.DeletedAccountKeys, StringComparer.Ordinal)];
            }
            access.Logins.RemoveAll(settings => string.Equals(settings.Id, loginId, StringComparison.Ordinal));
            access.Logins.Add(pending);
            if (pending.Kind == LoginKind.CustomOidc)
            {
                access.Oidc = pending;
            }

            access.Mode = access.PendingMode ?? AccountMode.Oidc;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.PendingOidc = null;
            access.PendingMode = null;
            promoted = true;
        });
        if (listDropped)
        {
            LogListDropped(loginId);
        }
        return promoted;
    }

    public bool PromotePendingOidc(long revision, string issuer, string subject)
    {
        var loginId = _stateService.GetState().Access.PendingOidc?.Id;
        return loginId is not null
            && PromotePendingLogin(loginId, revision, issuer, subject);
    }

    public void SetOidcOwnerAccount(string loginId, Guid accountId, long revision)
    {
        _stateService.UpdateAccess(access =>
        {
            var settings = access.Logins.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, loginId, StringComparison.Ordinal)
                && candidate.Revision == revision);
            if (settings is not null)
            {
                settings.OwnerAccountId = accountId;
            }
            if (access.Oidc is { } legacy
                && string.Equals(legacy.Id, loginId, StringComparison.Ordinal)
                && legacy.Revision == revision)
            {
                legacy.OwnerAccountId = accountId;
            }
        });
    }

    public Guid GetOrCreateAccountId(string loginId, string issuer, string subject, long revision)
    {
        var accountId = Guid.Empty;
        var identityKey = IdentityKey(issuer, subject);
        bool listDropped = false;
        _stateService.UpdateAccess(access =>
        {
            var settings = access.Logins.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, loginId, StringComparison.Ordinal)
                && candidate.Revision == revision);
            if (settings is null
                && access.Oidc is { } legacy
                && string.Equals(legacy.Id, loginId, StringComparison.Ordinal)
                && legacy.Revision == revision)
            {
                settings = legacy;
            }
            if (settings is null
                && access.Logins.All(candidate => !string.Equals(candidate.Id, loginId, StringComparison.Ordinal))
                && ActiveSettings(access).FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, loginId, StringComparison.Ordinal)
                    && _environment.Logins.ContainsKey(candidate.Id)
                    && candidate.Revision == revision) is { } environmentLogin)
            {
                // The first sign-in through a login only the environment holds: store its account
                // links on a row that carries no setting.
                settings = SecretFreeLogin(environmentLogin);
                access.Logins.Add(settings);
            }
            if (settings is null)
            {
                return;
            }

            // Without an owner no sign-in has stored the issuer yet. The delete of this account needs it to find
            // the person on the list.
            if (string.IsNullOrWhiteSpace(settings.OwnerIssuer)
                && ActiveSettings(access).FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, loginId, StringComparison.Ordinal)) is { } current)
            {
                listDropped = SaveService(settings, current.Authority, issuer);
            }

            // The next start would hash this link a second time on a row that still counts as unconverted.
            KeyAccountLinks(settings, issuer);
            if (!settings.AccountIds.TryGetValue(identityKey, out accountId))
            {
                accountId = Guid.NewGuid();
                settings.AccountIds[identityKey] = accountId;
            }
        });
        if (listDropped)
        {
            LogListDropped(loginId);
        }

        return accountId == Guid.Empty
            ? throw new ValidationException("Login settings changed during sign-in")
            : accountId;
    }

    /// <summary>
    /// Removes a stored login service, unless somebody would be left without a way to sign in, now or
    /// once the environment variables are gone.
    /// </summary>
    public bool RemoveLogin(string loginId, bool ownerHasPassword = true)
    {
        var removed = false;
        _stateService.UpdateAccess(access =>
        {
            if (_environment.Fields.ContainsKey(loginId))
            {
                throw new ConflictException("This login service is set by environment variables");
            }

            var active = ActiveSettings(access);
            if (active.All(settings => !string.Equals(settings.Id, loginId, StringComparison.Ordinal)))
            {
                return;
            }
            // Read without the environment's values, so only a service that works on its own counts.
            bool storedLeft = access.Logins
                .Concat(access.Oidc is null ? [] : [access.Oidc])
                .Any(settings => !string.Equals(settings.Id, loginId, StringComparison.Ordinal)
                    && Usable(settings) is not null);
            bool savedSingleSignOn = access.Mode is AccountMode.Oidc or AccountMode.ApiKeyOidc;
            if (GetMode(access) is AccountMode.Oidc or AccountMode.ApiKeyOidc)
            {
                if (active.Count == 1 || (savedSingleSignOn && !storedLeft))
                {
                    throw new ConflictException("The last login service cannot be removed while external sign-in is selected")
                    {
                        StageKey = "accessSetup.lastServiceInUse"
                    };
                }
            }
            else if (!storedLeft)
            {
                // With no service left the owner signs in with a password, so one has to exist first.
                if (!ownerHasPassword)
                {
                    throw new ConflictException("The last login service cannot be removed while the main administrator has no local password")
                    {
                        StageKey = "accessSetup.lastServiceNeedsPassword"
                    };
                }
                // Security__SignInMode can hide a saved single sign-on mode, which would have no
                // service once the variable is removed.
                if (savedSingleSignOn)
                {
                    access.Mode = AccountMode.ApiKeyPassword;
                }
            }

            access.Logins.RemoveAll(settings => string.Equals(settings.Id, loginId, StringComparison.Ordinal));
            if (string.Equals(access.Oidc?.Id, loginId, StringComparison.Ordinal))
            {
                access.Oidc = null;
            }
            if (string.Equals(access.PendingOidc?.Id, loginId, StringComparison.Ordinal))
            {
                access.PendingOidc = null;
                access.PendingMode = null;
            }
            access.Revision = checked(access.Revision + 1);
            removed = true;
        });
        return removed;
    }

    public void ForgetAccounts(IEnumerable<Guid> accountIds)
    {
        var forgotten = accountIds.ToHashSet();
        if (forgotten.Count == 0)
        {
            return;
        }

        _stateService.UpdateAccess(access =>
        {
            var ids = access.Logins.Select(settings => settings.Id)
                .Concat(access.Oidc is null ? [] : [access.Oidc.Id])
                .Concat(access.PendingOidc is null ? [] : [access.PendingOidc.Id])
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var id in ids)
            {
                List<OidcSettings> settings = CopiesOf(access, id);
                // Read from every copy first: a first sign-in after new settings were saved links the
                // account on the stored copy only, while the waiting copy still allows its subject.
                HashSet<string> identityKeys = settings
                    .SelectMany(candidate => candidate.AccountIds)
                    .Where(entry => forgotten.Contains(entry.Value))
                    .Select(entry => entry.Key)
                    .ToHashSet(StringComparer.Ordinal);
                bool changed = identityKeys.Count > 0;
                _environment.Logins.TryGetValue(id, out OidcSettings? environment);
                // The issuer in the tokens, and the addresses it is the same as for most services.
                List<string> issuers = settings
                    .SelectMany(candidate => new[]
                    {
                        candidate.OwnerIssuer,
                        SavedAddress(candidate),
                        candidate.Kind == LoginKind.GitHub ? GitHubEvents.Issuer : null
                    })
                    .Append(environment?.OwnerIssuer)
                    .Append(NormalizedAuthority(environment?.Authority))
                    .OfType<string>()
                    .Where(candidate => candidate.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                bool issuerStored = settings.Any(candidate =>
                    candidate.Kind == LoginKind.GitHub || !string.IsNullOrWhiteSpace(candidate.OwnerIssuer));
                var found = new HashSet<string>(StringComparer.Ordinal);
                foreach (var login in settings)
                {
                    changed |= ForgetAccounts(login, forgotten, identityKeys, issuers, found);
                }
                // The tokens can name another issuer than the address. Without it nothing tells which entry of
                // the list is a deleted person's, so their next sign-in does (IdentityAllowed).
                if (!issuerStored
                    && (environment is null || !_environment.Fields[id].Contains(EnvironmentField.AllowedSubjects)))
                {
                    foreach (OidcSettings login in settings.Where(candidate => candidate.AllowedSubjects.Count > 0))
                    {
                        login.DeletedAccountKeys =
                            [.. login.DeletedAccountKeys.Union(identityKeys.Except(found, StringComparer.Ordinal), StringComparer.Ordinal)];
                    }
                }
                if (!changed)
                {
                    continue;
                }

                var revision = checked(access.Revision + 1);
                access.Revision = revision;
                // An environment login's settings did not change, so a sign-in already started
                // through it stays valid.
                if (_environment.Logins.ContainsKey(id))
                {
                    continue;
                }
                foreach (var login in settings)
                {
                    login.Revision = revision;
                }
            }
        });
    }

    /// <summary>
    /// Takes accounts whose rows are deleted off the services too, and deletes the rows once more. A sign-in that
    /// read its account before the delete can save the row again; after the links are gone it no longer ends signed
    /// in, and the row it saved goes here. The caller ends the accounts' sessions afterwards.
    /// </summary>
    public async Task ForgetDeletedAccountsAsync(IReadOnlyCollection<Guid> accountIds)
    {
        if (accountIds.Count > 0)
        {
            ForgetAccounts(accountIds);
            await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync();
            await context.UserAccounts.Where(account => accountIds.Contains(account.Id)).ExecuteDeleteAsync();
            await context.DeletedAccounts.Where(entry => accountIds.Contains(entry.AccountId)).ExecuteDeleteAsync();
        }

        await FinishOwedAccountForgetsAsync();
    }

    /// <summary>
    /// Removes any deleted account whose <see cref="DeletedAccount"/> record is still stored and whose
    /// <see cref="UserAccount"/> row is absent, then deletes the records it read. A record whose account
    /// exists again keeps its sign-in links and only loses its record.
    /// </summary>
    internal async Task FinishOwedAccountForgetsAsync(CancellationToken cancellationToken = default)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        List<DeletedAccount> rows = await context.DeletedAccounts.AsNoTracking().ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return;
        }

        HashSet<Guid> recordedIds = rows.Select(row => row.AccountId).ToHashSet();
        HashSet<Guid> existingIds = (await context.UserAccounts
                .Where(account => recordedIds.Contains(account.Id))
                .Select(account => account.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        HashSet<Guid> missingIds = recordedIds.Where(id => !existingIds.Contains(id)).ToHashSet();
        if (missingIds.Count > 0)
        {
            ForgetAccounts(missingIds);
        }

        List<long> rowIds = rows.Select(row => row.Id).ToList();
        await context.DeletedAccounts.Where(row => rowIds.Contains(row.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Takes a person whose account was deleted off the list, now that their sign-in shows the ID behind the key
    /// stored then. The owner can allow the ID again.
    /// </summary>
    private void ForgetDeletedPerson(string loginId, string issuer, string subject)
        => _stateService.UpdateAccess(access =>
        {
            string[] keys = LinkKeys(issuer, subject);
            foreach (OidcSettings settings in CopiesOf(access, loginId))
            {
                settings.AllowedSubjects.RemoveAll(allowed => string.Equals(allowed, subject, StringComparison.Ordinal));
                settings.DeletedAccountKeys.RemoveAll(key => keys.Contains(key, StringComparer.Ordinal));
            }
        });

    /// <summary>Every copy of one service: the row in force, the older custom one and the one that waits for its test sign-in.</summary>
    private static List<OidcSettings> CopiesOf(AccessSettings access, string loginId)
        => access.Logins
            .Concat(access.Oidc is null ? [] : [access.Oidc])
            .Concat(access.PendingOidc is null ? [] : [access.PendingOidc])
            .Where(settings => string.Equals(settings.Id, loginId, StringComparison.Ordinal))
            .ToList();

    private static LoginSetupRequest? FromLegacy(OidcSetupRequest? request)
        => request is null
            ? null
            : new LoginSetupRequest
            {
                Kind = LoginKind.CustomOidc,
                Authority = request.Authority,
                ClientId = request.ClientId,
                ClientSecret = request.ClientSecret,
                DisplayName = request.DisplayName,
                AllowedSubjects = request.AllowedSubjects
            };

    private static bool ForgetAccounts(
        OidcSettings settings,
        HashSet<Guid> forgotten,
        HashSet<string> identityKeys,
        List<string> issuers,
        HashSet<string> found)
    {
        foreach (var key in identityKeys)
        {
            settings.AccountIds.Remove(key);
        }

        if (identityKeys.Count > 0)
        {
            settings.AllowedSubjects.RemoveAll(subject =>
            {
                List<string> matched = issuers
                    .SelectMany(issuer => LinkKeys(issuer, subject))
                    .Where(identityKeys.Contains)
                    .ToList();
                found.UnionWith(matched);
                return matched.Count > 0;
            });
        }

        var ownerRemoved = settings.OwnerAccountId is { } ownerId && forgotten.Contains(ownerId);
        if (ownerRemoved)
        {
            settings.OwnerAccountId = null;
            settings.OwnerIssuer = null;
            settings.OwnerSubject = null;
        }
        return ownerRemoved;
    }

    private static OidcSettings ValidateLogin(LoginSetupRequest request, Guid? ownerAccountId)
    {
        var id = LoginId(request.Kind);
        string authority = ServiceAddress(request.Kind, request.Tenant, request.Authority);

        if (string.IsNullOrWhiteSpace(request.ClientId) || request.ClientId.Length > 512)
        {
            throw new ValidationException("Client ID is required");
        }
        if (request.Kind != LoginKind.Apple
            && (string.IsNullOrWhiteSpace(request.ClientSecret) || request.ClientSecret.Length > 4096))
        {
            throw new ValidationException("Client secret is required");
        }
        if (request.Kind == LoginKind.Apple)
        {
            ValidateApple(request);
        }

        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? DisplayName(request.Kind)
            : request.DisplayName.Trim();
        if (displayName.Length > 80)
        {
            throw new ValidationException("Login display name cannot exceed 80 characters");
        }

        var allowedSubjects = request.AllowedSubjects ?? [];
        if (allowedSubjects.Count > 100 || allowedSubjects.Any(subject => subject?.Length > 512))
        {
            throw new ValidationException("Login subject allowlist is too large");
        }

        return new OidcSettings
        {
            Id = id,
            Kind = request.Kind,
            Authority = authority,
            ClientId = request.ClientId.Trim(),
            ClientSecret = request.Kind == LoginKind.Apple ? null : request.ClientSecret,
            DisplayName = displayName,
            Tenant = request.Kind == LoginKind.Microsoft ? request.Tenant?.Trim() : null,
            TeamId = request.Kind == LoginKind.Apple ? request.TeamId?.Trim() : null,
            KeyId = request.Kind == LoginKind.Apple ? request.KeyId?.Trim() : null,
            PrivateKey = request.Kind == LoginKind.Apple ? request.PrivateKey?.Trim() : null,
            AllowedSubjects = allowedSubjects
                .Where(subject => !string.IsNullOrWhiteSpace(subject))
                .Select(subject => subject.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            OwnerAccountId = ownerAccountId,
            IdentityVersion = 1
        };
    }

    /// <summary>
    /// The address of a service, empty for GitHub, which has none. Throws <see cref="ValidationException"/> when the
    /// setting that names it is missing or invalid.
    /// </summary>
    private static string ServiceAddress(LoginKind kind, string? tenant, string? authority)
        => kind switch
        {
            LoginKind.Google => "https://accounts.google.com",
            LoginKind.GitHub => string.Empty,
            LoginKind.Apple => "https://appleid.apple.com",
            LoginKind.Microsoft => MicrosoftAuthority(tenant),
            LoginKind.CustomOidc => CustomAuthority(authority),
            _ => throw new ValidationException("Unsupported login kind")
        };

    private static string CustomAuthority(string? value)
        => NormalizedAuthority(value)
            ?? throw new ValidationException("OIDC authority must be an absolute HTTP or HTTPS URL");

    /// <summary>The address in the form it is stored and compared in, or null when it is not an HTTP or HTTPS URL.</summary>
    private static string? NormalizedAuthority(string? value)
    {
        var authorityValue = value?.Trim();
        return string.IsNullOrWhiteSpace(authorityValue)
            || authorityValue.Length > 2048
            || !Uri.TryCreate(authorityValue, UriKind.Absolute, out var authority)
            || (authority.Scheme != Uri.UriSchemeHttps && authority.Scheme != Uri.UriSchemeHttp)
                ? null
                : authority.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string MicrosoftAuthority(string? tenantValue)
    {
        var tenant = tenantValue?.Trim();
        if (!string.Equals(tenant, "consumers", StringComparison.OrdinalIgnoreCase)
            && (!Guid.TryParseExact(tenant, "D", out var tenantId) || tenantId == Guid.Empty))
        {
            throw new ValidationException("Microsoft tenant must be a tenant GUID or consumers");
        }
        var tenantName = string.Equals(tenant, "consumers", StringComparison.OrdinalIgnoreCase)
            ? "9188040d-6c67-4c5b-b112-36a304b66dad"
            : tenant!.ToLowerInvariant();
        return $"https://login.microsoftonline.com/{tenantName}/v2.0";
    }

    private static void ValidateApple(LoginSetupRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TeamId)
            || request.TeamId.Length > 128
            || string.IsNullOrWhiteSpace(request.KeyId)
            || request.KeyId.Length > 128
            || string.IsNullOrWhiteSpace(request.PrivateKey)
            || request.PrivateKey.Length > 16384)
        {
            throw new ValidationException("Apple Team ID, Key ID, and private key are required");
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(request.PrivateKey);
            if (key.KeySize != 256)
            {
                throw new ValidationException("Apple private key must use the P-256 curve");
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new ValidationException("Apple private key is not a valid EC private key");
        }
    }

    internal static string LoginId(LoginKind kind)
        => kind switch
        {
            LoginKind.CustomOidc => "customOidc",
            LoginKind.Google => "google",
            LoginKind.GitHub => "github",
            LoginKind.Microsoft => "microsoft",
            LoginKind.Apple => "apple",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static string DisplayName(LoginKind kind)
        => kind switch
        {
            LoginKind.CustomOidc => "OpenID Connect",
            LoginKind.Google => "Google",
            LoginKind.GitHub => "GitHub",
            LoginKind.Microsoft => "Microsoft",
            LoginKind.Apple => "Apple",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    internal static string IdentityKey(string issuer, string subject)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{issuer}\0{subject}"));
        return Convert.ToHexString(bytes);
    }

    /// <summary>
    /// Moves account links that a row still holds under the bare subject to their <see cref="IdentityKey"/>.
    /// </summary>
    internal static void KeyAccountLinks(OidcSettings settings, string issuer)
    {
        if (settings.IdentityVersion >= 1)
        {
            return;
        }

        settings.AccountIds = settings.AccountIds.ToDictionary(
            entry => IdentityKey(issuer, entry.Key),
            entry => entry.Value,
            StringComparer.Ordinal);
        settings.IdentityVersion = 1;
    }

    /// <summary>
    /// The keys a person's account link can carry: the issuer in their token may have a trailing slash that a
    /// stored issuer or address lacks.
    /// </summary>
    private static string[] LinkKeys(string issuer, string subject)
    {
        string trimmed = issuer.TrimEnd('/');
        return [IdentityKey(trimmed, subject), IdentityKey(trimmed + "/", subject)];
    }

    internal static bool IsOwner(OidcSettings settings, string issuer, string subject)
        => SameIssuer(settings.OwnerIssuer, issuer)
            && string.Equals(settings.OwnerSubject, subject, StringComparison.Ordinal);

    /// <summary>
    /// Issuer equality that ignores a trailing slash on either side. The stored default issuer is
    /// the trimmed authority, while the handler accepts the issuer from the discovery document, which
    /// OpenID Connect Discovery 1.0 §4.3 lets carry the trailing slash the trimmed authority lacks.
    /// </summary>
    internal static bool SameIssuer(string? left, string right)
        => left is not null
            && string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.Ordinal);

    /// <summary>
    /// The address a row's list and owner were saved for. A row an earlier version wrote names it only in its
    /// own address or, when a variable supplied that, in the owner's issuer.
    /// </summary>
    private static string? SavedAddress(OidcSettings settings)
        => settings.SavedAuthority
            ?? (settings.Kind == LoginKind.CustomOidc && string.IsNullOrWhiteSpace(settings.Authority)
                ? settings.OwnerIssuer
                : settings.Authority);

    /// <summary>
    /// Whether the environment moved the service away from the address its stored list was typed for. The same
    /// ID at another service can be another person, so that list is not in force.
    /// </summary>
    private static bool ListSavedElsewhere(OidcSettings stored, OidcSettings environment, IReadOnlySet<EnvironmentField> fields)
        => fields.Contains(EnvironmentField.Authority)
            && !fields.Contains(EnvironmentField.AllowedSubjects)
            && NormalizedAuthority(environment.Authority) is { } address
            && !SameIssuer(SavedAddress(stored), address);

    /// <summary>Whether a stored row holds a list that <see cref="ListSavedElsewhere"/> keeps out of force.</summary>
    private bool ListOutOfForce(OidcSettings stored)
        => stored.AllowedSubjects.Count > 0
            && _environment.Logins.TryGetValue(stored.Id, out OidcSettings? environment)
            && ListSavedElsewhere(stored, environment, _environment.Fields[stored.Id]);

    /// <summary>
    /// Whether a row does not say for which address its list was saved. An earlier version wrote such a row while a
    /// variable supplied the address.
    /// </summary>
    private static bool AddressUnknown(OidcSettings stored)
        => stored.Kind == LoginKind.CustomOidc
            && stored.SavedAuthority is null
            && string.IsNullOrWhiteSpace(stored.Authority);

    /// <summary>The row of a service that is stored, not the one that waits for its test sign-in.</summary>
    private static OidcSettings? StoredRow(AccessSettings access, string loginId)
        => CopiesOf(access, loginId).FirstOrDefault(settings => !ReferenceEquals(settings, access.PendingOidc));

    /// <summary>
    /// Stores the address a verified sign-in came through on a row that does not say its own, when the token names the
    /// issuer stored on it: the service there is the one the row belongs to, so its list is in force from now on.
    /// </summary>
    public void SaveProvenAddress(string loginId, string address, string issuer)
    {
        bool Proven(OidcSettings stored) => AddressUnknown(stored) && SameIssuer(stored.OwnerIssuer, issuer);
        if (!CopiesOf(_stateService.GetState().Access, loginId).Any(Proven))
        {
            return;
        }

        try
        {
            _stateService.UpdateAccess(access =>
            {
                foreach (OidcSettings stored in CopiesOf(access, loginId).Where(Proven))
                {
                    stored.SavedAuthority = address;
                }
            });
        }
        catch (ServiceUnavailableException ex)
        {
            // The owner is on no list and signs in without this save; the next sign-in tries it again.
            _logger.LogWarning(ex, "The address of the {LoginId} sign-in service could not be saved", loginId);
        }
    }

    /// <summary>
    /// Stores the address and the issuer a sign-in just showed. A list saved for another service goes, because
    /// from now on the row belongs to this one. Returns whether a list went.
    /// </summary>
    private static bool SaveService(OidcSettings stored, string address, string issuer)
    {
        bool listDropped = stored.AllowedSubjects.Count > 0
            && !SameIssuer(SavedAddress(stored), address)
            && !SameIssuer(stored.OwnerIssuer, issuer);
        if (listDropped)
        {
            stored.AllowedSubjects = [];
        }
        stored.SavedAuthority = address;
        stored.OwnerIssuer = issuer;
        return listDropped;
    }

    private void LogListDropped(string loginId)
        => _logger.LogWarning(
            "The stored list of allowed users of the {LoginId} sign-in service was not saved for the service that is in use now, so it was removed. Save a list for this service",
            loginId);

    /// <summary>
    /// The issuer whose people the account links of this service name, or null while a missing setting or a custom
    /// service that never showed its issuer leaves it unknown.
    /// </summary>
    private string? KnownIssuer(OidcSettings settings)
    {
        string address;
        try
        {
            address = ServiceAddress(settings.Kind, settings.Tenant, settings.Authority);
        }
        catch (ValidationException)
        {
            return null;
        }

        // The stored issuer belongs to the address it was saved with, unless the environment names it.
        bool issuerInForce = settings.SavedAuthority is null
            || SameIssuer(settings.SavedAuthority, address)
            || (_environment.Fields.TryGetValue(settings.Id, out IReadOnlySet<EnvironmentField>? fields)
                && fields.Contains(EnvironmentField.OwnerIssuer));
        return (issuerInForce ? settings.OwnerIssuer : null)
            ?? settings.Kind switch
            {
                LoginKind.CustomOidc => null,
                LoginKind.GitHub => GitHubEvents.Issuer,
                _ => address
            };
    }

    /// <summary>Whether one of these subjects of the service is linked to the account.</summary>
    private bool IsLinked(OidcSettings settings, IEnumerable<string> subjects, Guid accountId)
    {
        string issuer = KnownIssuer(settings) ?? DefaultIssuer(settings);
        return subjects.Any(subject => LinkKeys(issuer, subject).Any(key =>
            settings.AccountIds.TryGetValue(key, out Guid linked) && linked == accountId));
    }

    /// <summary>Every stored login with the environment's settings in place, complete or not.</summary>
    private List<OidcSettings> StoredSettings(AccessSettings access)
    {
        var stored = (access.Logins ?? []).ToList();
        if (access.Oidc is { } legacy
            && stored.All(settings => settings.Kind != LoginKind.CustomOidc))
        {
            legacy.Id = "customOidc";
            legacy.Kind = LoginKind.CustomOidc;
            stored.Add(legacy);
        }

        return stored
            .Select(settings => _environment.Logins.TryGetValue(settings.Id, out OidcSettings? login)
                ? Merge(settings, login, _environment.Fields[settings.Id])
                : settings)
            .ToList();
    }

    private List<OidcSettings> ActiveSettings(AccessSettings access)
    {
        // A stored row is listed only while it is complete: one stripped of environment settings
        // stays out once the environment no longer fills them.
        List<OidcSettings> stored = StoredSettings(access);
        var active = new List<OidcSettings>();
        foreach (var settings in stored)
        {
            if (Usable(settings) is { } usable)
            {
                active.Add(_environment.Logins.ContainsKey(settings.Id) ? usable : settings);
            }
        }
        foreach (var (loginId, login) in _environment.Logins)
        {
            if (stored.All(settings => !string.Equals(settings.Id, loginId, StringComparison.Ordinal))
                && Usable(login.Copy()) is { } usable)
            {
                active.Add(usable);
            }
        }
        return active;
    }

    /// <summary>
    /// True when an environment login's owner subject or subject allow list covers the account,
    /// so deleting it would only let the next sign-in create it again. The variable counts also while
    /// another setting of its login is missing, because that can pass with the next start.
    /// </summary>
    public bool IsAllowedByEnvironment(Guid accountId)
    {
        foreach (OidcSettings settings in StoredSettings(_stateService.GetState().Access))
        {
            if (!_environment.Fields.TryGetValue(settings.Id, out var fields))
            {
                continue;
            }

            var owner = fields.Contains(EnvironmentField.OwnerSubject);
            if (owner && settings.OwnerAccountId == accountId)
            {
                return true;
            }

            List<string> subjects = (fields.Contains(EnvironmentField.AllowedSubjects) ? settings.AllowedSubjects : [])
                .Concat(owner && settings.OwnerSubject is { } ownerSubject ? [ownerSubject] : [])
                .ToList();
            if (IsLinked(settings, subjects, accountId))
            {
                return true;
            }

            // A link does not show its ID without the issuer, so any linked account can be one the variable names.
            if (subjects.Count > 0
                && settings.AccountIds.ContainsValue(accountId)
                && Usable(settings) is null
                && KnownIssuer(settings) is null)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Starts from the stored row (or the environment row when nothing is stored) and puts every
    /// environment-set field over it. A stored row keeps its own revision and account links, and its list
    /// only while the service is at the address the list was saved for.
    /// </summary>
    private static OidcSettings Merge(
        OidcSettings? stored,
        OidcSettings environment,
        IReadOnlySet<EnvironmentField> fields)
    {
        var merged = (stored ?? environment).Copy();
        if (stored is not null)
        {
            // Without it the links of an earlier version's row would count at any address a variable names.
            merged.SavedAuthority ??= SavedAddress(stored);
            if (ListSavedElsewhere(stored, environment, fields))
            {
                merged.AllowedSubjects = [];
            }
        }
        foreach (var field in fields)
        {
            switch (field)
            {
                case EnvironmentField.ClientId: merged.ClientId = environment.ClientId; break;
                case EnvironmentField.ClientSecret: merged.ClientSecret = environment.ClientSecret; break;
                case EnvironmentField.Authority: merged.Authority = environment.Authority; break;
                case EnvironmentField.DisplayName: merged.DisplayName = environment.DisplayName; break;
                case EnvironmentField.AllowedSubjects: merged.AllowedSubjects = [.. environment.AllowedSubjects]; break;
                case EnvironmentField.OwnerSubject: merged.OwnerSubject = environment.OwnerSubject; break;
                case EnvironmentField.OwnerIssuer: merged.OwnerIssuer = environment.OwnerIssuer; break;
                case EnvironmentField.Tenant: merged.Tenant = environment.Tenant; break;
                case EnvironmentField.TeamId: merged.TeamId = environment.TeamId; break;
                case EnvironmentField.KeyId: merged.KeyId = environment.KeyId; break;
                case EnvironmentField.PrivateKey: merged.PrivateKey = environment.PrivateKey; break;
            }
        }
        return merged;
    }

    /// <summary>
    /// Runs a merged row through the same validation a saved login passes and returns the
    /// normalized row with the merged owner, account links and revision. Throws
    /// <see cref="ValidationException"/> when a required field is missing or invalid.
    /// </summary>
    private static OidcSettings Validated(OidcSettings merged)
    {
        var valid = ValidateLogin(
            new LoginSetupRequest
            {
                Kind = merged.Kind,
                ClientId = merged.ClientId,
                ClientSecret = merged.ClientSecret ?? string.Empty,
                DisplayName = merged.DisplayName,
                Tenant = merged.Tenant,
                Authority = merged.Authority,
                TeamId = merged.TeamId,
                KeyId = merged.KeyId,
                PrivateKey = merged.PrivateKey,
                AllowedSubjects = merged.AllowedSubjects
            },
            merged.OwnerAccountId);
        valid.OwnerSubject = merged.OwnerSubject;
        valid.OwnerIssuer = merged.OwnerIssuer
            ?? (merged.OwnerSubject is null ? null : DefaultIssuer(valid));
        valid.SavedAuthority = merged.SavedAuthority;
        valid.AccountIds = merged.AccountIds;
        valid.DeletedAccountKeys = merged.DeletedAccountKeys;
        valid.Revision = merged.Revision;
        return valid;
    }

    private static OidcSettings? Usable(OidcSettings merged)
    {
        try
        {
            return Validated(merged);
        }
        catch (ValidationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The stored half of a login whose settings all come from the environment: its id, kind,
    /// revision and account links, and no secret.
    /// </summary>
    private static OidcSettings SecretFreeLogin(OidcSettings login)
        => new()
        {
            Id = login.Id,
            Kind = login.Kind,
            DisplayName = string.Empty,
            AccountIds = new Dictionary<string, Guid>(login.AccountIds, StringComparer.Ordinal),
            IdentityVersion = 1,
            Revision = login.Revision
        };

    /// <summary>
    /// The issuer an identity from this login carries when no owner issuer is set. GitHub has no
    /// authority; its sign-in handler uses this issuer.
    /// </summary>
    private static string DefaultIssuer(OidcSettings settings)
        => settings.Kind == LoginKind.GitHub ? GitHubEvents.Issuer : settings.Authority;
}
