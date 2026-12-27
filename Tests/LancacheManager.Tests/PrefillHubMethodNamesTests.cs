using System.Net;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// A page calls a hub method by the name it sends over the live connection, which no compiler compares with the
/// method. A page left open over an update goes on using the name it was built with.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class PrefillHubMethodNamesTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task EveryPrefillHubAnswersTheListOfOwnPrefillsByThePagesNameAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using IServiceScope scope = host.Application.Services.CreateScope();
        string cookie = (await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin)).Cookie;

        foreach (string hub in BannedGuestStaysBannedInTheBrowserTests.PrefillHubs(host))
        {
            using SignedInHubSocket socket = await BannedGuestStaysBannedInTheBrowserTests.ConnectAsync(host, hub, cookie);
            await socket.SendFrameAsync(
                "{\"type\":1,\"invocationId\":\"own\",\"target\":\"GetMySessions\",\"arguments\":[]}\u001e", _wait);

            string? answer = await socket.ReadFrameContainingAsync("\"invocationId\":\"own\"", _wait);

            Assert.True(answer?.Contains("\"result\":[]", StringComparison.Ordinal) == true, $"{hub} answered {answer ?? "nothing"}");
        }
    }

    [Fact]
    public void EveryPrefillHubKeepsSharedOptionsAndAllowsTwoParallelCalls()
    {
        using var host = new EndpointAuthorizationHost();
        IServiceProvider services = host.Application.Services;
        HubOptions shared = services.GetRequiredService<IOptions<HubOptions>>().Value;
        HubOptions<DownloadHub> downloads = services.GetRequiredService<IOptions<HubOptions<DownloadHub>>>().Value;
        Assert.Equal(1, downloads.MaximumParallelInvocationsPerClient);

        HubOptions[] prefillOptions =
        [
            services.GetRequiredService<IOptions<HubOptions<SteamDaemonHub>>>().Value,
            services.GetRequiredService<IOptions<HubOptions<EpicPrefillDaemonHub>>>().Value,
            services.GetRequiredService<IOptions<HubOptions<BattleNetDaemonHub>>>().Value,
            services.GetRequiredService<IOptions<HubOptions<RiotDaemonHub>>>().Value,
            services.GetRequiredService<IOptions<HubOptions<XboxPrefillDaemonHub>>>().Value
        ];

        PropertyInfo hubFiltersProperty = typeof(HubOptions).GetProperty(
            "HubFilters", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var sharedFilters = (System.Collections.IList?)hubFiltersProperty.GetValue(shared);
        Assert.NotNull(sharedFilters);
        Assert.NotEmpty(sharedFilters!);

        foreach (HubOptions options in prefillOptions)
        {
            Assert.Equal(2, options.MaximumParallelInvocationsPerClient);
            Assert.Equal(shared.KeepAliveInterval, options.KeepAliveInterval);
            Assert.Equal(shared.ClientTimeoutInterval, options.ClientTimeoutInterval);
            Assert.Equal(shared.HandshakeTimeout, options.HandshakeTimeout);
            Assert.Equal(shared.EnableDetailedErrors, options.EnableDetailedErrors);
            var hubFilters = (System.Collections.IList?)hubFiltersProperty.GetValue(options);
            Assert.NotNull(hubFilters);
            Assert.Equal(sharedFilters!.Count, hubFilters!.Count);
            Assert.Equal(
                sharedFilters.Cast<object>().Select(filter => filter.GetType()),
                hubFilters.Cast<object>().Select(filter => filter.GetType()));
        }
    }

    [Fact]
    public async Task EveryPrefillHubAnswersGetStartWhileOpenSessionIsHeldAsync()
    {
        using var doubles = new PrefillContainerOrchestrationTests();
        Dictionary<PrefillPlatform, RecordingContainerGateway> gateways =
            Enum.GetValues<PrefillPlatform>().ToDictionary(platform => platform, _ => new RecordingContainerGateway());
        using var host = new EndpointAuthorizationHost(testServices: services =>
        {
            services.AddSingleton<SteamDaemonService>(app => (SteamDaemonService)NewDaemon(app, PrefillPlatform.Steam));
            services.AddSingleton<EpicPrefillDaemonService>(app => (EpicPrefillDaemonService)NewDaemon(app, PrefillPlatform.Epic));
            services.AddSingleton<XboxPrefillDaemonService>(app => (XboxPrefillDaemonService)NewDaemon(app, PrefillPlatform.Xbox));
            services.AddSingleton<BattleNetDaemonService>(app => (BattleNetDaemonService)NewDaemon(app, PrefillPlatform.BattleNet));
            services.AddSingleton<RiotDaemonService>(app => (RiotDaemonService)NewDaemon(app, PrefillPlatform.Riot));
        });
        BanSurvivesANewSignInTests.TurnGuestPrefillOn(host);

        using IServiceScope scope = host.Application.Services.CreateScope();
        (string adminCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin);
        (string otherCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin);

        (string hub, PrefillPlatform platform)[] targets =
        [
            ("/hubs/steam-daemon", PrefillPlatform.Steam),
            ("/hubs/epic-prefill-daemon", PrefillPlatform.Epic),
            ("/hubs/battlenet-prefill-daemon", PrefillPlatform.BattleNet),
            ("/hubs/riot-prefill-daemon", PrefillPlatform.Riot),
            ("/hubs/xbox-prefill-daemon", PrefillPlatform.Xbox)
        ];

        foreach ((string hub, PrefillPlatform platform) in targets)
        {
            RecordingContainerGateway gateway = gateways[platform];
            gateway.HoldStartContainer = true;
            if (platform == PrefillPlatform.Steam)
            {
                gateway.HoldImagePull = true;
            }

            using SignedInHubSocket caller = await BannedGuestStaysBannedInTheBrowserTests.ConnectAsync(host, hub, adminCookie);
            using SignedInHubSocket other = await BannedGuestStaysBannedInTheBrowserTests.ConnectAsync(host, hub, otherCookie);

            JsonElement before = await GetStartAsync(caller, "before");
            Assert.Equal(JsonValueKind.Null, before.GetProperty("step").ValueKind);
            Assert.Equal(JsonValueKind.Null, before.GetProperty("session").ValueKind);

            await caller.SendFrameAsync(
                "{\"type\":1,\"invocationId\":\"open\",\"target\":\"OpenSessionAsync\",\"arguments\":[]}\u001e", _wait);

            if (platform == PrefillPlatform.Steam)
            {
                await gateway.ImagePullEntered.Task.WaitAsync(_wait);
                JsonElement downloading = await GetStartAsync(caller, "downloading");
                Assert.Equal("DownloadingImage", downloading.GetProperty("step").GetString());
                Assert.Equal(0, downloading.GetProperty("downloadedBytes").GetInt64());
                Assert.Equal(JsonValueKind.Null, downloading.GetProperty("session").ValueKind);
                gateway.ReleaseImagePull.SetResult();
            }

            await gateway.StartContainerEntered.Task.WaitAsync(_wait);

            JsonElement starting = await GetStartAsync(caller, "starting");
            Assert.Equal("StartingContainer", starting.GetProperty("step").GetString());
            Assert.Equal(JsonValueKind.Null, starting.GetProperty("session").ValueKind);

            JsonElement otherDuring = await GetStartAsync(other, "other-during");
            Assert.Equal(JsonValueKind.Null, otherDuring.GetProperty("step").ValueKind);
            Assert.Equal(JsonValueKind.Null, otherDuring.GetProperty("session").ValueKind);

            gateway.ReleaseStartContainer.SetResult();
            string? openFrame = await caller.ReadFrameContainingAsync("\"invocationId\":\"open\"", _wait);
            Assert.NotNull(openFrame);

            JsonElement after = await GetStartAsync(caller, "after");
            Assert.Equal(JsonValueKind.Null, after.GetProperty("step").ValueKind);
            Assert.Equal(JsonValueKind.Object, after.GetProperty("session").ValueKind);

            JsonElement otherAfter = await GetStartAsync(other, "other-after");
            Assert.Equal(JsonValueKind.Null, otherAfter.GetProperty("step").ValueKind);
            Assert.Equal(JsonValueKind.Null, otherAfter.GetProperty("session").ValueKind);
        }

        // Older pages still create and list sessions through CreateSessionAsync and GetMySessions.
        using (SignedInHubSocket older = await BannedGuestStaysBannedInTheBrowserTests.ConnectAsync(host, "/hubs/steam-daemon", otherCookie))
        {
            await older.SendFrameAsync(
                "{\"type\":1,\"invocationId\":\"legacy-create\",\"target\":\"CreateSessionAsync\",\"arguments\":[]}\u001e", _wait);
            string? createdFrame = await older.ReadFrameContainingAsync("\"invocationId\":\"legacy-create\"", _wait);
            Assert.True(createdFrame?.Contains("\"result\":{", StringComparison.Ordinal) == true, createdFrame ?? "nothing");

            await older.SendFrameAsync(
                "{\"type\":1,\"invocationId\":\"legacy-list\",\"target\":\"GetMySessions\",\"arguments\":[]}\u001e", _wait);
            string? listFrame = await older.ReadFrameContainingAsync("\"invocationId\":\"legacy-list\"", _wait);
            Assert.True(listFrame?.Contains("\"status\":\"Active\"", StringComparison.Ordinal) == true, listFrame ?? "nothing");
        }

        // A guest whose prefill access expired gets null for every field of GetStart.
        Uri appUri = host.Application.Server.BaseAddress;
        CookieContainer guestCookies = new();
        using (HttpClient guestSetup = host.Application.CreateDefaultClient(appUri, new CookieContainerHandler(guestCookies)))
        {
            await EndpointAuthorizationHost.PrimeAntiforgeryAsync(guestSetup);
            await BanSurvivesANewSignInTests.SignInAsync(host, guestSetup, account: null);
        }
        using HttpClient guestClient = host.Application.CreateDefaultClient(appUri, new CookieContainerHandler(guestCookies));
        Guid guestSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(guestClient);
        using (SignedInHubSocket guestSocket = await BannedGuestStaysBannedInTheBrowserTests.ConnectAsync(
            host, "/hubs/steam-daemon", guestCookies.GetCookieHeader(appUri)))
        {
            await using (AppDbContext db = await host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            {
                UserSession row = await db.UserSessions.SingleAsync(entry => entry.Id == guestSessionId);
                row.SteamPrefillExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
                await db.SaveChangesAsync();
            }

            JsonElement expired = await GetStartAsync(guestSocket, "expired-guest");
            Assert.Equal(JsonValueKind.Null, expired.GetProperty("step").ValueKind);
            Assert.Equal(JsonValueKind.Null, expired.GetProperty("downloadedBytes").ValueKind);
            Assert.Equal(JsonValueKind.Null, expired.GetProperty("session").ValueKind);
        }

        PrefillDaemonServiceBase NewDaemon(IServiceProvider app, PrefillPlatform service)
        {
            DaemonDeps deps = doubles.MakeDeps(
                app.GetRequiredService<IDbContextFactory<AppDbContext>>(),
                app.GetRequiredService<PrefillSessionService>(),
                PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true),
                notifications: app.GetRequiredService<ISignalRNotificationService>());
            return PrefillContainerOrchestrationTests.BuildDaemon(
                service, deps with { StateService = app.GetRequiredService<IStateService>() }, gateways[service]);
        }
    }

    private static async Task<JsonElement> GetStartAsync(SignedInHubSocket socket, string invocationId)
    {
        await socket.SendFrameAsync(
            $"{{\"type\":1,\"invocationId\":\"{invocationId}\",\"target\":\"GetStart\",\"arguments\":[]}}\u001e", _wait);
        string? frame = await socket.ReadFrameContainingAsync($"\"invocationId\":\"{invocationId}\"", _wait);
        Assert.True(frame is not null, $"no answer for GetStart ({invocationId})");
        using JsonDocument document = JsonDocument.Parse(frame);
        Assert.True(document.RootElement.TryGetProperty("result", out JsonElement result), frame);
        return result.Clone();
    }
}
