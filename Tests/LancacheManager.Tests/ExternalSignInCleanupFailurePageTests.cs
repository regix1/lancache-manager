using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A GitHub or OpenID Connect callback runs after the authentication handler's own error handling, so a throw there
/// reaches the browser as the raw JSON error page at the callback address. A database failure in a cleanup step of
/// the callback must end on the app's own sign-in failure page, the one the same step gives when it does not fail:
/// "unavailable" when the guest session the browser held cannot be ended, "expired" when a setup whose pending login
/// moved cannot take its new session back out. The callback is delivered by ExternalSignInDatabaseOutageTests.cs.
/// </summary>
// The first sign-in retires the shared session, which is process-wide (SessionService.cs:44).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ExternalSignInCleanupFailurePageTests : IDisposable
{
    private const string GuestToken = "guest-token-before-the-sign-in";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-signin-cleanup-page-{Guid.NewGuid():N}");

    [Fact]
    public async Task ASignInFromAGuestBrowserWhoseGuestEndFailsLandsOnTheUnavailablePageAsync()
    {
        var wrong = new List<string>();
        foreach (var kind in new[] { LoginKind.GitHub, LoginKind.CustomOidc })
        {
            await using var database = await TestDatabase.CreateAsync();
            var (access, loginId, state, notifications) = await CompletedSetupAsync(kind, database);
            var active = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: false));
            var guestId = Guid.NewGuid();
            await using (var seed = await database.Factory.CreateDbContextAsync())
            {
                seed.UserSessions.Add(new UserSession
                {
                    Id = guestId,
                    SessionTokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(GuestToken))),
                    SessionType = SessionType.Guest,
                    IpAddress = "10.0.0.5",
                    UserAgent = "browser",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                    LastSeenAtUtc = DateTime.UtcNow
                });
                await seed.SaveChangesAsync();
            }

            // The owner signs in again from a browser that holds a guest session, and the database fails while that
            // guest session is ended.
            var refusal = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
                saving: context => context.ChangeTracker.Entries<UserSession>().Any(entry =>
                    entry.State == EntityState.Modified && entry.Entity.Id == guestId && entry.Entity.IsRevoked),
                reading: _ => false);
            var refusing = ExternalSignInLateCleanupFailurePageTests.Failing(database, refusal);
            var signIns = new ExternalSignInService(
                access,
                refusing,
                new SessionService(refusing, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifications,
                    new ConfigurationBuilder().Build()),
                notifications,
                NullLogger<ExternalSignInService>.Instance);
            await using var app = new ServiceCollection().BuildServiceProvider();
            HttpContext? callback = null;
            Exception? thrown = null;
            try
            {
                callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(kind, access, signIns,
                    ExternalSignInDatabaseOutageTests.Transaction(loginId, active.Revision, setup: false), app,
                    $"LancacheManager.Session={GuestToken}");
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            if (!refusal.Failed)
                wrong.Add($"{kind}: the guest session end was never refused, so this case proves nothing");
            else if (thrown is not null)
                wrong.Add($"{kind}: the callback threw {thrown.GetType().Name} ({thrown.Message}), so the browser lands on the "
                    + "raw JSON error page instead of the sign-in-unavailable page");
            else if (callback!.Response.Headers.Location.ToString() != OidcEvents.FailureLocation("unavailable", returnToSetup: false))
                wrong.Add($"{kind}: the callback sent the browser to {callback.Response.Headers.Location}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASetupSignInWhosePendingLoginMovedAndWhoseCleanupFailsLandsOnTheExpiredPageAsync()
    {
        var wrong = new List<string>();
        foreach (var kind in new[] { LoginKind.GitHub, LoginKind.CustomOidc })
        {
            await using var database = await TestDatabase.CreateAsync();
            var (access, loginId, state, notifications) = PendingSetup(kind, database);
            var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));

            // While the setup's sign-in saves its new session, the owner starts the setup again in another tab, so
            // the pending login this sign-in verified is gone when it is promoted. Taking the new session back out
            // then fails on the database.
            Guid? created = null;
            var refusal = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
                saving: context =>
                {
                    var added = context.ChangeTracker.Entries<UserSession>()
                        .FirstOrDefault(entry => entry.State == EntityState.Added && entry.Entity.AccountId != null);
                    if (added is not null && created is null)
                    {
                        created = added.Entity.Id;
                        access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: $"{kind}-client-restarted"), null);
                        return false;
                    }
                    return context.ChangeTracker.Entries<UserSession>().Any(entry =>
                        entry.State == EntityState.Modified && entry.Entity.Id == created && entry.Entity.IsRevoked);
                },
                reading: _ => false);
            var refusing = ExternalSignInLateCleanupFailurePageTests.Failing(database, refusal);
            var signIns = new ExternalSignInService(
                access,
                refusing,
                new SessionService(refusing, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifications,
                    new ConfigurationBuilder().Build()),
                notifications,
                NullLogger<ExternalSignInService>.Instance);
            await using var app = new ServiceCollection().BuildServiceProvider();
            HttpContext? callback = null;
            Exception? thrown = null;
            try
            {
                callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(kind, access, signIns,
                    ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app, cookie: null);
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            if (!refusal.Failed)
                wrong.Add($"{kind}: taking the setup's session back out was never refused, so this case proves nothing");
            else if (thrown is not null)
                wrong.Add($"{kind}: the setup callback threw {thrown.GetType().Name} ({thrown.Message}), so the browser lands on "
                    + "the raw JSON error page instead of the sign-in-expired page");
            else if (callback!.Response.Headers.Location.ToString() != OidcEvents.FailureLocation("expired", returnToSetup: true))
                wrong.Add($"{kind}: the setup callback sent the browser to {callback.Response.Headers.Location}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>The login service set up and waiting for its owner's first sign-in.</summary>
    private (AccessService Access, string LoginId, StateService State, ISignalRNotificationService Notifications)
        PendingSetup(LoginKind kind, TestDatabase database)
    {
        var state = StateTestMethods.CreateStateService(Path.Combine(_root, kind.ToString()));
        var access = new AccessService(state, new ConfigurationBuilder().Build(), database.Factory);
        access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: $"{kind}-client"), null);
        return (access, AccessService.LoginId(kind), state,
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>());
    }

    /// <summary>The login service set up, with its owner's first sign-in completed while the database works.</summary>
    private async Task<(AccessService Access, string LoginId, StateService State, ISignalRNotificationService Notifications)>
        CompletedSetupAsync(LoginKind kind, TestDatabase database)
    {
        var (access, loginId, state, notifications) = PendingSetup(kind, database);
        var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));
        var working = new ExternalSignInService(
            access,
            database.Factory,
            new SessionService(database.Factory, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifications,
                new ConfigurationBuilder().Build()),
            notifications,
            NullLogger<ExternalSignInService>.Instance);
        await using var app = new ServiceCollection().BuildServiceProvider();
        var setup = await ExternalSignInDatabaseOutageTests.CallbackAsync(kind, access, working,
            ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app, cookie: null);
        Assert.Contains("loginTest=success", setup.Response.Headers.Location.ToString(), StringComparison.Ordinal);
        return (access, loginId, state, notifications);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
