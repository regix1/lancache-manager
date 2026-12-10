using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The confirmed switch to unauthenticated mode deletes every account, saves the mode, and deletes again any
/// account another request saved in between. That second delete runs with sign-in already off, so when it fails
/// the switch has still taken effect: the page must not read it as failed, and an account it could not delete
/// must be named by a key both shipped languages translate. The other request's account write is run in every
/// order against the switch, each time with the deleted accounts' saved Steam logins refusing to be removed.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInOffSecondWipeFailureTests
{
    private enum AccountWriteOrder
    {
        BeforeTheSwitch,
        BetweenTheWipeAndTheModeSave,
        AfterTheSwitch
    }

    [Fact]
    public async Task AnAccountWipeThatFailsAfterSignInIsOff_AnswersTheSwitchAsDoneAndNamesTheAccountLeftAsync()
    {
        var wrong = new List<string>();
        var answered = new Dictionary<AccountWriteOrder, (object? Body, int AccountsLeft)>();
        foreach (var order in Enum.GetValues<AccountWriteOrder>())
        {
            await using var installation = await SignInModeScene.SignedInInstallationAsync();
            var owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
            await installation.SeedAsync(owner);
            var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);

            // A sign-in or an account create in another request saves an account, and from then on a deleted
            // account's saved Steam login cannot be removed, so a delete that reaches that account fails.
            async Task AccountWriteAsync()
            {
                await installation.SeedAsync(SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false));
                installation.Logins.Storage.FailDelete = true;
            }

            // The switch is held at its first wipe's accounts broadcast, after that wipe saved and before the mode save.
            var hold = DispatchProxy.Create<ISignalRNotificationService, ForceStoppedOwnerHost.HeldNotifications>();
            var held = (ForceStoppedOwnerHost.HeldNotifications)(object)hold;
            if (order == AccountWriteOrder.BetweenTheWipeAndTheModeSave)
                held.Hold(SignalREvents.AccountsChanged);
            if (order == AccountWriteOrder.BeforeTheSwitch)
                await AccountWriteAsync();

            // The person confirmed the count the page showed.
            var confirmedCount = (await installation.Access.AccountIdsAsync()).Count;
            var controller = ActivatorUtilities.CreateInstance<AccessController>(installation.App);
            var request = new DefaultHttpContext
            {
                RequestServices = new ExternalSignInDuringSignInOffSwitchTests.HeldNotificationsServices(installation.App, hold)
            };
            request.Items["Session"] = ownerSession;
            controller.ControllerContext = new ControllerContext { HttpContext = request };
            var switching = controller.SetUpAsync(installation.UnauthenticatedSwitchRequest(confirmedCount));

            if (order == AccountWriteOrder.BetweenTheWipeAndTheModeSave)
            {
                await Task.WhenAny(held.Entered.Task, switching);
                Assert.True(held.Entered.Task.IsCompleted, $"{order}: the switch never reached its wipe's broadcast, so the test proves nothing");
                Assert.True(installation.Access.IsAuthenticationEnabled(), $"{order}: sign-in was already off at the wipe, so the test proves nothing");
                await AccountWriteAsync();
                held.Release();
            }

            ActionResult<AccessSetupResponse>? answer = null;
            var thrown = await Record.ExceptionAsync(async () => answer = await switching);
            var signInOff = !installation.Access.IsAuthenticationEnabled();
            var accountsLeft = (await installation.LeftoverAccountsAsync()).Usernames.Count;
            var answeredDone = thrown is null && answer?.Result is OkObjectResult;
            var reply = thrown is not null
                ? $"threw {thrown.GetType().Name}, which the app answers with 500"
                : $"was answered {(answer?.Result as ObjectResult)?.StatusCode}";

            if (order == AccountWriteOrder.AfterTheSwitch)
                await AccountWriteAsync();

            if (signInOff && !answeredDone)
            {
                wrong.Add($"{order}: sign-in is off, but the switch {reply}, so the page shows the switch failed and skips its reload");
                continue;
            }
            if (!signInOff && answeredDone)
            {
                wrong.Add($"{order}: the switch was answered as done while sign-in is still on");
                continue;
            }
            if (answeredDone)
                answered[order] = (((OkObjectResult)answer!.Result!).Value, accountsLeft);
        }

        Assert.True(
            answered.TryGetValue(AccountWriteOrder.AfterTheSwitch, out var clean) && clean.AccountsLeft == 0,
            "the switch with no account write during it did not finish cleanly, so there is no clean answer to compare with: " + string.Join("; ", wrong));
        Assert.True(
            answered.TryGetValue(AccountWriteOrder.BetweenTheWipeAndTheModeSave, out var between) && between.AccountsLeft > 0,
            "the account write between the wipe and the mode save was not answered as done with an account left, so the key check below never ran: " + string.Join("; ", wrong));
        var cleanKeys = RotationKeptAccountsNoticeTests.TranslatedKeysIn(clean.Body).ToHashSet(StringComparer.Ordinal);
        foreach (var (order, (body, accountsLeft)) in answered.Where(entry => entry.Value.AccountsLeft > 0))
        {
            if (!RotationKeptAccountsNoticeTests.TranslatedKeysIn(body).Any(key => !cleanKeys.Contains(key)))
                wrong.Add($"{order}: {accountsLeft} account(s) remain with sign-in off, and the answer "
                    + JsonSerializer.Serialize(body, JsonSerializerOptions.Web) + " carries no translated key a clean switch lacks");
        }

        Assert.True(wrong.Count == 0, "an account write landing while the owner turns sign-in off: " + string.Join("; ", wrong));
    }
}
