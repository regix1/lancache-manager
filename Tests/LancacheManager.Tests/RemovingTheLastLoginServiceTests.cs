using LancacheManager.Controllers;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Remove button for the last sign-in service, pressed by the main administrator. While the mode in use signs in
/// with a password the service can go, but only once the main administrator has one.
/// </summary>
// The scenes write the process-wide shared session, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RemovingTheLastLoginServiceTests
{
    [Theory]
    [InlineData(false, "accessSetup.lastServiceNeedsPassword")]
    [InlineData(true, null)]
    public async Task TheLastServiceStaysUntilTheMainAdministratorHasAPasswordAsync(bool hasPassword, string? refusal)
    {
        // Single sign-on is saved, and a variable has users sign in with a password for now.
        await using SignInModeScene installation = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc);
        await using SignInModeScene scene = installation.Restart(
            new Dictionary<string, string?> { ["Security:SignInMode"] = nameof(AccountMode.Password) });
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        owner.PasswordHash = hasPassword ? "seeded" : string.Empty;
        await scene.SeedAsync(owner);

        await RemovesAsync(scene, owner, refusal);

        Assert.Equal(hasPassword ? 0 : 1, scene.Access.GetLoginServices().Count);
        await using SignInModeScene withoutVariable = installation.Restart(new Dictionary<string, string?>());
        Assert.Equal(hasPassword ? AccountMode.ApiKeyPassword : AccountMode.Oidc, withoutVariable.Access.GetMode());
    }

    /// <summary>
    /// The form cannot create a password while single sign-on is in use, so the refusal names the sign-in method and
    /// says nothing about a password.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLastServiceInUseIsRefusedByItsMethodAsync(bool hasPassword)
    {
        await using SignInModeScene scene = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc);
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        owner.PasswordHash = hasPassword ? "seeded" : string.Empty;
        await scene.SeedAsync(owner);

        await RemovesAsync(scene, owner, "accessSetup.lastServiceInUse");

        Assert.Equal("github", Assert.Single(scene.Access.GetLoginServices()).Id);
        Assert.Equal(AccountMode.Oidc, scene.Access.GetMode());
    }

    private static async Task RemovesAsync(SignInModeScene scene, UserAccount owner, string? refusal)
    {
        UserSession session = (await scene.Sessions.CreateAccountSessionAsync(
            new DefaultHttpContext(), owner)).Session;
        Task<IActionResult> removal = scene.Controller<AccessController>(session)
            .RemoveLoginAsync("github", new RemoveLoginRequest { ApiKey = scene.ApiKey.GetApiKey() });
        if (refusal is null)
        {
            Assert.IsType<NoContentResult>(await removal);
            return;
        }
        ConflictException refused = await Assert.ThrowsAsync<ConflictException>(() => removal);
        Assert.Equal(refusal, refused.StageKey);
    }
}
