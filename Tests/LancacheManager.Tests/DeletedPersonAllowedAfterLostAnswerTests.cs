using System.Data.Common;
using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A deleted person must not be able to sign in again through an outside sign-in service when the database drops the
/// answer to the committed delete, or when the follow-up update to state.json fails after the delete is saved and the
/// app restarts.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DeletedPersonAllowedAfterLostAnswerTests
{
    private const string Deleted = "deleted-person";
    private const string Staying = "staying-person";
    private const string NotYetHere = "person-without-an-account";
    private const string OwnerSubject = "owner-person";

    [Fact]
    public async Task ApiKeyChangeWithLostCommitAnswer_PreventsDeletedPersonFromSigningInAgainAsync()
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync();
        (UserSession ownerSession, ExternalSignInResult deleted, ExternalSignInResult staying) =
            await SeedOwnerAndTwoExternalUsersAsync(scene);
        var lost = new PrefillRunHistoryTests.LostCommitAnswer();
        var contexts = new TestDbContextFactory(DepotOwnerLockTests.RetryOptions(scene.Database, lost));

        IActionResult answer = await scene.Rotation(ownerSession, contexts: contexts).RegenerateApiKeyAsync();

        Assert.True(lost.Lost, "no commit lost its answer, so this test proves nothing");
        Assert.IsType<OkObjectResult>(answer);
        Assert.False(await AccountExistsAsync(scene, deleted.AccountId), "the deleted person's account row still exists");
        Assert.False(await AccountExistsAsync(scene, staying.AccountId), "the other deleted person's account row still exists");

        var wrong = new List<string>();
        if (await SignInGitHubAsync(scene, Deleted) is not null)
            wrong.Add("the deleted person signs in again with a new account");
        if (await SignInGitHubAsync(scene, Staying) is not null)
            wrong.Add("the other person deleted by the key change signs in again with a new account");
        Assert.True(wrong.Count == 0, $"after API key change with lost commit answer: {string.Join("; ", wrong)}");
    }

    [Fact]
    public async Task AccountWipeWithLostCommitAnswer_PreventsDeletedPersonFromSigningInAgainAsync()
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync();
        (UserSession ownerSession, ExternalSignInResult deleted, ExternalSignInResult staying) =
            await SeedOwnerAndTwoExternalUsersAsync(scene);
        var lost = new PrefillRunHistoryTests.LostCommitAnswer();
        var contexts = new TestDbContextFactory(DepotOwnerLockTests.RetryOptions(scene.Database, lost));
        var access = new AccessService(scene.State, scene.App.GetRequiredService<IConfiguration>(), contexts);

        ActionResult<MessageResponse> answer = await scene.Controller<AccountsController>(ownerSession, access).WipeAccountsAsync();

        Assert.True(lost.Lost, "no commit lost its answer, so this test proves nothing");
        Assert.IsType<OkObjectResult>(answer.Result);
        Assert.False(await AccountExistsAsync(scene, deleted.AccountId), "the deleted person's account row still exists");
        Assert.False(await AccountExistsAsync(scene, staying.AccountId), "the other deleted person's account row still exists");
        // An ordinary external sign-in is refused while no main administrator exists, so claim one first.
        Assert.True(await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene), "the new first administrator cannot be created");

        var wrong = new List<string>();
        if (await SignInGitHubAsync(scene, Deleted) is not null)
            wrong.Add("the deleted person signs in again with a new account");
        if (await SignInGitHubAsync(scene, Staying) is not null)
            wrong.Add("the other person deleted by the wipe signs in again with a new account");
        Assert.True(wrong.Count == 0, $"after account wipe with lost commit answer: {string.Join("; ", wrong)}");
    }

    [Fact]
    public async Task SingleAccountDeleteWithLostCommitAnswer_PreventsDeletedPersonFromSigningInAgainAsync()
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync();
        (UserSession ownerSession, ExternalSignInResult deleted, _) = await SeedOwnerAndTwoExternalUsersAsync(scene);
        var lost = new PrefillRunHistoryTests.LostCommitAnswer();
        bool lostAutocommit = false;
        Task LoseSingleDeleteAnswer(DbCommand command, CancellationToken _)
        {
            // EF Core sends a single-row DELETE without an explicit transaction, so Postgres commits it on completion.
            if (!lostAutocommit
                && !lost.Lost
                && command.Transaction is null
                && command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
            {
                lostAutocommit = true;
                throw new PostgresException("Connection lost", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
            }
            return Task.CompletedTask;
        }
        var gate = new CleanupCommandGate
        {
            NonQueryFinished = LoseSingleDeleteAnswer,
            ReaderFinished = LoseSingleDeleteAnswer
        };
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(scene.Database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3, TimeSpan.Zero, null))
            .AddInterceptors(lost, gate)
            .Options;
        var contexts = new TestDbContextFactory(options);

        await scene.Controller<AccountsController>(ownerSession, contexts).DeleteAccountAsync(deleted.AccountId);

        Assert.True(lost.Lost || lostAutocommit, "no commit lost its answer, so this test proves nothing");
        Assert.False(await AccountExistsAsync(scene, deleted.AccountId), "the deleted person's account row still exists");
        Assert.Null(await SignInGitHubAsync(scene, Deleted));
    }

    [Theory]
    [InlineData(DeletedPeopleLeaveTheAllowedListTests.Deletion.OneAccount)]
    [InlineData(DeletedPeopleLeaveTheAllowedListTests.Deletion.EveryAccount)]
    [InlineData(DeletedPeopleLeaveTheAllowedListTests.Deletion.ApiKeyChanged)]
    public async Task DeleteWhoseFollowUpStateWriteFails_PreventsDeletedPersonFromSigningInAfterRestartAsync(
        DeletedPeopleLeaveTheAllowedListTests.Deletion deletion)
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync(OperationRepairTests.CreateFailingStateService);
        (UserSession ownerSession, ExternalSignInResult deleted, ExternalSignInResult staying) =
            await SeedOwnerAndTwoExternalUsersAsync(scene);
        var failingState = (OperationRepairTests.FailingStateService)scene.State;
        failingState.FailStateWrites = true;

        try
        {
            switch (deletion)
            {
                case DeletedPeopleLeaveTheAllowedListTests.Deletion.OneAccount:
                    await scene.Controller<AccountsController>(ownerSession).DeleteAccountAsync(deleted.AccountId);
                    break;
                case DeletedPeopleLeaveTheAllowedListTests.Deletion.EveryAccount:
                    await scene.Controller<AccountsController>(ownerSession).WipeAccountsAsync();
                    break;
                case DeletedPeopleLeaveTheAllowedListTests.Deletion.ApiKeyChanged:
                    await scene.Rotation(ownerSession).RegenerateApiKeyAsync();
                    break;
            }
        }
        catch (ServiceUnavailableException)
        {
            // The account delete has already committed; the follow-up state.json write failed.
        }
        finally
        {
            failingState.FailStateWrites = false;
        }

        Assert.False(await AccountExistsAsync(scene, deleted.AccountId), "the deleted person's account row still exists");

        // Start a fresh set of services over the same database and state directory so startup reconciliation can run.
        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();
        if (deletion == DeletedPeopleLeaveTheAllowedListTests.Deletion.EveryAccount)
        {
            Assert.True(
                await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(restarted),
                "the new first administrator cannot be created");
        }

        var wrong = new List<string>();
        if (await SignInGitHubAsync(restarted, Deleted) is not null)
            wrong.Add("the deleted person signs in again with a new account");
        if (deletion != DeletedPeopleLeaveTheAllowedListTests.Deletion.OneAccount
            && await SignInGitHubAsync(restarted, Staying) is not null)
        {
            wrong.Add("the other deleted person signs in again with a new account");
        }
        Assert.True(wrong.Count == 0, $"{deletion} with failed follow-up state write after restart: {string.Join("; ", wrong)}");
    }

    [Fact]
    public async Task Guard_PersonWhoseAccountStillExistsStaysAllowedAsync()
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync();
        (UserSession ownerSession, ExternalSignInResult deleted, ExternalSignInResult staying) =
            await SeedOwnerAndTwoExternalUsersAsync(scene);

        Assert.IsType<OkObjectResult>(
            (await scene.Controller<AccountsController>(ownerSession).DeleteAccountAsync(deleted.AccountId)).Result);

        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();

        ExternalSignInResult? stayingAgain = await SignInGitHubAsync(restarted, Staying);
        Assert.NotNull(stayingAgain);
        Assert.Equal(staying.AccountId, stayingAgain.AccountId);
    }

    [Theory]
    [InlineData(DeletedPeopleLeaveTheAllowedListTests.Deletion.OneAccount)]
    [InlineData(DeletedPeopleLeaveTheAllowedListTests.Deletion.EveryAccount)]
    [InlineData(DeletedPeopleLeaveTheAllowedListTests.Deletion.ApiKeyChanged)]
    public async Task Guard_PersonOnListWhoNeverSignedInStaysAllowedAsync(
        DeletedPeopleLeaveTheAllowedListTests.Deletion deletion)
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync();
        (UserSession ownerSession, ExternalSignInResult deleted, _) = await SeedOwnerAndTwoExternalUsersAsync(scene);

        switch (deletion)
        {
            case DeletedPeopleLeaveTheAllowedListTests.Deletion.OneAccount:
                Assert.IsType<OkObjectResult>(
                    (await scene.Controller<AccountsController>(ownerSession).DeleteAccountAsync(deleted.AccountId)).Result);
                break;
            case DeletedPeopleLeaveTheAllowedListTests.Deletion.EveryAccount:
                Assert.IsType<OkObjectResult>(
                    (await scene.Controller<AccountsController>(ownerSession).WipeAccountsAsync()).Result);
                break;
            case DeletedPeopleLeaveTheAllowedListTests.Deletion.ApiKeyChanged:
                Assert.IsType<OkObjectResult>(await scene.Rotation(ownerSession).RegenerateApiKeyAsync());
                break;
        }

        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();
        if (deletion == DeletedPeopleLeaveTheAllowedListTests.Deletion.EveryAccount)
        {
            Assert.True(
                await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(restarted),
                "the new first administrator cannot be created");
        }

        ExternalSignInResult? allowed = await SignInGitHubAsync(restarted, NotYetHere);
        Assert.NotNull(allowed);
    }

    [Fact]
    public async Task OldExternalOwnerAfterFailedWipeFollowUp_CannotSignInToNewPasswordOwnerAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.Oidc,
            github =>
            {
                github.OwnerIssuer = GitHubEvents.Issuer;
                github.OwnerSubject = OwnerSubject;
            },
            OperationRepairTests.CreateFailingStateService);
        UserSession oldOwnerSession = Assert.IsType<UserSession>(await SignInViaGitHubCallbackAsync(scene, OwnerSubject));
        Guid oldOwnerAccountId = Assert.IsType<Guid>(oldOwnerSession.AccountId);
        var failingState = (OperationRepairTests.FailingStateService)scene.State;
        failingState.FailStateWrites = true;

        try
        {
            await scene.Controller<AccountsController>(oldOwnerSession).WipeAccountsAsync();
        }
        catch (ServiceUnavailableException)
        {
            // The wipe has already committed; the follow-up state.json write failed.
        }
        finally
        {
            failingState.FailStateWrites = false;
        }

        Assert.False(await AccountExistsAsync(scene, oldOwnerAccountId), "the old main administrator's account row still exists");
        Assert.True(
            await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(scene),
            "the new first administrator cannot be created");
        Guid newOwnerAccountId = (await RecoveryWithAReplacedKeyTests.OwnerAsync(scene)).Id;
        Assert.NotEqual(oldOwnerAccountId, newOwnerAccountId);

        UserSession? signedInAgain = await SignInViaGitHubCallbackAsync(scene, OwnerSubject);

        Assert.True(
            signedInAgain is null,
            signedInAgain?.AccountId == newOwnerAccountId
                ? "the old main administrator signed in to the new main administrator's account"
                : "the old main administrator signed in again after the wipe");
    }

    [Fact]
    public async Task ConcurrentSignInDuringDeleteWithFailedStateWrite_NeverLetsDeletedPersonInAsync()
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync(
            OperationRepairTests.CreateFailingStateService,
            AccountMode.Oidc);
        (UserSession ownerSession, ExternalSignInResult deleted, _) = await SeedOwnerAndTwoExternalUsersAsync(scene);
        SignInWhileItsAccountIsDeletedTests.SteppedRequest signIn =
            SignInWhileItsAccountIsDeletedTests.SignInRequest(scene, LoginKind.GitHub, Deleted);
        Assert.True(await signIn.StepAsync(besideAnother: false), "the sign-in did not pass its first checks");

        var failingState = (OperationRepairTests.FailingStateService)scene.State;
        failingState.FailStateWrites = true;
        try
        {
            await scene.Controller<AccountsController>(ownerSession).DeleteAccountAsync(deleted.AccountId);
        }
        catch (ServiceUnavailableException)
        {
            // The delete has already committed; the follow-up state.json write failed.
        }
        finally
        {
            failingState.FailStateWrites = false;
        }

        Assert.False(await AccountExistsAsync(scene, deleted.AccountId), "the deleted person's account row still exists");

        await signIn.FinishAsync();

        var wrong = new List<string>();
        await using (AppDbContext read = await scene.Database.Factory.CreateDbContextAsync())
        {
            if (await read.UserAccounts.AnyAsync(account => !account.IsMainAdmin && account.Id == deleted.AccountId))
                wrong.Add("the concurrent sign-in left an account for the deleted person");
            if (await read.UserSessions.AnyAsync(session => session.AccountId == deleted.AccountId && !session.IsRevoked))
                wrong.Add("the concurrent sign-in left a live session for the deleted person");
        }
        if (await SignInGitHubAsync(scene, Deleted) is not null)
            wrong.Add("a later sign-in let the deleted person in");

        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();
        if (await SignInGitHubAsync(restarted, Deleted) is not null)
            wrong.Add("a sign-in after restart let the deleted person in");

        Assert.True(wrong.Count == 0, $"concurrent sign-in during delete with failed follow-up state write: {string.Join("; ", wrong)}");
    }

    [Fact]
    public async Task Guard_AccountCreatedDuringWipeAndRemovedInLatePassStaysAllowedAfterRestartAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.Oidc,
            github => github.AllowedSubjects = [NotYetHere]);
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await scene.SeedAsync(owner);
        UserSession ownerSession = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        SignInWhileItsAccountIsDeletedTests.SteppedRequest lateSignIn =
            SignInWhileItsAccountIsDeletedTests.SignInRequest(scene, LoginKind.GitHub, NotYetHere);
        Assert.True(await lateSignIn.StepAsync(besideAnother: false), "the sign-in did not pass its first checks");
        Assert.True(await lateSignIn.StepAsync(besideAnother: false), "the sign-in did not reach its account save");

        int accountSelects = 0;
        bool lateAccountPresentBeforeLastPass = false;
        var gate = new CleanupCommandGate
        {
            ReaderStarting = async (command, cancellationToken) =>
            {
                if (!command.CommandText.Contains("DELETE", StringComparison.Ordinal)
                    && command.CommandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal)
                    && Interlocked.Increment(ref accountSelects) == 2)
                {
                    Assert.True(
                        await lateSignIn.StepAsync(besideAnother: false),
                        "the sign-in did not save its account before the wipe's last pass");
                    await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync(cancellationToken);
                    lateAccountPresentBeforeLastPass = await read.UserAccounts.AnyAsync(account => !account.IsMainAdmin, cancellationToken);
                }
            }
        };
        var contexts = new TestDbContextFactory(
            new DbContextOptionsBuilder<AppDbContext>(scene.Database.Options).AddInterceptors(gate).Options);
        var access = new AccessService(scene.State, scene.App.GetRequiredService<IConfiguration>(), contexts);

        Assert.IsType<OkObjectResult>((await scene.Controller<AccountsController>(ownerSession, access).WipeAccountsAsync()).Result);
        await lateSignIn.FinishAsync();

        Assert.True(lateAccountPresentBeforeLastPass, "no account was created before the wipe's last pass, so this guard proves nothing");
        Assert.Empty((await scene.LeftoverAccountsAsync()).Usernames);

        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();
        Assert.True(
            await SetupSignInMeetsTheFirstAdministratorTests.CreateOwnerAsync(restarted),
            "the new first administrator cannot be created");

        Assert.NotNull(await SignInGitHubAsync(restarted, NotYetHere));
    }

    [Fact]
    public async Task Guard_MainAdminWithExistingAccountSignsInWhileOtherCleanupIsUnfinishedAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(
            AccountMode.Oidc,
            github =>
            {
                github.OwnerIssuer = GitHubEvents.Issuer;
                github.OwnerSubject = OwnerSubject;
                github.AllowedSubjects = [Deleted];
            },
            OperationRepairTests.CreateFailingStateService);
        UserSession ownerSession = Assert.IsType<UserSession>(await SignInViaGitHubCallbackAsync(scene, OwnerSubject));
        Guid ownerAccountId = Assert.IsType<Guid>(ownerSession.AccountId);
        ExternalSignInResult deleted = Assert.IsType<ExternalSignInResult>(await SignInGitHubAsync(scene, Deleted));

        var failingState = (OperationRepairTests.FailingStateService)scene.State;
        failingState.FailStateWrites = true;
        try
        {
            await scene.Controller<AccountsController>(ownerSession).DeleteAccountAsync(deleted.AccountId);
        }
        catch (ServiceUnavailableException)
        {
            // The deleted person's clean-up stays unfinished while state.json refuses writes.
        }

        Assert.False(await AccountExistsAsync(scene, deleted.AccountId), "the deleted person's account row still exists");

        UserSession? ownerAgain = await SignInViaGitHubCallbackAsync(scene, OwnerSubject);
        failingState.FailStateWrites = false;

        Assert.NotNull(ownerAgain);
        Assert.Equal(ownerAccountId, ownerAgain.AccountId);
    }

    [Fact]
    public async Task Guard_FailedDeleteLeavesPersonAllowedEvenAfterRestartAsync()
    {
        await using SignInModeScene scene = await CreateGitHubSceneAsync();
        (UserSession ownerSession, ExternalSignInResult deleted, _) = await SeedOwnerAndTwoExternalUsersAsync(scene);
        await TestDatabase.RefuseWritesAsync(scene.Database.Factory, "UserAccounts", "DELETE");
        try
        {
            await scene.Controller<AccountsController>(ownerSession).DeleteAccountAsync(deleted.AccountId);
        }
        catch (DbUpdateException)
        {
            // The database refused the delete, so nothing was stored.
        }
        finally
        {
            await TestDatabase.AllowWritesAsync(scene.Database.Factory);
        }

        Assert.True(await AccountExistsAsync(scene, deleted.AccountId), "the failed delete removed the account row");

        ExternalSignInResult? beforeRestart = await SignInGitHubAsync(scene, Deleted);
        Assert.NotNull(beforeRestart);
        Assert.Equal(deleted.AccountId, beforeRestart.AccountId);

        await using SignInModeScene restarted = scene.Restart(new Dictionary<string, string?>());
        await restarted.StartAsync();

        ExternalSignInResult? afterRestart = await SignInGitHubAsync(restarted, Deleted);
        Assert.NotNull(afterRestart);
        Assert.Equal(deleted.AccountId, afterRestart.AccountId);
    }

    private static Task<SignInModeScene> CreateGitHubSceneAsync(
        Func<string, StateService>? createState = null,
        AccountMode mode = AccountMode.ApiKeyOidc)
        => SignInModeScene.GitHubInstallationAsync(
            mode,
            github => github.AllowedSubjects = [Deleted, Staying, NotYetHere],
            createState);

    private static async Task<UserSession?> SignInViaGitHubCallbackAsync(SignInModeScene scene, string subject)
    {
        string loginId = AccessService.LoginId(LoginKind.GitHub);
        OidcSettings login = Assert.IsType<OidcSettings>(scene.Access.GetLoginSettings(loginId, setup: false));
        HttpContext callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(
            LoginKind.GitHub,
            scene.Access,
            ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App),
            ExternalSignInDatabaseOutageTests.Transaction(loginId, login.Revision, setup: false),
            scene.App,
            cookie: null,
            subject: subject);
        string cookie = SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(callback);
        if (string.IsNullOrEmpty(cookie))
            return null;
        var next = new DefaultHttpContext();
        next.Request.Headers.Cookie = cookie;
        return SessionService.TokenFromCookie(next) is { Length: > 0 } raw
            ? await scene.Sessions.ValidateSessionAsync(raw)
            : null;
    }

    private static async Task<(UserSession OwnerSession, ExternalSignInResult Deleted, ExternalSignInResult Staying)>
        SeedOwnerAndTwoExternalUsersAsync(SignInModeScene scene)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await scene.SeedAsync(owner);
        UserSession ownerSession = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        ExternalSignInResult deleted = Assert.IsType<ExternalSignInResult>(await SignInGitHubAsync(scene, Deleted));
        ExternalSignInResult staying = Assert.IsType<ExternalSignInResult>(await SignInGitHubAsync(scene, Staying));
        return (ownerSession, deleted, staying);
    }

    private static Task<ExternalSignInResult?> SignInGitHubAsync(SignInModeScene scene, string subject)
        => DeletedPeopleLeaveTheAllowedListTests.SignInAsync(scene, LoginKind.GitHub, GitHubEvents.Issuer, subject);

    private static async Task<bool> AccountExistsAsync(SignInModeScene scene, Guid accountId)
    {
        await using AppDbContext context = await scene.Database.Factory.CreateDbContextAsync();
        return await context.UserAccounts.AnyAsync(account => account.Id == accountId);
    }
}
