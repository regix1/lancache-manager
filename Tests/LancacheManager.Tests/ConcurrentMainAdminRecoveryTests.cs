using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ConcurrentMainAdminRecoveryTests
{
    private const string FirstPassword = "First-Recovery-Password-1";
    private const string SecondPassword = "Second-Recovery-Password-2";

    [Fact]
    public async Task TwoConcurrentRecoveries_AllowOnlyOneAndKeepItsPasswordAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
        AccountClaimWindow window = scene.App.GetRequiredService<AccountClaimWindow>();
        Assert.True(window.OpenRecovery());
        string apiKey = scene.ApiKey.GetApiKey();
        AccountLockout lockout = scene.App.GetRequiredService<AccountLockout>();

        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IDbContextFactory<AppDbContext> contexts, _) = scene.WatchAccountLoads(count =>
        {
            if (count == 2)
            {
                bothRead.TrySetResult();
            }
            return Task.CompletedTask;
        });

        AccountSetupController firstController = scene.Controller<AccountSetupController>(null, contexts);
        AccountSetupController secondController = scene.Controller<AccountSetupController>(null, contexts);

        Task<ActionResult<MessageResponse>> firstTask;
        Task<ActionResult<MessageResponse>> secondTask;
        await AccountsController._accountWriteLock.WaitAsync();
        try
        {
            firstTask = Task.Run(() => firstController.RecoverMainAdminPasswordAsync(
                new AccountCredentialsRequest { Username = owner.Username, Password = FirstPassword, ApiKey = apiKey },
                scene.Sessions,
                lockout));
            secondTask = Task.Run(() => secondController.RecoverMainAdminPasswordAsync(
                new AccountCredentialsRequest { Username = owner.Username, Password = SecondPassword, ApiKey = apiKey },
                scene.Sessions,
                lockout));

            await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // Give both tasks time to reach _accountWriteLock.WaitAsync() after their account query finishes.
            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }
        finally
        {
            AccountsController._accountWriteLock.Release();
        }

        ActionResult<MessageResponse>[] results = await Task.WhenAll(firstTask, secondTask);
        (AccountSetupController Controller, string Password, ActionResult<MessageResponse> Result)[] outcomes =
        [
            (firstController, FirstPassword, results[0]),
            (secondController, SecondPassword, results[1])
        ];

        (AccountSetupController Controller, string Password, ActionResult<MessageResponse> Result) winner =
            Assert.Single(outcomes, outcome => MainAdminRecoveryTests.StatusOf(outcome.Result) == StatusCodes.Status200OK);
        (AccountSetupController Controller, string Password, ActionResult<MessageResponse> Result) loser =
            Assert.Single(outcomes, outcome => MainAdminRecoveryTests.StatusOf(outcome.Result) == StatusCodes.Status403Forbidden);

        AccountSetupRefusalResponse refusal = Assert.IsType<AccountSetupRefusalResponse>(
            Assert.IsAssignableFrom<ObjectResult>(loser.Result.Result).Value);
        Assert.Equal(AccountSetupRefusalResponse.RecoveryWindowClosed, refusal.StageKey);

        UserAccount stored = await RecoveryWithAReplacedKeyTests.OwnerAsync(scene);
        Assert.True(RecoveryWithAReplacedKeyTests.Opens(stored, winner.Password));
        Assert.False(RecoveryWithAReplacedKeyTests.Opens(stored, loser.Password));
        Assert.False(RecoveryWithAReplacedKeyTests.Opens(stored, KeyChangeEndsOldSignInsTests.Password));

        string cookie = SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(winner.Controller.HttpContext);
        Assert.True((await scene.AuthenticateAsync(cookie)).Result.Succeeded);
        Assert.False(window.IsOpen);
        Assert.False(window.IsRecoveryOpen);
    }

    [Fact]
    public async Task FailureAfterPasswordStore_LeavesRecoveryClosedAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
        AccountClaimWindow window = scene.App.GetRequiredService<AccountClaimWindow>();
        Assert.True(window.OpenRecovery());

        ISignalRNotificationService notifications = CacheScanGateHarness.CreateProxy<ISignalRNotificationService>(
            (method, _) => method.Name == nameof(ISignalRNotificationService.NotifySessionAsync)
                ? Task.FromException(new InvalidOperationException("push failed"))
                : Task.CompletedTask);

        AccountSetupController controller = scene.Controller<AccountSetupController>(null, notifications);

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.RecoverMainAdminPasswordAsync(
            new AccountCredentialsRequest
            {
                Username = owner.Username,
                Password = FirstPassword,
                ApiKey = scene.ApiKey.GetApiKey()
            },
            scene.Sessions,
            scene.App.GetRequiredService<AccountLockout>()));

        Assert.False(window.IsOpen);
        Assert.False(window.IsRecoveryOpen);
        UserAccount stored = await RecoveryWithAReplacedKeyTests.OwnerAsync(scene);
        Assert.True(RecoveryWithAReplacedKeyTests.Opens(stored, FirstPassword));
    }
}
