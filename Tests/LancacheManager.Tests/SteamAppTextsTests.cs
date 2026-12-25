using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using SteamKit2;
using SteamKit2.Internal;
using static LancacheManager.Tests.DepotImportTests;

namespace LancacheManager.Tests;

/// <summary>
/// Steam names the hash of every app's text but does not always send the text. A depot scan then downloads the text by
/// its hash, and the depot file lists every app the scan could not read either way, so the next scan asks for it first.
/// </summary>
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class SteamAppTextsTests
{
    // The number is far from every app here, so the lookup of depots without a game never asks for one of them.
    internal const uint Depot = 5101;
    private const string AddressHost = "clientconfig.akamai.steamstatic.com";
    private const string UnreadWarning = "common.notifications.warnings.orphanDepotsNotResolved";

    private static readonly TimeSpan _scanLimit = TimeSpan.FromSeconds(90);

    [Theory]
    [InlineData("main", false)]
    [InlineData("main", true)]
    [InlineData("dlc", false)]
    [InlineData("dlc", true)]
    [InlineData("owner", false)]
    [InlineData("owner", true)]
    [InlineData("orphan", false)]
    [InlineData("orphan", true)]
    public async Task ATextSteamDoesNotSend_IsReadByItsHashAsync(string part, bool signedIn)
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn);
        var steam = new SteamWithTexts();
        string expected;
        switch (part)
        {
            case "main":
                steam.ChangedApps = [100];
                steam.Texts[100] = AppText(100, "Game A", "game", Lists(Depot));
                steam.Unsent.Add(100);
                expected = "app 100 'Game A', download 'Game A'";
                break;
            case "dlc":
                steam.ChangedApps = [300];
                steam.Texts[300] = AppTextWithDlc(300, "Game B", "game", 100);
                steam.Texts[100] = AppText(100, "Game B Extra", "dlc", Lists(Depot));
                steam.Unsent.Add(100);
                expected = "app 100 'Game B Extra', download 'Game B Extra'";
                break;
            case "owner":
                // The owner has a stored name, so the scan asks for it only to learn its type.
                await StoreOwnerAsync(fixture, depotId: 5501, appId: 500, "Game Y");
                steam.ChangedApps = [100];
                steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
                steam.Texts[500] = AppText(500, "Game Y", "game", Lists(5501));
                steam.Unsent.Add(500);
                expected = "app 500 'Game Y', download 'Game Y'";
                break;
            default:
                steam.ChangedApps = [400];
                steam.Texts[Depot - 1] = AppText(Depot - 1, "Game O", "game", Lists(Depot));
                steam.Unsent.Add(Depot - 1);
                expected = $"app {Depot - 1} 'Game O', download 'Game O'";
                break;
        }

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal(expected, await DescribeDepotAsync(fixture));
        AssertCompleted(run);
        await AssertPendingAsync(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAppThatCannotBeRead_IsAskedFirstByTheNextScanAsync(bool signedIn)
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn);
        var steam = new SteamWithTexts { ChangedApps = [100, 110], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game A", "game", Lists(Depot));
        steam.Unsent.Add(100);

        OperationRun first = await ScanAsync(fixture, steam);

        // Steam does not know app 110, so there is nothing to ask for again.
        await AssertPendingAsync(fixture, 100);
        AssertCompleted(first, unreadApps: 1);
        Assert.Equal(101u, fixture.State.GetState().LastPicsChangeNumber);

        var next = new SteamWithTexts { ChangedApps = [60], ChangeNumber = 102 };
        next.Texts[60] = AppText(60, "Game L", "game", Lists(6001));
        next.Texts[100] = steam.Texts[100];
        OperationRun second = await ScanAsync(fixture, next);

        Assert.Equal([100u, 60u], next.Requests[0].Apps);
        AssertCompleted(second);
        await AssertPendingAsync(fixture);
        Assert.Equal("app 100 'Game A', download 'Game A'", await DescribeDepotAsync(fixture));
    }

    [Fact]
    public async Task AnAppThatStaysUnread_WarnsOnlyInTheScanThatFirstMissedItAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [100], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game A", "game", Lists(Depot));
        steam.Texts[110] = AppText(110, "Game C", "game", Lists(5201));
        steam.Unsent.UnionWith([100, 110]);

        AssertCompleted(await ScanAsync(fixture, steam), unreadApps: 1);
        AssertCompleted(await ScanAsync(fixture, steam));
        await AssertPendingAsync(fixture, 100);

        steam.ChangedApps = [110];
        steam.ChangeNumber = 102;
        AssertCompleted(await ScanAsync(fixture, steam), unreadApps: 1);
        await AssertPendingAsync(fixture, 100, 110);
    }

    [Fact]
    public async Task ASavedLogin_AsksForHashesFirst_AndInFullOnlyForWhatTheAddressDoesNotServeAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        uint[] apps = [.. Enumerable.Range(1000, 253).Select(id => (uint)id)];
        uint[] served = apps[..3];
        SteamWithTexts steam = ManyGames(apps);
        steam.Address = (appId, _) => served.Contains(appId) ? HttpStatusCode.OK : HttpStatusCode.NotFound;

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.True(steam.Requests[0].HashesOnly, "The first request asked Steam for the texts themselves");
        Assert.Equal(apps, steam.Requests[0].Apps);
        List<AppRequest> inFull = steam.Requests.Where(request => !request.HashesOnly).ToList();
        Assert.Equal(apps.Except(served), inFull.SelectMany(request => request.Apps));
        Assert.All(inFull, request => Assert.InRange(request.Apps.Length, 1, 200));
        AssertCompleted(run);
        await AssertPendingAsync(fixture);
        Assert.Equal(apps.Length, await CountNamedGamesAsync(fixture));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task AnAddressThatIsDown_EndsALargeScanAndSavesNothingAsync(HttpStatusCode? answer)
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        SteamWithTexts steam = ManyGames([.. Enumerable.Range(1000, 253).Select(id => (uint)id)]);
        // Steam still sends an account a few small texts.
        steam.Unsent.UnionWith(steam.ChangedApps.Skip(3));
        steam.Address = (_, _) => answer;
        byte[] depotFile = await File.ReadAllBytesAsync(fixture.MappingFile);

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal("failed", run.Status);
        Assert.Equal("errors.http.hostUnreachable", run.FailureReason?.StageKey);
        Assert.Equal(AddressHost, run.FailureReason!.Context["host"]);
        Assert.InRange(steam.Downloads, 3 * 200, 3 * steam.ChangedApps.Length);
        Assert.Equal(100u, fixture.State.GetState().LastPicsChangeNumber);
        Assert.Equal(depotFile, await File.ReadAllBytesAsync(fixture.MappingFile));
    }

    [Fact]
    public async Task AnAddressThatIsDown_LeavesTheAppsOfASmallScanForTheNextOneAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        SteamWithTexts steam = ManyGames([1000, 1001, 1002, 1003, 1004]);
        steam.Unsent.UnionWith([1001, 1002, 1003, 1004]);
        steam.Address = (_, _) => null;

        OperationRun run = await ScanAsync(fixture, steam);

        await AssertPendingAsync(fixture, 1001, 1002, 1003, 1004);
        AssertCompleted(run, unreadApps: 4);
        Assert.Equal(101u, fixture.State.GetState().LastPicsChangeNumber);
        Assert.Equal(1, await CountNamedGamesAsync(fixture));
    }

    [Fact]
    public async Task OneFailedDownloadOfOneDlc_IsTriedAgainInTheSameScanAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        var steam = new SteamWithTexts { ChangedApps = [300] };
        steam.Texts[300] = AppTextWithDlc(300, "Game B", "game", 100);
        steam.Texts[100] = AppText(100, "Game B Extra", "dlc", Lists(Depot));
        steam.Unsent.Add(100);
        steam.Address = (appId, attempt) => appId == 100 && attempt == 1 ? null : HttpStatusCode.OK;

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal("app 100 'Game B Extra', download 'Game B Extra'", await DescribeDepotAsync(fixture));
        AssertCompleted(run);
        await AssertPendingAsync(fixture);
    }

    [Fact]
    public async Task AShortOutageOfTheAddress_LeavesNoAppUnreadAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        SteamWithTexts steam = ManyGames([.. Enumerable.Range(1000, 500).Select(id => (uint)id)]);
        steam.Unsent.UnionWith(steam.ChangedApps);
        int downloads = 0;
        steam.Address = (_, _) => Interlocked.Increment(ref downloads) is > 100 and <= 400 ? null : HttpStatusCode.OK;

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal(steam.ChangedApps.Length, await CountNamedGamesAsync(fixture));
        AssertCompleted(run);
        await AssertPendingAsync(fixture);
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("cut")]
    [InlineData("empty")]
    [InlineData("another text")]
    public async Task ADownloadThatIsNotTheText_LeavesTheAppUnreadAsync(string body)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [100] };
        steam.Texts[100] = AppText(100, "Game A", "game", Lists(Depot));
        steam.Unsent.Add(100);
        steam.Body = zipped => body switch
        {
            "damaged" => [.. Enumerable.Repeat((byte)7, zipped.Length)],
            "cut" => zipped[..(zipped.Length / 2)],
            "empty" => [],
            _ => Zip(AppText(100, "Game Z", "game", Lists(Depot)))
        };

        OperationRun run = await ScanAsync(fixture, steam);

        await AssertPendingAsync(fixture, 100);
        AssertCompleted(run, unreadApps: 1);
        Assert.Equal("no app, download ''", await DescribeDepotAsync(fixture));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task AScanWithoutALogin_LogsOnAgainBefore25000AppsAsync(bool signedIn, int logons)
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn);
        var steam = new SteamWithTexts { ChangedApps = [.. Enumerable.Range(100_000, 25_200).Select(id => (uint)id)] };

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal(logons, steam.LogonsAfterApps.Count);
        Assert.All(steam.LogonsAfterApps, apps => Assert.InRange(apps, 20_000, 25_000));
        AssertCompleted(run);
        await AssertPendingAsync(fixture);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("logon")]
    public async Task AScansNewLogonThatTimesOut_IsTriedOnceMoreAsync(string step)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts
        {
            ChangedApps = [.. Enumerable.Range(100_000, 50_200).Select(id => (uint)id)],
            FailLogon = logon => logon == 1 ? TimedOut(step) : null
        };

        OperationRun run = await ScanAsync(fixture, steam);

        AssertCompleted(run);
        // The apps are counted from the logon that worked, so the next new logon comes 25,000 apps after it.
        Assert.Equal([25_000, 25_000, 50_000], steam.LogonsAfterApps);
        Assert.DoesNotContain(fixture.Events.Snapshots, sent => sent.Event == SignalREvents.SteamSessionError);
        await AssertPendingAsync(fixture);
    }

    [Theory]
    [InlineData("connect", 1)]
    [InlineData("logon", 0)]
    public async Task AScansNewLogonThatTimesOutTwice_EndsTheScanAndSavesNothingAsync(string step, int sessionErrors)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts
        {
            ChangedApps = [.. Enumerable.Range(100_000, 25_200).Select(id => (uint)id)],
            FailLogon = _ => TimedOut(step)
        };
        byte[] depotFile = await File.ReadAllBytesAsync(fixture.MappingFile);

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal("failed", run.Status);
        Assert.Equal([25_000, 25_000], steam.LogonsAfterApps);
        Assert.Equal(sessionErrors, fixture.Events.Snapshots.Count(sent => sent.Event == SignalREvents.SteamSessionError));
        Assert.Equal(100u, fixture.State.GetState().LastPicsChangeNumber);
        Assert.Equal(depotFile, await File.ReadAllBytesAsync(fixture.MappingFile));
    }

    [Fact]
    public async Task AScansNewLogonThatSteamRefuses_IsNotTriedAgainAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts
        {
            ChangedApps = [.. Enumerable.Range(100_000, 25_200).Select(id => (uint)id)],
            LogonAnswer = EResult.RateLimitExceeded
        };

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal("failed", run.Status);
        Assert.Equal([25_000], steam.LogonsAfterApps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelDuringAScansNewLogon_EndsTheScanWithoutAnotherTryAsync(bool afterATimeout)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts
        {
            ChangedApps = [.. Enumerable.Range(100_000, 25_200).Select(id => (uint)id)],
            LogonAnswer = null,
            FailLogon = _ =>
            {
                Get<CancellationTokenSource>(fixture.Service, "_currentRebuildCts").CancelAfter(TimeSpan.FromMilliseconds(200));
                return afterATimeout ? TimedOut("logon") : null;
            }
        };

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal("canceled", run.Status);
        Assert.Equal([25_000], steam.LogonsAfterApps);
    }

    [Fact]
    public async Task ThePendingAppsOfAnImportedFile_AreAskedByTheNextScanAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        fixture.Source = """
            {"metadata":{"lastChangeNumber":200,"version":"2.8","lastUpdated":"2026-01-01T00:00:00Z","pendingAppIds":[100]},
             "depotMappings":{"10":{"ownerId":2,"appIds":[2,3],"appNames":["New owner","Shared app"],"discoveredAt":"2026-01-01T00:00:00Z"}}}
            """;
        Assert.True(await fixture.Service.ImportFromGitHubAsync());

        var steam = new SteamWithTexts { ChangeNumber = 201 };
        steam.Texts[100] = AppText(100, "Game A", "game", Lists(Depot));
        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal("app 100 'Game A', download 'Game A'", await DescribeDepotAsync(fixture));
        AssertCompleted(run);
        await AssertPendingAsync(fixture);
    }

    [Fact]
    public async Task TheAppsOfAFailedBatch_AreAskedByTheNextScanAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [100] };
        steam.Texts[100] = AppText(100, "Game A", "game", Lists(Depot));
        steam.FailCallback = callback => callback.Apps.ContainsKey(100) ? new InvalidOperationException("batch failed") : null;

        OperationRun failed = await ScanAsync(fixture, steam);

        Assert.Equal("completed", failed.Status);
        await AssertPendingAsync(fixture, 100);

        steam.FailCallback = null;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 100 'Game A', download 'Game A'", await DescribeDepotAsync(fixture));
    }

    [Fact]
    public async Task AFullScan_AsksForAPendingAppThatSteamsListLeavesOutAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [100], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game A", "game", Lists(Depot));
        steam.Unsent.Add(100);
        await ScanAsync(fixture, steam);

        steam.Address = (_, _) => HttpStatusCode.OK;
        fixture.Source = """{"applist":{"apps":[{"appid":400,"name":"L"}]}}""";
        AssertCompleted(await ScanAsync(fixture, steam, full: true));

        Assert.Equal("app 100 'Game A', download 'Game A'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAppWhoseTokenSteamRefused_CountsAsReadAsync(bool signedIn)
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn);
        var steam = new SteamWithTexts { ChangedApps = [100] };
        // Steam sends only the public part, which often has neither a name nor a type.
        steam.Texts[100] = """ "appinfo" { "appid" "100" "public_only" "1" } """;
        steam.Refused.Add(100);

        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Contains(steam.Requests, request => request.Apps.Contains(100u));
        await AssertPendingAsync(fixture);

        steam.Requests.Clear();
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.DoesNotContain(steam.Requests, request => request.Apps.Contains(100u));
    }

    [Fact]
    public async Task AFullScanWithARefusedToken_KeepsTheStoredDepotOfThatAppAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreOwnerAsync(fixture, Depot, appId: 500, "Game Y");
        fixture.Source = """{"applist":{"apps":[{"appid":400,"name":"L"},{"appid":500,"name":"L"}]}}""";
        var steam = new SteamWithTexts();
        steam.Texts[500] = """ "appinfo" { "appid" "500" "public_only" "1" "common" { "name" "Game Y" "type" "game" } } """;
        steam.Refused.Add(500);

        AssertCompleted(await ScanAsync(fixture, steam, full: true));

        Assert.Contains(steam.Requests, request => request.Apps.Contains(500u));
        Assert.Equal("app 500 'Game Y', download 'Game Y'", await DescribeDepotAsync(fixture));
    }

    [Fact]
    public async Task AToolThatOwnsADepot_GivesItToItsOnlyGameOnceTheToolIsReadAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [100], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot));
        steam.Unsent.Add(500);

        await ScanAsync(fixture, steam);
        Assert.Equal("app 500 '', download ''", await DescribeDepotAsync(fixture));
        await ScanAsync(fixture, steam);
        Assert.Equal("app 500 '', download ''", await DescribeDepotAsync(fixture));

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Fact]
    public async Task AToolThatSeveralGamesShare_KeepsItsDepotWhenOneOfThemChangesAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [100, 200], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[200] = AppText(200, "Game Z", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot));
        steam.Unsent.Add(500);
        await ScanAsync(fixture, steam);

        steam.Address = (_, _) => HttpStatusCode.OK;
        steam.ChangedApps = [100];
        steam.ChangeNumber = 102;
        AssertCompleted(await ScanAsync(fixture, steam));

        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
    }

    [Fact]
    public async Task ADepotOwnerThatWasNotAskedWithoutAConnection_IsKeptWithItsGameAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts();
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Attach(fixture.Service);
        Set(fixture.Service, "_lastChangeNumberSeen", 200u);
        // The owner has a name, so only the look at its type is left for the end of the scan.
        Get<ConcurrentDictionary<uint, string>>(fixture.Service, "_appNames")[500] = "Tool T";
        using var source = new CancellationTokenSource();
        await using MappingOperationReporter reporter = await StartReporterAsync(fixture, source);

        await (Task)Invoke(fixture.Service, "ProcessAppBatchesAsync", new List<uint> { 100 }, reporter.Token)!;
        Set(fixture.Service, "_isLoggedOn", false);
        steam.FailLogon = _ => TimedOut("logon");
        await (Task)Invoke(fixture.Service, "FinalizeAndNotifyAsync", true, reporter.Token)!;

        await AssertPendingAsync(fixture, 500);
        await AssertUndecidedAsync(fixture, (Depot, 500, 100));
        Assert.StartsWith("app 500 ", await DescribeDepotAsync(fixture), StringComparison.Ordinal);
    }

    // The tool and the first game are read. The second game, which lists the depot too, is not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFullScanWithAnUnreadGame_LeavesAStoredDepotWithItsToolAsync(bool nextIsFull)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreOwnerAsync(fixture, Depot, appId: 500, "Tool T");
        await (Task)Invoke(fixture.Service, "LoadDepotMappingsAsync", false, CancellationToken.None)!;
        await NameDownloadAsync(fixture, 500, "Tool T");
        SteamWithTexts steam = ToolWithAnUnreadGame(fixture, unreadGameLists: true);

        await ScanAsync(fixture, steam, full: true);
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture, 200);
        await AssertUndecidedAsync(fixture);

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam, nextIsFull));
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Theory]
    [InlineData(true, "app 500 'Tool T', download 'Tool T'")]
    [InlineData(false, "app 100 'Game X', download 'Game X'")]
    public async Task ANewDepotOfATool_WaitsUntilTheUnreadGameIsReadAsync(bool unreadGameLists, string expected)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = ToolWithAnUnreadGame(fixture, unreadGameLists);

        await ScanAsync(fixture, steam, full: true);
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture, 200);
        await AssertUndecidedAsync(fixture, (Depot, 500, 100));

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal(expected, await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    // An app that never answers holds a new depot back for one scan only.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGameThatStaysUnread_HoldsNoDepotBackForGoodAsync(bool depotAlreadyWaits)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = ToolWithAnUnreadGame(fixture, unreadGameLists: true);
        steam.ChangedApps = [200];
        await ScanAsync(fixture, steam, full: depotAlreadyWaits);
        if (depotAlreadyWaits) await AssertUndecidedAsync(fixture, (Depot, 500, 100));

        await ScanAsync(fixture, steam, full: true);

        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture, 200);
        await AssertUndecidedAsync(fixture);
    }

    // Steam does not answer for the apps the lookup of depot 9001 asks for, in this scan and in the next one.
    [Fact]
    public async Task ALookupThatFailsInEveryScan_HoldsNoDepotBackForGoodAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await SeedDownloadAsync(fixture, 9001);
        var steam = new SteamWithTexts
        {
            ChangedApps = [100],
            FailCallback = callback => callback.UnknownApps.Contains(9000u) ? new InvalidOperationException("lookup failed") : null
        };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot));

        await ScanAsync(fixture, steam);
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture, 8999, 9000, 9001);
        await AssertUndecidedAsync(fixture, (Depot, 500, 100));

        await ScanAsync(fixture, steam);
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture, 8999, 9000, 9001);
        await AssertUndecidedAsync(fixture);
    }

    [Fact]
    public async Task AFullScanWithAnUnrelatedUnreadApp_LeavesADepotWithItsOnlyGameAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreOwnerAsync(fixture, Depot, appId: 100, "Game X");
        await (Task)Invoke(fixture.Service, "LoadDepotMappingsAsync", false, CancellationToken.None)!;
        await NameDownloadAsync(fixture, 100, "Game X");
        SteamWithTexts steam = ToolWithAnUnreadGame(fixture, unreadGameLists: false);

        await ScanAsync(fixture, steam, full: true);

        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture, 200);
        await AssertUndecidedAsync(fixture);
    }

    // The tool is known by name and shares the depot with many games. It and one of these games change together, and
    // neither text comes.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KnownSharedTool_KeepsItsOldDepotAsync(bool toolUnread)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreOwnerAsync(fixture, Depot, appId: 500, "Tool T");
        await NameDownloadAsync(fixture, 500, "Tool T");
        var steam = new SteamWithTexts { ChangedApps = [100, 500], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot));
        steam.Unsent.Add(100);
        if (toolUnread) steam.Unsent.Add(500);
        await ScanAsync(fixture, steam);
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
    }

    // The same tool gets a new depot. The one game that lists it lists the old depot too.
    [Fact]
    public async Task KnownSharedToolWithANewDepot_KeepsItsOldDepotAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreOwnerAsync(fixture, Depot, appId: 500, "Tool T");
        await NameDownloadAsync(fixture, 500, "Tool T");
        var steam = new SteamWithTexts { ChangedApps = [100, 500], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500) + " " + Lists(5102, owner: 500));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot) + " " + Lists(5102));
        steam.Unsent.Add(500);
        await ScanAsync(fixture, steam);
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
    }

    // The published map lists the tool and the game as unread, and the next scan reads both.
    [Fact]
    public async Task ImportedPendingToolAndGame_KeepTheSharedDepotAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        fixture.Source = """
            {"metadata":{"lastChangeNumber":200,"version":"2.8","lastUpdated":"2026-01-01T00:00:00Z","pendingAppIds":[100,500]},
             "depotMappings":{"5101":{"ownerId":500,"appIds":[500,100,200],"appNames":["Tool T","Game X","Game Z"],"discoveredAt":"2026-01-01T00:00:00Z"}}}
            """;
        Assert.True(await fixture.Service.ImportFromGitHubAsync());
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));

        var steam = new SteamWithTexts { ChangeNumber = 201 };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot));
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    // The second scan reads what the first one missed and is canceled while it looks up a depot without a game, after
    // its first save.
    [Theory]
    [InlineData("tool", false, "app 100 'Game X', download 'Game X'")]
    [InlineData("tool", true, "app 100 'Game X', download 'Game X'")]
    [InlineData("game", false, "app 500 'Owner T', download 'Owner T'")]
    [InlineData("game", true, "app 500 'Owner T', download 'Owner T'")]
    public async Task CanceledAfterTheFirstSave_LosesNothingAsync(string ownerType, bool cancel, string expected)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner(ownerType);
        await ScanAsync(fixture, steam);
        Assert.Equal("app 500 '', download ''", await DescribeDepotAsync(fixture));

        await SeedDownloadAsync(fixture, 9001);
        steam.Address = (_, _) => HttpStatusCode.OK;
        if (cancel)
        {
            steam.OnRequest = apps =>
            {
                if (apps.Contains(9000u)) Get<CancellationTokenSource>(fixture.Service, "_currentRebuildCts").Cancel();
            };
            Assert.Equal("canceled", (await ScanAsync(fixture, steam)).Status);
            steam.OnRequest = null;
            steam.Requests.Clear();
        }

        await ScanAsync(fixture, steam);
        Assert.Equal(expected, await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    // The second scan gives the depot to the game. It stops when the import fails, right after the import, or when the
    // depot file cannot be written at the end; the app then starts again.
    [Theory]
    [InlineData("import fails", "failed")]
    [InlineData("canceled after the import", "canceled")]
    [InlineData("last write fails", "failed")]
    public async Task AScanThatStopsLate_KeepsItsListsForTheNextOneAsync(string stop, string status)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        await ScanAsync(fixture, steam);
        steam.Address = (_, _) => HttpStatusCode.OK;
        steam.ChangeNumber = 102;
        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        if (stop == "import fails")
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"SteamDepotMappings\" ADD CONSTRAINT reject_owner CHECK (NOT (\"AppId\" = 100 AND \"IsOwner\"))");
        }
        if (stop == "canceled after the import") CancelScanAt(fixture, "signalr.depotMapping.applyingToDownloads");
        if (stop == "last write fails")
        {
            fixture.Events.BeforeSend = (name, content) =>
                fixture.FailPublication |= IsScanStage(name, content, "signalr.depotMapping.applyingToDownloads");
        }

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal(status, run.Status);
        await AssertPendingAsync(fixture, 500);
        await AssertUndecidedAsync(fixture, (Depot, 500, 100));
        Assert.Equal(101u, fixture.State.GetState().LastPicsChangeNumber);

        fixture.Events.BeforeSend = null;
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"SteamDepotMappings\" DROP CONSTRAINT IF EXISTS reject_owner");
        using SteamKit2Service restarted = fixture.Restart();
        // Steam names no change now, so the scan has only the lists to go by.
        steam.ChangedApps = [];
        AssertCompleted(await ScanAsync(fixture, steam, service: restarted));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    // The table never held the depot: the first scan is canceled before its import, and the second one reads the tool only.
    [Fact]
    public async Task AnUndecidedDepotOnlyTheFileHolds_StillGoesToItsGameAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        CancelScanAt(fixture, "signalr.depotMapping.importing");
        Assert.Equal("canceled", (await ScanAsync(fixture, steam)).Status);
        fixture.Events.BeforeSend = null;

        steam.Unsent.Clear();
        steam.Unsent.Add(100);
        await ScanAsync(fixture, steam);

        steam.Unsent.Clear();
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    // Only the lookup of depots without a game finds this game, and it does not run for a depot that has an owner.
    [Fact]
    public async Task AGameFoundForAnUnknownDepot_KeepsItsNameAfterACancelAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [400], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[Depot - 1] = AppText(Depot - 1, "Game O", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot));
        steam.Unsent.Add(500);
        CancelScanAt(fixture, "signalr.depotMapping.importing");
        Assert.Equal("canceled", (await ScanAsync(fixture, steam)).Status);
        fixture.Events.BeforeSend = null;

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal($"app {Depot - 1} 'Game O', download 'Game O'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    // The published map says that several games share the depot. The import is canceled while it names the downloads.
    [Fact]
    public async Task ACanceledGitHubImport_LeavesNoOlderListBesideItsTableAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        object gitHubClients = Get<object>(fixture.Service, "_httpClientFactory");
        await ScanAsync(fixture, steam);
        Set(fixture.Service, "_httpClientFactory", gitHubClients);
        fixture.Source = """
            {"metadata":{"lastChangeNumber":200,"version":"2.8","lastUpdated":"2026-01-01T00:00:00Z"},
             "depotMappings":{"5101":{"ownerId":500,"appIds":[500,100,200],"appNames":["Tool T","Game X","Game Z"],"discoveredAt":"2026-01-01T00:00:00Z"}}}
            """;
        CancelScanAt(fixture, "signalr.depotMapping.applyingToDownloads");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.ImportFromGitHubAsync());
        fixture.Events.BeforeSend = null;

        steam.Address = (_, _) => HttpStatusCode.OK;
        steam.ChangeNumber = 201;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Fact]
    public async Task ADepotFileThatCannotBeReadAtTheEnd_IsNotReplacedByAnEmptyOneAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        await ScanAsync(fixture, steam);

        steam.Address = (_, _) => HttpStatusCode.OK;
        fixture.Events.BeforeSend = (name, content) =>
        {
            if (!IsScanStage(name, content, "signalr.depotMapping.applyingToDownloads")) return;
            File.WriteAllText(fixture.MappingFile, string.Empty);
            fixture.Pics.ClearCache();
        };

        Assert.Equal("failed", (await ScanAsync(fixture, steam)).Status);
        Assert.Equal(0, new FileInfo(fixture.MappingFile).Length);
    }

    [Fact]
    public async Task AToolReadBeforeItsGame_StillGivesTheDepotToTheGameAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        await ScanAsync(fixture, steam);

        steam.Unsent.Clear();
        steam.Unsent.Add(100);
        await ScanAsync(fixture, steam);
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));

        steam.Unsent.Clear();
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Fact]
    public async Task AToolWithAName_GivesItsNewDepotToItsOnlyGameAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreOwnerAsync(fixture, depotId: 5501, appId: 500, "Tool T");
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        await ScanAsync(fixture, steam);
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Fact]
    public async Task AGameThatListsTheDepotLater_LeavesItWithTheToolAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        await ScanAsync(fixture, steam);

        steam.Texts[200] = AppText(200, "Game Z", "game", Lists(Depot, owner: 500));
        steam.ChangedApps = [200];
        steam.ChangeNumber = 102;
        await ScanAsync(fixture, steam);

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    // A full scan starts from nothing, and the game's text does not come in it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUndecidedDepot_StaysOnItsListThroughAFullScanAsync(bool toolIsRead)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        await ScanAsync(fixture, steam);

        fixture.Source = """{"applist":{"apps":[{"appid":100,"name":"L"},{"appid":400,"name":"L"},{"appid":500,"name":"L"}]}}""";
        steam.Unsent.Add(100);
        if (toolIsRead) steam.Unsent.Remove(500);
        await ScanAsync(fixture, steam, full: true);
        if (toolIsRead) Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        else await AssertUndecidedAsync(fixture, (Depot, 500, 100));

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Fact]
    public async Task AFullScanWithAnUnreadTool_IsRepairedByTheNextScanAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        await StoreOwnerAsync(fixture, Depot, appId: 100, "Game X");
        await using (AppDbContext db = fixture.Database.Factory.CreateDbContext())
        {
            db.SteamDepotMappings.Add(new SteamDepotMapping
            {
                DepotId = Depot,
                AppId = 500,
                AppName = "Tool T",
                DiscoveredAt = fixture.PreviousCrawl
            });
            await db.SaveChangesAsync();
        }
        await NameDownloadAsync(fixture, 100, "Game X");
        fixture.Source = """{"applist":{"apps":[{"appid":100,"name":"L"},{"appid":400,"name":"L"},{"appid":500,"name":"L"}]}}""";
        SteamWithTexts steam = GameWithAnUnreadOwner("tool");
        await ScanAsync(fixture, steam, full: true);
        Assert.Equal("app 500 'Tool T', download 'Tool T'", await DescribeDepotAsync(fixture));

        steam.Address = (_, _) => HttpStatusCode.OK;
        AssertCompleted(await ScanAsync(fixture, steam));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        await AssertPendingAsync(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAppOnlyTheOrphanPartMissed_IsKeptForTheNextScanAsync(bool readsOneTheMainPartMissed)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [readsOneTheMainPartMissed ? Depot - 1 : 400] };
        steam.Texts[Depot - 1] = AppText(Depot - 1, "Game P", "game", Lists(5201));
        steam.Texts[Depot - 2] = AppText(Depot - 2, "Game O", "game", Lists(Depot));
        steam.Unsent.UnionWith([Depot - 1, Depot - 2]);
        steam.Address = (appId, attempt) => appId == Depot - 2 || (readsOneTheMainPartMissed && attempt == 1)
            ? HttpStatusCode.NotFound
            : HttpStatusCode.OK;

        OperationRun run = await ScanAsync(fixture, steam);

        await AssertPendingAsync(fixture, Depot - 2);
        AssertCompleted(run, unreadApps: 1);
    }

    [Fact]
    public async Task ACancelBetweenTwoDownloadTries_EndsTheScanAndSavesNothingAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        SteamWithTexts steam = ManyGames([1000]);
        steam.RetryPause = TimeSpan.FromMinutes(10);
        steam.Address = (_, _) =>
        {
            Get<CancellationTokenSource>(fixture.Service, "_currentRebuildCts").CancelAfter(TimeSpan.FromMilliseconds(200));
            return null;
        };
        byte[] depotFile = await File.ReadAllBytesAsync(fixture.MappingFile);

        OperationRun run = await ScanAsync(fixture, steam);

        Assert.Equal("canceled", run.Status);
        Assert.Equal(100u, fixture.State.GetState().LastPicsChangeNumber);
        Assert.Equal(depotFile, await File.ReadAllBytesAsync(fixture.MappingFile));
    }

    /// <summary>The depots of an app text, with the app Steam names as their owner when that is another app.</summary>
    internal static string Lists(uint depotId, uint? owner = null) =>
        owner is null ? $"\"{depotId}\" {{ }}" : $"\"{depotId}\" {{ \"depotfromapp\" \"{owner}\" }}";

    /// <summary>Game 100 changed and is the only game that lists the depot of app 500, whose text does not come.</summary>
    private static SteamWithTexts GameWithAnUnreadOwner(string ownerType)
    {
        var steam = new SteamWithTexts { ChangedApps = [100], Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = AppText(500, ownerType == "tool" ? "Tool T" : "Owner T", ownerType, Lists(Depot));
        steam.Unsent.Add(500);
        return steam;
    }

    /// <summary>
    /// A full scan reads tool 500, which lends the depot, and game 100, which lists it. The text of game 200 does not come.
    /// </summary>
    private static SteamWithTexts ToolWithAnUnreadGame(Fixture fixture, bool unreadGameLists)
    {
        fixture.Source = """{"applist":{"apps":[{"appid":100,"name":"L"},{"appid":200,"name":"L"},{"appid":400,"name":"L"},{"appid":500,"name":"L"}]}}""";
        var steam = new SteamWithTexts { Address = (_, _) => HttpStatusCode.NotFound };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[200] = AppText(200, "Game Z", "game", unreadGameLists ? Lists(Depot, owner: 500) : Lists(5201));
        steam.Texts[500] = AppText(500, "Tool T", "tool", Lists(Depot));
        steam.Unsent.Add(200);
        return steam;
    }

    private static SteamWithTexts ManyGames(uint[] apps)
    {
        var steam = new SteamWithTexts { ChangedApps = apps };
        foreach (uint appId in apps)
        {
            steam.Texts[appId] = AppText(appId, $"Game {appId}", "game", Lists(appId + 10_000));
        }

        return steam;
    }

    /// <summary>What the service throws when Steam does not answer a connect or a logon within a minute.</summary>
    internal static Exception TimedOut(string step)
    {
        var timeout = new TimeoutException("Steam did not answer");
        return step == "connect"
            ? new ServiceUnavailableException("LANCache Manager could not reach Steam.", timeout)
            {
                StageKey = HttpClientExtensions.HostUnreachableStageKey,
                Context = new Dictionary<string, object?> { ["host"] = "Steam" }
            }
            : timeout;
    }

    internal static void AssertCompleted(OperationRun run, int unreadApps = 0)
    {
        Assert.Equal("completed", run.Status);
        if (unreadApps == 0)
        {
            Assert.Empty(run.Warnings);
            return;
        }

        RunWarning warning = Assert.Single(run.Warnings);
        Assert.Equal(UnreadWarning, warning.StageKey);
        Assert.Equal(unreadApps, warning.Context["count"]);
    }

    internal static bool IsScanStage(string name, JsonElement content, string stageKey) =>
        name == "DepotMappingProgress"
        && content.TryGetProperty("StageKey", out JsonElement stage)
        && stage.GetString() == stageKey;

    private static void CancelScanAt(Fixture fixture, string stageKey) => fixture.Events.BeforeSend = (name, content) =>
    {
        if (IsScanStage(name, content, stageKey)) Get<CancellationTokenSource>(fixture.Service, "_currentRebuildCts").Cancel();
    };

    internal static async Task<OperationRun> ScanAsync(
        Fixture fixture, SteamWithTexts steam, bool full = false, SteamKit2Service? service = null)
    {
        service ??= fixture.Service;
        SteamClient client = steam.Attach(service);

        Guid? operationId = await service.StartRebuildAsync(
            incrementalOnly: !full, new RunNotice(NotificationMode.Manual, RunTrigger.Manual), CancellationToken.None);
        await Get<Task>(service, "_currentBuildTask").WaitAsync(_scanLimit);

        Assert.Null(Get<object?>(client, "connection"));
        Assert.Null(Get<object?>(client, "connectionSetupTask"));
        return Assert.Single(
            Get<UnifiedOperationTracker>(service, "_operationTracker").GetRuns().Runs, run => run.OperationId == operationId);
    }

    internal static async Task<Fixture> CreateFixtureAsync(bool signedIn = false)
    {
        Fixture fixture = await Fixture.CreateAsync();
        await fixture.SeedAsync();
        await SeedDownloadAsync(fixture, Depot);
        // The Steam store knows none of these games, so their names can only come from the scan.
        fixture.StoreAnswer = "{}";
        if (signedIn)
        {
            Get<SteamAuthStorageService>(fixture.State, "_steamAuthStorage").SaveAuthData(new SteamAuthData
            {
                Mode = SteamAuthMode.Authenticated.ToWireString(),
                Username = "steam-user",
                RefreshToken = "steam-token"
            });
        }

        return fixture;
    }

    private static async Task StoreOwnerAsync(Fixture fixture, uint depotId, uint appId, string name)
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

    private static async Task NameDownloadAsync(Fixture fixture, uint appId, string name)
    {
        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        await db.Downloads.Where(row => row.DepotId == Depot).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.SteamAppId, (long)appId)
            .SetProperty(row => row.GameName, name)
            .SetProperty(row => row.GameImageUrl, "https://example.invalid/tool.jpg"));
    }

    /// <summary>The game the table and the download name for the depot, as the Downloads page shows it.</summary>
    internal static async Task<string> DescribeDepotAsync(Fixture fixture)
    {
        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        SteamDepotMapping? owner = await db.SteamDepotMappings.AsNoTracking()
            .SingleOrDefaultAsync(row => row.DepotId == Depot && row.IsOwner);
        Download download = await db.Downloads.AsNoTracking().SingleAsync(row => row.DepotId == Depot);
        Assert.Equal(owner?.AppId, download.SteamAppId);
        return owner is null
            ? $"no app, download '{download.GameName}'"
            : $"app {owner.AppId} '{owner.AppName}', download '{download.GameName}'";
    }

    private static async Task<int> CountNamedGamesAsync(Fixture fixture)
    {
        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        return await db.SteamDepotMappings.CountAsync(row => row.IsOwner && row.AppName == "Game " + row.AppId);
    }

    /// <summary>Checks which apps the depot file keeps for the next scan. Without such an app no depot waits either.</summary>
    internal static async Task AssertPendingAsync(Fixture fixture, params uint[] apps)
    {
        using JsonDocument file = JsonDocument.Parse(await File.ReadAllTextAsync(fixture.MappingFile));
        uint[] kept = file.RootElement.GetProperty("metadata").TryGetProperty("pendingAppIds", out JsonElement pending)
            ? [.. pending.EnumerateArray().Select(app => app.GetUInt32()).Order()]
            : [];
        Assert.Equal(apps, kept);
        if (apps.Length == 0) await AssertUndecidedAsync(fixture);
    }

    /// <summary>Checks for which depots the depot file keeps the owner and the only game, to decide between them later.</summary>
    private static async Task AssertUndecidedAsync(Fixture fixture, params (uint Depot, uint Owner, uint Game)[] depots)
    {
        using JsonDocument file = JsonDocument.Parse(await File.ReadAllTextAsync(fixture.MappingFile));
        (uint, uint, uint)[] kept = file.RootElement.GetProperty("metadata").TryGetProperty("undecidedDepots", out JsonElement undecided)
            ? [.. undecided.EnumerateArray().Select(depot => (
                depot.GetProperty("depotId").GetUInt32(),
                depot.GetProperty("ownerAppId").GetUInt32(),
                depot.GetProperty("gameAppId").GetUInt32()))]
            : [];
        Assert.Equal(depots, kept);
    }

    private static byte[] Zip(string text)
    {
        var zipped = new MemoryStream();
        using (var zip = new GZipStream(zipped, CompressionLevel.Fastest))
        {
            zip.Write(Encoding.UTF8.GetBytes(text + "\0"));
        }

        return zipped.ToArray();
    }

    internal sealed record AppRequest(uint[] Apps, bool HashesOnly);

    /// <summary>
    /// Steam with the texts it holds and the address it serves them at by their hash. It answers app requests and logons;
    /// every other message goes to the scripted Steam the other scan tests use.
    /// </summary>
    internal sealed class SteamWithTexts : IDebugNetworkListener
    {
        private readonly ConcurrentDictionary<uint, int> _downloads = new();
        private SteamKit2Service _service = null!;
        private SteamClient _client = null!;
        private CallbackManager _callbacks = null!;
        private ScriptedPicsListener _scripted = null!;
        private int _appsAsked;

        /// <summary>The text of every app Steam knows.</summary>
        public Dictionary<uint, string> Texts { get; } = new()
        {
            // A full scan that finds no depot at all leaves nothing the next scan could build on.
            [400] = AppText(400, "Game W", "game", Lists(5401))
        };

        /// <summary>Apps a full answer names with their hash but without their text.</summary>
        public HashSet<uint> Unsent { get; } = [];
        public HashSet<uint> Refused { get; } = [];
        public uint[] ChangedApps { get; set; } = [];
        public uint ChangeNumber { get; set; } = 101;
        /// <summary>Changes the answer to a question for changes before it goes out.</summary>
        public Action<CMsgClientPICSChangesSinceResponse>? OnChanges { get; set; }
        public Func<SteamApps.PICSProductInfoCallback, Exception?>? FailCallback { get; set; }

        /// <summary>
        /// What the address answers for an app and how often it was asked for it; null when it cannot be reached.
        /// </summary>
        public Func<uint, int, HttpStatusCode?> Address { get; set; } = (_, _) => HttpStatusCode.OK;
        public Func<byte[], byte[]> Body { get; set; } = zipped => zipped;
        public TimeSpan RetryPause { get; set; } = TimeSpan.FromMilliseconds(20);
        public Action<uint[]>? OnRequest { get; set; }

        /// <summary>What Steam answers a new logon; null when it does not answer.</summary>
        public EResult? LogonAnswer { get; set; } = EResult.OK;
        /// <summary>How the wait for a new logon ends instead, by the number of that logon.</summary>
        public Func<int, Exception?>? FailLogon { get; set; }

        public List<AppRequest> Requests { get; } = [];
        /// <summary>For each new logon, the number of apps asked for before it.</summary>
        public List<int> LogonsAfterApps { get; } = [];
        public int Downloads => _downloads.Values.Sum();

        public SteamClient Attach(SteamKit2Service service)
        {
            _service = service;
            (_client, _scripted) = AttachScriptedSteam(service);
            _callbacks = Get<CallbackManager>(service, "_manager");
            _scripted.ChangedApps = ChangedApps;
            _scripted.CurrentChangeNumber = ChangeNumber;
            _scripted.OnChanges = OnChanges;
            _scripted.FailCallback = FailCallback;
            _client.DebugNetworkListener = this;
            _downloads.Clear();
            _appsAsked = 0;
            if (service.IsSteamAuthenticated)
            {
                typeof(CMClient).GetProperty(nameof(CMClient.SteamID))!
                    .SetValue(_client, new SteamID(1, EUniverse.Public, EAccountType.Individual));
            }

            Set(service, "_httpClientFactory", new SingleHandlerHttpClients(new StubHttpMessageHandler(AnswerDownloadAsync)));
            typeof(SteamKit2Service).GetField("_textRetryPause", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(service, RetryPause);
            return _client;
        }

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] bytes)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] bytes)
        {
            switch (msgType)
            {
                case EMsg.ClientLogon:
                    AnswerLogon();
                    break;
                case EMsg.ClientPICSProductInfoRequest:
                    AnswerApps(new ClientMsgProtobuf<CMsgClientPICSProductInfoRequest>(new PacketClientMsgProtobuf(msgType, bytes)));
                    break;
                default:
                    _scripted.OnOutgoingNetworkMessage(msgType, bytes);
                    break;
            }
        }

        /// <summary>
        /// The client counts as connected although it has no connection, so a new logon sends only its message. The
        /// service's own callback loop does not run here, so the answer is handed to the service at once.
        /// </summary>
        private void AnswerLogon()
        {
            LogonsAfterApps.Add(_appsAsked);
            if (FailLogon?.Invoke(LogonsAfterApps.Count) is { } failure)
            {
                Get<TaskCompletionSource>(_service, "_loggedOnTcs").TrySetException(failure);
                return;
            }

            if (LogonAnswer is not { } result) return;

            var answer = new ClientMsgProtobuf<CMsgClientLogonResponse>(EMsg.ClientLogOnResponse);
            answer.Body.eresult = (int)result;
            _client.GetHandler<SteamUser>()!.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientLogOnResponse, answer.Serialize()));
            while (_callbacks.RunCallbacks())
            {
            }
        }

        private void AnswerApps(ClientMsgProtobuf<CMsgClientPICSProductInfoRequest> request)
        {
            uint[] requested = [.. request.Body.apps.Select(app => app.appid)];
            bool hashesOnly = request.Body.meta_data_only;
            OnRequest?.Invoke(requested);
            Requests.Add(new AppRequest(requested, hashesOnly));
            _appsAsked += requested.Length;

            var answer = new CMsgClientPICSProductInfoResponse { meta_data_only = hashesOnly, response_pending = false };
            foreach (uint appId in requested)
            {
                if (!Texts.TryGetValue(appId, out string? text))
                {
                    answer.unknown_appids.Add(appId);
                    continue;
                }

                var app = new CMsgClientPICSProductInfoResponse.AppInfo
                {
                    appid = appId,
                    change_number = ChangeNumber,
                    sha = Hash(text),
                    size = (uint)text.Length + 1,
                    missing_token = Refused.Contains(appId),
                    only_public = Refused.Contains(appId)
                };
                if (!hashesOnly && !Unsent.Contains(appId)) app.buffer = Encoding.UTF8.GetBytes(text + "\0");
                answer.apps.Add(app);
            }

            _scripted.Answer(EMsg.ClientPICSProductInfoResponse, request.SourceJobID, answer);
        }

        private Task<HttpResponseMessage> AnswerDownloadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            uint appId = uint.Parse(request.RequestUri!.Segments[2].TrimEnd('/'));
            string text = Texts[appId];
            Assert.Equal(
                $"https://{AddressHost}/appinfo/{appId}/sha/{Convert.ToHexStringLower(Hash(text))}.txt.gz",
                request.RequestUri.AbsoluteUri);

            HttpStatusCode? answer = Address(appId, _downloads.AddOrUpdate(appId, 1, (_, earlier) => earlier + 1));
            if (answer is null) throw StubHttpMessageHandler.UnreachableException(timeout: false, AddressHost);

            var response = new HttpResponseMessage(answer.Value);
            if (answer == HttpStatusCode.OK) response.Content = new ByteArrayContent(Body(Zip(text)));
            return Task.FromResult(response);
        }

        // Steam names each text by its SHA-1.
#pragma warning disable CA5350
        private static byte[] Hash(string text) => SHA1.HashData(Encoding.UTF8.GetBytes(text));
#pragma warning restore CA5350
    }
}
