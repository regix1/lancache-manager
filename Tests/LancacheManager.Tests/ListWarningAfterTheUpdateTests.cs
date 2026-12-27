using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// Release 1.10.7 stored the custom sign-in service twice. While its list of allowed people is not in force, each start
/// says so in the log. Once a sign-in settled the list, a start that still says it sends the operator after a problem
/// that is gone.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ListWarningAfterTheUpdateTests
{
    private const string AuthorityVariable = "Security:Oidc:Authority";

    /// <summary>
    /// The variable moves the service at the update, and the administrator signs in through it. When it is the same
    /// service at a new address the list is in force again; when it is another service the list is gone.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoStartWarnsAfterTheAdministratorSignedInAtTheNewAddressAsync(bool sameService)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount person) =
            await AllowedUsersAfterTheUpdateTests.InstallationOf1107Async(addressTyped: true, AllowedUsersAfterTheUpdateTests.PublicName);
        await using SignInModeScene release = scene;
        scene.State.UpdateAccess(access => access.Oidc = access.Logins.Single().Copy());
        string personCookie = $"LancacheManager.Session={await AllowedUsersAfterTheUpdateTests.SessionTokenAsync(scene, person)}";
        string issuer = sameService ? AllowedUsersAfterTheUpdateTests.PublicName : AllowedUsersAfterTheUpdateTests.Elsewhere;
        var variables = new Dictionary<string, string?> { [AuthorityVariable] = AllowedUsersAfterTheUpdateTests.Elsewhere };
        await using SignInModeScene updated = scene.Restart(variables);
        await updated.StartAsync();
        Assert.True(WarningsOfAStart(updated).Count > 0, "the start does not say that the list is out of force before anybody signed in");

        (string token, UserSession administrator) =
            await updated.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner, SignInMethod.External);
        Assert.Null((await AllowedUsersAfterTheUpdateTests.ComeBackAsync(
            updated, issuer, AllowedUsersAfterTheUpdateTests.Owner, $"LancacheManager.Session={token}", administrator)).Refused);

        List<string> wrong = await WarningsOfLaterStartsAsync(updated, variables);
        await using SignInModeScene restarted = updated.Restart(variables);
        string? refused = (await AllowedUsersAfterTheUpdateTests.ComeBackAsync(
            restarted, issuer, AllowedUsersAfterTheUpdateTests.Person, personCookie)).Refused;
        Assert.True(refused is null == sameService,
            $"the person on the list of {(sameService ? "the same" : "another")} service is {(refused is null ? "let in" : $"refused: {refused}")}");
        Assert.True(wrong.Count == 0,
            $"the administrator signed in at {(sameService ? "the same service, whose list is in force again" : "another service, and the list is gone")}: "
            + string.Join("; ", wrong));
    }

    /// <summary>
    /// The service has no owner, and a variable brings a list of its own. The first person who signs in shows the issuer,
    /// and the list that was stored for an unknown service goes. Later the variable of the list is gone.
    /// </summary>
    [Fact]
    public async Task NoStartWarnsAfterTheFirstSignInAtAServiceWithoutAnOwnerAsync()
    {
        (SignInModeScene scene, _, _) =
            await AllowedUsersAfterTheUpdateTests.InstallationOf1107Async(addressTyped: false, AllowedUsersAfterTheUpdateTests.PublicName);
        await using SignInModeScene release = scene;
        scene.State.UpdateAccess(access =>
        {
            OidcSettings service = access.Logins.Single();
            service.OwnerIssuer = null;
            service.OwnerSubject = null;
            service.OwnerAccountId = null;
            access.Oidc = service.Copy();
        });
        var withoutTheList = new Dictionary<string, string?> { [AuthorityVariable] = SignInWhileItsAccountIsDeletedTests.Address };
        await using (SignInModeScene unsettled = scene.Restart(withoutTheList))
            Assert.True(WarningsOfAStart(unsettled).Count > 0, "the start does not say that the list is out of force before anybody signed in");

        await using SignInModeScene updated = scene.Restart(new Dictionary<string, string?>(withoutTheList)
        {
            ["Security:Oidc:AllowedSubjects"] = AllowedUsersAfterTheUpdateTests.Person
        });
        await updated.StartAsync();
        Assert.Null((await AllowedUsersAfterTheUpdateTests.ComeBackAsync(
            updated, AllowedUsersAfterTheUpdateTests.PublicName, AllowedUsersAfterTheUpdateTests.Person, cookie: null)).Refused);

        List<string> wrong = await WarningsOfLaterStartsAsync(updated, withoutTheList);
        Assert.Empty(updated.State.GetState().Access.Logins.Single().AllowedSubjects);
        Assert.True(wrong.Count == 0,
            $"the first person signed in, and the list of the unknown service is gone: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Release 1.10.7 stored the issuer a sign-in showed on the first copy alone, so the second one can still name the
    /// service of before. Only the first one is in force. It names the address of today, or a sign-in shows its service.
    /// </summary>
    [Theory]
    [InlineData(SignInWhileItsAccountIsDeletedTests.Address)]
    [InlineData(AllowedUsersAfterTheUpdateTests.PublicName)]
    public async Task NoStartWarnsAboutASecondCopyThatNamesAnotherServiceAsync(string issuer)
    {
        (SignInModeScene scene, UserAccount owner, UserAccount person) =
            await AllowedUsersAfterTheUpdateTests.InstallationOf1107Async(addressTyped: false, issuer);
        await using SignInModeScene release = scene;
        scene.State.UpdateAccess(access =>
        {
            access.Oidc = access.Logins.Single().Copy();
            access.Oidc.OwnerIssuer = AllowedUsersAfterTheUpdateTests.Elsewhere;
        });
        string ownerCookie = $"LancacheManager.Session={await AllowedUsersAfterTheUpdateTests.SessionTokenAsync(scene, owner)}";
        string personCookie = $"LancacheManager.Session={await AllowedUsersAfterTheUpdateTests.SessionTokenAsync(scene, person)}";
        var variables = new Dictionary<string, string?> { [AuthorityVariable] = SignInWhileItsAccountIsDeletedTests.Address };
        await using SignInModeScene updated = scene.Restart(variables);
        await updated.StartAsync();
        foreach ((string subject, string cookie) in new[]
        {
            (AllowedUsersAfterTheUpdateTests.Owner, ownerCookie),
            (AllowedUsersAfterTheUpdateTests.Person, personCookie)
        })
        {
            Assert.Null((await AllowedUsersAfterTheUpdateTests.ComeBackAsync(updated, issuer, subject, cookie)).Refused);
        }

        List<string> wrong = await WarningsOfLaterStartsAsync(updated, variables);
        Assert.True(wrong.Count == 0, $"the person on the list signs in: {string.Join("; ", wrong)}");
    }

    /// <summary>The copy in force was saved for another address, so every start says it, whatever the second copy names.</summary>
    [Fact]
    public async Task EveryStartWarnsWhileTheListIsOutOfForceAsync()
    {
        (SignInModeScene scene, _, UserAccount person) =
            await AllowedUsersAfterTheUpdateTests.InstallationOf1107Async(addressTyped: true, SignInWhileItsAccountIsDeletedTests.Address);
        await using SignInModeScene release = scene;
        scene.State.UpdateAccess(access =>
        {
            access.Oidc = access.Logins.Single().Copy();
            access.Oidc.Authority = AllowedUsersAfterTheUpdateTests.Elsewhere;
        });
        string cookie = $"LancacheManager.Session={await AllowedUsersAfterTheUpdateTests.SessionTokenAsync(scene, person)}";
        var variables = new Dictionary<string, string?> { [AuthorityVariable] = AllowedUsersAfterTheUpdateTests.Elsewhere };

        Assert.Equal(2, (await WarningsOfLaterStartsAsync(scene, variables)).Count);
        await using SignInModeScene updated = scene.Restart(variables);
        Assert.NotNull((await AllowedUsersAfterTheUpdateTests.ComeBackAsync(
            updated, AllowedUsersAfterTheUpdateTests.Elsewhere, AllowedUsersAfterTheUpdateTests.Person, cookie)).Refused);
    }

    private static async Task<List<string>> WarningsOfLaterStartsAsync(SignInModeScene updated, Dictionary<string, string?> variables)
    {
        var warnings = new List<string>();
        for (int start = 1; start <= 2; start++)
        {
            await using SignInModeScene restarted = updated.Restart(variables);
            await restarted.StartAsync();
            warnings.AddRange(WarningsOfAStart(restarted).Select(warning => $"start {start} warns: {warning}"));
        }
        return warnings;
    }

    /// <summary>What the sign-in settings warn about when the app starts.</summary>
    private static List<string> WarningsOfAStart(SignInModeScene scene)
    {
        var log = new CapturingLogger<AccessService>();
        _ = new AccessService(scene.State, scene.App.GetRequiredService<IConfiguration>(), scene.Database.Factory, log);
        return [.. log.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message)];
    }
}
