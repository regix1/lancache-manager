using System.Net;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// What belongs to one Epic or Xbox login ends with it. A new API key signs both platforms out, also a login that
/// finishes while the key changes, and a count of games read for one account is never written to the next account's.
/// </summary>
// The key change ends every session, the process-wide shared one included (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class GameLoginDuringAKeyChangeTests
{
    private const string Epic = "Epic";
    private const string Xbox = "Xbox";
    private const string ApprovedToken = """{"access_token":"access-token","refresh_token":"refresh-token"}""";

    /// <summary>The points of a key change at which a person starts or finishes a login.</summary>
    private enum Point
    {
        BeforeTheSignOut,
        /// <summary>Both platforms were signed out and their stored logins are not cleared yet.</summary>
        BeforeTheClear,
        AfterTheChange
    }

    [Theory]
    [InlineData(Epic)]
    [InlineData(Xbox)]
    public async Task ALoginThatFinishesWhileTheKeyChangesIsSignedOutAsync(string store)
    {
        var wrong = new List<string>();
        foreach (Point start in Enum.GetValues<Point>())
        {
            foreach (Point finish in Enum.GetValues<Point>().Where(point => point >= start))
            {
                wrong.AddRange(await SignInAroundAKeyChangeAsync(store, start, finish));
            }
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static async Task<List<string>> SignInAroundAKeyChangeAsync(string store, Point start, Point finish)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserSession session = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        var caller = new IntegrationCaller(session.AccountId, session.Id, true, true);

        // The key change signs Xbox out last, whichever platform the person signs in to.
        var signedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        ((RecordingNotificationProxy)(object)notifications).OnInvoked = (_, args) =>
        {
            if (args[0] as string == SignalREvents.XboxAuthStatusChanged) signedOut.TrySetResult();
        };
        using var processes = new SignedOutProcesses(scene.Database.Factory, notifications: notifications);
        using var epicRig = new EpicSignInMappingTests.Rig();
        using var xboxServers = new XboxScheduledRefreshProgressTests.StubDeviceCodeHandler
        {
            TokenBody = ApprovedToken,
            CompleteHarvest = true,
            HoldFirstAccountCheck = true
        };
        using var catalog = new StubHttpMessageHandler((_, _) => Task.FromResult(StubHttpMessageHandler.JsonResponse("{}")));
        using var xboxHarness = new XboxScheduledRefreshProgressTests.Harness(catalog, xboxServers);
        if (store == Xbox)
        {
            xboxHarness.Notifications.OnNotify = eventName =>
            {
                if (eventName == SignalREvents.XboxAuthStatusChanged) signedOut.TrySetResult();
            };
        }
        EpicMappingService epic = epicRig.Service;
        XboxCatalogMappingService xbox = xboxHarness.Service;
        ApiKeysController page = scene.Controller<ApiKeysController>(
            session,
            processes.Steam,
            epic,
            epicRig.Fixture.Epic,
            store == Xbox ? xbox : processes.Xbox,
            xboxHarness.AuthStorage,
            new AuthenticationHelper(scene.ApiKey, NullLogger<AuthenticationHelper>.Instance));

        Guid attempt = Guid.Empty;
        async Task AtAsync(Point point)
        {
            if (start == point && store == Epic)
            {
                attempt = (await epic.GetAuthorizationUrl(caller)).AttemptId;
            }
            else if (start == point)
            {
                await xbox.StartLoginAsync(caller);
                await xboxServers.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
            }
            if (finish == point && store == Epic)
            {
                try
                {
                    await epic.OnAuthCodeReceivedAsync("code", caller, attempt);
                    await epicRig.MappingEndsAsync();
                }
                catch (Exception ex) when (ex is ConflictException or OperationCanceledException)
                {
                    // The key change ended this attempt, so its code signs nobody in.
                }
            }
            else if (finish == point)
            {
                xboxServers.ReleaseFirstHarvest();
                await OperationRepairTests.WaitForAsync(() => !xbox.GetAuthStatus().LoginInProgress);
            }
        }
        bool SignedIn() => store == Epic ? epic.IsAuthenticated : xbox.IsAuthenticated;
        bool Saved() => store == Epic ? epicRig.Fixture.Epic.HasSavedCredentials() : xboxHarness.AuthStorage.HasSavedCredentials();

        await AtAsync(Point.BeforeTheSignOut);
        if (finish == Point.BeforeTheSignOut)
            Assert.True(SignedIn() && Saved(), $"the {store} login did not finish, so the case proves nothing");
        // The key change clears the Steam login first, so it waits here between the sign-out and the clear.
        Task<IActionResult> change;
        await using (await scene.Logins.Storage.BeginIntegrationReleaseAsync())
        {
            change = Task.Run(() => page.RegenerateApiKeyAsync());
            // A repair may sign out only while it holds the stored logins; then there is no gap and this wait runs out.
            await Task.WhenAny(signedOut.Task, change, Task.Delay(TimeSpan.FromSeconds(10)));
            await AtAsync(Point.BeforeTheClear);
        }
        Assert.IsType<OkObjectResult>(await change.WaitAsync(TimeSpan.FromSeconds(60)));
        await AtAsync(Point.AfterTheChange);

        string when = $"{store}, started {start}, finished {finish}";
        if (start == Point.AfterTheChange)
            return SignedIn() && Saved() ? [] : [$"{when}: a new login after the key change does not work"];
        var wrong = new List<string>();
        if (SignedIn())
            wrong.Add($"{when}: the login goes on in memory after the key change");
        if (Saved())
            wrong.Add($"{when}: the login is still saved after the key change");
        return wrong;
    }

    /// <summary>
    /// A person signs in to Xbox with an account that owns three titles and, while its titles are read, with another
    /// that owns one. The first count can arrive before the second login, before the second count and after it.
    /// </summary>
    [Fact]
    public async Task ALateCountOfAnEarlierXboxAccountIsNotWrittenToTheNextOneAsync()
    {
        var wrong = new List<string>();
        foreach (int firstCountAfter in new[] { 0, 1, 2 })
        {
            using var first = new XboxScheduledRefreshProgressTests.StubDeviceCodeHandler
            {
                TokenBody = ApprovedToken,
                CompleteHarvest = true,
                HoldFirstHarvest = true,
                OwnedProductIds = ["9FIRSTTITLE1", "9FIRSTTITLE2", "9FIRSTTITLE3"]
            };
            using var second = new XboxScheduledRefreshProgressTests.StubDeviceCodeHandler
            {
                TokenBody = ApprovedToken,
                CompleteHarvest = true,
                HoldFirstHarvest = true,
                OwnedProductIds = ["9SECONDTITLE"]
            };
            using var firstAnswers = new HttpMessageInvoker(first, disposeHandler: false);
            using var secondAnswers = new HttpMessageInvoker(second, disposeHandler: false);
            // The requests of a login run in the flow that started it.
            var signsInAsSecond = new AsyncLocal<bool>();
            using var servers = new StubHttpMessageHandler(async (request, cancellationToken) =>
            {
                bool asSecond = signsInAsSecond.Value;
                HttpResponseMessage answer = await (asSecond ? secondAnswers : firstAnswers).SendAsync(request, cancellationToken);
                if (!asSecond || request.RequestUri!.ToString() != XboxAuthConstants.XstsAuthUrl)
                    return answer;
                string body = await answer.Content.ReadAsStringAsync(cancellationToken);
                return StubHttpMessageHandler.JsonResponse(body.Replace("\"xuid\"", "\"second-xuid\"", StringComparison.Ordinal));
            });
            using var catalog = new StubHttpMessageHandler((_, _) => Task.FromResult(StubHttpMessageHandler.JsonResponse("{}")));
            using var harness = new XboxScheduledRefreshProgressTests.Harness(catalog, servers);
            var person = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true, true);
            Task EndedAsync(int mappings) => OperationRepairTests.WaitForAsync(
                () => harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete).Count == mappings);
            string when = firstCountAfter switch
            {
                0 => "the first count came before the second login",
                1 => "the first count came before the second count",
                _ => "the first count came last"
            };
            void Check(int count, string step)
            {
                XboxAuthData stored = harness.AuthStorage.GetAuthData();
                if (stored.Xuid == "second-xuid" && (stored.GamesDiscovered != count || harness.Service.GamesDiscovered != count))
                {
                    wrong.Add($"{when}: {step}, the second account's record says {stored.GamesDiscovered} games and the card "
                        + $"{harness.Service.GamesDiscovered}, not {count}");
                }
            }

            await harness.Service.StartLoginAsync(person);
            await first.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
            if (firstCountAfter == 0)
            {
                first.ReleaseFirstHarvest();
                await EndedAsync(1);
                Assert.Equal(3, harness.AuthStorage.GetAuthData().GamesDiscovered);
            }
            signsInAsSecond.Value = true;
            await harness.Service.StartLoginAsync(person, recover: true);
            await second.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("second-xuid", harness.AuthStorage.GetAuthData().Xuid);
            Check(0, "before its titles were read");
            if (firstCountAfter == 1)
            {
                first.ReleaseFirstHarvest();
                await EndedAsync(1);
                Check(0, "before its titles were read");
            }
            second.ReleaseFirstHarvest();
            await EndedAsync(firstCountAfter == 2 ? 1 : 2);
            Check(1, "after its titles were read");
            if (firstCountAfter == 2)
            {
                first.ReleaseFirstHarvest();
                await EndedAsync(2);
                Check(1, "at the end");
            }
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// The next Epic login is saved before its library is read. When that read fails, its record has no count; the
    /// same account that signs in again keeps the count it had.
    /// </summary>
    [Theory]
    [InlineData("account-a", 1)]
    [InlineData("account-b", 0)]
    public async Task ANewEpicAccountDoesNotTakeOverTheCountOfTheOneBeforeItAsync(string nextAccount, int expected)
    {
        using var rig = new EpicSignInMappingTests.Rig();
        rig.Handler.AccountId = "account-a";
        await rig.SignInAsync();
        await rig.MappingEndsAsync();
        Assert.Equal(1, rig.Fixture.Epic.GetAuthData().GamesDiscovered);

        rig.Handler.AccountId = nextAccount;
        rig.Handler.AssetsStatus = HttpStatusCode.InternalServerError;
        await rig.SignInAsync();
        await rig.MappingEndsAsync();

        EpicAuthData stored = rig.Fixture.Epic.GetAuthData();
        Assert.Equal(nextAccount, stored.AccountId);
        Assert.True(
            stored.GamesDiscovered == expected && rig.Service.GetAuthStatus().GamesDiscovered == expected,
            $"after {nextAccount} signed in and its library could not be read, its record says {stored.GamesDiscovered} games "
                + $"and the card {rig.Service.GetAuthStatus().GamesDiscovered}, not {expected}");
    }
}
