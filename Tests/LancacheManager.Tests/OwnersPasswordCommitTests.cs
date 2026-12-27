using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The owner's password is stored in a transaction of its own. The save goes on when the connection breaks after the
/// database committed it, and a name that is already used still gets its own answer.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class OwnersPasswordCommitTests
{
    private const string NewPassword = "The-Owners-Own-7";

    /// <summary>The save is repeated and finds its own password, which must not count as a password set by somebody else.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APasswordWhoseCommitLostItsAnswerIsSetAsync(bool firstPassword)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        var lost = new PrefillRunHistoryTests.LostCommitAnswer();
        var contexts = new TestDbContextFactory(DepotOwnerLockTests.RetryOptions(scene.Database, lost));

        int? answered = await SetPasswordAsync(scene, contexts, firstPassword, "owner");

        Assert.True(lost.Lost, "no commit lost its answer, so this case proves nothing");
        Assert.Equal(StatusCodes.Status200OK, answered);
        Assert.True(
            RecoveryWithAReplacedKeyTests.Opens(await RecoveryWithAReplacedKeyTests.OwnerAsync(scene), NewPassword),
            "the password that was answered with success does not open the account");
        await using AppDbContext context = await scene.Database.Factory.CreateDbContextAsync();
        Assert.Equal(1, await context.UserSessions.CountAsync(session => !session.IsRevoked));
    }

    [Fact]
    public async Task ANameThatIsUsedIsRefusedAndChangesNothingAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        await scene.SeedAsync(SignInModeScene.Account(Guid.NewGuid(), "helper", SessionType.User, mainAdmin: false));

        int? answered = await SetPasswordAsync(scene, scene.Database.Factory, firstPassword: true, "helper");

        Assert.Equal(StatusCodes.Status409Conflict, answered);
        UserAccount stored = await RecoveryWithAReplacedKeyTests.OwnerAsync(scene);
        Assert.Equal("owner", stored.Username);
        Assert.Empty(stored.PasswordHash);
    }

    private static async Task<int?> SetPasswordAsync(
        SignInModeScene scene, TestDbContextFactory contexts, bool firstPassword, string username)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        owner.PasswordHash = firstPassword ? string.Empty : "lost";
        await scene.SeedAsync(owner);
        UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, owner);
        var request = new AccountCredentialsRequest { Username = username, Password = NewPassword, ApiKey = scene.ApiKey.GetApiKey() };
        AccountLockout lockout = scene.App.GetRequiredService<AccountLockout>();
        Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());

        ActionResult<MessageResponse> answer = firstPassword
            ? await scene.Controller<AccountSetupController>(session, contexts).SetMainAdminPasswordAsync(request, lockout)
            : await scene.Controller<AccountSetupController>(null, contexts).RecoverMainAdminPasswordAsync(request, scene.Sessions, lockout);
        return (answer.Result as IStatusCodeActionResult)?.StatusCode;
    }
}
