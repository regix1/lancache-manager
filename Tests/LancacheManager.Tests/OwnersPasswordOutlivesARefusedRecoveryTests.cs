using System.Data.Common;
using LancacheManager.Controllers;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A password recovery is refused because its API key was replaced, and the owner set a password of their own while it
/// ran. Taking the recovery back must not take that password back too, nor end the session the owner opened with it.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class OwnersPasswordOutlivesARefusedRecoveryTests
{
    private const string OwnersNew = "The-Owners-Own-7";
    private const string Visitors = "A-Visitors-Pick-3";

    /// <summary>The owner changes the password after the recovery read the account and before it stores its own.</summary>
    [Fact]
    public async Task APasswordSetBeforeTheRecoveryWritesComesBackAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
        var accountRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stops = new CleanupCommandGate
        {
            ReaderFinished = (command, _) =>
            {
                if (command.CommandText.Contains("UPDATE \"UserAccounts\"", StringComparison.Ordinal))
                    scene.ApiKey.RegenerateApiKey();
                else if (command.CommandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal))
                    accountRead.TrySetResult();
                return Task.CompletedTask;
            }
        };

        Task<int?> recovering;
        await AccountsController._accountWriteLock.WaitAsync();
        try
        {
            recovering = RecoverAsync(scene, owner, stops);
            await accountRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await SignInRaceTests.StoreMemberHashAsync(
                scene.Database.Factory, owner.Id, new PasswordHasher<UserAccount>().HashPassword(owner, OwnersNew));
        }
        finally
        {
            AccountsController._accountWriteLock.Release();
        }

        Assert.Equal(StatusCodes.Status401Unauthorized, await recovering);
        await AssertOwnersPasswordOpensAsync(scene);
    }

    /// <summary>The owner changes the password and signs in with it before the recovery stores its session.</summary>
    [Fact]
    public async Task APasswordSetAfterTheRecoveryWroteStaysWithItsSessionAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
        string? ownersSession = null;
        async Task BeforeAsync(DbCommand command)
        {
            if (ownersSession is not null || !command.CommandText.Contains("INSERT INTO \"UserSessions\"", StringComparison.Ordinal))
                return;
            await SignInRaceTests.StoreMemberHashAsync(
                scene.Database.Factory, owner.Id, new PasswordHasher<UserAccount>().HashPassword(owner, OwnersNew));
            ownersSession = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).RawToken;
            scene.ApiKey.RegenerateApiKey();
        }

        int? answered = await RecoverAsync(scene, owner, new CleanupCommandGate
        {
            ReaderStarting = (command, _) => BeforeAsync(command),
            NonQueryStarting = (command, _) => BeforeAsync(command)
        });

        Assert.Equal(StatusCodes.Status401Unauthorized, answered);
        await AssertOwnersPasswordOpensAsync(scene);
        Assert.NotNull(ownersSession);
        Assert.True(await scene.Sessions.ValidateSessionAsync(ownersSession) is not null, "the owner was signed out by the refused recovery");
    }

    private static async Task<int?> RecoverAsync(SignInModeScene scene, UserAccount owner, CleanupCommandGate stops)
    {
        Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
        TestDbContextFactory contexts = SignInWhileItsAccountIsDeletedTests.Stopping(scene, stops);
        ActionResult<MessageResponse> answer = await scene.Controller<AccountSetupController>(null, contexts).RecoverMainAdminPasswordAsync(
            new AccountCredentialsRequest { Username = owner.Username, Password = Visitors, ApiKey = scene.ApiKey.GetApiKey() },
            ActivatorUtilities.CreateInstance<SessionService>(scene.App, contexts),
            scene.App.GetRequiredService<AccountLockout>());
        return (answer.Result as ObjectResult)?.StatusCode;
    }

    private static async Task AssertOwnersPasswordOpensAsync(SignInModeScene scene)
        => Assert.True(
            RecoveryWithAReplacedKeyTests.Opens(await RecoveryWithAReplacedKeyTests.OwnerAsync(scene), OwnersNew),
            "the owner's password does not open the account");
}
