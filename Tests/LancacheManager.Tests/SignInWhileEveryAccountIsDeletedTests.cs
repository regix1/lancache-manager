using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The main administrator deletes every account, and another request makes one during the delete or after it: a person
/// who is allowed to sign in and has no account yet comes back from the sign-in service, or an administrator creates an
/// account. That account would be the only one, so nobody would own the installation and the owner could not make the
/// first administrator again.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInWhileEveryAccountIsDeletedTests
{
    private static readonly string[] _createSteps = ["find the caller", "hash the password", "save the account", "answer"];
    private static readonly string[] _deleteSteps =
        ["LOAD THE ACCOUNTS", "DELETE THEM", "TAKE THEM OFF THE LIST", "END SESSIONS"];

    /// <summary>
    /// Every order of the steps of both, a sign-in before the delete and one after it included. A service with one
    /// setting in the environment keeps its revision through the delete.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub, null)]
    [InlineData(LoginKind.CustomOidc, "Security:Oidc:ClientSecret")]
    public async Task AFirstSignInLeavesTheInstallationToTheOwnerWhateverTheOrderAsync(LoginKind kind, string? variable)
    {
        await using SignInModeScene scene = await SignInWhileItsAccountIsDeletedTests.InstallationAsync(kind, variable);
        string subject = string.Empty;
        await RunEveryOrderAsync(
            scene,
            SignInWhileItsAccountIsDeletedTests._signInSteps,
            savedAt: 3,
            () =>
            {
                subject = $"person-{Guid.NewGuid():N}";
                SignInWhileItsAccountIsDeletedTests.Allow(scene, kind, subject);
                return Task.FromResult(SignInWhileItsAccountIsDeletedTests.SignInRequest(scene, kind, subject));
            },
            async owner =>
            {
                await SignInWhileItsAccountIsDeletedTests.SignInRequest(scene, kind, subject).FinishAsync();
                return await SignInWhileItsAccountIsDeletedTests.TakeWhatIsLeftAsync(scene, owner) is (1, 1)
                    ? null
                    : "the person cannot sign in once an administrator exists";
            });
    }

    /// <summary>Another administrator, whose own account goes with the rest, creates an account.</summary>
    [Fact]
    public async Task AnAccountCreatedMeanwhileLeavesTheInstallationToTheOwnerWhateverTheOrderAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        await RunEveryOrderAsync(
            scene,
            _createSteps,
            savedAt: 3,
            async () =>
            {
                UserAccount administrator = SignInModeScene.Account(Guid.NewGuid(), "administrator", SessionType.Admin, mainAdmin: false);
                await scene.SeedAsync(administrator);
                UserSession session = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), administrator)).Session;
                return CreateRequest(scene, session);
            },
            afterwards: null);
    }

    /// <summary>
    /// An installation can have accounts and no main administrator already. A person who has an account there keeps
    /// signing in to it.
    /// </summary>
    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task APersonWithAnAccountSignsInWithoutAMainAdministratorAsync(LoginKind kind)
    {
        await using SignInModeScene scene = await SignInWhileItsAccountIsDeletedTests.InstallationAsync(kind, variable: null);
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        ExternalSignInResult first = await SignInWhileItsAccountIsDeletedTests.AllowAndSignInAsync(scene, kind, "person");
        await scene.DeleteElsewhereAsync(Assert.IsType<Guid>(owner.AccountId));

        ActionResult<OidcStartResponse> started = await scene.Controller<AccessController>(null)
            .StartLoginAsync(new LoginStartRequest { LoginId = AccessService.LoginId(kind) });
        string url = Assert.IsType<OidcStartResponse>(Assert.IsType<OkObjectResult>(started.Result).Value).Url;
        string token = Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
        ChallengeResult challenge = Assert.IsType<ChallengeResult>(scene.Controller<AccessController>(null).GetOidcChallenge(token));
        HttpContext callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(
            kind,
            scene.Access,
            ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App),
            challenge.Properties!,
            scene.App,
            $"LancacheManager.Session={first.RawToken}",
            subject: "person");

        var next = new DefaultHttpContext();
        next.Request.Headers.Cookie = SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(callback);
        UserSession? session = SessionService.TokenFromCookie(next) is { Length: > 0 } raw
            ? await scene.Sessions.ValidateSessionAsync(raw)
            : null;
        Assert.True(session?.AccountId == first.AccountId,
            $"the person with an account is not signed in to it, sent to {callback.Response.Headers.Location}");
    }

    /// <summary>
    /// Runs the request against the delete in every order of their steps. After each order no account is left and the
    /// owner makes the first administrator. When the request reached the save of its account, step
    /// <paramref name="savedAt"/>, only after the accounts were deleted, <paramref name="afterwards"/> then says what
    /// is wrong for the refused person, or null.
    /// </summary>
    private static async Task RunEveryOrderAsync(
        SignInModeScene scene,
        string[] requestSteps,
        int savedAt,
        Func<Task<SignInWhileItsAccountIsDeletedTests.SteppedRequest>> newRequestAsync,
        Func<UserSession, Task<string?>>? afterwards)
    {
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        List<bool[]> orders = [.. SignInWhileItsAccountIsDeletedTests.Orders(requestSteps.Length, _deleteSteps.Length)];
        Assert.Equal(70, orders.Count);

        var wrong = new List<string>();
        foreach (bool[] order in orders)
        {
            SignInWhileItsAccountIsDeletedTests.SteppedRequest request = await newRequestAsync();
            ActionResult<MessageResponse>? deleted = null;
            UserSession deleting = owner;
            var delete = new SignInWhileItsAccountIsDeletedTests.SteppedRequest(async steps =>
                deleted = await scene.Controller<AccountsController>(deleting, SteppedDeletes(scene, steps)).WipeAccountsAsync());

            var ran = new List<string>();
            int requestStep = 0, deleteStep = 0;
            bool savedAfterTheDelete = false;
            foreach (bool requestIsNext in order)
            {
                ran.Add(requestIsNext ? requestSteps[requestStep++] : _deleteSteps[deleteStep++]);
                savedAfterTheDelete |= deleteStep >= 2 && requestStep < savedAt;
                if (!await (requestIsNext ? request : delete).StepAsync())
                {
                    savedAfterTheDelete = false;
                    break;
                }
            }
            Task<Exception?> requestEnded = Record.ExceptionAsync(request.FinishAsync);
            await delete.FinishAsync();

            var found = new List<string>();
            if (await requestEnded is { } failure)
                found.Add($"the request threw {failure.GetType().Name}: {failure.Message}");
            if (deleted?.Result is not OkObjectResult)
                found.Add($"the delete was answered {FullDiskDeleteRoutesTests.Describe(deleted?.Result)}");
            if ((await scene.LeftoverAccountsAsync()).Usernames.Count > 0)
                found.Add("an account is left and no main administrator");
            if (!await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene))
            {
                found.Add("the owner cannot make the first administrator");
                await SignInWhileItsAccountIsDeletedTests.TakeWhatIsLeftAsync(scene, owner);
                Assert.True(await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene),
                    "the owner cannot make the first administrator on an installation without accounts either");
            }

            UserAccount first = await RecoveryWithAReplacedKeyTests.OwnerAsync(scene);
            owner = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, first);
            await SignInWhileItsAccountIsDeletedTests.TakeWhatIsLeftAsync(scene, owner);
            if (savedAfterTheDelete && afterwards is not null && await afterwards(owner) is { } refused)
                found.Add(refused);
            if (found.Count > 0)
                wrong.Add($"[{string.Join(", ", ran)}] {string.Join(" and ", found)}");
        }

        Assert.True(wrong.Count == 0, $"wrong in {wrong.Count} of {orders.Count} orders: {string.Join("; ", wrong)}");
    }

    /// <summary>The create, which stops while it hashes the password, before it saves the account and after that.</summary>
    private static SignInWhileItsAccountIsDeletedTests.SteppedRequest CreateRequest(SignInModeScene scene, UserSession caller)
        => new(async steps =>
        {
            static bool Creates(DbContext context)
                => context.ChangeTracker.Entries<UserAccount>().Any(entry => entry.State == EntityState.Added);
            await scene.Controller<AccountsController>(
                caller,
                SignInWhileItsAccountIsDeletedTests.Stopping(
                    scene, new SignInWhileItsAccountIsDeletedTests.StopAroundSaves(steps) { Before = Creates, After = Creates }),
                new AccountWriteDuringSignInOffSwitchTests.SwitchWhileHashing(async () =>
                {
                    await steps.StopAsync();
                    return null;
                })).CreateAccountAsync(new CreateAccountRequest { Username = "created", Password = "Correct-Horse-9" });
        });

    /// <summary>The delete of every account, which stops after it read them, deleted them and took them off the list.</summary>
    private static AccessService SteppedDeletes(SignInModeScene scene, SignInWhileItsAccountIsDeletedTests.SteppedRequest steps)
    {
        bool readSeen = false, saveSeen = false, linksSeen = false;
        return new AccessService(
            scene.State,
            scene.App.GetRequiredService<IConfiguration>(),
            SignInWhileItsAccountIsDeletedTests.Stopping(
                scene,
                new SignInWhileItsAccountIsDeletedTests.StopAroundSaves(steps)
                {
                    After = context => !saveSeen
                        && (saveSeen = context.ChangeTracker.Entries<UserAccount>().Any(entry => entry.State == EntityState.Deleted))
                },
                new CleanupCommandGate
                {
                    ReaderFinished = async (command, _) =>
                    {
                        if (!readSeen && command.CommandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal))
                        {
                            readSeen = true;
                            await steps.StopAsync();
                        }
                    },
                    NonQueryFinished = async (command, _) =>
                    {
                        if (!linksSeen && command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                        {
                            linksSeen = true;
                            await steps.StopAsync();
                        }
                    }
                }));
    }
}
