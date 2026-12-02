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
/// When a mode save switches away from password sign-in after <c>AuthController.LoginAsync</c> checked the mode and
/// before its post-create check runs, the newly created session is revoked and the handler immediately refuses with
/// 401 <c>CredentialRefusalResponse.InvalidCredentials</c>: it keeps any prior session the browser held, sets no
/// session cookie for the revoked token, and records no <c>LoginSucceeded</c> audit entry.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInRefusedByConcurrentModeSaveTests
{
    private const string MemberPassword = "member-password";

    [Fact]
    public async Task APasswordSignInRevokedByAConcurrentModeSave_Answers401WithoutReplacingCookieEndingPriorSessionOrAuditingSuccessAsync()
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

        var (ownerToken, ownerSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var (savingToken, savingSession) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        Assert.NotNull(ownerToken);
        Assert.NotNull(savingToken);

        var app = scene.App;
        var httpContext = new DefaultHttpContext { RequestServices = app };
        httpContext.Request.Headers.Cookie = $"LancacheManager.Session={ownerToken}";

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
            AccessModeRead = async () =>
            {
                // Switching to Oidc leaves the owner's session live, so the browser's `ownerSession` is ended only
                // if `AuthController.LoginAsync` mistakenly continues to `EndReplacedSessionAsync` after revoking
                // the newly created member password session.
                var saved = await scene.Controller<AccessController>(savingSession)
                    .SetUpAsync(new AccessSetupRequest { Mode = AccountMode.Oidc, ApiKey = scene.ApiKey.GetApiKey() });
                Assert.IsType<OkObjectResult>(saved.Result);
            }
        };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var answer = await controller.LoginAsync(new LoginRequest
        {
            Username = member.Username,
            Password = MemberPassword
        });

        await using var read = await scene.Database.Factory.CreateDbContextAsync();
        var memberSession = await read.UserSessions.SingleAsync(s => s.AccountId == member.Id);
        var priorOwnerSession = await read.UserSessions.SingleAsync(s => s.Id == ownerSession.Id);
        var loginSucceededRecorded = await read.IdentityAuditEntries.AnyAsync(
            e => e.Event == IdentityAuditEvent.LoginSucceeded && e.TargetAccountId == member.Id);
        var setCookieHeader = httpContext.Response.Headers.SetCookie.ToString();

        var failures = new List<string>();
        if (answer.Result is not ObjectResult { StatusCode: StatusCodes.Status401Unauthorized, Value: CredentialRefusalResponse refusal }
            || refusal.StageKey != CredentialRefusalResponse.InvalidCredentials)
        {
            var observedStatus = (answer.Result as ObjectResult)?.StatusCode;
            failures.Add($"expected 401 CredentialRefusalResponse({CredentialRefusalResponse.InvalidCredentials}), got {answer.Result?.GetType().Name ?? "Value"} (status={observedStatus})");
        }
        if (!memberSession.IsRevoked)
        {
            failures.Add("the newly created member password session was not revoked");
        }
        if (priorOwnerSession.IsRevoked)
        {
            failures.Add("the browser's prior live owner session was ended even though the new sign-in was refused");
        }
        if (!string.IsNullOrEmpty(setCookieHeader))
        {
            failures.Add($"response set a session cookie (`{setCookieHeader}`) for a revoked sign-in");
        }
        if (loginSucceededRecorded)
        {
            failures.Add("IdentityAuditEvent.LoginSucceeded was recorded for a revoked sign-in");
        }

        Assert.True(failures.Count == 0,
            "a password sign-in whose session was revoked by a concurrent mode save continued as a successful sign-in: "
            + string.Join("; ", failures));
    }
}
