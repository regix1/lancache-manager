using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The switch to sign-in off deletes every account and ends every session, then saves the mode, then deletes any
/// account written in between and ends the sessions again. When the first session delete is refused, the answer
/// says the sessions were kept. That notice must match what is left once the switch answers, in every order of an
/// account write against the switch: a later session clear that ends every session leaves no session to keep.
/// The switch is held at its first wipe's accounts broadcast, after that wipe's session clear, so the account
/// write can land between the wipe and the mode save.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SignInOffSwitchSessionsKeptNoticeTests
{
    private const string SessionsKeptKey = "management.access.sessionsKept";

    private enum AccountWrite
    {
        BeforeTheSwitch,
        BetweenTheWipeAndTheModeSave
    }

    private static readonly TimeSpan HoldWindow = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheSwitchSaysSessionsWereKeptOnlyWhenASessionIsLeftAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<AccountWrite>())
        {
            await using var installation = await SignInModeScene.SignedInInstallationAsync();
            var (_, ownerSession) = await KeySaveFailureKeepsGameLoginsTests.OwnerSessionAsync(installation);

            async Task WriteMemberAsync()
            {
                var member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
                await installation.SeedAsync(member);
                await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), member);
            }

            if (order == AccountWrite.BeforeTheSwitch)
                await WriteMemberAsync();

            // From here the database refuses to delete a session row, so the first wipe's session clear fails.
            await TestDatabase.RefuseDeletesAsync(installation.Database.Factory, "UserSessions");
            var hold = DispatchProxy.Create<ISignalRNotificationService, ForceStoppedOwnerHost.HeldNotifications>();
            var held = (ForceStoppedOwnerHost.HeldNotifications)(object)hold;
            if (order == AccountWrite.BetweenTheWipeAndTheModeSave)
                held.Hold(SignalREvents.AccountsChanged);
            var controller = installation.Controller<AccessController>(ownerSession);
            controller.ControllerContext.HttpContext.RequestServices =
                new ExternalSignInDuringSignInOffSwitchTests.HeldNotificationsServices(installation.App, hold);
            var count = (await installation.Access.AccountIdsAsync()).Count;

            var switching = controller.SetUpAsync(installation.UnauthenticatedSwitchRequest(count));
            if (order == AccountWrite.BetweenTheWipeAndTheModeSave)
            {
                await held.Entered.Task.WaitAsync(HoldWindow);
                // The session delete goes through again, and a sign-in saves its account before the mode save.
                await using (var context = await installation.Database.Factory.CreateDbContextAsync())
                {
                    await context.Database.ExecuteSqlRawAsync("""DROP TRIGGER refuse_row_delete ON "UserSessions";""");
                }
                await WriteMemberAsync();
                held.Release();
            }
            var answer = (await switching).Result;

            if (answer is not OkObjectResult { Value: AccessSetupResponse response })
            {
                wrong.Add($"{order}: the confirmed switch was answered {(answer as ObjectResult)?.StatusCode}");
                continue;
            }
            bool sessionsLeft;
            await using (var read = await installation.Database.Factory.CreateDbContextAsync())
            {
                sessionsLeft = await read.UserSessions.AnyAsync();
            }
            var saysKept = response.StageKey == SessionsKeptKey;
            if (saysKept != sessionsLeft)
            {
                wrong.Add(saysKept
                    ? $"{order}: the switch says people who signed in before can stay signed in, while no session is left"
                    : $"{order}: a session is still live, and the switch does not say the sessions were kept");
            }
        }

        Assert.True(wrong.Count == 0, "the switch to sign-in off after a refused session clear: " + string.Join("; ", wrong));
    }
}
