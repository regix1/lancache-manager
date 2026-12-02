using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A password sign-in that a mode save turns away is a failed sign-in in the audit log, whichever
/// side of the sign-in's mode read the save lands on. Saved before the read, the sign-in is refused
/// up front; saved after it, the sign-in makes its session and then takes it back. Either way the
/// person was refused, and an administrator reading the log has to see that attempt.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInRefusedByModeSaveAuditTests
{
    private const string MemberPassword = "member-password";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignInRefusedByAModeSaveIsAuditedAsAFailedSignInAsync(bool saveBeforeTheModeRead)
    {
        var owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        var member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        member.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(member, MemberPassword);

        await using var scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.Password;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.Logins.Add(new OidcSettings
            {
                Id = "github",
                Kind = LoginKind.GitHub,
                ClientId = "github-client",
                ClientSecret = "secret",
                DisplayName = "GitHub"
            });
        });
        await scene.SeedAsync(owner, member);

        var (_, savingSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);

        async Task SaveOidcModeAsync()
        {
            var saved = await scene.Controller<AccessController>(savingSession)
                .SetUpAsync(new AccessSetupRequest { Mode = AccountMode.Oidc, ApiKey = scene.ApiKey.GetApiKey() });
            Assert.IsType<OkObjectResult>(saved.Result);
        }

        if (saveBeforeTheModeRead)
        {
            await SaveOidcModeAsync();
        }

        var app = scene.App;
        var controller = new AuthController(
            app.GetRequiredService<SessionService>(),
            NullLogger<AuthController>.Instance,
            app.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            app.GetRequiredService<StateService>(),
            app.GetRequiredService<ISignalRNotificationService>(),
            app.GetRequiredService<ApiKeyService>(),
            app.GetRequiredService<IPasswordHasher<UserAccount>>(),
            app.GetRequiredService<AccountLockout>(),
            app.GetRequiredService<IdentityAuditService>(),
            app.GetRequiredService<AccessService>())
        {
            AccessModeRead = saveBeforeTheModeRead ? null : SaveOidcModeAsync
        };
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = app }
        };

        var answer = await controller.LoginAsync(new LoginRequest
        {
            Username = member.Username,
            Password = MemberPassword
        });

        var refusal = Assert.IsType<CredentialRefusalResponse>(Assert.IsAssignableFrom<ObjectResult>(answer.Result).Value);
        Assert.Equal(CredentialRefusalResponse.InvalidCredentials, refusal.StageKey);

        await using var read = await scene.Database.Factory.CreateDbContextAsync();
        var failedSignIns = await read.IdentityAuditEntries
            .Where(e => e.Event == IdentityAuditEvent.LoginFailed && e.TargetAccountId == member.Id)
            .CountAsync();

        Assert.True(
            failedSignIns == 1,
            $"A sign-in refused by a mode save saved {(saveBeforeTheModeRead ? "before" : "after")} its mode read "
            + $"left {failedSignIns} LoginFailed audit entries for the account; expected 1.");
    }

    [Fact]
    public async Task ASignInRefusedBecauseTheKeyRotatedUnderItIsAuditedAsAFailedSignInAsync()
    {
        var member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        member.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(member, MemberPassword);

        await using var scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        await scene.SeedAsync(member);

        var app = scene.App;
        var apiKeys = app.GetRequiredService<ApiKeyService>();
        var keyTheMemberHolds = apiKeys.GetApiKey();
        var controller = new AuthController(
            app.GetRequiredService<SessionService>(),
            NullLogger<AuthController>.Instance,
            app.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            app.GetRequiredService<StateService>(),
            app.GetRequiredService<ISignalRNotificationService>(),
            apiKeys,
            app.GetRequiredService<IPasswordHasher<UserAccount>>(),
            app.GetRequiredService<AccountLockout>(),
            app.GetRequiredService<IdentityAuditService>(),
            app.GetRequiredService<AccessService>())
        {
            // The key the sign-in already checked is rotated before the sign-in makes its session.
            AccessModeRead = () =>
            {
                apiKeys.RegenerateApiKey();
                return Task.CompletedTask;
            }
        };
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = app }
        };

        var answer = await controller.LoginAsync(new LoginRequest
        {
            Username = member.Username,
            Password = MemberPassword,
            ApiKey = keyTheMemberHolds
        });

        var refusal = Assert.IsType<CredentialRefusalResponse>(Assert.IsAssignableFrom<ObjectResult>(answer.Result).Value);
        Assert.Equal(CredentialRefusalResponse.InvalidCredentials, refusal.StageKey);

        await using var read = await scene.Database.Factory.CreateDbContextAsync();
        var failedSignIns = await read.IdentityAuditEntries
            .Where(e => e.Event == IdentityAuditEvent.LoginFailed && e.TargetAccountId == member.Id)
            .CountAsync();

        Assert.True(
            failedSignIns == 1,
            $"A sign-in refused because the API key rotated under it left {failedSignIns} LoginFailed audit entries "
            + "for the account; expected 1.");
    }
}
