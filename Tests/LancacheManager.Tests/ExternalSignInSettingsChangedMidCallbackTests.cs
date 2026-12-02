using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// An admin who edits a GitHub or OpenID Connect login while a member's sign-in through it is coming back from the
/// provider turns that sign-in down. Whenever the edit lands, before the callback checks the login, while it reads the
/// session the browser holds, or after the sign-in is done, the browser must end on the app: the sign-in-expired
/// message when the sign-in was turned down, never the raw JSON error page at the callback address.
/// </summary>
// The first sign-in retires the shared session, which is process-wide (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ExternalSignInSettingsChangedMidCallbackTests : IDisposable
{
    private const string HeldCookie = "LancacheManager.Session=a-cookie-the-browser-still-holds";
    private const string MemberSubject = "member-subject";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-signin-edit-{Guid.NewGuid():N}");

    private enum EditLands
    {
        BeforeTheCallback,
        WhileTheCallbackReadsTheHeldSession,
        AfterTheCallback
    }

    [Fact]
    public async Task ALoginEditAroundTheSignInCallbackEndsOnTheAppNotTheErrorPageAsync()
    {
        var kinds = new[] { LoginKind.GitHub, LoginKind.CustomOidc };
        Assert.NotEmpty(kinds);

        var wrong = new List<string>();
        foreach (var kind in kinds)
        {
            foreach (var lands in Enum.GetValues<EditLands>())
            {
                if (await CallbackProblemAsync(kind, lands) is { } problem)
                {
                    wrong.Add($"{kind}, the edit lands {lands}: {problem}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private async Task<string?> CallbackProblemAsync(LoginKind kind, EditLands lands)
    {
        await using var database = await TestDatabase.CreateAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var state = StateTestMethods.CreateStateService(Path.Combine(_root, $"{kind}-{lands}"));
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var access = new AccessService(state, configuration, database.Factory);
        var loginId = AccessService.LoginId(kind);
        await using var app = new ServiceCollection().BuildServiceProvider();

        // The login service is set up and its first sign-in, the owner's, completes.
        access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: $"{kind}-client"), null);
        var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));
        var working = ExternalSignInLateCleanupFailurePageTests.SignIns(access, database.Factory, state, notifications);
        var setup = await ExternalSignInDatabaseOutageTests.CallbackAsync(kind, access, working,
            ExternalSignInDatabaseOutageTests.Transaction(loginId, pending.Revision, setup: true), app, cookie: null);
        if (!setup.Response.Headers.Location.ToString().Contains("loginTest=success", StringComparison.Ordinal))
        {
            return $"the setup sign-in ended at {setup.Response.Headers.Location}, so this case proves nothing";
        }

        // The owner lets a member in through the login.
        state.UpdateAccess(settings => settings.Logins.Single(candidate => candidate.Id == loginId)
            .AllowedSubjects.Add(MemberSubject));
        var started = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: false));

        // The admin saves a new client secret for the login, which moves its revision.
        var edited = false;
        void Edit()
        {
            if (edited) return;
            edited = true;
            state.UpdateAccess(settings =>
            {
                settings.Revision = checked(settings.Revision + 1);
                // An OpenID Connect login is also kept in the single-login field older installs read.
                foreach (var login in settings.Logins.Append(settings.Oidc)
                             .Where(candidate => candidate?.Id == loginId))
                {
                    login!.Revision = settings.Revision;
                    login.ClientSecret = "rotated-secret";
                }
            });
        }

        // The callback reads the session its cookie names after it checked the login and before it stores the
        // sign-in's account link; the edit lands at the end of that read.
        var heldSessionRead = new CleanupCommandGate
        {
            ReaderFinished = (_, _) =>
            {
                if (lands == EditLands.WhileTheCallbackReadsTheHeldSession) Edit();
                return Task.CompletedTask;
            }
        };
        var contexts = new TestDbContextFactory(
            new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(heldSessionRead).Options);
        var signIns = ExternalSignInLateCleanupFailurePageTests.SignIns(access, contexts, state, notifications);

        if (lands == EditLands.BeforeTheCallback) Edit();
        var (callback, thrown) = await ExternalSignInDatabaseOutageTests.CallbackCatchingAsync(
            kind,
            access,
            signIns,
            ExternalSignInDatabaseOutageTests.Transaction(loginId, started.Revision, setup: false),
            app,
            HeldCookie,
            subject: MemberSubject);
        if (lands == EditLands.AfterTheCallback) Edit();

        if (!edited)
        {
            return "the callback never read the held session, so the edit never landed and this order proves nothing";
        }

        if (thrown is not null)
        {
            return $"the callback threw {thrown.GetType().Name} ({thrown.Message}), so the browser lands on the raw "
                + "JSON error page at the callback address instead of the app";
        }

        // Before the callback, GitHub's identity check reads the moved revision first; OpenID Connect checked the
        // identity at token validation, so its callback refuses on the revision.
        var expected = lands switch
        {
            EditLands.AfterTheCallback => "/",
            EditLands.BeforeTheCallback when kind == LoginKind.GitHub
                => OidcEvents.FailureLocation("identity", returnToSetup: false),
            _ => OidcEvents.FailureLocation("expired", returnToSetup: false)
        };
        var location = callback!.Response.Headers.Location.ToString();
        return location == expected
            ? null
            : $"the callback sent the browser to {location}, expected {expected}";
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
