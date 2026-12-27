using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// An open session is not enough to replace the password of its own account: whoever finds a browser signed in would
/// lock the person out and sign in as them. The account edit therefore takes no password for the caller's own account
/// and does not tell whether a sent one is right. A person changes it through the password route, which asks for the
/// current one, and an administrator still sets the password of somebody else.
/// </summary>
// The sessions touch the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class OwnPasswordNeedsTheCurrentOneTests
{
    private const string CurrentPassword = "Correct-Horse-9";
    private const string NewPassword = "Chosen-Badger-3";

    [Theory]
    [InlineData(SessionType.User, true)]
    // An account made by single sign-on has no password.
    [InlineData(SessionType.User, false)]
    [InlineData(SessionType.Admin, true)]
    public async Task AnOpenSessionDoesNotReplaceThePasswordOfItsOwnAccountAsync(SessionType role, bool hasPassword)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount person = await PersonAsync(scene, role, hasPassword);
        (_, UserSession openSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), person);
        (string atHome, _) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), person);

        ActionResult<AccountResponse> answer = await scene.Controller<AccountsController>(openSession).EditAccountAsync(
            person.Id, new EditAccountRequest { Username = person.Username, Password = NewPassword });

        var wrong = new List<string>();
        if (answer.Result is OkObjectResult)
            wrong.Add("the edit was answered as saved");
        string key = scene.ApiKey.GetApiKey();
        if (await RemovingALoginServiceKeepsAWayInTests.SignsInAsync(scene, person.Username, NewPassword, key))
            wrong.Add("the new password signs in as the person");
        if (hasPassword && !await RemovingALoginServiceKeepsAWayInTests.SignsInAsync(scene, person.Username, CurrentPassword, key))
            wrong.Add("the person's own password no longer signs in");
        if (await scene.Sessions.ValidateSessionAsync(atHome) is null)
            wrong.Add("the person's browser at home was signed out");
        Assert.True(wrong.Count == 0,
            $"a new password sent on an open session of the account itself, without the current one: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// A save from before a change is let through when its password matches the stored one. For one's own account that
    /// would confirm a guess, with no count of failed tries.
    /// </summary>
    [Fact]
    public async Task TheAccountEditDoesNotTellWhetherAGuessedPasswordIsRightAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount person = await PersonAsync(scene, SessionType.User, hasPassword: true);
        (_, UserSession openSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), person);

        var answers = new List<string>();
        foreach (string guess in new[] { NewPassword, CurrentPassword })
        {
            ActionResult<AccountResponse> answer = await scene.Controller<AccountsController>(openSession).EditAccountAsync(
                person.Id,
                new EditAccountRequest
                {
                    Username = person.Username,
                    Password = guess,
                    ExpectedUpdatedAtUtc = person.CreatedAtUtc.AddDays(-1)
                });
            answers.Add(FullDiskDeleteRoutesTests.Describe(answer.Result));
        }

        Assert.True(answers[0] == answers[1],
            $"a wrong guess was answered {answers[0]} and the right password {answers[1]}, so an open session can try passwords here");
    }

    [Fact]
    public async Task APersonStillRenamesTheirAccountAndChangesThePasswordWithTheCurrentOneAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount person = await PersonAsync(scene, SessionType.User, hasPassword: true);
        (_, UserSession session) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), person);

        ActionResult<AccountResponse> renamed = await scene.Controller<AccountsController>(session)
            .EditAccountAsync(person.Id, new EditAccountRequest { Username = "renamed" });
        ActionResult<MessageResponse> changed = await scene.Controller<AuthController>(session).ChangePasswordAsync(
            new ChangePasswordRequest { CurrentPassword = CurrentPassword, NewPassword = NewPassword });

        Assert.IsType<OkObjectResult>(renamed.Result);
        Assert.IsType<OkObjectResult>(changed.Result);
        Assert.True(
            await RemovingALoginServiceKeepsAWayInTests.SignsInAsync(scene, "renamed", NewPassword, scene.ApiKey.GetApiKey()),
            "the changed password does not sign in under the new name");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAdministratorStillSetsThePasswordOfSomebodyElseAsync(bool hasPassword)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await scene.SeedAsync(owner);
        UserAccount person = await PersonAsync(scene, SessionType.User, hasPassword);
        (_, UserSession ownerSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);

        ActionResult<AccountResponse> answer = await scene.Controller<AccountsController>(ownerSession).EditAccountAsync(
            person.Id, new EditAccountRequest { Username = person.Username, Password = NewPassword });

        Assert.IsType<OkObjectResult>(answer.Result);
        Assert.True(
            await RemovingALoginServiceKeepsAWayInTests.SignsInAsync(scene, person.Username, NewPassword, scene.ApiKey.GetApiKey()),
            "the password the administrator set does not sign in");
    }

    private static async Task<UserAccount> PersonAsync(SignInModeScene scene, SessionType role, bool hasPassword)
    {
        UserAccount person = SignInModeScene.Account(Guid.NewGuid(), "person", role, mainAdmin: false);
        person.PasswordHash = hasPassword ? new PasswordHasher<UserAccount>().HashPassword(person, CurrentPassword) : string.Empty;
        await scene.SeedAsync(person);
        return person;
    }
}
