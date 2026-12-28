// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Security;

public sealed class ExternalSignInService
{
    private static readonly SemaphoreSlim _setupLock = new(1, 1);
    private readonly AccessService _accessService;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly SessionService _sessionService;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<ExternalSignInService> _logger;

    public ExternalSignInService(
        AccessService accessService,
        IDbContextFactory<AppDbContext> dbContextFactory,
        SessionService sessionService,
        ISignalRNotificationService notifications,
        ILogger<ExternalSignInService> logger)
    {
        _accessService = accessService;
        _dbContextFactory = dbContextFactory;
        _sessionService = sessionService;
        _notifications = notifications;
        _logger = logger;
    }

    /// <summary>
    /// The item of a sign-in's encrypted properties that holds <see cref="ApiKeyService.HashOf"/> of the API key it
    /// showed. A sign-in that had to show none has no such item.
    /// </summary>
    internal const string ShownKeyItem = "access_key";

    internal static string? ShownKeyHash(AuthenticationProperties properties)
        => properties.Items.TryGetValue(ShownKeyItem, out string? hash) ? hash : null;

    /// <summary>Whether the API key was not replaced since this sign-in showed it.</summary>
    public bool ShownKeyIsCurrent(AuthenticationProperties properties)
        => _sessionService.IsCurrentKey(ShownKeyHash(properties));

    /// <summary>
    /// Signs a verified identity in: finds or makes its account and saves the session. Null when the account may
    /// not sign in, also when it lost that right while this ran; nothing of the sign-in is left then.
    /// </summary>
    /// <param name="setup">
    /// Whether this is the test sign-in of the sign-in settings. Its identity is the owner's and is on no list yet.
    /// </param>
    /// <param name="shownKeyHash">What <see cref="ShownKeyHash"/> reads from the sign-in's properties.</param>
    /// <exception cref="ValidationException">
    /// The service or the API key changed during the sign-in, or a setup finds an account that this browser may
    /// not act for.
    /// </exception>
    public async Task<ExternalSignInResult?> TryCreateSessionAsync(
        OidcSettings settings,
        bool owner,
        string issuer,
        string subject,
        HttpContext httpContext,
        bool setupStartedWithSignInOff = false,
        bool setup = false,
        string? shownKeyHash = null)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        UserAccount? account = null;
        Guid accountId;
        if (owner && settings.OwnerAccountId is { } ownerAccountId)
        {
            account = await context.UserAccounts.SingleOrDefaultAsync(candidate => candidate.Id == ownerAccountId);
            if (account is null && !setup)
            {
                await _accessService.FinishOwedAccountForgetsAsync();
                if (!_accessService.IdentityStillAllowed(settings, issuer, subject, ownerAccountId))
                {
                    return null;
                }
                settings = _accessService.GetLoginSettings(settings.Id, setup: false) ?? settings;
            }
        }

        if (owner && account is null)
        {
            account = await context.UserAccounts.SingleOrDefaultAsync(candidate => candidate.IsMainAdmin);
        }

        // The API key alone starts a setup while no account exists. The first administrator can be made while the
        // person is at the service, so the rule of the start is asked again after the account was looked up. An
        // administrator made after this read is caught by the unique index on the main administrator.
        if (setup
            && _accessService.IsAuthenticationEnabled()
            && (account is not null || await context.UserAccounts.AnyAsync())
            && !await _accessService.IsMainAdminAsync(await ReadHeldSessionAsync(httpContext)))
        {
            throw new ValidationException("The main administrator must authorize this change");
        }

        if (owner)
        {
            accountId = account?.Id ?? settings.OwnerAccountId ?? Guid.NewGuid();
        }
        else
        {
            // Asked right before the link is stored: with sign-in off a returning sign-in stores no
            // link to an account that is never created.
            if (!setupStartedWithSignInOff && !_accessService.IsAuthenticationEnabled())
            {
                return null;
            }

            try
            {
                accountId = _accessService.GetOrCreateAccountId(
                    settings.Id,
                    issuer,
                    subject,
                    settings.Revision);
            }
            catch (ValidationException)
            {
                // An account delete, reset or key rotation moves the login's revision without
                // changing how it signs in; re-read once and keep the sign-in when the provider and
                // this identity are unchanged.
                var current = _accessService.GetLoginSettings(settings.Id, setup: false);
                if (current is null
                    || current.Revision == settings.Revision
                    || current.Kind != settings.Kind
                    || !string.Equals(current.Authority, settings.Authority, StringComparison.Ordinal)
                    || !string.Equals(current.ClientId, settings.ClientId, StringComparison.Ordinal)
                    || !string.Equals(current.ClientSecret, settings.ClientSecret, StringComparison.Ordinal)
                    || !string.Equals(current.Tenant, settings.Tenant, StringComparison.Ordinal)
                    || !string.Equals(current.TeamId, settings.TeamId, StringComparison.Ordinal)
                    || !string.Equals(current.KeyId, settings.KeyId, StringComparison.Ordinal)
                    || !string.Equals(current.PrivateKey, settings.PrivateKey, StringComparison.Ordinal)
                    || !_accessService.IdentityAllowed(
                        settings.Id,
                        current.Revision,
                        setup: false,
                        ownerOnly: false,
                        issuer,
                        subject))
                {
                    throw;
                }

                if (!setupStartedWithSignInOff && !_accessService.IsAuthenticationEnabled())
                {
                    return null;
                }

                accountId = _accessService.GetOrCreateAccountId(
                    settings.Id,
                    issuer,
                    subject,
                    current.Revision);
            }

            account = await context.UserAccounts.SingleOrDefaultAsync(candidate => candidate.Id == accountId);
            if (account is null)
            {
                await _accessService.FinishOwedAccountForgetsAsync();
                if (!_accessService.IdentityStillAllowed(settings, issuer, subject, accountId))
                {
                    // Remove the link GetOrCreateAccountId wrote before returning, matching the later !stillAllowed path.
                    OidcSettings? current = _accessService.GetLoginSettings(settings.Id, setup: false);
                    if (current is null || current.AccountIds.ContainsValue(accountId))
                    {
                        _accessService.ForgetAccounts([accountId]);
                    }
                    return null;
                }
                settings = _accessService.GetLoginSettings(settings.Id, setup: false) ?? settings;
            }
        }

        // Stays set when another sign-in of the same person stores the account first; accountCreated does not.
        bool accountMissing = account is null;
        var accountCreated = false;
        if (account is null)
        {
            // An ordinary account without a main administrator would keep the first one from being made.
            if (!owner && !await context.UserAccounts.AnyAsync(candidate => candidate.IsMainAdmin))
            {
                _logger.LogWarning("A first sign-in was refused because there is no main administrator yet");
                return null;
            }

            accountCreated = true;
            var username = await AvailableUsernameAsync(context, issuer, subject, accountId);
            account = new UserAccount
            {
                Id = accountId,
                Username = username,
                Role = owner ? SessionType.Admin : SessionType.User,
                IsMainAdmin = owner,
                CreatedAtUtc = DateTime.UtcNow
            };
            // An external identity has no usable local credential. Keeping this empty lets the
            // access-mode guard distinguish it from a password the owner deliberately established.
            account.PasswordHash = string.Empty;
            context.UserAccounts.Add(account);
        }

        if (account.IsDisabled || (owner && !account.IsMainAdmin))
        {
            return null;
        }

        // With sign-in off no account exists. A sign-in that started while sign-in was on and returns after
        // the switch saves nothing; only a setup that started with sign-in off goes on, since it turns sign-in on.
        // Asked again here because the switch can land during the reads above.
        if (!setupStartedWithSignInOff && !_accessService.IsAuthenticationEnabled())
        {
            return null;
        }

        account.LastLoginAtUtc = DateTime.UtcNow;
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException) when (accountCreated && !owner)
        {
            // Another callback for the same new identity created this account first (both read
            // the same id from the login's account links): continue with the row it stored.
            context.Entry(account).State = EntityState.Detached;
            account = await context.UserAccounts.SingleAsync(candidate => candidate.Id == accountId);
            accountCreated = false;
            if (account.IsDisabled || (owner && !account.IsMainAdmin))
            {
                return null;
            }
            account.LastLoginAtUtc = DateTime.UtcNow;
            await context.SaveChangesAsync();
        }

        (string RawToken, UserSession Session)? session = null;
        bool refused = false;
        bool keyReplaced = false;
        try
        {
            if (owner && settings.OwnerAccountId != account.Id)
            {
                _accessService.SetOidcOwnerAccount(settings.Id, account.Id, settings.Revision);
            }

            (string RawToken, UserSession Session) createdSession =
                await _sessionService.CreateAccountSessionAsync(httpContext, account, SignInMethod.External);
            session = createdSession;

            // The switch to sign-in off deletes the accounts it finds once its mode is saved. A sign-in that
            // reads sign-in still on here saved before that delete, which removes it; one that reads it off
            // takes its own rows back out, an owner's account included, since none may exist with sign-in off.
            // The same look finds a person who was taken off the list, or whose account was deleted or disabled,
            // while this ran. Such a loss ends the sessions it finds afterwards, so one of the two always ends this one.
            bool signInOff = !setupStartedWithSignInOff && !_accessService.IsAuthenticationEnabled();
            bool deleteRecordFound = accountMissing && !setup
                && await context.DeletedAccounts.AnyAsync(entry => entry.AccountId == account.Id);
            bool stillAllowed = setup
                || (!deleteRecordFound && _accessService.IdentityStillAllowed(settings, issuer, subject, account.Id));
            // Asked for a new account only: a person who had one keeps it on an installation without a main administrator.
            bool ownerMissing = accountMissing
                && !owner
                && !await context.UserAccounts.AnyAsync(candidate => candidate.IsMainAdmin);
            if (signInOff
                || !stillAllowed
                || ownerMissing
                || !await context.UserAccounts.AnyAsync(candidate => candidate.Id == account.Id && !candidate.IsDisabled))
            {
                await _sessionService.RevokeSessionAsync(createdSession.Session.Id);
                if (accountMissing && (signInOff || !stillAllowed || ownerMissing))
                {
                    // The delete of the account can have taken the row already. It goes also while a second sign-in of
                    // the same person uses it, or it would be the only account and keep the first administrator out.
                    await context.UserAccounts.Where(candidate => candidate.Id == account.Id).ExecuteDeleteAsync();
                }
                // With only the main administrator missing the person stays on the list and signs in once there is one.
                if (accountMissing && (signInOff || !stillAllowed))
                {
                    _accessService.ForgetAccounts([account.Id]);
                    if (deleteRecordFound)
                    {
                        await context.DeletedAccounts.Where(entry => entry.AccountId == account.Id).ExecuteDeleteAsync();
                    }
                }
                await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
                refused = true;
            }
            // The key change replaces the key and then clears the sessions, so either this finds the new key or that
            // clear finds this session. Only the account row goes: the change keeps the list of allowed people.
            else if (!_sessionService.IsCurrentKey(shownKeyHash))
            {
                await _sessionService.RevokeSessionAsync(createdSession.Session.Id);
                if (accountMissing)
                {
                    if (owner)
                    {
                        await RemoveUnusedAccountAsync(account.Id);
                    }
                    else
                    {
                        // It goes also while a second sign-in of the same person uses it, so a callback that read
                        // the row after this insert cannot leave the account behind after the key change.
                        await context.UserAccounts.Where(candidate => candidate.Id == account.Id).ExecuteDeleteAsync();
                    }
                }
                await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
                keyReplaced = true;
            }
            else
            {
                // An open Users page loads its accounts and sessions once, as the password sign-in's
                // broadcast assumes.
                if (accountCreated)
                {
                    await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
                }
                await _notifications.NotifySessionAsync(SignalREvents.UserSessionCreated, new
                {
                    sessionId = createdSession.Session.Id.ToString(),
                    sessionType = createdSession.Session.SessionType
                }, new SessionAudience(createdSession.Session.Id, account.IsMainAdmin, OwnGroup: false,
                    UserAccountId: createdSession.Session.SessionType == SessionType.User ? account.Id : null));
            }
        }
        catch when (accountCreated || session is not null)
        {
            // Only the row goes. ForgetAccounts would also take the person off the allowed list and clear the
            // owner's identity; with the login's settings kept, the next try makes the account again.
            try
            {
                if (session is { } created)
                {
                    await _sessionService.RevokeSessionAsync(created.Session.Id);
                }
                if (accountCreated)
                {
                    await RemoveUnusedAccountAsync(account.Id);
                }
                await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
            }
            catch (Exception ex)
            {
                if (session is { } failedSession)
                {
                    _logger.LogWarning(ex, "Could not take back external sign-in session {SessionId} after a failed step", failedSession.Session.Id);
                }
                else
                {
                    _logger.LogWarning(ex, "Could not remove account {AccountId} after its first sign-in failed", account.Id);
                }
            }
            throw;
        }

        if (refused)
        {
            return null;
        }

        if (keyReplaced)
        {
            throw new ValidationException("The API key was replaced during the sign-in");
        }

        (string RawToken, UserSession Session) completedSession = session.Value;
        return new ExternalSignInResult(
            account.Id,
            completedSession.Session.Id,
            completedSession.RawToken,
            completedSession.Session.ExpiresAtUtc,
            accountMissing);
    }

    /// <summary>
    /// The session this browser holds as the sign-in lands. A sign-in in another tab can replace the
    /// cookie while the person is at the provider, so the request's own cookie names the session this
    /// sign-in replaces. Apple's cross-site post carries no Lax session cookie, so an Apple sign-in
    /// lands on the same-site GET its post redirects to, which does carry it.
    /// </summary>
    public async Task<UserSession?> ReadHeldSessionAsync(HttpContext httpContext)
    {
        var rawToken = SessionService.TokenFromCookie(httpContext);
        if (string.IsNullOrEmpty(rawToken))
        {
            return null;
        }

        return await _sessionService.ValidateSessionAsync(rawToken);
    }

    public void SetSessionCookie(HttpContext httpContext, ExternalSignInResult signIn)
        => _sessionService.SetSessionCookie(httpContext, signIn.RawToken, signIn.ExpiresAtUtc);

    /// <summary>
    /// Ends the browser's held session before the new cookie is set when it is a guest's, so its
    /// prefill stops with it.
    /// </summary>
    public async Task EndGuestSessionAsync(UserSession? held, HttpContext httpContext, ExternalSignInResult signIn)
    {
        if (held is not { SessionType: SessionType.Guest })
        {
            return;
        }

        try
        {
            await _sessionService.EndGuestSessionAsync(held.Id, httpContext.RequestServices);
        }
        catch
        {
            // The account session already exists; without its cookie no browser could ever use or end it.
            await CancelAfterFailureAsync(signIn);
            throw;
        }
    }

    /// <summary>
    /// Ends the browser's held account or administrator session, the last step before the new cookie is set, so a
    /// sign-in that fails here leaves the browser on the session it held.
    /// </summary>
    public async Task EndReplacedSessionAsync(UserSession? held, HttpContext httpContext, ExternalSignInResult signIn)
    {
        try
        {
            await _sessionService.EndReplacedSessionAsync(held, httpContext.RequestServices);
        }
        catch
        {
            // The account session already exists; without its cookie no browser could ever use or end it.
            await CancelAfterFailureAsync(signIn);
            throw;
        }
    }

    public async Task CancelAsync(ExternalSignInResult signIn)
    {
        await _sessionService.RevokeSessionAsync(signIn.SessionId);
        if (signIn.AccountMissing && !_accessService.HasOwnerAccount(signIn.AccountId))
        {
            await RemoveUnusedAccountAsync(signIn.AccountId);
        }

        // The sign-in already told open Users pages about this session, and about the account when
        // it was new. The revoke sends no list event, and this one reloads both lists.
        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
    }

    /// <summary>
    /// Removes the row of an account a sign-in created, unless a session that is not revoked uses it. Without a main
    /// administrator it goes in any case, or it would keep the first one from being made.
    /// </summary>
    private async Task RemoveUnusedAccountAsync(Guid accountId)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync();
        if (await context.UserSessions.AnyAsync(session => session.AccountId == accountId && !session.IsRevoked)
            && await context.UserAccounts.AnyAsync(candidate => candidate.IsMainAdmin))
        {
            return;
        }

        await context.UserAccounts.Where(candidate => candidate.Id == accountId).ExecuteDeleteAsync();
    }

    /// <summary>
    /// Takes the sign-in back out after a later step failed or refused it. A failure here is logged, not thrown, so the
    /// caller rethrows the step's own failure, which is what it answers the browser from.
    /// </summary>
    private async Task CancelAfterFailureAsync(ExternalSignInResult signIn)
    {
        try
        {
            await CancelAsync(signIn);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not take back external sign-in session {SessionId} after a failed step", signIn.SessionId);
        }
    }

    public static async Task<IDisposable> EnterSetupAsync(CancellationToken cancellationToken = default)
    {
        await _setupLock.WaitAsync(cancellationToken);
        return new SetupLease();
    }

    public async Task<bool> CompleteSetupAsync(ExternalSignInResult? signIn, Func<bool> promote)
    {
        bool promoted;
        try
        {
            promoted = promote();
        }
        catch
        {
            if (signIn is not null)
            {
                await CancelAfterFailureAsync(signIn);
            }
            throw;
        }

        if (!promoted)
        {
            if (signIn is not null)
            {
                await CancelAfterFailureAsync(signIn);
            }
            return false;
        }

        await _notifications.NotifyAllAsync(SignalREvents.SignInConnectionsChanged);
        return true;
    }

    /// <summary>
    /// Retires the shared session once a completed setup has saved a secure mode, and stops the prefill it
    /// started: every browser now has to sign in under a session of its own, so no page can reach it. A
    /// stop that fails is logged by the stop and stays listed for an admin.
    /// </summary>
    public async Task RetireSharedSessionAsync(HttpContext httpContext)
    {
        if (!_accessService.IsAuthenticationEnabled())
            return;
        if (await _sessionService.RetireSharedAdminSessionAsync() is { } retired)
            await PrefillDaemonServiceBase.TerminateGuestSessionsAsync(PrefillDaemonServiceBase.ResolveAllDaemons(httpContext.RequestServices),
                retired, "Shared session retired", PrefillDaemonServiceBase.AccessEndedReasonKey, retired.ToString());
    }

    /// <summary>Ends the sessions the mode a test sign-in just saved refuses.</summary>
    public async Task<int> EndSessionsTheModeRefusesAsync(HttpContext httpContext, ExternalSignInResult signIn)
    {
        try
        {
            return await _sessionService.EndSessionsTheModeRefusesAsync(_accessService, httpContext.RequestServices, keepSessionId: null);
        }
        catch
        {
            // The account session already exists; without its cookie no browser could ever use or end it.
            await CancelAfterFailureAsync(signIn);
            throw;
        }
    }

    private static string Username(string issuer, string subject)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{issuer}\0{subject}"));
        return $"oidc-{Convert.ToHexString(bytes.AsSpan(0, 12)).ToLowerInvariant()}";
    }

    private static async Task<string> AvailableUsernameAsync(
        AppDbContext context,
        string issuer,
        string subject,
        Guid accountId)
    {
        var username = Username(issuer, subject);
        if (!await context.UserAccounts.AnyAsync(account => account.Username == username))
        {
            return username;
        }

        var reserved = $"oidc-{accountId:N}";
        if (await context.UserAccounts.AnyAsync(account => account.Username == reserved))
        {
            throw new ValidationException("Could not reserve an external account name");
        }

        return reserved;
    }

    private sealed class SetupLease : IDisposable
    {
        public void Dispose() => _setupLock.Release();
    }
}
