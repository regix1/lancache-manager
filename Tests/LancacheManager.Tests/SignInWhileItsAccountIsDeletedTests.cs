using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The owner deletes the account of a person whose single sign-on sign-in is just coming back. Whatever the order of
/// their steps, once both are done the person has no account and no live session. The sign-in checks the identity,
/// looks its account up, saves the account and saves the session. The delete removes the account, takes the person off
/// the allowed list and ends the account's sessions. With Apple the checked identity waits in a cookie, so the whole
/// delete can fit between the check and the rest.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInWhileItsAccountIsDeletedTests
{
    internal const string Address ="https://login.example.test";
    internal static readonly string[] _signInSteps = ["check", "look up", "save account", "save session"];
    private static readonly string[] _deleteSteps = ["DELETE ACCOUNT", "TAKE OFF THE LIST", "END SESSIONS"];

    public enum Loss
    {
        TakenOffTheList,
        ServiceRemoved,
        EveryAccountDeleted,
        ApiKeyChanged
    }

    /// <summary>
    /// GitHub's callback checks the identity itself; the OpenID Connect one relies on the earlier check. A service with
    /// one setting in the environment keeps its revision through the delete.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, null)]
    [InlineData(LoginKind.CustomOidc, "Security:Oidc:ClientSecret")]
    public async Task ADeletedPersonIsOutWhateverTheOrderAsync(LoginKind kind, string? variable)
    {
        await using SignInModeScene scene = await InstallationAsync(kind, variable);
        UserSession owner = await OwnerSessionAsync(scene);
        List<bool[]> orders = [.. Orders(_signInSteps.Length, _deleteSteps.Length)];
        Assert.Equal(35, orders.Count);

        var wrong = new List<string>();
        foreach (bool[] order in orders)
        {
            if (await LeftOverAsync(scene, owner, kind, order) is { } left)
                wrong.Add($"[{Describe(order)}] {left}");
        }

        Assert.True(wrong.Count == 0,
            $"{kind}: {wrong.Count} of {orders.Count} orders let the deleted person back in: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The same holds for every other way a person loses the right to sign in: the owner takes them off the list,
    /// removes the service, deletes every account, or changes the API key, which deletes every account but the owner's.
    /// It lands after each step of the sign-in but the last; later the session exists and the change itself ends it.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, Loss.TakenOffTheList)]
    [InlineData(LoginKind.GitHub, Loss.ServiceRemoved)]
    [InlineData(LoginKind.GitHub, Loss.EveryAccountDeleted)]
    [InlineData(LoginKind.GitHub, Loss.ApiKeyChanged)]
    [InlineData(LoginKind.CustomOidc, Loss.TakenOffTheList)]
    [InlineData(LoginKind.CustomOidc, Loss.ServiceRemoved)]
    [InlineData(LoginKind.CustomOidc, Loss.EveryAccountDeleted)]
    [InlineData(LoginKind.CustomOidc, Loss.ApiKeyChanged)]
    public async Task APersonNoLongerAllowedIsOutWhateverTheOrderAsync(LoginKind kind, Loss loss)
    {
        // The other service stays, so this one can be removed.
        LoginKind stays = kind == LoginKind.GitHub ? LoginKind.CustomOidc : LoginKind.GitHub;
        bool deletesAccounts = loss is Loss.EveryAccountDeleted or Loss.ApiKeyChanged;

        var wrong = new List<string>();
        // Who has no account yet stays on the list when the accounts are deleted, so their first sign-in may go on.
        foreach (bool firstSignIn in deletesAccounts ? new[] { false } : [true, false])
        {
            for (int steps = 1; steps < _signInSteps.Length; steps++)
            {
                await using SignInModeScene scene = await InstallationAsync(kind, variable: null);
                scene.State.UpdateAccess(access => access.Logins.Add(Service(stays)));
                UserSession owner = await OwnerSessionAsync(scene);
                if (firstSignIn)
                    Allow(scene, kind, "person");
                else
                    await scene.Sessions.RevokeSessionAsync((await AllowAndSignInAsync(scene, kind, "person")).SessionId);

                SteppedRequest signIn = SignInRequest(scene, kind, "person");
                for (int step = 0; step < steps; step++)
                    await signIn.StepAsync(besideAnother: false);
                await LoseAsync(scene, owner, kind, loss);
                Exception? failure = await Record.ExceptionAsync(signIn.FinishAsync);

                (int accounts, int sessions) = await TakeWhatIsLeftAsync(scene, owner);
                string when = $"{(firstSignIn ? "a first" : "a later")} sign-in, after \"{_signInSteps[steps - 1]}\"";
                if (failure is not null)
                    wrong.Add($"{when}: the sign-in threw {failure.GetType().Name}: {failure.Message}");
                if (sessions > 0)
                    wrong.Add($"{when}: a live session");
                if ((firstSignIn || deletesAccounts) && accounts > 0)
                    wrong.Add($"{when}: an account");
            }
        }

        Assert.True(wrong.Count == 0, $"{kind}, {loss} during {string.Join("; ", wrong)}");
    }

    private static async Task LoseAsync(SignInModeScene scene, UserSession owner, LoginKind kind, Loss loss)
    {
        switch (loss)
        {
            case Loss.TakenOffTheList:
                LoginSetupRequest credentials = Assert.IsType<LoginSetupRequest>(
                    ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: "client").Login);
                credentials.AllowedSubjects = [];
                NewCredentialsKeepTheAllowedUsersTests.Connect(scene.Access, credentials);
                break;
            case Loss.ServiceRemoved:
                Assert.IsType<NoContentResult>(await scene.Controller<AccessController>(owner).RemoveLoginAsync(
                    AccessService.LoginId(kind), new RemoveLoginRequest { ApiKey = scene.ApiKey.GetApiKey() }));
                break;
            case Loss.EveryAccountDeleted:
                Assert.IsType<OkObjectResult>((await scene.Controller<AccountsController>(owner).WipeAccountsAsync()).Result);
                break;
            case Loss.ApiKeyChanged:
                Assert.IsType<OkObjectResult>(await scene.Rotation(owner).RegenerateApiKeyAsync());
                break;
        }
    }

    /// <summary>The delete does not shut the person out for good: the owner can allow them again.</summary>
    [Fact]
    public async Task APersonAllowedAgainAfterTheDeleteSignsInAsync()
    {
        await using SignInModeScene scene = await InstallationAsync(LoginKind.GitHub, variable: null);
        UserSession owner = await OwnerSessionAsync(scene);
        ExternalSignInResult first = await AllowAndSignInAsync(scene, LoginKind.GitHub, "person");
        ActionResult<MessageResponse> deleted = await scene.Controller<AccountsController>(owner).DeleteAccountAsync(first.AccountId);
        Assert.IsType<OkObjectResult>(deleted.Result);

        ExternalSignInResult again = await AllowAndSignInAsync(scene, LoginKind.GitHub, "person");

        Assert.NotNull(await scene.Sessions.ValidateSessionAsync(again.RawToken));
    }

    /// <summary>Runs one order on a new person and returns what of them is left, or null when nothing is.</summary>
    private static async Task<string?> LeftOverAsync(SignInModeScene scene, UserSession owner, LoginKind kind, bool[] order)
    {
        string subject = $"person-{Guid.NewGuid():N}";
        Guid accountId = (await AllowAndSignInAsync(scene, kind, subject)).AccountId;

        SteppedRequest signIn = SignInRequest(scene, kind, subject);

        ActionResult<MessageResponse>? deleted = null;
        var delete = new SteppedRequest(async steps =>
        {
            bool endingSeen = false;
            TestDbContextFactory contexts = Stopping(
                scene,
                new StopAroundSaves(steps)
                {
                    After = context => context.ChangeTracker.Entries<UserAccount>().Any(entry => entry.State == EntityState.Deleted)
                },
                new CleanupCommandGate
                {
                    ReaderStarting = async (command, _) =>
                    {
                        if (!endingSeen && command.CommandText.Contains("\"UserSessions\"", StringComparison.Ordinal))
                        {
                            endingSeen = true;
                            await steps.StopAsync();
                        }
                    }
                });
            var sessions = new SessionService(
                contexts,
                scene.ApiKey,
                NullLogger<SessionService>.Instance,
                scene.State,
                scene.App.GetRequiredService<ISignalRNotificationService>(),
                scene.App.GetRequiredService<IConfiguration>());
            deleted = await scene.Controller<AccountsController>(owner, contexts, sessions).DeleteAccountAsync(accountId);
        });

        foreach (bool signInIsNext in order)
        {
            if (!await (signInIsNext ? signIn : delete).StepAsync())
                break;
        }
        Exception? signInFailure = await Record.ExceptionAsync(signIn.FinishAsync);
        await delete.FinishAsync();

        (int accounts, int sessions) = await TakeWhatIsLeftAsync(scene, owner);
        var left = new List<string>();
        if (deleted?.Result is not OkObjectResult)
            left.Add($"the delete was answered {FullDiskDeleteRoutesTests.Describe(deleted?.Result)}");
        if (signInFailure is not null)
            left.Add($"the sign-in threw {signInFailure.GetType().Name}: {signInFailure.Message}");
        if (accounts > 0)
            left.Add("an account");
        if (sessions > 0)
            left.Add("a live session");
        return left.Count == 0 ? null : string.Join(" and ", left);
    }

    /// <summary>
    /// The person's sign-in, which stops after its check, before it saves the account and before it saves the session.
    /// <paramref name="faults"/> see each of its saves after that stop.
    /// </summary>
    internal static SteppedRequest SignInRequest(
        SignInModeScene scene, LoginKind kind, string subject, params IInterceptor[] faults) => new(async steps =>
    {
        string loginId = AccessService.LoginId(kind);
        OidcSettings started = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(loginId, setup: false));
        if (!scene.Access.IdentityAllowed(loginId, started.Revision, setup: false, ownerOnly: false, IssuerOf(kind), subject))
            return;
        await steps.StopAsync();

        bool accountSeen = false, sessionSeen = false;
        var stops = new StopAroundSaves(steps)
        {
            Before = context => !accountSeen
                ? accountSeen = context.ChangeTracker.Entries<UserAccount>().Any(entry => entry.State is EntityState.Added or EntityState.Modified)
                : !sessionSeen && (sessionSeen = context.ChangeTracker.Entries<UserSession>().Any(entry => entry.State == EntityState.Added))
        };
        TestDbContextFactory contexts = Stopping(scene, [stops, .. faults]);
        await ExternalSignInDatabaseOutageTests.CallbackAsync(
            kind,
            scene.Access,
            ExternalSignInLateCleanupFailurePageTests.SignIns(
                scene.Access, contexts, scene.State, scene.App.GetRequiredService<ISignalRNotificationService>()),
            ExternalSignInDatabaseOutageTests.Transaction(loginId, started.Revision, setup: false),
            scene.App,
            cookie: null,
            subject: subject);
    });

    /// <summary>
    /// The accounts and live sessions that are not the owner's. They are deleted, so the next order starts without them.
    /// </summary>
    internal static async Task<(int Accounts, int LiveSessions)> TakeWhatIsLeftAsync(SignInModeScene scene, UserSession owner)
    {
        await using AppDbContext context = await scene.Database.Factory.CreateDbContextAsync();
        int liveSessions = await context.UserSessions.CountAsync(session => !session.IsRevoked && session.AccountId != owner.AccountId);
        await context.UserSessions.Where(session => session.AccountId != owner.AccountId).ExecuteDeleteAsync();
        return (await context.UserAccounts.Where(account => !account.IsMainAdmin).ExecuteDeleteAsync(), liveSessions);
    }

    /// <summary>Every order of the steps of both requests, each one in its own sequence. True is the sign-in's next step.</summary>
    internal static IEnumerable<bool[]> Orders(int signIn, int delete)
    {
        if (signIn == 0 && delete == 0)
            yield return [];
        if (signIn > 0)
        {
            foreach (bool[] rest in Orders(signIn - 1, delete))
                yield return [true, .. rest];
        }
        if (delete > 0)
        {
            foreach (bool[] rest in Orders(signIn, delete - 1))
                yield return [false, .. rest];
        }
    }

    private static string Describe(bool[] order)
    {
        int signIn = 0, delete = 0;
        return string.Join(", ", order.Select(signInIsNext => signInIsNext ? _signInSteps[signIn++] : _deleteSteps[delete++]));
    }

    internal static Task<SignInModeScene> InstallationAsync(LoginKind kind, string? variable)
        => SignInModeScene.CreateAsync(
            variable is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { [variable] = "secret" },
            access =>
            {
                access.Mode = AccountMode.Oidc;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
                access.Logins.Add(Service(kind));
            });

    /// <summary>A complete service as the page saves it, with an owner and nobody else allowed.</summary>
    internal static OidcSettings Service(LoginKind kind) => new()
    {
        Id = AccessService.LoginId(kind),
        Kind = kind,
        Authority = kind == LoginKind.CustomOidc ? Address : string.Empty,
        ClientId = "client",
        ClientSecret = "secret",
        DisplayName = kind.ToString(),
        OwnerIssuer = IssuerOf(kind),
        OwnerSubject = "owner"
    };

    internal static async Task<UserSession> OwnerSessionAsync(SignInModeScene scene)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await scene.SeedAsync(owner);
        return (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
    }

    internal static void Allow(SignInModeScene scene, LoginKind kind, string subject)
        => scene.State.UpdateAccess(access => access.Logins.Single(login => login.Kind == kind).AllowedSubjects.Add(subject));

    /// <summary>The owner allows the person, who signs in, for the first time with that account.</summary>
    internal static async Task<ExternalSignInResult> AllowAndSignInAsync(SignInModeScene scene, LoginKind kind, string subject)
    {
        Allow(scene, kind, subject);
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(AccessService.LoginId(kind), setup: false));
        Assert.True(scene.Access.IdentityAllowed(login.Id, login.Revision, setup: false, ownerOnly: false, IssuerOf(kind), subject));
        return Assert.IsType<ExternalSignInResult>(await ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App)
            .TryCreateSessionAsync(login, owner: false, IssuerOf(kind), subject, new DefaultHttpContext { RequestServices = scene.App }));
    }

    private static string IssuerOf(LoginKind kind) => kind == LoginKind.GitHub ? GitHubEvents.Issuer : Address;

    internal static TestDbContextFactory Stopping(SignInModeScene scene, params IInterceptor[] stops)
        => new(new DbContextOptionsBuilder<AppDbContext>(scene.Database.Options).AddInterceptors(stops).Options);

    /// <summary>A request that runs one step at a time: it stops before each later step until the test lets it go on.</summary>
    internal sealed class SteppedRequest(Func<SteppedRequest, Task> request)
    {
        private readonly SemaphoreSlim _stopped = new(0);
        private readonly SemaphoreSlim _goOn = new(0);
        private volatile bool _toTheEnd;
        private Task? _running;

        /// <summary>Called by the request where its next step begins.</summary>
        public Task StopAsync()
        {
            if (_toTheEnd)
                return Task.CompletedTask;
            _stopped.Release();
            return _goOn.WaitAsync();
        }

        /// <summary>
        /// Runs the next step. False when it does not end because it waits for the other request, which is held: the
        /// two then have an order of their own, and both go on to their end. The time only ends that wait. A step that
        /// is merely slow gives another valid order, never another verdict. With no other request there is no such wait.
        /// </summary>
        public async Task<bool> StepAsync(bool besideAnother = true)
        {
            if (_running is null)
                _running = Task.Run(() => request(this));
            else
                _goOn.Release();
            Task stopped = _stopped.WaitAsync();
            Task first = await Task.WhenAny(
                _running, stopped, Task.Delay(besideAnother ? TimeSpan.FromSeconds(1) : Timeout.InfiniteTimeSpan));
            return first == _running || first == stopped;
        }

        public Task FinishAsync()
        {
            _toTheEnd = true;
            _goOn.Release();
            return _running ??= request(this);
        }
    }

    /// <summary>Stops the request before the saves <see cref="Before"/> picks and after the ones <see cref="After"/> picks.</summary>
    internal sealed class StopAroundSaves(SteppedRequest request) : SaveChangesInterceptor
    {
        private bool _stopsAfter;

        public Func<DbContext, bool> Before { get; init; } = _ => false;

        public Func<DbContext, bool> After { get; init; } = _ => false;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _stopsAfter = After(saving.Context!);
            if (Before(saving.Context!))
                await request.StopAsync();
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData saved, int result, CancellationToken cancellationToken = default)
        {
            if (_stopsAfter)
            {
                _stopsAfter = false;
                await request.StopAsync();
            }
            return result;
        }
    }
}
