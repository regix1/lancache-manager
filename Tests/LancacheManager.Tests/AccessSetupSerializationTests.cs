using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Access setup changes must observe what an earlier setup or returning test sign-in saved. Two overlapping setups
/// cannot both pass checks read while sign-in was still off or while recovery was still open.
/// </summary>
// Sign-in mode switches and setup sign-ins touch the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccessSetupSerializationTests
{
    private const string Visitor = "visitor-with-the-key";
    private const string OwnerName = "owner";
    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task RecoveryToPasswordAndSignInOffSwitchCannotBothSucceedAsync()
    {
        await using SignInModeScene scene = await SignInOffWithOwnerAndRecoveryAsync();
        string apiKey = scene.ApiKey.GetApiKey();
        Task<ActionResult<AccessSetupResponse>>? switching = null;
        int paused = 0;

        var gate = new CleanupCommandGate
        {
            ReaderStarting = async (command, cancellationToken) =>
            {
                if (!command.CommandText.Contains("\"UserAccounts\"", StringComparison.Ordinal)
                    || Interlocked.Exchange(ref paused, 1) != 0)
                {
                    return;
                }

                // Wait at most a second so a serialized second setup does not deadlock the first.
                switching = scene.Controller<AccessController>(null)
                    .SetUpAsync(scene.UnauthenticatedSwitchRequest(accountCount: 1));
                await Task.WhenAny(switching, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
            }
        };

        ActionResult<AccessSetupResponse> recovered = await InterceptedAccessController(scene, gate)
            .SetUpAsync(new AccessSetupRequest
            {
                Mode = AccountMode.Password,
                Recovery = true,
                ApiKey = apiKey
            });

        Assert.Equal(1, paused);
        Assert.NotNull(switching);
        ActionResult<AccessSetupResponse> switched = await switching.WaitAsync(_waitLimit);

        Assert.IsType<OkObjectResult>(recovered.Result);
        ObjectResult refused = Assert.IsType<ObjectResult>(switched.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.True(scene.Access.IsAuthenticationEnabled());
        Assert.Equal(AccountMode.Password, scene.Access.GetMode());
        Assert.Equal([OwnerName], (await scene.LeftoverAccountsAsync()).Usernames);
    }

    [Fact]
    public async Task TwoRecoveriesWithDifferentModesAllowOnlyTheFirstAsync()
    {
        await using SignInModeScene scene = await SignInOffWithOwnerAndRecoveryAsync();
        string apiKey = scene.ApiKey.GetApiKey();
        Task<ActionResult<AccessSetupResponse>>? second = null;
        int paused = 0;

        var gate = new CleanupCommandGate
        {
            ReaderStarting = async (command, cancellationToken) =>
            {
                if (!command.CommandText.Contains("\"UserAccounts\"", StringComparison.Ordinal)
                    || Interlocked.Exchange(ref paused, 1) != 0)
                {
                    return;
                }

                second = scene.Controller<AccessController>(null)
                    .SetUpAsync(new AccessSetupRequest
                    {
                        Mode = AccountMode.ApiKeyPassword,
                        Recovery = true,
                        ApiKey = apiKey
                    });
                await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
            }
        };

        ActionResult<AccessSetupResponse> first = await InterceptedAccessController(scene, gate)
            .SetUpAsync(new AccessSetupRequest
            {
                Mode = AccountMode.Password,
                Recovery = true,
                ApiKey = apiKey
            });

        Assert.Equal(1, paused);
        Assert.NotNull(second);
        ActionResult<AccessSetupResponse> overlapped = await second.WaitAsync(_waitLimit);

        Assert.IsType<OkObjectResult>(first.Result);
        ObjectResult refused = Assert.IsType<ObjectResult>(overlapped.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal(AccountMode.Password, scene.Access.GetMode());
    }

    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task SetupSignInWithSignInOffAndRecoverySetupNeverBothSucceedAsync(LoginKind kind)
    {
        var bothSucceeded = new List<string>();
        int query = 1;
        while (true)
        {
            Assert.True(query < 50, "the returning setup sign-in never ran out of account queries");
            AccessSetupRequest request = ExternalSignInDatabaseOutageTests.SetupRequest(kind, clientId: "client");
            string section = $"Security:{NewCredentialsKeepTheAllowedUsersTests.SectionOf(kind)}";
            var settings = new Dictionary<string, string?>
            {
                [$"{section}:ClientId"] = request.Login!.ClientId,
                [$"{section}:ClientSecret"] = request.Login.ClientSecret,
                [$"{section}:Authority"] = request.Login.Authority
            };
            await using SignInModeScene scene = await SignInOffWithOwnerAndRecoveryAsync(settings);
            string apiKey = scene.ApiKey.GetApiKey();

            AccessController starter = scene.Controller<AccessController>(null);
            starter.Request.Host = new HostString("localhost");
            ActionResult<OidcStartResponse> started = await starter.StartLoginAsync(new LoginStartRequest
            {
                LoginId = AccessService.LoginId(kind),
                ApiKey = apiKey,
                Setup = true,
                Recovery = true
            });
            string url = Assert.IsType<OidcStartResponse>(Assert.IsType<OkObjectResult>(started.Result).Value).Url;
            string token = Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
            ChallengeResult challenge = Assert.IsType<ChallengeResult>(
                scene.Controller<AccessController>(null).GetOidcChallenge(token));

            // Starting the login closed recovery; reopen the window as after a restart and open recovery again before the callback lands.
            AccountClaimWindow window = scene.App.GetRequiredService<AccountClaimWindow>();
            window.Reopen();
            Assert.True(window.OpenRecovery());

            int queries = 0;
            Task<ActionResult<AccessSetupResponse>>? recoverySetup = null;
            var gate = new CleanupCommandGate
            {
                ReaderStarting = async (command, cancellationToken) =>
                {
                    if (!command.CommandText.Contains("\"UserAccounts\"", StringComparison.Ordinal) || ++queries != query)
                    {
                        return;
                    }

                    recoverySetup = scene.Controller<AccessController>(null)
                        .SetUpAsync(new AccessSetupRequest
                        {
                            Mode = AccountMode.Password,
                            Recovery = true,
                            ApiKey = apiKey
                        });
                    await Task.WhenAny(recoverySetup, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
                }
            };

            TestDbContextFactory contexts = SignInWhileItsAccountIsDeletedTests.Stopping(scene, gate);
            ExternalSignInService signIns = ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App, contexts);
            HttpContext callback = await ExternalSignInDatabaseOutageTests.CallbackAsync(
                kind, scene.Access, signIns, challenge.Properties!, scene.App, cookie: null, subject: Visitor);

            if (recoverySetup is null)
            {
                break;
            }

            ActionResult<AccessSetupResponse> recovered = await recoverySetup.WaitAsync(_waitLimit);
            bool callbackSucceeded = callback.Response.Headers.Location.ToString()
                .Contains("loginTest=success", StringComparison.Ordinal);
            if (callbackSucceeded && recovered.Result is OkObjectResult)
            {
                bothSucceeded.Add(
                    $"account query {query}: recovery returned 200 and callback returned success with mode {scene.Access.GetMode()}");
            }

            query++;
        }

        Assert.True(bothSucceeded.Count == 0, $"{kind}: {string.Join("; ", bothSucceeded)}");
    }

    private static async Task<SignInModeScene> SignInOffWithOwnerAndRecoveryAsync(
        IReadOnlyDictionary<string, string?>? settings = null)
    {
        SignInModeScene scene = await SignInModeScene.CreateAsync(settings ?? new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.Unauthenticated;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        await scene.SeedAsync(SignInModeScene.Account(Guid.NewGuid(), OwnerName, SessionType.Admin, mainAdmin: true));
        Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
        return scene;
    }

    private static AccessController InterceptedAccessController(SignInModeScene scene, CleanupCommandGate gate)
    {
        TestDbContextFactory contexts = SignInWhileItsAccountIsDeletedTests.Stopping(scene, gate);
        var access = new AccessService(scene.State, scene.App.GetRequiredService<IConfiguration>(), contexts);
        return scene.Controller<AccessController>(null, access);
    }
}
