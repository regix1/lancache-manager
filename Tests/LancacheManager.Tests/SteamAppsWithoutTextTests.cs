using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using SteamKit2;
using SteamKit2.Internal;
using static LancacheManager.Tests.DepotImportTests;

namespace LancacheManager.Tests;

/// <summary>
/// Steam can answer an app with the size of its text but without the text, and report no error. A depot scan has not
/// read such an app: the next scan asks for it again although Steam reports no newer change for it, no stored name
/// or depot row gives way to the missing text, and the scan does not end as one that read every app.
/// </summary>
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class SteamAppsWithoutTextTests
{
    // The number is far from every app here, so the lookup of depots without a game never asks for one of them.
    private const uint Depot = 5101;
    private const uint StatedSize = 2048;

    private static readonly TimeSpan _scanLimit = TimeSpan.FromSeconds(90);

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AnAppOfTheMainScanWithoutItsText_IsReadByTheNextScanAsync(bool firstScanIsFull, bool restarted)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await SeedDownloadAsync(fixture, Depot);

        ScanEnd first = await ScanAsync(fixture, firstScanIsFull, steam =>
        {
            steam.ChangedApps = [100];
            steam.AppsWithoutText[100] = StatedSize;
        });
        Assert.Contains(100u, first.AskedApps);

        await AssertNextScanReadsAsync(fixture, restarted, 100, "Game A", steam =>
        {
            steam.ChangedApps = [100];
            steam.Apps[100] = AppText(100, "Game A", "game", $$""" "{{Depot}}" { } """);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADlcWithoutItsText_IsReadByTheNextScanAsync(bool restarted)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await SeedDownloadAsync(fixture, Depot);

        // Steam reports only the game as changed; the scan finds the DLC in the game's own text.
        ScanEnd first = await ScanAsync(fixture, full: false, steam =>
        {
            steam.ChangedApps = [300];
            steam.Apps[300] = AppTextWithDlc(300, "Game B", "game", 100);
            steam.AppsWithoutText[100] = StatedSize;
        });
        Assert.Contains(100u, first.AskedApps);

        await AssertNextScanReadsAsync(fixture, restarted, 100, "Game B Extra", steam =>
        {
            steam.ChangedApps = [300];
            steam.Apps[300] = AppTextWithDlc(300, "Game B", "game", 100);
            steam.Apps[100] = AppText(100, "Game B Extra", "dlc", $$""" "{{Depot}}" { } """);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADepotOwnerWithoutItsText_IsReadByTheNextScanAsync(bool restarted)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await SeedDownloadAsync(fixture, Depot);
        // The owner has a stored name, so the scan asks for it only to learn its type.
        await StoreGameAsync(fixture, depotId: 5501, appId: 500, "Game Y");
        string changedGame = AppText(100, "Game X", "game", $$""" "{{Depot}}" { "depotfromapp" "500" } """);

        ScanEnd first = await ScanAsync(fixture, full: false, steam =>
        {
            steam.ChangedApps = [100];
            steam.Apps[100] = changedGame;
            steam.AppsWithoutText[500] = StatedSize;
        });
        Assert.Contains(500u, first.AskedApps);

        await AssertNextScanReadsAsync(fixture, restarted, 500, "Game Y", steam =>
        {
            steam.ChangedApps = [100];
            steam.Apps[100] = changedGame;
            steam.Apps[500] = AppText(500, "Game Y", "game", """ "5501" { } """);
        });
    }

    [Fact]
    public async Task AFullScanThatGetsNoText_KeepsTheStoredNamesAndDepotOwnersAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreGameAsync(fixture, Depot, appId: 500, "Game Y");
        await StoreGameAsync(fixture, depotId: 5201, appId: 200, "Game Z");
        await using (AppDbContext db = fixture.Database.Factory.CreateDbContext())
        {
            db.Downloads.AddRange(
                new Download { DepotId = Depot, SteamAppId = 500, GameName = "Game Y" },
                new Download { DepotId = 5201, SteamAppId = 200, GameName = "Game Z" });
            await db.SaveChangesAsync();
        }

        ScanEnd scan = await ScanAsync(fixture, full: true, steam =>
        {
            // Game X borrows the depot of Game Y.
            steam.Apps[100] = AppText(100, "Game X", "game", $$""" "{{Depot}}" { "depotfromapp" "500" } """);
            steam.AppsWithoutText[200] = StatedSize;
            steam.AppsWithoutText[500] = StatedSize;
        });

        Assert.Contains(200u, scan.AskedApps);
        Assert.Contains(500u, scan.AskedApps);
        Assert.Equal("app 200 'Game Z', download 'Game Z'", await DescribeDepotAsync(fixture, 5201));
        Assert.Equal("app 500 'Game Y', download 'Game Y'", await DescribeDepotAsync(fixture, Depot));
    }

    [Fact]
    public async Task AppsThatHoldNothingAtSteam_DoNotKeepScansFromEndingAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await SeedDownloadAsync(fixture, Depot);

        // Steam states no size for app 110 and lists app 120 as unknown, in every scan.
        static void Script(ScriptedPicsListener steam)
        {
            steam.ChangedApps = [100, 110, 120];
            steam.AppsWithoutText[110] = 0;
        }

        await ScanAsync(fixture, full: false, steam =>
        {
            Script(steam);
            steam.AppsWithoutText[100] = StatedSize;
        });
        void ScriptWithEveryText(ScriptedPicsListener steam)
        {
            Script(steam);
            steam.Apps[100] = AppText(100, "Game A", "game", $$""" "{{Depot}}" { } """);
        }
        await AssertNextScanReadsAsync(fixture, restarted: false, 100, "Game A", ScriptWithEveryText);

        ScanEnd last = await ScanAsync(fixture, full: false, ScriptWithEveryText);
        Assert.True(!last.AskedApps.Intersect([100u, 110u, 120u]).Any(),
            $"Every app with a text was read, and the scan after that still asked Steam for app(s) {string.Join(", ", last.AskedApps)}");
        Assert.True(last.Run.Status == "completed" && last.Run.Warnings.Count == 0,
            $"Every app with a text was read, and the scan after that ended as: {last.Ending}");
        Assert.Equal(101u, fixture.State.GetState().LastPicsChangeNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScanThatLeftAnAppUnread_DoesNotEndAsOneThatReadEveryAppAsync(bool full)
    {
        async Task<ScanEnd> ScanOnceAsync(Action<ScriptedPicsListener> script)
        {
            await using Fixture fixture = await CreateFixtureAsync();
            return await ScanAsync(fixture, full, script);
        }

        ScanEnd readAll = await ScanOnceAsync(steam =>
        {
            steam.ChangedApps = [100];
            steam.Apps[100] = AppText(100, "Game A", "game", $$""" "{{Depot}}" { } """);
        });
        ScanEnd leftOneUnread = await ScanOnceAsync(steam =>
        {
            steam.ChangedApps = [100];
            steam.AppsWithoutText[100] = StatedSize;
        });

        Assert.Equal("completed", readAll.Run.Status);
        Assert.True(readAll.Ending != leftOneUnread.Ending,
            $"Steam gave no text for app 100, and the scan ended exactly as a scan that read every app: {leftOneUnread.Ending}");
    }

    /// <summary>
    /// Runs the scan after the one that got no text for <paramref name="app"/>. Steam has the text now and reports no
    /// change since that scan.
    /// </summary>
    private static async Task AssertNextScanReadsAsync(
        Fixture fixture, bool restarted, uint app, string name, Action<ScriptedPicsListener> script)
    {
        SteamKit2Service? restartedService = restarted ? fixture.Restart() : null;
        try
        {
            ScanEnd scan = await ScanAsync(fixture, full: false, script, restartedService);

            Assert.True(scan.Run.Status == "completed" && scan.Run.Warnings.Count == 0,
                $"Steam had every text for the second scan, and it ended as: {scan.Ending}");
            Assert.True(scan.AskedApps.Contains(app),
                $"Steam gave no text for app {app}, and the next scan did not ask for it again; it asked for " +
                $"{scan.AskedApps.Length} app(s): [{string.Join(", ", scan.AskedApps)}]. " +
                $"Depot {Depot} now reads: {await DescribeDepotAsync(fixture, Depot)}");
            Assert.Equal($"app {app} '{name}', download '{name}'", await DescribeDepotAsync(fixture, Depot));
        }
        finally
        {
            restartedService?.Dispose();
        }
    }

    /// <summary>Runs one depot scan to its end against a Steam that answers as <paramref name="script"/> says.</summary>
    private static async Task<ScanEnd> ScanAsync(
        Fixture fixture, bool full, Action<ScriptedPicsListener> script, SteamKit2Service? restartedService = null)
    {
        SteamKit2Service service = restartedService ?? fixture.Service;
        (SteamClient client, ScriptedPicsListener steam) = AttachScriptedSteam(service);
        // A full scan that finds no depot at all leaves nothing the next scan could build on.
        steam.Apps[400] = AppText(400, "Game W", "game", """ "5401" { } """);
        script(steam);
        client.DebugNetworkListener = new LogonAccepted(client, Get<CallbackManager>(service, "_manager"), steam);
        var askedApps = new ConcurrentQueue<uint>();
        steam.OnAppRequest = requested =>
        {
            foreach (uint appId in requested.Where(id => id < Depot - 2)) askedApps.Enqueue(appId);
        };

        Guid? operationId = await service.StartRebuildAsync(
            incrementalOnly: !full, new RunNotice(NotificationMode.Manual, RunTrigger.Manual), CancellationToken.None);
        await Get<Task>(service, "_currentBuildTask").WaitAsync(_scanLimit);

        OperationRun run = Assert.Single(
            Get<UnifiedOperationTracker>(service, "_operationTracker").GetRuns().Runs, item => item.OperationId == operationId);
        (_, JsonElement sent) = Assert.Single(
            fixture.Events.Snapshots,
            item => item.Event == "DepotMappingComplete" && item.Content.GetProperty("OperationId").GetGuid() == operationId);
        Assert.Null(Get<object?>(client, "connection"));
        Assert.Null(Get<object?>(client, "connectionSetupTask"));
        return new ScanEnd([.. askedApps], run, sent.GetProperty("StageKey").GetString()!);
    }

    private static async Task<Fixture> CreateFixtureAsync()
    {
        Fixture fixture = await Fixture.CreateAsync();
        await fixture.SeedAsync();
        // The Steam store knows none of these games, so their names can only come from the scan.
        fixture.StoreAnswer = "{}";
        // The app list of a full scan.
        fixture.Source = """{"applist":{"apps":[{"appid":100,"name":"L"},{"appid":200,"name":"L"},{"appid":400,"name":"L"}]}}""";
        return fixture;
    }

    private static async Task StoreGameAsync(Fixture fixture, uint depotId, uint appId, string name)
    {
        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        db.SteamDepotMappings.Add(new SteamDepotMapping
        {
            DepotId = depotId,
            AppId = appId,
            AppName = name,
            IsOwner = true,
            DiscoveredAt = fixture.PreviousCrawl
        });
        await db.SaveChangesAsync();
    }

    /// <summary>The game the table and the download name for a depot, as the Downloads page shows it.</summary>
    private static async Task<string> DescribeDepotAsync(Fixture fixture, uint depotId)
    {
        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        SteamDepotMapping? owner = await db.SteamDepotMappings.AsNoTracking()
            .SingleOrDefaultAsync(row => row.DepotId == depotId && row.IsOwner);
        Download download = await db.Downloads.AsNoTracking().SingleAsync(row => row.DepotId == depotId);
        return owner is null
            ? $"no app, download '{download.GameName}'"
            : $"app {owner.AppId} '{owner.AppName}', download '{download.GameName}'";
    }

    private sealed record ScanEnd(uint[] AskedApps, OperationRun Run, string StageKey)
    {
        /// <summary>What the scan's card tells a person.</summary>
        public string Ending =>
            $"status {Run.Status}, stage {StageKey}, error {Run.Error ?? "none"}, " +
            $"failure {Run.FailureReason?.StageKey ?? "none"}, {Run.Warnings.Count} warning(s)";
    }

    /// <summary>
    /// Lets a scan log on again. The client of these tests counts as connected although it has no connection, so a new
    /// logon sends only its message, which this Steam accepts. The service's own callback loop does not run here, so the
    /// acceptance is handed to the service at once.
    /// </summary>
    private sealed class LogonAccepted(SteamClient client, CallbackManager callbacks, IDebugNetworkListener steam)
        : IDebugNetworkListener
    {
        public void OnIncomingNetworkMessage(EMsg msgType, byte[] bytes)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] bytes)
        {
            if (msgType != EMsg.ClientLogon)
            {
                steam.OnOutgoingNetworkMessage(msgType, bytes);
                return;
            }

            var accepted = new ClientMsgProtobuf<CMsgClientLogonResponse>(EMsg.ClientLogOnResponse);
            accepted.Body.eresult = (int)EResult.OK;
            client.GetHandler<SteamUser>()!.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientLogOnResponse, accepted.Serialize()));
            while (callbacks.RunCallbacks())
            {
            }
        }
    }
}
