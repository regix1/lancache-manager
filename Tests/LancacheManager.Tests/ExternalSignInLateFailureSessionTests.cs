using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// A GitHub or OpenID Connect sign-in whose database fails after its new session exists ends on the sign-in-unavailable
/// page with nothing half done: the new session is taken back out and its cookie is never written, so the browser keeps
/// the session it held. A setup whose sessions-the-mode-refuses step fails still drops the cached handler options of the
/// login it saved, so the next sign-in uses that login.
/// </summary>
// The first sign-in retires the shared session, which is process-wide (SessionService.cs:44).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ExternalSignInLateFailureSessionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-signin-late-failure-{Guid.NewGuid():N}");

    [Fact]
    public async Task AHeldSessionThatCannotBeEnded_KeepsTheBrowserOnItAndTakesTheNewSessionBackAsync()
    {
        var wrong = new List<string>();
        foreach (var kind in new[] { LoginKind.GitHub, LoginKind.CustomOidc })
        {
            await using var database = await TestDatabase.CreateAsync();
            var state = StateTestMethods.CreateStateService(Path.Combine(_root, $"held-{kind}"));
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var access = new AccessService(state, new ConfigurationBuilder().Build(), database.Factory);
            var loginId = AccessService.LoginId(kind);
            await using var app = new ServiceCollection().BuildServiceProvider();

            access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: $"{kind}-client"), null);
            var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));
            var setup = await ExternalSignInDatabaseOutageTests.CallbackAsync(kind, access,
                SignIns(access, database.Factory, state, notifications),
                ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app, cookie: null);
            var cookie = setup.Response.Headers.SetCookie.ToString().Split(';')[0];
            var heldHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(cookie[(cookie.IndexOf('=') + 1)..])));
            Guid heldId;
            await using (var read = await database.Factory.CreateDbContextAsync())
                heldId = (await read.UserSessions.SingleAsync(session => session.SessionTokenHash == heldHash)).Id;
            var active = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: false));

            var refusal = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
                saving: context => context.ChangeTracker.Entries<UserSession>().Any(entry =>
                    entry.State == EntityState.Modified && entry.Entity.Id == heldId && entry.Entity.IsRevoked),
                reading: _ => false);
            var (callback, thrown) = await ExternalSignInDatabaseOutageTests.CallbackCatchingAsync(kind, access,
                SignIns(access, ExternalSignInLateCleanupFailurePageTests.Failing(database, refusal), state, notifications),
                ExternalSignInDatabaseOutageTests.Transaction(loginId, active.Revision, setup: false), app, cookie);

            await using var check = await database.Factory.CreateDbContextAsync();
            var sessions = await check.UserSessions.AsNoTracking().ToListAsync();
            if (!refusal.Failed)
                wrong.Add($"{kind}: ending the held session was never refused, so this case proves nothing");
            else if (thrown is not null)
                wrong.Add($"{kind}: the callback threw {thrown.GetType().Name} ({thrown.Message})");
            else
            {
                if (callback!.Response.Headers.Location.ToString() != OidcEvents.FailureLocation("unavailable", returnToSetup: false))
                    wrong.Add($"{kind}: the callback sent the browser to {callback.Response.Headers.Location}");
                if (callback.Response.Headers.SetCookie.Count != 0)
                    wrong.Add($"{kind}: the failed sign-in wrote a cookie over the held one ({callback.Response.Headers.SetCookie})");
                if (sessions.Single(session => session.Id == heldId).IsRevoked)
                    wrong.Add($"{kind}: the held session was revoked, so the person is signed out");
                if (sessions.Any(session => session.Id != heldId && session.AccountId != null && !session.IsRevoked))
                    wrong.Add($"{kind}: the new session is still live with no browser holding its cookie");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASetupWhoseRefusedSessionsCannotBeEnded_TakesItsSessionBackAndDropsTheCachedOptionsAsync()
    {
        var wrong = new List<string>();
        foreach (var kind in new[] { LoginKind.GitHub, LoginKind.CustomOidc })
        {
            await using var database = await TestDatabase.CreateAsync();
            var state = StateTestMethods.CreateStateService(Path.Combine(_root, $"setup-{kind}"));
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var access = new AccessService(state, new ConfigurationBuilder().Build(), database.Factory);
            var loginId = AccessService.LoginId(kind);
            await using var app = new ServiceCollection().BuildServiceProvider();
            access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: $"{kind}-client"), null);
            var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));

            // A member's password session, which the single sign-on mode this setup saves refuses.
            var member = new UserAccount { Id = Guid.NewGuid(), Username = "member", Role = SessionType.User, CreatedAtUtc = DateTime.UtcNow };
            var refused = new UserSession
            {
                Id = Guid.NewGuid(),
                AccountId = member.Id,
                SessionTokenHash = "member-session",
                SessionType = SessionType.User,
                SignInMethod = SignInMethod.Password,
                IpAddress = "10.0.0.6",
                UserAgent = "browser",
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                LastSeenAtUtc = DateTime.UtcNow
            };
            await using (var seed = await database.Factory.CreateDbContextAsync())
            {
                seed.UserAccounts.Add(member);
                seed.UserSessions.Add(refused);
                await seed.SaveChangesAsync();
            }

            var oauth = new OptionsCache<OAuthOptions>();
            var oidc = new OptionsCache<OpenIdConnectOptions>();
            var scheme = AccessService.GetScheme(kind, setup: false);
            if (kind == LoginKind.GitHub)
                oauth.TryAdd(scheme, new OAuthOptions());
            else
                oidc.TryAdd(scheme, new OpenIdConnectOptions());

            var refusal = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
                saving: context => context.ChangeTracker.Entries<UserSession>().Any(entry =>
                    entry.State == EntityState.Modified && entry.Entity.Id == refused.Id && entry.Entity.IsRevoked),
                reading: _ => false);
            var (callback, thrown) = await ExternalSignInDatabaseOutageTests.CallbackCatchingAsync(kind, access,
                SignIns(access, ExternalSignInLateCleanupFailurePageTests.Failing(database, refusal), state, notifications),
                ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app, cookie: null, oauth, oidc);

            await using var check = await database.Factory.CreateDbContextAsync();
            var owner = await check.UserAccounts.AsNoTracking().SingleOrDefaultAsync(account => account.IsMainAdmin);
            var ownerSessions = owner is null
                ? []
                : await check.UserSessions.AsNoTracking().Where(session => session.AccountId == owner.Id).ToListAsync();
            var optionsDropped = kind == LoginKind.GitHub
                ? oauth.TryAdd(scheme, new OAuthOptions())
                : oidc.TryAdd(scheme, new OpenIdConnectOptions());
            if (!refusal.Failed)
                wrong.Add($"{kind}: ending the refused session was never refused, so this case proves nothing");
            else if (thrown is not null)
                wrong.Add($"{kind}: the setup callback threw {thrown.GetType().Name} ({thrown.Message})");
            else
            {
                if (callback!.Response.Headers.Location.ToString() != OidcEvents.FailureLocation("unavailable", returnToSetup: true))
                    wrong.Add($"{kind}: the setup callback sent the browser to {callback.Response.Headers.Location}");
                if (callback.Response.Headers.SetCookie.Count != 0)
                    wrong.Add($"{kind}: the failed setup sign-in wrote a session cookie");
                if (owner is null)
                    wrong.Add($"{kind}: the owner account the promoted login names was deleted");
                else if (ownerSessions.Count == 0 || ownerSessions.Any(session => !session.IsRevoked))
                    wrong.Add($"{kind}: the setup's new session is still live with no browser holding its cookie");
                if (!optionsDropped)
                    wrong.Add($"{kind}: the cached handler options of the replaced login were kept");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static ExternalSignInService SignIns(AccessService access, IDbContextFactory<AppDbContext> contexts,
        StateService state, ISignalRNotificationService notifications)
        => new(
            access,
            contexts,
            new SessionService(contexts, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifications,
                new ConfigurationBuilder().Build()),
            notifications,
            NullLogger<ExternalSignInService>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
