using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The switch to unauthenticated mode deletes every account, clears every session and saves the mode. A member's
/// GitHub sign-in that comes back from the provider while the switch runs must leave no account and no live session
/// behind once sign-in is off, in every order of the callback against the switch, or the next start shows the access
/// step again unasked and turning sign-in back on finds that browser still signed in. The switch is held after its
/// account wipe, at the wipe's accounts broadcast, so the callback can run between the wipe and the mode save. The
/// setup is the one of ExternalSignInAfterSignInOffTests.cs.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ExternalSignInDuringSignInOffSwitchTests
{
    private const string GitHubIssuer = "https://github.com";

    private enum CallbackOrder
    {
        BeforeTheSwitch,
        BetweenTheWipeAndTheModeSave,
        AfterTheSwitch
    }

    [Fact]
    public async Task ASignInFinishingWhileSignInIsTurnedOffLeavesNoAccountAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<CallbackOrder>())
        {
            var owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
            await using var installation = await SignInModeScene.CreateAsync(
                new Dictionary<string, string?>(),
                access =>
                {
                    access.Mode = AccountMode.Oidc;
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
            await installation.SeedAsync(owner);
            var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
            var signIns = new ExternalSignInService(
                installation.Access,
                installation.Database.Factory,
                installation.Sessions,
                installation.App.GetRequiredService<ISignalRNotificationService>(),
                NullLogger<ExternalSignInService>.Instance);
            // A member starts a GitHub sign-in and is on GitHub's consent page.
            var started = Assert.IsType<OidcSettings>(installation.Access.GetLoginSettings("github", setup: false));

            async Task<ExternalSignInResult?> CallbackAsync()
            {
                // The callback re-reads the login and compares only its revision (GitHubEvents.TicketReceived).
                var current = installation.Access.GetLoginSettings("github", setup: false) ?? started;
                try
                {
                    return await signIns.TryCreateSessionAsync(
                        current,
                        owner: false,
                        GitHubIssuer,
                        "member-subject",
                        new DefaultHttpContext { RequestServices = installation.App });
                }
                catch (ValidationException)
                {
                    // The callbacks turn this refusal into the sign-in-expired redirect (OidcEvents.CompleteSignInAsync, GitHubEvents.TicketReceived).
                    return null;
                }
            }

            var hold = DispatchProxy.Create<ISignalRNotificationService, ForceStoppedOwnerHost.HeldNotifications>();
            var held = (ForceStoppedOwnerHost.HeldNotifications)(object)hold;
            if (order == CallbackOrder.BetweenTheWipeAndTheModeSave)
                held.Hold(SignalREvents.AccountsChanged);
            var requestServices = new HeldNotificationsServices(installation.App, hold);

            if (order == CallbackOrder.BeforeTheSwitch)
            {
                await CallbackAsync();
            }

            var switching = SwitchToUnauthenticatedAsync(installation, ownerSession, requestServices);
            if (order == CallbackOrder.BetweenTheWipeAndTheModeSave)
            {
                await held.Entered.Task;
                Assert.True(installation.Access.IsAuthenticationEnabled(),
                    $"{order}: sign-in was already off at the wipe, so the test proves nothing");
                var callback = CallbackAsync();
                // A switch that makes the callback wait for it gets the hold back after a bounded wait, so the
                // switch can finish and the callback can see its outcome.
                await Task.WhenAny(callback, Task.Delay(TimeSpan.FromSeconds(30)));
                held.Release();
                await callback;
            }
            var switched = await switching;
            if (switched is not OkObjectResult)
            {
                wrong.Add($"{order}: the confirmed switch was answered {(switched as ObjectResult)?.StatusCode}");
                continue;
            }
            if (order == CallbackOrder.AfterTheSwitch)
            {
                await CallbackAsync();
            }

            Assert.False(installation.Access.IsAuthenticationEnabled(), $"{order}: the switch did not turn sign-in off");
            var (accounts, liveSessions) = await installation.LeftoverAccountsAsync();
            if (accounts.Count > 0)
                wrong.Add($"{order}: {accounts.Count} account(s) exist with sign-in off ({string.Join(", ", accounts)})");
            if (liveSessions > 0)
                wrong.Add($"{order}: {liveSessions} account session(s) are still live with sign-in off, so turning "
                    + "sign-in back on finds that browser signed in");

            await using var restarted = installation.Restart(new Dictionary<string, string?>());
            await restarted.StartAsync();
            var setupVersion = restarted.State.GetState().Access.SetupVersion;
            if (setupVersion != AccessSettings.RequiredSetupVersion)
                wrong.Add($"{order}: the next start shows the access step again unasked (setup version {setupVersion})");
        }

        Assert.True(wrong.Count == 0,
            "a member's GitHub sign-in finishing while the owner turns sign-in off: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// The owner confirms the switch to unauthenticated mode. A sign-in that saved an account before the switch read
    /// the count is confirmed again with the count the switch names, as the person's second Confirm does.
    /// </summary>
    private static async Task<IActionResult?> SwitchToUnauthenticatedAsync(
        SignInModeScene installation, UserSession ownerSession, IServiceProvider requestServices)
    {
        IActionResult? answer = null;
        foreach (var attempt in new[] { 1, 2 })
        {
            var controller = ActivatorUtilities.CreateInstance<AccessController>(installation.App);
            var request = new DefaultHttpContext { RequestServices = requestServices };
            request.Items["Session"] = ownerSession;
            controller.ControllerContext = new ControllerContext { HttpContext = request };
            var count = answer is ConflictObjectResult { Value: AccountRefusalResponse refusal }
                && refusal.Context?["count"] is int named ? named : 1;
            answer = (await controller.SetUpAsync(installation.UnauthenticatedSwitchRequest(count))).Result;
            if (answer is not ConflictObjectResult || attempt == 2)
                break;
        }
        return answer;
    }

    /// <summary>The app's request services, with the switch's notifications replaced by the held one.</summary>
    internal sealed class HeldNotificationsServices(IServiceProvider app, ISignalRNotificationService notifications)
        : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(ISignalRNotificationService) ? notifications : app.GetService(serviceType);
    }
}
