using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed class XboxDaemonOnlyRefreshIgnoresManagerLogoutTests
{
    private const string ApprovedTokenBody = """{"access_token":"access-token","refresh_token":"shared-refresh"}""";
    private const string OneGameAnswer = """
        {"apps":[{"appId":"9NBLGGH4R311","name":"Halo Infinite","cdnHost":"assets1.xboxlive.com","chunkBaseUrl":"",
        "filePathFragments":["/filestreamingservice/files/11111111-2222-3333-4444-555555555555"]}],"failedApps":0}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagerLogoutDuringNamingCancelsOnlyARefreshUsingManagerLoginAsync(bool withManagerLogin)
    {
        using DaemonClientConnectionLifecycleTests.ScriptedDaemon daemon = new(_ =>
            new DaemonClientConnectionLifecycleTests.Reply(true, Result: JsonSerializer.Deserialize<JsonElement>(OneGameAnswer)));
        DaemonSession session = new()
        {
            Id = "xbox-catalog",
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.Authenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = daemon.Client
        };
        using XboxScheduledRefreshProgressTests.StubDeviceCodeHandler authHandler = new()
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true
        };
        using StubHttpMessageHandler catalogHandler = new((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse("""{"Products":[]}""")));
        using XboxScheduledRefreshProgressTests.Harness harness = new(
            catalogHandler,
            authHandler,
            createDaemon: mapping => PersistentLoginSessionPinningTests.CreateXboxDaemon(session, mapping));

        if (withManagerLogin)
        {
            using XblRequestSigner signer = XblRequestSigner.CreateNew();
            IntegrationCaller owner = new(Guid.NewGuid(), Guid.NewGuid(), true);
            harness.AuthStorage.SaveAuthData(new XboxAuthData
            {
                OwnerAccountId = owner.AccountId,
                RefreshToken = "original",
                DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
                DisplayName = "Player",
                Xuid = "xuid",
                GamesDiscovered = 1,
                LastAuthenticated = DateTime.UtcNow
            });
            typeof(XboxCatalogMappingService).GetField("_isAuthenticated", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(harness.Service, true);
        }

        Task? logout = null;
        harness.Notifications.OnNotify = eventName =>
        {
            if (eventName == SignalREvents.XboxMappingProgress
                && logout is null
                && harness.Tracker.GetActiveOperations(OperationType.XboxMapping)
                    .Any(op => op.Message == "signalr.xboxMapping.resolving"))
            {
                // LogoutAsync touches no lock held by ReportAsync or the mapping reporter.
                logout = harness.Service.LogoutAsync();
                logout.GetAwaiter().GetResult();
            }
        };

        Exception? error = await Record.ExceptionAsync(() =>
            harness.Service.RefreshNowAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(daemon.Commands.Contains("get-cdn-info"), "the refresh never asked the daemon");
        Assert.NotNull(logout);
        await logout!.WaitAsync(TimeSpan.FromSeconds(5));

        XboxScheduledRefreshProgressTests.ProgressSnapshot terminal = Assert.Single(
            harness.Notifications.XboxLifecycleEvents(),
            snapshot => snapshot.IsTerminal);
        if (withManagerLogin)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.Equal(OperationStatus.Canceled, terminal.Status);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(OperationStatus.Completed, terminal.Status);
            Assert.NotEqual("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);
        }
    }
}
