using System.Security.Claims;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// A sign-in mode change ends the sessions the new mode refuses, in every way the mode can change: a
/// save in the app, a start with a new <c>Security__SignInMode</c>, and the test sign-in that finishes a
/// switch. Other accounts' password sessions end when single sign-on becomes the only way in, and single
/// sign-on sessions end when it is turned off. The primary administrator keeps the sessions that account
/// may always use, the session that saves the change stays signed in, and a session with no recorded
/// sign-in method ends for an ordinary account on a switch to single sign-on only (or in a password
/// mode when its account has no password that single sign-on still allows).
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SessionsFollowTheSignInModeTests
{
    private const string GitHubIssuer = "https://github.com";
    private const string OwnerSubject = "owner-subject";
    private const string MemberPassword = "member-password";

    [Fact]
    public async Task SavingSingleSignOnOnly_EndsAMembersPasswordSessionAndKeepsTheOwnersAsync()
    {
        var (installation, owner, member) = await InstallationAsync(AccountMode.ApiKeyPassword, OwnerSubject);
        await using var _ = installation;
        var saving = await PasswordSessionAsync(installation, owner);
        var ownerElsewhere = await PasswordSessionAsync(installation, owner);
        var memberSession = await PasswordSessionAsync(installation, member);

        await SaveAsync(installation, saving, AccountMode.Oidc);

        Assert.True(await RevokedAsync(installation, memberSession), "a member's password session outlived the switch to single sign-on only");
        Assert.False(await RevokedAsync(installation, ownerElsewhere), "the primary administrator's password session ended, though that account may always sign in with its password");
        Assert.False(await RevokedAsync(installation, saving), "the session that saved the change was signed out");
    }

    [Fact]
    public async Task StartingWithSingleSignOnOnlyFromTheEnvironment_EndsAMembersPasswordSessionAndKeepsTheOwnersAsync()
    {
        var (installation, owner, member) = await InstallationAsync(AccountMode.ApiKeyPassword, OwnerSubject);
        await using var _ = installation;
        var ownerSession = await PasswordSessionAsync(installation, owner);
        var memberSession = await PasswordSessionAsync(installation, member);

        await using var restarted = installation.Restart(new Dictionary<string, string?> { ["Security:SignInMode"] = "Oidc" });
        await restarted.StartAsync();

        Assert.True(await RevokedAsync(installation, memberSession), "a member's password session outlived a start with Security__SignInMode=Oidc");
        Assert.False(await RevokedAsync(installation, ownerSession), "the primary administrator's password session ended at the start");
    }

    [Fact]
    public async Task SavingAPasswordMode_EndsAMembersSingleSignOnSessionAsync()
    {
        var (installation, owner, member) = await InstallationAsync(AccountMode.Oidc, OwnerSubject);
        await using var _ = installation;
        var saving = await PasswordSessionAsync(installation, owner);
        var memberSession = await ExternalSessionAsync(installation, member);

        await SaveAsync(installation, saving, AccountMode.ApiKeyPassword);

        Assert.True(await RevokedAsync(installation, memberSession), "a member's single sign-on session outlived the switch to a password mode");
    }

    [Fact]
    public async Task ASessionWithNoRecordedSignInMethod_EndsOnSingleSignOnOnlyAndKeepsTheOwnerAndSavingSessionAsync()
    {
        (SignInModeScene installation, UserAccount owner, UserAccount member) = await InstallationAsync(AccountMode.ApiKeyPassword, OwnerSubject);
        await using SignInModeScene _ = installation;
        Guid saving = await PasswordSessionAsync(installation, owner);
        Guid ownerElsewhere = await PasswordSessionAsync(installation, owner);
        Guid memberOldPassword = await PasswordSessionAsync(installation, member);
        Guid memberOldExternal = await ExternalSessionAsync(installation, member);
        await using (AppDbContext context = await installation.Database.Factory.CreateDbContextAsync())
        {
            await context.UserSessions
                .Where(session => session.Id == ownerElsewhere || session.Id == memberOldPassword || session.Id == memberOldExternal)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.SignInMethod, (SignInMethod?)null));
        }

        await SaveAsync(installation, saving, AccountMode.Oidc);

        Assert.True(await RevokedAsync(installation, memberOldPassword), "a member's unrecorded password session outlived the switch to single sign-on only");
        Assert.True(await RevokedAsync(installation, memberOldExternal), "a member's unrecorded single sign-on session outlived the switch to single sign-on only");
        Assert.False(await RevokedAsync(installation, ownerElsewhere), "the owner's unrecorded session ended on the switch to single sign-on only");
        Assert.False(await RevokedAsync(installation, saving), "the session that saved the change ended");

        // Verify the same rule at startup.
        Guid memberAtStart = await PasswordSessionAsync(installation, member);
        Guid ownerAtStart = await PasswordSessionAsync(installation, owner);
        await using (AppDbContext context = await installation.Database.Factory.CreateDbContextAsync())
        {
            await context.UserSessions
                .Where(session => session.Id == memberAtStart || session.Id == ownerAtStart)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.SignInMethod, (SignInMethod?)null));
        }

        await installation.StartAsync();

        Assert.True(await RevokedAsync(installation, memberAtStart), "a member's unrecorded session outlived a start in single sign-on only");
        Assert.False(await RevokedAsync(installation, ownerAtStart), "the owner's unrecorded session ended at a start in single sign-on only");
    }

    [Fact]
    public async Task ASessionWithNoRecordedSignInMethod_ForAnAccountWithoutAPassword_EndsInAPasswordModeAsync()
    {
        (SignInModeScene installation, UserAccount owner, UserAccount member) = await InstallationAsync(AccountMode.ApiKeyPassword, OwnerSubject);
        await using SignInModeScene _ = installation;
        Guid saving = await PasswordSessionAsync(installation, owner);
        Guid memberNoPassword = await PasswordSessionAsync(installation, member);
        await using (AppDbContext context = await installation.Database.Factory.CreateDbContextAsync())
        {
            await context.UserAccounts
                .Where(account => account.Id == member.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(account => account.PasswordHash, string.Empty));
            await context.UserSessions
                .Where(session => session.Id == memberNoPassword)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.SignInMethod, (SignInMethod?)null));
        }

        await SaveAsync(installation, saving, AccountMode.Password);

        Assert.True(await RevokedAsync(installation, memberNoPassword), "an unrecorded session of an account without a password that single sign-on no longer allows survived a password mode");
    }

    [Fact]
    public async Task ASwitchThatNeedsATestSignIn_EndsAMembersPasswordSessionOnceTheTestSignInSucceedsAsync()
    {
        var (installation, owner, member) = await InstallationAsync(AccountMode.ApiKeyPassword, ownerSubject: null, withLogin: false);
        await using var _ = installation;
        (string savingToken, UserSession saving) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var memberSession = await PasswordSessionAsync(installation, member);

        ActionResult<AccessSetupResponse> saved = await installation.Controller<AccessController>(await SessionAsync(installation, saving.Id)).SetUpAsync(new AccessSetupRequest
        {
            Mode = AccountMode.Oidc,
            ApiKey = installation.ApiKey.GetApiKey(),
            Login = new LoginSetupRequest { Kind = LoginKind.GitHub, ClientId = "github-client", ClientSecret = "secret" }
        });
        var response = Assert.IsType<AccessSetupResponse>(Assert.IsType<OkObjectResult>(saved.Result).Value);
        Assert.True(response.RequiresLoginTest, "the switch with a new login did not ask for a test sign-in");
        Assert.False(await RevokedAsync(installation, memberSession), "a member's password session ended before the test sign-in finished the switch");

        var pending = Assert.IsType<OidcSettings>(installation.Access.GetLoginSettings("github", setup: true));
        var properties = new AuthenticationProperties();
        properties.Items["access_revision"] = pending.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        properties.Items["access_setup"] = "true";
        properties.Items["access_owner"] = "false";
        properties.Items["login_id"] = "github";
        var callback = new DefaultHttpContext { RequestServices = installation.App };
        callback.Request.Scheme = Uri.UriSchemeHttp;
        callback.Request.Host = new HostString("localhost");
        callback.Request.Headers.Cookie = $"LancacheManager.Session={savingToken}";
        var scheme = new AuthenticationScheme(AccessService.GitHubSetupScheme, AccessService.GitHubSetupScheme, typeof(OAuthHandler<OAuthOptions>));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, OwnerSubject)], scheme.Name));
        await new GitHubEvents(installation.Access, SignIns(installation), new OptionsCache<OAuthOptions>(), TimeProvider.System, NullLogger<GitHubEvents>.Instance)
            .TicketReceived(new TicketReceivedContext(callback, scheme, new OAuthOptions(), new AuthenticationTicket(principal, properties, scheme.Name)));
        Assert.Contains("loginTest=success", callback.Response.Headers.Location.ToString(), StringComparison.Ordinal);
        Assert.Equal(AccountMode.Oidc, installation.Access.GetMode());

        Assert.True(await RevokedAsync(installation, memberSession), "a member's password session outlived the test sign-in that finished the switch to single sign-on");
        await using var read = await installation.Database.Factory.CreateDbContextAsync();
        var promoting = await read.UserSessions.SingleAsync(session => session.AccountId == owner.Id && session.SignInMethod == SignInMethod.External);
        Assert.False(promoting.IsRevoked, "the test sign-in's own single sign-on session was ended");
    }

    [Fact]
    public async Task AStartWhileTheAccessStepWaitsForAMode_EndsNoSessionAsync()
    {
        var (installation, owner, member) = await InstallationAsync(AccountMode.Unauthenticated, OwnerSubject);
        await using var _ = installation;
        installation.State.UpdateAccess(access => access.SetupVersion = 0);
        var ownerSession = await PasswordSessionAsync(installation, owner);
        var memberPassword = await PasswordSessionAsync(installation, member);
        var memberExternal = await ExternalSessionAsync(installation, member);
        Assert.True(installation.Sessions.IsAuthenticationEnabled(), "sign-in is not on while the access step waits for a mode");
        Assert.True(installation.Access.IsSetupRequired(), "the access step is not waiting for a mode");

        await installation.StartAsync();

        foreach (var session in new[] { ownerSession, memberPassword, memberExternal })
            Assert.False(await RevokedAsync(installation, session), "a start ended a session while the access step waits for a mode");
    }

    [Fact]
    public async Task AMembersPasswordSignInThatNeedsTheKey_IsRecordedAndEndedBySingleSignOnOnlyAsync()
    {
        var (installation, owner, member) = await InstallationAsync(AccountMode.ApiKeyPassword, OwnerSubject);
        await using var _ = installation;
        var saving = await PasswordSessionAsync(installation, owner);

        var signedIn = await installation.Controller<AuthController>(null).LoginAsync(new LoginRequest
        {
            ApiKey = installation.ApiKey.GetApiKey(),
            Username = member.Username,
            Password = MemberPassword
        });
        Assert.IsType<OkObjectResult>(signedIn.Result);
        Guid memberSession;
        await using (var read = await installation.Database.Factory.CreateDbContextAsync())
        {
            var row = await read.UserSessions.SingleAsync(session => session.AccountId == member.Id);
            Assert.Equal(SignInMethod.Password, row.SignInMethod);
            memberSession = row.Id;
        }

        await SaveAsync(installation, saving, AccountMode.Oidc);

        Assert.True(await RevokedAsync(installation, memberSession), "a member's key-and-password session outlived the switch to single sign-on only");
    }

    [Fact]
    public async Task TheOwnersSingleSignOnSessionInAPasswordMode_StaysWhileAnOwnerSubjectIsSetAsync()
    {
        var (installation, owner, member) = await InstallationAsync(AccountMode.ApiKeyPassword, OwnerSubject);
        await using var _ = installation;
        var saving = await PasswordSessionAsync(installation, owner);
        var settings = Assert.IsType<OidcSettings>(installation.Access.GetLoginSettings("github", setup: false));
        var ownerSignIn = Assert.IsType<ExternalSignInResult>(
            await SignIns(installation).TryCreateSessionAsync(settings, owner: true, GitHubIssuer, OwnerSubject, new DefaultHttpContext()));
        var memberExternal = await ExternalSessionAsync(installation, member);

        await installation.StartAsync();

        Assert.True(await RevokedAsync(installation, memberExternal), "a member's single sign-on session outlived a start in a password mode");
        Assert.False(await RevokedAsync(installation, ownerSignIn.SessionId), "the primary administrator's single sign-on session ended at a start, though an owner subject is set");

        await SaveAsync(installation, saving, AccountMode.Password);

        Assert.False(await RevokedAsync(installation, ownerSignIn.SessionId), "the primary administrator's single sign-on session ended at a mode save, though an owner subject is set");
    }

    [Fact]
    public async Task TheOwnerSavingAPasswordModeFromASingleSignOnSession_StaysSignedInAsync()
    {
        (SignInModeScene installation, UserAccount owner, UserAccount member) = await InstallationAsync(AccountMode.Oidc, ownerSubject: null);
        await using var _ = installation;
        Guid ownerExternal = await ExternalSessionAsync(installation, owner);
        var memberExternal = await ExternalSessionAsync(installation, member);

        await SaveAsync(installation, ownerExternal, AccountMode.ApiKeyPassword);

        Assert.True(await RevokedAsync(installation, memberExternal), "a member's single sign-on session outlived the switch to a password mode");
        Assert.False(await RevokedAsync(installation, ownerExternal), "the session that saved the change was signed out");
    }

    /// <summary>
    /// A finished setup in <paramref name="mode"/> with an owner and a member account, and, unless
    /// <paramref name="withLogin"/> is false, a GitHub login whose owner subject is <paramref name="ownerSubject"/>.
    /// </summary>
    private static async Task<(SignInModeScene Installation, UserAccount Owner, UserAccount Member)> InstallationAsync(
        AccountMode mode, string? ownerSubject, bool withLogin = true)
    {
        var owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        var member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        member.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(member, MemberPassword);
        var installation = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = mode;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            if (withLogin)
            {
                access.Logins.Add(new OidcSettings
                {
                    Id = "github",
                    Kind = LoginKind.GitHub,
                    ClientId = "github-client",
                    ClientSecret = "secret",
                    DisplayName = "GitHub",
                    OwnerIssuer = ownerSubject is null ? null : GitHubIssuer,
                    OwnerSubject = ownerSubject,
                    OwnerAccountId = ownerSubject is null ? null : owner.Id
                });
            }
        });
        await installation.SeedAsync(owner, member);
        return (installation, owner, member);
    }

    private static ExternalSignInService SignIns(SignInModeScene installation)
        => new(installation.Access, installation.Database.Factory, installation.Sessions,
            installation.App.GetRequiredService<ISignalRNotificationService>(), NullLogger<ExternalSignInService>.Instance);

    private static async Task<Guid> PasswordSessionAsync(SignInModeScene installation, UserAccount account)
        => (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;

    private static async Task<Guid> ExternalSessionAsync(SignInModeScene installation, UserAccount account)
        => (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account, SignInMethod.External)).Session.Id;

    private static async Task<UserSession> SessionAsync(SignInModeScene installation, Guid sessionId)
    {
        await using var read = await installation.Database.Factory.CreateDbContextAsync();
        return await read.UserSessions.SingleAsync(session => session.Id == sessionId);
    }

    private static async Task SaveAsync(SignInModeScene installation, Guid savingSessionId, AccountMode mode)
    {
        var saved = await installation.Controller<AccessController>(await SessionAsync(installation, savingSessionId))
            .SetUpAsync(new AccessSetupRequest { Mode = mode, ApiKey = installation.ApiKey.GetApiKey() });
        Assert.True(saved.Result is OkObjectResult, $"saving {mode} was answered {(saved.Result as ObjectResult)?.StatusCode}");
    }

    private static async Task<bool> RevokedAsync(SignInModeScene installation, Guid sessionId)
        => (await SessionAsync(installation, sessionId)).IsRevoked;
}
