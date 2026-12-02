using System.Data.Common;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The GitHub and OpenID Connect ticket events run after the authentication handler's own error handling, so a
/// throw there reaches the browser as the raw JSON error page at the callback address. Two database calls run after
/// the new session exists: ending the account session the browser held before the new cookie is set, and, in a setup,
/// ending the sessions the saved sign-in mode refuses. A database failure in either must end on the app's own
/// sign-in-unavailable page. The callback is delivered by ExternalSignInDatabaseOutageTests.cs.
/// </summary>
// The first sign-in retires the shared session, which is process-wide (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ExternalSignInLateCleanupFailurePageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-signin-late-cleanup-{Guid.NewGuid():N}");

    [Fact]
    public async Task ASignInWhoseHeldSessionCannotBeEndedLandsOnTheUnavailablePageAsync()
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

            // The owner's first sign-in completes the setup while the database works, and the browser keeps the
            // account session cookie it set.
            access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: $"{kind}-client"), null);
            var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));
            var setup = await ExternalSignInDatabaseOutageTests.CallbackAsync(kind, access,
                SignIns(access, database.Factory, state, notifications),
                ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app, cookie: null);
            Assert.Contains("loginTest=success", setup.Response.Headers.Location.ToString(), StringComparison.Ordinal);
            var cookie = setup.Response.Headers.SetCookie.ToString().Split(';')[0];
            var heldHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(cookie[(cookie.IndexOf('=') + 1)..])));
            Guid heldId;
            await using (var read = await database.Factory.CreateDbContextAsync())
                heldId = (await read.UserSessions.SingleAsync(session => session.SessionTokenHash == heldHash)).Id;
            var active = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: false));

            // The owner signs in again from that browser, and the database fails while the session the new cookie
            // replaces is ended.
            var failure = new LateDatabaseFailure(
                saving: context => context.ChangeTracker.Entries<UserSession>().Any(entry =>
                    entry.State == EntityState.Modified && entry.Entity.Id == heldId && entry.Entity.IsRevoked),
                reading: _ => false);
            var (callback, thrown) = await ExternalSignInDatabaseOutageTests.CallbackCatchingAsync(kind, access,
                SignIns(access, Failing(database, failure), state, notifications),
                ExternalSignInDatabaseOutageTests.Transaction(loginId, active.Revision, setup: false), app, cookie);

            if (!failure.Failed)
                wrong.Add($"{kind}: ending the held session was never refused, so this case proves nothing");
            else if (thrown is not null)
                wrong.Add($"{kind}: the callback threw {thrown.GetType().Name} ({thrown.Message}) before the new cookie is set, "
                    + "so the browser lands on the raw JSON error page instead of the sign-in-unavailable page");
            else if (callback!.Response.Headers.Location.ToString() != OidcEvents.FailureLocation("unavailable", returnToSetup: false))
                wrong.Add($"{kind}: the callback sent the browser to {callback.Response.Headers.Location}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASetupSignInWhoseRefusedSessionsCannotBeReadLandsOnTheUnavailablePageAsync()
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

            // The setup's sign-in makes its session and saves the login; then the database fails while the sessions
            // the saved sign-in mode refuses are read.
            var failure = new LateDatabaseFailure(
                saving: _ => false,
                reading: text => access.GetLoginSettings(loginId, setup: false) is not null
                    && text.Contains("\"UserSessions\"", StringComparison.Ordinal)
                    && text.Contains("\"UserAccounts\"", StringComparison.Ordinal));
            var (callback, thrown) = await ExternalSignInDatabaseOutageTests.CallbackCatchingAsync(kind, access,
                SignIns(access, Failing(database, failure), state, notifications),
                ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app, cookie: null);

            if (!failure.Failed)
                wrong.Add($"{kind}: reading the sessions the saved mode refuses was never refused, so this case proves nothing");
            else if (thrown is not null)
                wrong.Add($"{kind}: the setup callback threw {thrown.GetType().Name} ({thrown.Message}) after the login was saved, "
                    + "so the browser lands on the raw JSON error page instead of the sign-in-unavailable page");
            else if (callback!.Response.Headers.Location.ToString() != OidcEvents.FailureLocation("unavailable", returnToSetup: true))
                wrong.Add($"{kind}: the setup callback sent the browser to {callback.Response.Headers.Location}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    internal static ExternalSignInService SignIns(AccessService access, IDbContextFactory<AppDbContext> contexts,
        StateService state, ISignalRNotificationService notifications)
        => new(
            access,
            contexts,
            new SessionService(contexts, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifications,
                new ConfigurationBuilder().Build()),
            notifications,
            NullLogger<ExternalSignInService>.Instance);

    /// <summary>A context factory on the test database whose saves and queries go through <paramref name="failure"/>.</summary>
    internal static TestDbContextFactory Failing(TestDatabase database, LateDatabaseFailure failure)
        => new(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(failure).Options);

    /// <summary>
    /// Fails a save or a query the way a dropped database connection does, whenever <c>saving</c> says so of the
    /// context being saved or <c>reading</c> says so of the query text.
    /// </summary>
    internal sealed class LateDatabaseFailure(Func<DbContext, bool> saving, Func<string, bool> reading)
        : ISaveChangesInterceptor, IDbCommandInterceptor
    {
        public bool Failed { get; private set; }

        public InterceptionResult<int> SavingChanges(DbContextEventData save, InterceptionResult<int> result)
        {
            if (save.Context is { } context && saving(context))
                Fail();
            return result;
        }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData save,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(SavingChanges(save, result));

        public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData executing,
            InterceptionResult<DbDataReader> result)
        {
            if (reading(command.CommandText))
                Fail();
            return result;
        }

        public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData executing,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ReaderExecuting(command, executing, result));

        private void Fail()
        {
            Failed = true;
            throw new TimeoutException("simulated database timeout");
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
