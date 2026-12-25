using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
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

    public async Task<ExternalSignInResult?> TryCreateSessionAsync(
        OidcSettings settings,
        bool owner,
        string issuer,
        string subject,
        HttpContext httpContext,
        bool setupStartedWithSignInOff = false)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        UserAccount? account = null;
        Guid accountId;
        if (owner && settings.OwnerAccountId is { } ownerAccountId)
        {
            account = await context.UserAccounts.SingleOrDefaultAsync(candidate => candidate.Id == ownerAccountId);
        }

        if (owner && account is null)
        {
            account = await context.UserAccounts.SingleOrDefaultAsync(candidate => candidate.IsMainAdmin);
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
        }

        var accountCreated = false;
        if (account is null)
        {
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

        if (owner && settings.OwnerAccountId != account.Id)
        {
            _accessService.SetOidcOwnerAccount(settings.Id, account.Id, settings.Revision);
        }

        (string RawToken, UserSession Session) session;
        try
        {
            session = await _sessionService.CreateAccountSessionAsync(httpContext, account, SignInMethod.External);
        }
        catch when (accountCreated)
        {
            // Only the row goes. ForgetAccounts would also take the person off the allowed list and clear the
            // owner's identity; with the login's settings kept, the next try makes the account again.
            try
            {
                await RemoveUnusedAccountAsync(account.Id);
                await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove account {AccountId} after its first sign-in failed", account.Id);
            }
            throw;
        }

        // The switch to sign-in off deletes the accounts it finds once its mode is saved. A sign-in that
        // reads sign-in still on here saved before that delete, which removes it; one that reads it off
        // takes its own rows back out, an owner's account included, since none may exist with sign-in off.
        if (!setupStartedWithSignInOff && !_accessService.IsAuthenticationEnabled())
        {
            await _sessionService.RevokeSessionAsync(session.Session.Id);
            if (accountCreated)
            {
                context.UserAccounts.Remove(account);
                await context.SaveChangesAsync();
                _accessService.ForgetAccounts([account.Id]);
            }
            await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
            return null;
        }

        // An open Users page loads its accounts and sessions once, as the password sign-in's
        // broadcast assumes.
        if (accountCreated)
        {
            await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
        }
        await _notifications.NotifyAllAsync(SignalREvents.UserSessionCreated, new
        {
            sessionId = session.Session.Id.ToString(),
            sessionType = session.Session.SessionType
        });

        return new ExternalSignInResult(
            account.Id,
            session.Session.Id,
            session.RawToken,
            session.Session.ExpiresAtUtc,
            accountCreated);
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
        if (signIn.AccountCreated && !_accessService.HasOwnerAccount(signIn.AccountId))
        {
            await RemoveUnusedAccountAsync(signIn.AccountId);
        }

        // The sign-in already told open Users pages about this session, and about the account when
        // it was new. The revoke sends no list event, and this one reloads both lists.
        await _notifications.NotifyAllAsync(SignalREvents.AccountsChanged);
    }

    /// <summary>Removes the row of an account a sign-in created, unless a session that is not revoked uses it.</summary>
    private async Task RemoveUnusedAccountAsync(Guid accountId)
    {
        await using AppDbContext context = await _dbContextFactory.CreateDbContextAsync();
        if (await context.UserSessions.AnyAsync(session => session.AccountId == accountId && !session.IsRevoked))
        {
            return;
        }

        UserAccount? account = await context.UserAccounts.SingleOrDefaultAsync(candidate => candidate.Id == accountId);
        if (account is not null)
        {
            context.UserAccounts.Remove(account);
            await context.SaveChangesAsync();
        }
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

    public async Task<IDisposable> EnterSetupAsync(CancellationToken cancellationToken)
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
