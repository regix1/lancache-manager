using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// Prefill rules: rows marked as prefill that a rule covers drop out of served, saved, hit ratio
/// and client numbers but stay in Added to cache; with no prefill rule every number counts them.
/// </summary>
public sealed class PrefillTrafficSeparationTests : IDisposable
{
    private const string Device = "10.0.0.1";
    private const string Container = "172.17.0.2";
    private const string OtherContainer = "172.17.0.3";
    // Host mode: the LANCACHE_IP alias the cache logs (production), and the one a daemon moved from.
    private const string HostAlias = "172.16.2.104";
    private const string MovedAlias = "172.16.2.98";
    // Bridge mode: a container's own address, and the gateway of a bridge cache's other network.
    private const string BridgeOwn = "172.21.0.2";
    private const string CacheGateway = "172.22.0.1";
    private static readonly DateTime Start = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlyDictionary<Guid, string> NoMeasured = new Dictionary<Guid, string>();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prefill-rules-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ServiceSharesAddUpToOneHundredWhileAClientIsStatsExcluded()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database,
            Row("steam", Device, 1000, 0),
            Row("steam", "10.0.0.9", 1000, 0),
            Row("epicgames", "10.0.0.2", 1000, 0));
        var excluded = new List<string> { "10.0.0.9" };

        var batch = await BatchDashboardAsync(database, [], statsExcluded: excluded);
        var stats = await StatsDashboardAsync(database, State([], statsExcluded: excluded));

        Assert.InRange(batch.ServiceBreakdown.Sum(item => item.Percentage), 99.9, 100.1);
        Assert.InRange(stats.ServiceBreakdown.Sum(item => item.Percentage), 99.9, 100.1);
    }

    [Fact]
    public async Task WithSeparationOffPrefillRowsCountLikeAnyOther()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("steam", Container, 0, 5000, isPrefill: true));

        foreach (var response in new[]
                 {
                     await BatchDashboardAsync(database, []),
                     await StatsDashboardAsync(database, State([]))
                 })
        {
            Assert.False(response.PrefillSeparated);
            Assert.Equal(6200, response.TotalServed);
            Assert.Equal(1000, response.TotalBandwidthSaved);
            Assert.Equal(5200, response.TotalAddedToCache);
            Assert.Equal(6200, response.Period.TotalServed);
            Assert.Equal(5200, response.Period.AddedToCache);
            Assert.Equal(2, response.Period.Downloads);
            Assert.Equal(2, response.UniqueClients);
        }
    }

    [Fact]
    public async Task WithSeparationOnPrefillRowsLeaveServedAndClientsButStayInAddedToCache()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("steam", Container, 0, 5000, isPrefill: true));

        var batch = await BatchDashboardAsync(database, [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]);
        var stats = await StatsDashboardAsync(database, State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]));
        // The batch reports the ratio as a percentage and the stats endpoint as a fraction.
        Assert.Equal(1000 * 100.0 / 1200, batch.CacheHitRatio, 3);
        Assert.Equal(1000.0 / 1200, stats.CacheHitRatio, 3);

        foreach (var response in new[] { batch, stats })
        {
            Assert.True(response.PrefillSeparated);
            Assert.Equal(1200, response.TotalServed);
            Assert.Equal(1000, response.TotalBandwidthSaved);
            Assert.Equal(5200, response.TotalAddedToCache);
            Assert.Equal(1200, response.Period.TotalServed);
            Assert.Equal(5200, response.Period.AddedToCache);
            Assert.Equal(1, response.Period.Downloads);
            Assert.Equal(1, response.UniqueClients);
            Assert.InRange(response.ServiceBreakdown.Sum(item => item.Percentage), 99.9, 100.1);
        }
    }

    [Fact]
    public async Task TheAddedToCacheSparklineKeepsPrefillBytesWhileServedDropsThem()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("steam", Container, 0, 5000, isPrefill: true));

        var on = Assert.IsType<SparklineDataResponse>(await InvokeSectionAsync(database, "GetSparklineDataAsync",
            [null, null, new List<long>(), new List<string>(),"show", new List<string>(), new List<ClientExclusionRule> { CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide) }, CancellationToken.None]));
        var off = Assert.IsType<SparklineDataResponse>(await InvokeSectionAsync(database, "GetSparklineDataAsync",
            [null, null, new List<long>(), new List<string>(),"show", new List<string>(), new List<ClientExclusionRule>(), CancellationToken.None]));

        Assert.Equal(5200, on.AddedToCache.Data.Sum(), 0);
        Assert.Equal(1200, on.TotalServed.Data.Sum(), 0);
        Assert.Equal(5200, off.AddedToCache.Data.Sum(), 0);
        Assert.Equal(6200, off.TotalServed.Data.Sum(), 0);
    }

    [Fact]
    public async Task WithSeparationOnTheDownloadSectionsLeavePrefillRowsOut()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("epicgames", Container, 0, 5000, isPrefill: true));

        object?[] Totals(bool separate) =>
            [null, null, new List<long>(), new List<string>(),"show",
                separate ? new List<ClientExclusionRule> { CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide) } : new List<ClientExclusionRule>(),
                CancellationToken.None];

        var onTotals = await InvokeSectionAsync(database, "GetDownloadTotalsAsync", Totals(true));
        var offTotals = await InvokeSectionAsync(database, "GetDownloadTotalsAsync", Totals(false));
        Assert.Equal(1, Property<int>(onTotals, "Count"));
        Assert.Equal(2, Property<int>(offTotals, "Count"));

        var onClients = Assert.IsType<List<string>>(await InvokeSectionAsync(database, "GetClientOptionsAsync", Totals(true)));
        var offClients = Assert.IsType<List<string>>(await InvokeSectionAsync(database, "GetClientOptionsAsync", Totals(false)));
        Assert.Equal([Device], onClients);
        Assert.Equal(2, offClients.Count);

        var onServices = (System.Collections.IEnumerable)await InvokeSectionAsync(database, "GetServiceOptionsAsync", Totals(true));
        Assert.DoesNotContain(
            onServices.Cast<object>(),
            option => Property<string>(option, "Service") == "epicgames");
    }

    [Fact]
    public async Task MarkingMarksOnlyRowsFromTheRunsAddressServiceAndWindow()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.PrefillSessions.Add(Session("steam-session", PrefillPlatform.Steam));
            seed.PrefillSessions.Add(Session("xbox-session", PrefillPlatform.Xbox));
            seed.PrefillRuns.Add(Run("steam-session", Start, Start.AddHours(1)));
            seed.PrefillRuns.Add(Run("xbox-session", Start, Start.AddHours(1)));
            seed.Downloads.AddRange(
                Row("steam", Container, 0, 100, start: Start.AddMinutes(10)),
                Row("xboxlive", Container, 0, 100, start: Start.AddMinutes(10)),
                Row("steam", Device, 0, 100, start: Start.AddMinutes(10)),
                Row("epicgames", Container, 0, 100, start: Start.AddMinutes(10)),
                Row("steam", Container, 0, 100, start: Start.AddHours(3)));
            await seed.SaveChangesAsync();
        }

        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        await sessions.MarkPrefillRowsAsync("default", DateTime.UtcNow, null, NoMeasured, CancellationToken.None);

        await using var read = new AppDbContext(database.Options);
        var marked = await read.Downloads
            .Where(d => d.IsPrefill)
            .Select(d => d.Service)
            .OrderBy(service => service)
            .ToListAsync();
        Assert.Equal(["steam", "xboxlive"], marked);
    }

    // With no prefill rule the pass still marks, and the numbers stay as they were; a Stats only
    // rule for Any address saved afterwards leaves the marked run out at once. Host mode: the cache
    // logs the LANCACHE_IP alias; bridge mode: the container's own address.
    [Theory]
    [InlineData(HostAlias)]
    [InlineData(BridgeOwn)]
    public async Task APassWithNoRuleChangesNoNumberAndASavedStatsOnlyRuleLeavesTheMarkedRunOut(string address)
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database, Run("steam-session", Start, Start.AddHours(1), address));
        var prefill = Row("steam", address, 0, 5000, start: Start.AddMinutes(10));
        await SeedAsync(database, Row("steam", Device, 1000, 200), prefill);
        var state = StateTestMethods.CreateStateService(_root);
        var unmarked = await StatsDashboardAsync(database, state);

        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", Start.AddHours(2), null, NoMeasured, CancellationToken.None);
        var marked = await StatsDashboardAsync(database, state);
        var (controller, _) = ExclusionsController(new AppDbContext(database.Options), state);
        await controller.UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest
        {
            Rules = [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Exclude)]
        });
        var ruled = await StatsDashboardAsync(database, state);

        Assert.True(await IsMarkedAsync(database, prefill.Id));
        foreach (var response in new[] { unmarked, marked })
        {
            Assert.Equal(6200, response.TotalServed);
            Assert.Equal(1000, response.TotalBandwidthSaved);
            Assert.Equal(2, response.Period.Downloads);
            Assert.Equal(2, response.UniqueClients);
            Assert.Equal(5200, response.TotalAddedToCache);
        }
        Assert.Equal(1200, ruled.TotalServed);
        Assert.Equal(1000, ruled.TotalBandwidthSaved);
        Assert.Equal(1000.0 / 1200, ruled.CacheHitRatio, 3);
        Assert.Equal(1, ruled.Period.Downloads);
        Assert.Equal(1, ruled.UniqueClients);
        Assert.Equal(5200, ruled.TotalAddedToCache);
    }

    // No marking window: a run that ended before the first rule was saved is marked too.
    [Fact]
    public async Task ARunThatEndedBeforeTheFirstRuleWasSavedIsStillMarked()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database, Run("steam-session", Start.AddDays(-2), Start.AddDays(-2).AddHours(1)));
        var row = Row("steam", Container, 0, 100, start: Start.AddDays(-2).AddMinutes(10));
        await SeedAsync(database, row);
        var state = StateTestMethods.CreateStateService(_root);
        var (controller, _) = ExclusionsController(new AppDbContext(database.Options), state);
        await controller.UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest
        {
            Rules = [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]
        });

        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", DateTime.UtcNow, state.GetPrefillMarkingCursorUtc("default"), NoMeasured, CancellationToken.None);

        Assert.True(await IsMarkedAsync(database, row.Id));
    }

    [Fact]
    public async Task ARunWithNoStoredAddressColumnIsSkippedAndThePassMarksTheRest()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database,
            RunStoring("steam-session", Start, Start.AddHours(1), null),
            Run("steam-session", Start, Start.AddHours(1)));
        var row = Row("steam", Container, 0, 100, start: Start.AddMinutes(10));
        await SeedAsync(database, row);

        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", DateTime.UtcNow, null, NoMeasured, CancellationToken.None);

        Assert.True(await IsMarkedAsync(database, row.Id));
    }

    // A restart builds a new service and passes the cursor the state stored, so a run that ended
    // before it is not read again; an open run is.
    [Fact]
    public async Task ARestartedServicePassedTheStoredCursorDoesNotReadRunsThatEndedBeforeIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database,
            Run("steam-session", Start, Start.AddHours(1)),
            Run("steam-session", Start, null, OtherContainer));
        var state = StateTestMethods.CreateStateService(_root);
        var cursor = await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", Start.AddHours(2), null, NoMeasured, CancellationToken.None);
        state.SetPrefillMarkingCursorUtc("default", cursor!.Value);
        var ended = Row("steam", Container, 0, 100, start: Start.AddMinutes(10));
        var open = Row("steam", OtherContainer, 0, 100, start: Start.AddMinutes(10));
        await SeedAsync(database, ended, open);

        var stored = StateTestMethods.CreateStateService(_root).GetPrefillMarkingCursorUtc("default");
        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", Start.AddHours(3), stored, NoMeasured, CancellationToken.None);

        Assert.Equal(Start.AddHours(2), cursor);
        Assert.Equal(cursor, stored);
        Assert.True(await IsMarkedAsync(database, open.Id));
        Assert.False(await IsMarkedAsync(database, ended.Id));
    }

    // With no stored cursor a catch-up pass marks the open run and every completed run, and
    // returns the ingest start; a pass that did not read to the end of its logs returns none.
    [Fact]
    public async Task ACatchUpPassMarksOpenAndCompletedRunsAndReturnsTheIngestStart()
    {
        await using var database = await TestDatabase.CreateAsync();
        string[] addresses = ["172.17.0.10", "172.17.0.11", "172.17.0.12", "172.17.0.13"];
        await SeedRunsAsync(database,
            Run("steam-session", Start, null, addresses[0]),
            Run("steam-session", Start, Start.AddHours(3), addresses[1]),
            Run("steam-session", Start, Start.AddHours(1), addresses[2]),
            Run("steam-session", Start, Start.AddHours(2), addresses[3]));
        var rows = addresses.Select(address => Row("steam", address, 0, 100, start: Start.AddMinutes(10))).ToArray();
        await SeedAsync(database, rows);
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        var ingest = Start.AddHours(5);

        Assert.Equal(ingest, await sessions.MarkPrefillRowsAsync("default", ingest, null, NoMeasured, CancellationToken.None));
        foreach (var row in rows)
        {
            Assert.True(await IsMarkedAsync(database, row.Id));
        }
        Assert.Null(await sessions.MarkPrefillRowsAsync("default", null, null, NoMeasured, CancellationToken.None));
    }

    // Every pass keeps the part of the large run it got done, the small run that ended after it is marked in the first
    // pass, and the stored position stays at the large run until all of it is marked.
    [Fact]
    public async Task ARunTooLargeForOnePassGetsFurtherInEachAndLeavesTheSmallRunBehindItItsTurn()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database,
            Run("steam-session", Start, Start.AddHours(1)),
            Run("steam-session", Start, Start.AddHours(2), OtherContainer));
        Download small = Row("steam", OtherContainer, 0, 100, start: Start.AddMinutes(10));
        await SeedAsync(database, [.. LargeRunRows(), small]);
        DateTime ingest = Start.AddHours(5);
        DateTime? position = null;
        var marked = new List<int> { 0 };

        while (position != ingest && marked.Count < 8)
        {
            position = await SlowSessions(database).MarkPrefillRowsAsync("default", ingest, position, NoMeasured, CancellationToken.None);

            Assert.True(await IsMarkedAsync(database, small.Id), "the large run kept the small one behind it unmarked");
            await using var read = new AppDbContext(database.Options);
            int now = await read.Downloads.CountAsync(row => row.IsPrefill && row.ClientIp == Container);
            Assert.True(now > marked[^1], $"pass {marked.Count} got no further than {marked[^1]} rows");
            marked.Add(now);
            Assert.Equal(now == LargeRunSize ? ingest : Start.AddHours(1), position);
        }

        Assert.Equal(LargeRunSize, marked[^1]);
    }

    internal const int LargeRunSize = 1200;

    /// <summary>The downloads of one run, more than <see cref="SlowSessions"/> marks in one pass.</summary>
    internal static Download[] LargeRunRows()
        => Enumerable.Range(0, LargeRunSize).Select(_ => Row("steam", Container, 0, 100, start: Start.AddMinutes(10))).ToArray();

    /// <summary>
    /// The marking service of one pass on a slow database. A statement that changes half of a large run's rows or more
    /// never ends, and a pass gets only one statement on that run done. A single row is always changed at once.
    /// </summary>
    internal static PrefillSessionService SlowSessions(TestDatabase database)
    {
        int largeRunStatements = 0;
        var gate = new CleanupCommandGate
        {
            NonQueryStarting = async (command, cancellationToken) =>
            {
                int rows = await RowsChangedByAsync(database, command, cancellationToken);
                if (rows <= 1 || (rows < LargeRunSize / 2 && ++largeRunStatements == 1)) return;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        };
        return new PrefillSessionService(
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(gate).Options),
            NullLogger<PrefillSessionService>.Instance);
    }

    // Runs the statement on a connection of its own and rolls it back.
    private static async Task<int> RowsChangedByAsync(TestDatabase database, DbCommand command, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using NpgsqlTransaction undone = await connection.BeginTransactionAsync(cancellationToken);
        await using NpgsqlCommand copy = ((NpgsqlCommand)command).Clone();
        copy.Connection = connection;
        copy.Transaction = undone;
        return await copy.ExecuteNonQueryAsync(cancellationToken);
    }

    // Host mode, the production shape: two services share the LANCACHE_IP alias and one daemon
    // moved from .98 to .104. Each run marks only its own service's rows on its own address
    // inside its own window; the loopback address is never marked.
    [Fact]
    public async Task HostModeRunsSharingOrMovingAnAliasMarkOnlyTheirOwnServicesRows()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database,
            Run("steam-session", Start, Start.AddMinutes(30), HostAlias),
            Run("xbox-session", Start.AddHours(1), Start.AddHours(1).AddMinutes(30), HostAlias),
            Run("xbox-session", Start.AddHours(2), Start.AddHours(2).AddMinutes(30), MovedAlias));
        var steamInside = Row("steam", HostAlias, 0, 100, start: Start.AddMinutes(10));
        var steamInXboxWindow = Row("steam", HostAlias, 0, 100, start: Start.AddHours(1).AddMinutes(10));
        var xboxInside = Row("xboxlive", HostAlias, 0, 100, start: Start.AddHours(1).AddMinutes(10));
        var xboxInSteamWindow = Row("xboxlive", HostAlias, 0, 100, start: Start.AddMinutes(10));
        var movedInside = Row("xboxlive", MovedAlias, 0, 100, start: Start.AddHours(2).AddMinutes(10));
        var movedBefore = Row("xboxlive", MovedAlias, 0, 100, start: Start.AddHours(1).AddMinutes(10));
        var loopback = Row("steam", "127.0.0.1", 0, 100, start: Start.AddMinutes(10));
        await SeedAsync(database, steamInside, steamInXboxWindow, xboxInside, xboxInSteamWindow, movedInside, movedBefore, loopback);

        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", DateTime.UtcNow, null, NoMeasured, CancellationToken.None);

        foreach (var row in new[] { steamInside, xboxInside, movedInside })
        {
            Assert.True(await IsMarkedAsync(database, row.Id));
        }
        foreach (var row in new[] { steamInXboxWindow, xboxInSteamWindow, movedBefore, loopback })
        {
            Assert.False(await IsMarkedAsync(database, row.Id));
        }
    }

    // Bridge mode, an old run the startup rewrite fixed: its own address and the cache network's
    // gateway mark that service's rows inside the window, and no other service's.
    [Fact]
    public async Task ABridgeRunWithItsOwnAddressAndTheCacheGatewayMarksOnlyItsServicesRows()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database,
            RunStoring("steam-session", Start, Start.AddHours(1), $"[\"{BridgeOwn}\",\"{CacheGateway}\"]"));
        var own = Row("steam", BridgeOwn, 0, 100, start: Start.AddMinutes(10));
        var gateway = Row("steam", CacheGateway, 0, 100, start: Start.AddMinutes(10));
        var otherService = Row("xboxlive", CacheGateway, 0, 100, start: Start.AddMinutes(10));
        await SeedAsync(database, own, gateway, otherService);

        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", DateTime.UtcNow, null, NoMeasured, CancellationToken.None);

        Assert.True(await IsMarkedAsync(database, own.Id));
        Assert.True(await IsMarkedAsync(database, gateway.Id));
        Assert.False(await IsMarkedAsync(database, otherService.Id));
    }

    [Fact]
    public async Task APassMarksOnlyRowsOfItsOwnDatasource()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database, Run("steam-session", Start, Start.AddHours(1)));
        var alpha = Row("steam", Container, 0, 100, start: Start.AddMinutes(10), datasource: "a");
        var beta = Row("steam", Container, 0, 100, start: Start.AddMinutes(10), datasource: "b");
        await SeedAsync(database, alpha, beta);

        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("a", DateTime.UtcNow, null, NoMeasured, CancellationToken.None);

        Assert.True(await IsMarkedAsync(database, alpha.Id));
        Assert.False(await IsMarkedAsync(database, beta.Id));
    }

    // Old bridge runs get the cache network's gateway; a run already on a cache network, a host-mode
    // run, a run with no address column and another service's run are left alone, and a second call
    // changes nothing. The next pass marks the gateway's rows.
    [Fact]
    public async Task AddingRunGatewaysFixesOnlyOldBridgeRunsOfThePlatformOnce()
    {
        await using var database = await TestDatabase.CreateAsync();
        var bridge = Run("steam-session", Start, Start.AddHours(1), BridgeOwn);
        var onCacheNetwork = Run("steam-session", Start, Start.AddHours(1), "172.22.0.7");
        var host = Run("steam-session", Start, Start.AddHours(1), HostAlias);
        var noColumn = RunStoring("steam-session", Start, Start.AddHours(1), null);
        var otherPlatform = Run("xbox-session", Start, Start.AddHours(1), BridgeOwn);
        await SeedRunsAsync(database, bridge, onCacheNetwork, host, noColumn, otherPlatform);
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        List<IPNetwork> bridgeSubnets = [IPNetwork.Parse("172.21.0.0/16"), IPNetwork.Parse("172.22.0.0/16")];
        List<(IPNetwork Subnet, string Gateway)> cacheNetworks = [(IPNetwork.Parse("172.22.0.0/16"), CacheGateway)];

        Assert.Equal(1, await sessions.AddRunGatewaysAsync(PrefillPlatform.Steam, bridgeSubnets, cacheNetworks, CancellationToken.None));
        Assert.Equal(0, await sessions.AddRunGatewaysAsync(PrefillPlatform.Steam, bridgeSubnets, cacheNetworks, CancellationToken.None));

        Assert.Equal($"[\"{BridgeOwn}\",\"{CacheGateway}\"]", await AddressesOfAsync(database, bridge.Id));
        Assert.Equal("[\"172.22.0.7\"]", await AddressesOfAsync(database, onCacheNetwork.Id));
        Assert.Equal($"[\"{HostAlias}\"]", await AddressesOfAsync(database, host.Id));
        Assert.Null(await AddressesOfAsync(database, noColumn.Id));
        Assert.Equal($"[\"{BridgeOwn}\"]", await AddressesOfAsync(database, otherPlatform.Id));

        var gatewayRow = Row("steam", CacheGateway, 0, 100, start: Start.AddMinutes(10));
        await SeedAsync(database, gatewayRow);
        await sessions.MarkPrefillRowsAsync("default", DateTime.UtcNow, null, NoMeasured, CancellationToken.None);
        Assert.True(await IsMarkedAsync(database, gatewayRow.Id));
    }

    // A probing run is saved with no address. Rows ingested before its measured address arrived
    // are marked in the pass that reads the address, over the run's whole window whatever the
    // stored cursor, on its own service only; the commit then stores the address and deletes the
    // hit. Host mode: the LANCACHE_IP alias; bridge mode with a cache on another network: that
    // network's gateway.
    [Theory]
    [InlineData(HostAlias)]
    [InlineData(CacheGateway)]
    public async Task RowsIngestedBeforeTheMeasuredAddressArrivedAreMarkedInThePassThatReadsIt(string logged)
    {
        await using var database = await TestDatabase.CreateAsync();
        var run = RunStoring("steam-session", Start, Start.AddMinutes(5), "[]");
        await SeedRunsAsync(database, run);
        var steam = Row("steam", logged, 0, 100, start: Start.AddMinutes(1));
        var xbox = Row("xboxlive", logged, 0, 100, start: Start.AddMinutes(1));
        await SeedAsync(database, steam, xbox);
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);

        var none = await sessions.ReadMeasuredAddressesAsync("default", CancellationToken.None);
        var cursor = await sessions.MarkPrefillRowsAsync("default", Start.AddMinutes(6), null, none.Addresses, CancellationToken.None);
        Assert.False(await IsMarkedAsync(database, steam.Id));

        await ProbeAsync(database, run.Id, logged, "default");
        var measured = await sessions.ReadMeasuredAddressesAsync("default", CancellationToken.None);
        await sessions.MarkPrefillRowsAsync("default", Start.AddMinutes(7), cursor, measured.Addresses, CancellationToken.None);
        await sessions.CommitMeasuredAddressesAsync(measured, CancellationToken.None);

        Assert.Equal(Start.AddMinutes(6), cursor);
        Assert.Equal(logged, Assert.Single(measured.Addresses).Value);
        Assert.True(await IsMarkedAsync(database, steam.Id));
        Assert.False(await IsMarkedAsync(database, xbox.Id));
        Assert.Equal($"[\"{logged}\"]", await AddressesOfAsync(database, run.Id));
        Assert.Equal(0, await ProbeCountAsync(database));
    }

    // An older daemon image sends no tagged request: its run keeps the addresses it started with and
    // is marked as before. Host mode stores the alias, bridge mode the container's own address.
    [Theory]
    [InlineData(HostAlias)]
    [InlineData(BridgeOwn)]
    public async Task AnOlderDaemonRunWithNoHitKeepsItsAddressesAndIsMarkedAsBefore(string address)
    {
        await using var database = await TestDatabase.CreateAsync();
        var run = Run("steam-session", Start, Start.AddMinutes(5), address);
        await SeedRunsAsync(database, run);
        var row = Row("steam", address, 0, 100, start: Start.AddMinutes(1));
        await SeedAsync(database, row);
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);

        var measured = await sessions.ReadMeasuredAddressesAsync("default", CancellationToken.None);
        await sessions.MarkPrefillRowsAsync("default", Start.AddMinutes(6), null, measured.Addresses, CancellationToken.None);
        await sessions.CommitMeasuredAddressesAsync(measured, CancellationToken.None);

        Assert.True(await IsMarkedAsync(database, row.Id));
        Assert.Equal($"[\"{address}\"]", await AddressesOfAsync(database, run.Id));
    }

    // A hit of another datasource waits for that datasource's pass; a hit whose token matches no run
    // is deleted and changes nothing; a probing run with no hit keeps no address, is never marked
    // and nothing throws.
    [Fact]
    public async Task AnotherDatasourcesHitWaitsAnUnmatchedHitIsDeletedAndARunWithNoHitStaysUnmarked()
    {
        await using var database = await TestDatabase.CreateAsync();
        var unmeasured = RunStoring("steam-session", Start, Start.AddMinutes(5), "[]");
        var otherDatasource = RunStoring("steam-session", Start, Start.AddMinutes(5), "[]");
        await SeedRunsAsync(database, unmeasured, otherDatasource);
        var hostRow = Row("steam", HostAlias, 0, 100, start: Start.AddMinutes(1), datasource: "a");
        var bridgeRow = Row("steam", BridgeOwn, 0, 100, start: Start.AddMinutes(1), datasource: "b");
        await SeedAsync(database, hostRow, bridgeRow);
        await ProbeAsync(database, otherDatasource.Id, BridgeOwn, "b");
        await ProbeAsync(database, Guid.NewGuid(), HostAlias, "a");
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);

        var measured = await sessions.ReadMeasuredAddressesAsync("a", CancellationToken.None);
        await sessions.MarkPrefillRowsAsync("a", Start.AddMinutes(6), null, measured.Addresses, CancellationToken.None);
        await sessions.CommitMeasuredAddressesAsync(measured, CancellationToken.None);

        Assert.Single(measured.Tokens);
        Assert.Empty(measured.Addresses);
        Assert.Equal(1, await ProbeCountAsync(database));
        Assert.Equal("[]", await AddressesOfAsync(database, unmeasured.Id));
        Assert.Equal("[]", await AddressesOfAsync(database, otherDatasource.Id));
        Assert.False(await IsMarkedAsync(database, hostRow.Id));
        Assert.False(await IsMarkedAsync(database, bridgeRow.Id));
    }

    // A marking that fails (here a canceled token on the marking only) is never followed by the
    // commit, so the hit and the stored address stay and the next pass marks, then writes.
    [Theory]
    [InlineData(HostAlias)]
    [InlineData(CacheGateway)]
    public async Task AMarkingThatFailsLeavesTheHitAndTheNextPassMarksThenWrites(string logged)
    {
        await using var database = await TestDatabase.CreateAsync();
        var run = RunStoring("steam-session", Start, Start.AddMinutes(5), "[]");
        await SeedRunsAsync(database, run);
        var row = Row("steam", logged, 0, 100, start: Start.AddMinutes(1));
        await SeedAsync(database, row);
        await ProbeAsync(database, run.Id, logged, "default");
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);

        var first = await sessions.ReadMeasuredAddressesAsync("default", CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sessions.MarkPrefillRowsAsync(
            "default", Start.AddMinutes(6), Start.AddMinutes(6), first.Addresses, new CancellationToken(canceled: true)));
        Assert.Equal("[]", await AddressesOfAsync(database, run.Id));
        Assert.Equal(1, await ProbeCountAsync(database));

        var second = await sessions.ReadMeasuredAddressesAsync("default", CancellationToken.None);
        await sessions.MarkPrefillRowsAsync("default", Start.AddMinutes(7), Start.AddMinutes(6), second.Addresses, CancellationToken.None);
        await sessions.CommitMeasuredAddressesAsync(second, CancellationToken.None);

        Assert.True(await IsMarkedAsync(database, row.Id));
        Assert.Equal($"[\"{logged}\"]", await AddressesOfAsync(database, run.Id));
        Assert.Equal(0, await ProbeCountAsync(database));
    }

    // A hit re-read after a log reprocess finds its address already stored: the read leaves the run
    // out of the unbudgeted marking but keeps its token, and the commit deletes the hit and writes
    // nothing. Host mode alias and bridge mode own address.
    [Theory]
    [InlineData(HostAlias)]
    [InlineData(BridgeOwn)]
    public async Task AHitWhoseAddressIsAlreadyStoredIsDeletedWithoutJoiningTheUnbudgetedMarking(string address)
    {
        await using var database = await TestDatabase.CreateAsync();
        var run = Run("steam-session", Start, Start.AddMinutes(5), address);
        await SeedRunsAsync(database, run);
        await ProbeAsync(database, run.Id, address, "default");
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);

        var measured = await sessions.ReadMeasuredAddressesAsync("default", CancellationToken.None);
        await sessions.CommitMeasuredAddressesAsync(measured, CancellationToken.None);

        Assert.Equal([run.Id], measured.Tokens);
        Assert.Empty(measured.Addresses);
        Assert.Equal(0, await ProbeCountAsync(database));
        Assert.Equal($"[\"{address}\"]", await AddressesOfAsync(database, run.Id));
    }

    // A progress save of the same run between the read and the commit raises its Revision; the
    // commit writes past it without a concurrency failure.
    [Theory]
    [InlineData(HostAlias)]
    [InlineData(CacheGateway)]
    public async Task AProgressSaveBetweenTheReadAndTheCommitNeverMakesTheCommitThrow(string logged)
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database);
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var run = new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = "steam-session",
            DaemonInstanceId = "instance",
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot
            {
                OperationId = runId.ToString(),
                DaemonInstanceId = "instance",
                StartedAt = now,
                UpdatedAt = now,
                State = "running"
            }
        };
        await sessions.CreateRunAsync(run, "manual", CancellationToken.None);
        await ProbeAsync(database, runId, logged, "default");

        var measured = await sessions.ReadMeasuredAddressesAsync("default", CancellationToken.None);
        Assert.True((await sessions.SaveRunAsync(run, run.Snapshot with { Sequence = 1, UpdatedAt = now },
            [], false, CancellationToken.None)).Applied);
        await sessions.CommitMeasuredAddressesAsync(measured, CancellationToken.None);

        Assert.Equal($"[\"{logged}\"]", await AddressesOfAsync(database, runId));
        Assert.Equal(0, await ProbeCountAsync(database));
    }

    [Fact]
    public async Task AMarkingPassThatThrowsRecordsNothingSoTheNextPassReadsEveryRun()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedRunsAsync(database, Run("steam-session", Start, Start.AddHours(1)));
        var ended = Row("steam", Container, 0, 100, start: Start.AddMinutes(10));
        await SeedAsync(database, ended);
        var contexts = new SwitchableDbContextFactory();
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sessions.MarkPrefillRowsAsync("default", Start.AddHours(2), null, NoMeasured, CancellationToken.None));
        contexts.Recover(database.Factory);
        await sessions.MarkPrefillRowsAsync("default", Start.AddHours(3), null, NoMeasured, CancellationToken.None);

        Assert.True(await IsMarkedAsync(database, ended.Id));
    }

    private static async Task<bool> IsMarkedAsync(TestDatabase database, long id)
    {
        await using var read = new AppDbContext(database.Options);
        return await read.Downloads.Where(d => d.Id == id).Select(d => d.IsPrefill).SingleAsync();
    }

    private static async Task<string?> AddressesOfAsync(TestDatabase database, Guid runId)
    {
        await using var read = new AppDbContext(database.Options);
        return await read.PrefillRuns.Where(run => run.Id == runId).Select(run => run.ClientAddressesJson).SingleAsync();
    }

    // A tagged request as the Rust log ingest records it.
    private static async Task ProbeAsync(TestDatabase database, Guid token, string clientIp, string datasource)
    {
        await using var write = new AppDbContext(database.Options);
        write.PrefillAddressProbes.Add(new PrefillAddressProbe { Token = token, ClientIp = clientIp, Datasource = datasource });
        await write.SaveChangesAsync();
    }

    private static async Task<int> ProbeCountAsync(TestDatabase database)
    {
        await using var read = new AppDbContext(database.Options);
        return await read.PrefillAddressProbes.CountAsync();
    }

    [Fact]
    public void TheLiveSnapshotHidesAPrefillAddressOnlyOnItsOwnService()
    {
        var snapshot = new DownloadSpeedSnapshot
        {
            StreamId = "prefill-visibility",
            GameSpeeds =
            [
                new GameSpeedInfo { ClientIp = Container, Service = "steam", BytesPerSecond = 100 },
                new GameSpeedInfo { ClientIp = Container, Service = "epicgames", BytesPerSecond = 40 },
                new GameSpeedInfo { ClientIp = Container, Service = "xboxlive", BytesPerSecond = 20 },
                new GameSpeedInfo { ClientIp = Device, Service = "steam", BytesPerSecond = 10 }
            ]
        };
        List<PrefillClientAddress> live = [new("steam", Container), new("xbox", Container)];

        var during = RustSpeedTrackerService.BuildClientVisibleSnapshot(snapshot, [], "show", live);
        var afterTeardown = RustSpeedTrackerService.BuildClientVisibleSnapshot(snapshot, [], "show", []);

        Assert.Equal(
            [("epicgames", Container), ("steam", Device)],
            during.GameSpeeds.Select(g => (g.Service, g.ClientIp)).OrderBy(pair => pair.Service).ToList());
        Assert.Equal(50, during.TotalBytesPerSecond);
        Assert.Equal(4, afterTeardown.GameSpeeds.Count);
    }

    [Fact]
    public async Task ASavedPrefillSettingComesBackAndTheSaveBroadcastsAfterTheRefresh()
    {
        await using var database = await TestDatabase.CreateAsync();
        var state = StateTestMethods.CreateStateService(_root);
        List<ClientExclusionRule> rules =
        [
            CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Exclude)
        ];
        var (controller, recorder) = ExclusionsController(new AppDbContext(database.Options), state);

        state.SetExcludedClientRules(rules);
        var stored = state.GetExcludedClientRules();
        var result = await controller.UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest { Rules = rules });

        var answer = Assert.IsType<StatsExclusionsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(rules.Select(rule => rule.RuleKey), stored.Select(rule => rule.RuleKey));
        Assert.Equal(rules.Select(rule => rule.RuleKey), answer.Rules.Select(rule => rule.RuleKey));
        Assert.Equal(
            [SignalREvents.DownloadsRefresh, SignalREvents.PrefillTrafficSettingChanged],
            recorder.Events.Select(item => item.EventName));
        Assert.All(recorder.Events, item => Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), item.Method));
    }

    [Fact]
    public async Task ARuleForEveryAddressMustBeAPrefillRuleAndTheTrafficValueMustBeKnown()
    {
        var state = StateTestMethods.CreateStateService(_root);
        state.SetExcludedClientRules([CacheScanGateHarness.PrefillRule("10.0.0.5", ClientExclusionModes.Hide, PrefillPlatform.Steam)]);
        var before = state.GetExcludedClientRules().Select(rule => rule.RuleKey).ToList();
        // The 400 answers before any database work, so no context is needed.
        var (controller, recorder) = ExclusionsController(null!, state);

        foreach (var (rule, reported) in new[]
                 {
                     (new ClientExclusionRule { Ip = "", Mode = ClientExclusionModes.Hide, Traffic = ClientExclusionTraffic.All }, ""),
                     (new ClientExclusionRule { Ip = "10.0.0.6", Mode = ClientExclusionModes.Hide, Traffic = "everything" }, "10.0.0.6")
                 })
        {
            var result = await controller.UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest { Rules = [rule] });

            var body = Assert.IsType<BadRequestObjectResult>(result.Result).Value!;
            Assert.Equal("errors.stats.invalidExclusions", Property<string>(body, "stageKey"));
            Assert.Equal([reported], Property<List<string>>(body, "invalidIps"));
        }

        Assert.Equal(before, state.GetExcludedClientRules().Select(rule => rule.RuleKey));
        Assert.Empty(recorder.Events);
    }

    [Fact]
    public async Task APrefillRuleWithAnAddressOrServicesOrASecondRuleIsRefused()
    {
        var state = StateTestMethods.CreateStateService(_root);
        state.SetExcludedClientRules([new ClientExclusionRule { Ip = "10.0.0.9", Mode = ClientExclusionModes.Exclude }]);
        var before = state.GetExcludedClientRules().Select(rule => rule.RuleKey).ToList();
        // The 400 answers before any database work, so no context is needed.
        var (controller, recorder) = ExclusionsController(null!, state);

        foreach (var rules in new List<ClientExclusionRule>[]
                 {
                     [CacheScanGateHarness.PrefillRule("10.0.0.5", ClientExclusionModes.Hide)],
                     [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide, PrefillPlatform.Steam)],
                     [
                         CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Exclude),
                         CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)
                     ]
                 })
        {
            var result = await controller.UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest { Rules = rules });

            var body = Assert.IsType<BadRequestObjectResult>(result.Result).Value!;
            Assert.Equal("errors.stats.prefillRuleRefused", Property<string>(body, "stageKey"));
        }

        Assert.Equal(before, state.GetExcludedClientRules().Select(rule => rule.RuleKey));
        Assert.Empty(recorder.Events);
    }

    [Theory]
    [InlineData(ClientExclusionModes.Exclude)]
    [InlineData(ClientExclusionModes.Hide)]
    public async Task AnAnyAddressPrefillRuleIsAcceptedAndRemovingItLeavesNone(string mode)
    {
        await using var database = await TestDatabase.CreateAsync();
        var state = StateTestMethods.CreateStateService(_root);
        var (controller, _) = ExclusionsController(new AppDbContext(database.Options), state);
        var rule = CacheScanGateHarness.PrefillRule("", mode);

        var result = await controller.UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest { Rules = [rule] });

        var answer = Assert.IsType<StatsExclusionsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(rule.RuleKey, Assert.Single(state.GetPrefillRules()).RuleKey);
        Assert.Equal(rule.RuleKey, Assert.Single(answer.Rules).RuleKey);

        var cleared = await controller.UpdateExcludedClientsAsync(new UpdateStatsExclusionsRequest
        {
            Rules = [new ClientExclusionRule { Ip = "10.0.0.9", Mode = ClientExclusionModes.Hide }]
        });

        Assert.IsType<StatsExclusionsResponse>(Assert.IsType<OkObjectResult>(cleared.Result).Value);
        Assert.Empty(state.GetPrefillRules());
    }

    [Fact]
    public async Task APrefillRuleForOneServiceHidesOnlyThatServicesPrefillDownloads()
    {
        await using var database = await TestDatabase.CreateAsync();
        var steamPrefill = Row("steam", Container, 0, 5000, isPrefill: true);
        var epicPrefill = Row("epicgames", Container, 0, 3000, isPrefill: true);
        var steamNormal = Row("steam", Device, 1000, 200);
        await SeedAsync(database, steamPrefill, epicPrefill, steamNormal);
        List<ClientExclusionRule> rules = [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide, PrefillPlatform.Steam)];
        var state = State(rules);

        await Assert.ThrowsAsync<NotFoundException>(() => DownloadByIdAsync(database, state, steamPrefill.Id));
        Assert.IsType<OkObjectResult>((await DownloadByIdAsync(database, state, epicPrefill.Id)).Result);
        Assert.IsType<OkObjectResult>((await DownloadByIdAsync(database, state, steamNormal.Id)).Result);

        foreach (var response in new[] { await BatchDashboardAsync(database, rules), await StatsDashboardAsync(database, state) })
        {
            Assert.Equal(4200, response.TotalServed);
            // Added to cache keeps every prefill row under every rule.
            Assert.Equal(8200, response.TotalAddedToCache);
            Assert.Equal(8200, response.Period.AddedToCache);
        }

        var clients = await StatsClientsAsync(database, includeExcluded: false, rules);
        Assert.Equal(3000, Assert.Single(clients, client => client.ClientIp == Container).TotalBytes);
        Assert.Equal(1200, Assert.Single(clients, client => client.ClientIp == Device).TotalBytes);
    }

    [Fact]
    public async Task APrefillRuleForOneAddressHidesOnlyThatClientsPrefillDownloads()
    {
        await using var database = await TestDatabase.CreateAsync();
        var hidden = Row("steam", Container, 0, 5000, isPrefill: true);
        var kept = Row("steam", OtherContainer, 0, 4000, isPrefill: true);
        await SeedAsync(database, hidden, kept, Row("steam", Device, 1000, 200));
        var state = State([CacheScanGateHarness.PrefillRule(Container, ClientExclusionModes.Hide)]);

        await Assert.ThrowsAsync<NotFoundException>(() => DownloadByIdAsync(database, state, hidden.Id));
        Assert.IsType<OkObjectResult>((await DownloadByIdAsync(database, state, kept.Id)).Result);
        Assert.Equal(5200, (await StatsDashboardAsync(database, state)).TotalServed);
    }

    [Fact]
    public async Task APrefillRuleForSteamAndXboxOnOneAddressKeepsThatAddresssOtherRows()
    {
        await using var database = await TestDatabase.CreateAsync();
        var steamPrefill = Row("steam", Container, 0, 5000, isPrefill: true);
        var xboxPrefill = Row("xboxlive", Container, 0, 4000, isPrefill: true);
        var epicPrefill = Row("epicgames", Container, 0, 3000, isPrefill: true);
        var steamOrdinary = Row("steam", Container, 1000, 200);
        await SeedAsync(database, steamPrefill, xboxPrefill, epicPrefill, steamOrdinary);
        await using var context = new AppDbContext(database.Options);

        var kept = await context.Downloads
            .ApplyClientFilters([], [], [CacheScanGateHarness.PrefillRule(Container, ClientExclusionModes.Hide, PrefillPlatform.Steam, PrefillPlatform.Xbox)])
            .Select(d => d.Id)
            .OrderBy(id => id)
            .ToListAsync();

        Assert.Equal(new[] { epicPrefill.Id, steamOrdinary.Id }.Order(), kept);
    }

    [Fact]
    public async Task TheClientFiltersDropEachPartAndTheAddedToCacheArmKeepsPrefillRows()
    {
        await using var database = await TestDatabase.CreateAsync();
        const string hiddenIp = "10.0.0.7";
        const string statsOnlyIp = "10.0.0.8";
        var hidden = Row("steam", hiddenIp, 1000, 200);
        var statsOnly = Row("steam", statsOnlyIp, 1000, 200);
        var prefill = Row("steam", Container, 0, 5000, isPrefill: true);
        var ordinary = Row("steam", Device, 1000, 200);
        await SeedAsync(database, hidden, statsOnly, prefill, ordinary);
        await using var context = new AppDbContext(database.Options);

        var served = await context.Downloads
            .ApplyClientFilters([hiddenIp], [statsOnlyIp], [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)])
            .Select(d => d.Id)
            .ToListAsync();
        var addedToCache = await context.Downloads
            .ApplyClientFilters([], [statsOnlyIp], [])
            .Select(d => d.Id)
            .OrderBy(id => id)
            .ToListAsync();

        Assert.Equal([ordinary.Id], served);
        Assert.Equal(new[] { hidden.Id, prefill.Id, ordinary.Id }.Order(), addedToCache);
    }

    [Fact]
    public void AStoredRuleWithNoTrafficFieldLoadsAsAWholeClientRule()
    {
        WriteState(new AppState { ExcludedClientRules = [new ClientExclusionRule { Ip = "10.0.0.5", Mode = ClientExclusionModes.Hide }] });
        var path = Path.Combine(_root, nameof(IPathResolver.GetStateDirectory), "state.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"Traffic\":\"all\",", "", StringComparison.Ordinal));
        Assert.DoesNotContain("\"Traffic\"", File.ReadAllText(path), StringComparison.Ordinal);

        var state = StateTestMethods.CreateStateService(_root);

        var rule = Assert.Single(state.GetExcludedClientRules());
        Assert.Equal(("10.0.0.5", ClientExclusionTraffic.All), (rule.Ip, rule.Traffic));
        Assert.Equal(["10.0.0.5"], state.GetHiddenClientIps());
        Assert.Empty(state.GetPrefillRules());
    }

    [Fact]
    public async Task AHiddenPrefillRuleLeavesPrefillBytesOutOfTheSpeedHistory()
    {
        await using var database = await TestDatabase.CreateAsync();
        var recent = DateTime.UtcNow.AddMinutes(-10);
        await SeedAsync(database, Row("steam", Device, 1000, 200, start: recent), Row("steam", Container, 0, 5000, isPrefill: true, start: recent));
        var controller = new SpeedsController(null!, database.Factory, State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]), null!);

        var result = await controller.GetSpeedHistoryAsync(60);

        var history = Assert.IsType<SpeedHistorySnapshot>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(1200, history.TotalBytes);
        Assert.Equal(1, history.TotalSessions);
    }

    [Fact]
    public async Task AHiddenPrefillRuleLeavesPrefillRowsOutOfTheListWithEventTags()
    {
        await using var database = await TestDatabase.CreateAsync();
        var device = Row("steam", Device, 1000, 200);
        await SeedAsync(database, device, Row("steam", Container, 0, 5000, isPrefill: true));
        var controller = DownloadsOver(database, State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]));

        var result = await controller.GetWithEventsAsync(startTime: new DateTimeOffset(Start.AddHours(-1)).ToUnixTimeSeconds());

        var rows = Assert.IsType<List<DownloadWithEventTags>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal([device.Id], rows.Select(row => row.Download.Id));
    }

    [Fact]
    public async Task AHiddenPrefillRuleLeavesPrefillRowsOutOfTheRetroList()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("steam", Container, 0, 5000, isPrefill: true));
        var controller = DownloadsOver(database, State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]));

        var result = await controller.GetRetroDownloadsAsync(new RetroDownloadQuery());

        var retro = Assert.IsType<RetroDownloadResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(1, retro.TotalDownloads);
        Assert.Equal(Device, Assert.Single(retro.Items).ClientIp);
    }

    [Fact]
    public async Task AHiddenPrefillRuleLeavesPrefillRowsOutOfAGroupsMemberList()
    {
        await using var database = await TestDatabase.CreateAsync();
        var device = Row("steam", Device, 1000, 200);
        var prefill = Row("steam", Container, 0, 5000, isPrefill: true);
        await SeedAsync(database, device, prefill);
        var controller = DownloadsOver(database, State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]));

        var result = await controller.GetByIdsAsync(new BatchDownloadEventsRequest { DownloadIds = [device.Id, prefill.Id] });

        var rows = Assert.IsType<List<Download>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal([device.Id], rows.Select(row => row.Id));
    }

    [Fact]
    public async Task AHiddenPrefillRuleLeavesPrefillBytesOutOfEventCompareServedButNotMissed()
    {
        await using var database = await TestDatabase.CreateAsync();
        var device = Row("steam", Device, 1000, 200);
        var prefill = Row("steam", Container, 0, 5000, isPrefill: true);
        await SeedAsync(database, device, prefill);
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Events.Add(new Event { Id = 7, Name = "LAN Party", StartTimeUtc = Start, EndTimeUtc = Start.AddHours(1), CreatedAtUtc = Start, ColorIndex = 1 });
            await seed.SaveChangesAsync();
        }
        var service = BatchOver(database);
        CacheScanGateHarness.SetField(service, "_stateRepository", State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]));

        var compare = await service.GetEventCompareAsync([7], CancellationToken.None);

        var series = Assert.Single(compare.Series);
        Assert.Equal(1200, series.Served.Sum() ?? 0, 0);
        Assert.Equal(5200, series.Missed.Sum() ?? 0, 0);
    }

    [Fact]
    public async Task AHiddenPrefillRuleLeavesPrefillBytesOutOfTheServiceStats()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("steam", Container, 0, 5000, isPrefill: true));
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        CacheScanGateHarness.SetField(controller, "_context", new AppDbContext(database.Options));
        CacheScanGateHarness.SetField(controller, "_stateRepository", State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)]));

        ActionResult<List<ServiceStats>> result = await controller.GetServicesAsync(cancellationToken: CancellationToken.None);

        var steam = Assert.Single(Assert.IsType<List<ServiceStats>>(Assert.IsType<OkObjectResult>(result.Result).Value));
        Assert.Equal(1200, steam.TotalBytes);
    }

    [Fact]
    public async Task AnExcludePrefillRuleKeepsTheDownloadsInListsAndTakesThemOutOfStats()
    {
        await using var database = await TestDatabase.CreateAsync();
        var prefill = Row("steam", Container, 0, 5000, isPrefill: true);
        await SeedAsync(database, Row("steam", Device, 1000, 200), prefill);
        var state = State([CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Exclude)]);

        Assert.IsType<OkObjectResult>((await DownloadByIdAsync(database, state, prefill.Id)).Result);
        var stats = await StatsDashboardAsync(database, state);
        Assert.Equal(1200, stats.TotalServed);
        Assert.Equal(5200, stats.TotalAddedToCache);
    }

    [Fact]
    public void ATwoRulePrefillFilterTranslatesToSql()
    {
        using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=localhost;Database=prefill_rule_translation_smoke_test")
                .Options);

        // ToQueryString throws when any part of the filter would need client evaluation.
        var sql = context.Downloads
            .ApplyClientFilters(
            [],
            [],
            [
                CacheScanGateHarness.PrefillRule("10.0.0.5", ClientExclusionModes.Hide, PrefillPlatform.Steam, PrefillPlatform.Xbox),
                CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Exclude)
            ])
            .ToQueryString();

        Assert.Contains("WHERE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AllThreeClientFilterPartsTranslateToSql()
    {
        using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=localhost;Database=client_filters_translation_smoke_test")
                .Options);

        // ToQueryString throws when any part of the filter would need client evaluation.
        var sql = context.Downloads
            .ApplyClientFilters(
                ["10.0.0.7"],
                ["10.0.0.8"],
                [CacheScanGateHarness.PrefillRule("10.0.0.5", ClientExclusionModes.Hide, PrefillPlatform.Steam)])
            .ToQueryString();

        Assert.Contains("WHERE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnUpgradeDropsEveryPrefillRuleAndKeepsAllTrafficRules()
    {
        WriteState(new AppState
        {
            ExcludedClientRules =
            [
                CacheScanGateHarness.PrefillRule("10.0.0.5", ClientExclusionModes.Hide),
                CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Exclude, PrefillPlatform.Steam),
                new ClientExclusionRule { Ip = "10.0.0.9", Mode = ClientExclusionModes.Exclude, Traffic = ClientExclusionTraffic.All }
            ]
        });

        // Each service reads the file on its first call, so the second one loads what the first saved.
        foreach (var read in new IStateService[] { StateTestMethods.CreateStateService(_root), StateTestMethods.CreateStateService(_root) })
        {
            Assert.Empty(read.GetPrefillRules());
            var kept = Assert.Single(read.GetExcludedClientRules());
            Assert.Equal(("10.0.0.9", ClientExclusionTraffic.All), (kept.Ip, kept.Traffic));
        }

        var saved = SavedState();
        Assert.False(saved.SeparatePrefillTraffic);
        Assert.True(saved.PrefillRulesMigrated);
        Assert.DoesNotContain(saved.ExcludedClientRules, rule => rule.Traffic == ClientExclusionTraffic.Prefill);
    }

    [Fact]
    public void AnUpgradeOfTheSeparatePrefillSwitchLeavesNoPrefillRule()
    {
        WriteState(new AppState { SeparatePrefillTraffic = true });

        foreach (var read in new IStateService[] { StateTestMethods.CreateStateService(_root), StateTestMethods.CreateStateService(_root) })
        {
            Assert.Empty(read.GetPrefillRules());
            Assert.Empty(read.GetHiddenPrefillRules());
        }

        Assert.False(SavedState().SeparatePrefillTraffic);
    }

    // With no prefill rule nothing is created at first start: a fresh state stores no exclusion
    // rule, and the marking cursors start empty.
    [Fact]
    public void AFreshStateStoresNoExclusionRuleAndNoMarkingCursor()
    {
        var state = StateTestMethods.CreateStateService(_root);

        Assert.Empty(state.GetExcludedClientRules());
        Assert.Null(state.GetPrefillMarkingCursorUtc("default"));
    }

    [Fact]
    public async Task WithSeparationOnTheStatsClientListLeavesThePrefillMachineOutButThePickersKeepIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("steam", Container, 0, 5000, isPrefill: true));

        List<ClientExclusionRule> rules = [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)];
        var stats = await StatsClientsAsync(database, includeExcluded: false, rules);
        var pickers = await StatsClientsAsync(database, includeExcluded: true, rules);

        Assert.Equal([Device], stats.Select(client => client.ClientIp));
        Assert.Equal([Device, Container], pickers.Select(client => client.ClientIp).Order());
    }

    /// <summary>
    /// One metrics refresh over the database per setting, then one collection of the global gauges,
    /// as an exporter scrape reads them. The storage read fails inside its own catch and leaves
    /// those gauges at zero, which no assert reads.
    /// </summary>
    [Fact]
    public async Task AMetricsScrapeFollowsThePrefillSetting()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Row("steam", Device, 1000, 200), Row("steam", Container, 0, 5000, isPrefill: true));

        foreach (var (separate, downloads, served) in new[] { (true, 1L, 1200L), (false, 2L, 6200L) })
        {
            var state = CacheScanGateHarness.CreateProxy<IStateService>((method, _) => method.Name switch
            {
                nameof(IStateService.GetHiddenClientIps) => (object)new List<string>(),
                nameof(IStateService.GetStatsExcludedOnlyClientIps) => new List<string>(),
                nameof(IStateService.GetPrefillRules) => separate
                    ? new List<ClientExclusionRule> { CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide) }
                    : new List<ClientExclusionRule>(),
                nameof(IStateService.GetTopGameCount) => 10,
                nameof(IStateService.GetMetricsUpdateInterval) => 15,
                _ => throw new NotSupportedException(method.Name)
            });
            using var services = new ServiceCollection()
                .AddSingleton(state)
                .AddSingleton((CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService)))
                .AddScoped(_ => new AppDbContext(database.Options))
                .BuildServiceProvider();
            using var metrics = new LancacheMetricsService(
                services,
                NullLogger<LancacheMetricsService>.Instance,
                new ConfigurationBuilder().Build(),
                Stopwatch.GetTimestamp,
                () => new DownloadSpeedSnapshot());
            using var scope = services.CreateScope();
            await (Task)typeof(LancacheMetricsService)
                .GetMethod(
                    "ExecuteWorkAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    [typeof(IServiceProvider), typeof(CancellationToken)])!
                .Invoke(metrics, [scope.ServiceProvider, CancellationToken.None])!;

            Assert.Equal(downloads, CacheSizeWithASilentDiskTests.ExportedCapacity(metrics, "lancache_downloads_total"));
            Assert.Equal(served, CacheSizeWithASilentDiskTests.ExportedCapacity(metrics, "lancache_bytes_served_total"));
            Assert.Equal(5200, CacheSizeWithASilentDiskTests.ExportedCapacity(metrics, "lancache_cache_miss_bytes_total"));
        }
    }

    /// <summary>
    /// Ingest runs in a child process, so the order is read from the source: the measured addresses
    /// are read, the rows marked, then the addresses committed and applied; no prefill rule gates the
    /// marking; the marking runs before the refresh the dashboard reloads on, and its own catch
    /// closes before the refresh and the checkpoint save, so a failed marking costs neither.
    /// </summary>
    [Fact]
    public void IngestMarksPrefillRowsBeforeTheRefreshAndAFailedMarkingStillRefreshes()
    {
        var source = File.ReadAllText(Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(),
            "Api", "LancacheManager", "Infrastructure", "Services", "Rust", "RustLogProcessorService.cs"));

        var block = source.IndexOf("var prefillSessions = _serviceProvider.GetRequiredService<PrefillSessionService>();", StringComparison.Ordinal);
        var read = source.IndexOf(".ReadMeasuredAddressesAsync(datasourceName, CancellationToken.None);", StringComparison.Ordinal);
        var mark = source.IndexOf(".MarkPrefillRowsAsync(datasourceName, riotSuccess ? ingestStartedUtc : null,", StringComparison.Ordinal);
        var commit = source.IndexOf(".CommitMeasuredAddressesAsync(measured, CancellationToken.None);", StringComparison.Ordinal);
        var apply = source.IndexOf("PrefillDaemonServiceBase.ApplyMeasuredAddresses(_serviceProvider, measured.Addresses);", StringComparison.Ordinal);
        var markCatch = source.IndexOf("Prefill row marking failed after an accepted log-processing checkpoint", StringComparison.Ordinal);
        var refresh = source.IndexOf("await NotifyCommittedDownloadsAsync(finalProgress);", StringComparison.Ordinal);
        var save = source.IndexOf("await SaveProcessingSourceAsync(", refresh, StringComparison.Ordinal);

        Assert.True(block >= 0 && read > block, "ingest must read the measured addresses");
        Assert.True(mark > read, "the marking follows the read");
        Assert.True(commit > mark && apply > commit, "the commit and the apply follow the marking");
        Assert.DoesNotContain("GetPrefillRules", source[block..markCatch], StringComparison.Ordinal);
        Assert.True(markCatch > apply, "a failed marking must be caught on its own");
        Assert.True(refresh > markCatch, "the refresh must follow the marking and its catch");
        Assert.True(save > refresh, "the checkpoint save must follow the refresh");
    }

    private static Download Row(
        string service,
        string clientIp,
        long hitBytes,
        long missBytes,
        bool isPrefill = false,
        DateTime? start = null,
        string datasource = "default") => new()
        {
            Service = service,
            ClientIp = clientIp,
            StartTimeUtc = start ?? Start,
            EndTimeUtc = (start ?? Start).AddMinutes(5),
            CacheHitBytes = hitBytes,
            CacheMissBytes = missBytes,
            IsPrefill = isPrefill,
            Datasource = datasource
        };

    private static PrefillSession Session(string sessionId, PrefillPlatform platform) => new()
    {
        SessionId = sessionId,
        Platform = platform,
        CreatedAtUtc = Start.AddDays(-3),
        LastLoginAtUtc = Start.AddDays(-3),
        ExpiresAtUtc = Start.AddDays(3)
    };

    internal static PrefillRun Run(string sessionId, DateTime startedAtUtc, DateTime? completedAtUtc, string address = Container)
        => RunStoring(sessionId, startedAtUtc, completedAtUtc, $"[\"{address}\"]");

    private static PrefillRun RunStoring(string sessionId, DateTime startedAtUtc, DateTime? completedAtUtc, string? addressesJson) => new()
    {
        Id = Guid.NewGuid(),
        SessionId = sessionId,
        DaemonInstanceId = Guid.NewGuid().ToString(),
        OptionsJson = "{}",
        SnapshotJson = "{}",
        ClientAddressesJson = addressesJson,
        StartedAtUtc = startedAtUtc,
        CompletedAtUtc = completedAtUtc
    };

    // The Steam and Xbox sessions every marking test's runs belong to, and those runs.
    internal static async Task SeedRunsAsync(TestDatabase database, params PrefillRun[] runs)
    {
        await using var seed = new AppDbContext(database.Options);
        seed.PrefillSessions.Add(Session("steam-session", PrefillPlatform.Steam));
        seed.PrefillSessions.Add(Session("xbox-session", PrefillPlatform.Xbox));
        seed.PrefillRuns.AddRange(runs);
        await seed.SaveChangesAsync();
    }

    internal static async Task SeedAsync(TestDatabase database, params Download[] rows)
    {
        await using var seed = new AppDbContext(database.Options);
        seed.Downloads.AddRange(rows);
        await seed.SaveChangesAsync();
    }

    private static DashboardBatchService BatchOver(TestDatabase database)
    {
        var service = (DashboardBatchService)RuntimeHelpers.GetUninitializedObject(typeof(DashboardBatchService));
        CacheScanGateHarness.SetField(service, "_dbContextFactory", database.Factory);
        CacheScanGateHarness.SetField(service, "_readActivity", new Func<DownloadSpeedSnapshot>(() => new DownloadSpeedSnapshot { StreamId = "prefill-tests" }));
        return service;
    }

    private static Task<object> InvokeSectionAsync(TestDatabase database, string name, object?[] arguments)
        => (Task<object>)typeof(DashboardBatchService)
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(BatchOver(database), arguments)!;

    private static async Task<DashboardStatsResponse> BatchDashboardAsync(
        TestDatabase database,
        List<ClientExclusionRule> prefillRules,
        List<string>? statsExcluded = null)
        => Assert.IsType<DashboardStatsResponse>(await InvokeSectionAsync(database, "GetDashboardStatsAsync",
            [null, null, new List<long>(), new List<string>(),"show", statsExcluded ?? [], prefillRules, CancellationToken.None]));

    private static async Task<DashboardStatsResponse> StatsDashboardAsync(TestDatabase database, IStateService state)
    {
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        CacheScanGateHarness.SetField(controller, "_context", new AppDbContext(database.Options));
        CacheScanGateHarness.SetField(controller, "_stateRepository", state);
        CacheScanGateHarness.SetField(controller, "_readActivity", new Func<DownloadSpeedSnapshot>(() => new DownloadSpeedSnapshot { StreamId = "prefill-tests" }));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        ActionResult<DashboardStatsResponse> result = await controller.DashboardStatsAsync(startTime: null, endTime: null, eventId: null, cancellationToken: CancellationToken.None);
        return Assert.IsType<DashboardStatsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
    }

    private static async Task<List<ClientStatsWithGroup>> StatsClientsAsync(
        TestDatabase database,
        bool includeExcluded,
        List<ClientExclusionRule> prefillRules)
    {
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        CacheScanGateHarness.SetField(controller, "_context", new AppDbContext(database.Options));
        CacheScanGateHarness.SetField(controller, "_stateRepository", State(prefillRules));
        CacheScanGateHarness.SetField(controller, "_apiOptions", Options.Create(new ApiOptions()));
        CacheScanGateHarness.SetField(controller, "_clientGroupsRepository", CacheScanGateHarness.CreateProxy<IClientGroupsService>(
            (_, _) => Task.FromResult(new Dictionary<string, ClientGroupAssignment>())));
        CacheScanGateHarness.SetField(controller, "_clientHostnameService", CacheScanGateHarness.CreateProxy<IClientHostnameService>(
            (_, _) => Task.FromResult(new ClientHostnameLookupOutcome(new Dictionary<string, string>(), ClientHostnamesReason.None))));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        ActionResult<List<ClientStatsWithGroup>> result = await controller.GetClientsAsync(includeExcluded: includeExcluded, cancellationToken: CancellationToken.None);
        return Assert.IsType<List<ClientStatsWithGroup>>(Assert.IsType<OkObjectResult>(result.Result).Value);
    }

    /// <summary>
    /// Answers the members the stats reads use; any other member fails the test, so a new state
    /// read the code under test starts making shows up here instead of returning a silent default.
    /// </summary>
    private static IStateService State(List<ClientExclusionRule> prefillRules, List<string>? statsExcluded = null)
        => CacheScanGateHarness.CreateProxy<IStateService>((method, _) => method.Name switch
        {
            nameof(IStateService.GetHiddenClientIps) => (object)new List<string>(),
            nameof(IStateService.GetStatsExcludedOnlyClientIps) => statsExcluded ?? [],
            nameof(IStateService.GetPrefillRules) => prefillRules,
            nameof(IStateService.GetHiddenPrefillRules) => prefillRules
                .Where(rule => rule.Mode == ClientExclusionModes.Hide)
                .ToList(),
            // The evicted display mode is the one string the stats action reads.
            _ when method.ReturnType == typeof(string) => "show",
            _ => throw new NotSupportedException(method.Name)
        });

    private static Task<ActionResult<DownloadWithEventsResponse>> DownloadByIdAsync(TestDatabase database, IStateService state, long id)
    {
        var downloads = (DownloadsController)RuntimeHelpers.GetUninitializedObject(typeof(DownloadsController));
        CacheScanGateHarness.SetField(downloads, "_context", new AppDbContext(database.Options));
        CacheScanGateHarness.SetField(downloads, "_stateRepository", state);
        return downloads.GetByIdAsync(id);
    }

    private static DownloadsController DownloadsOver(TestDatabase database, IStateService state)
    {
        var context = new AppDbContext(database.Options);
        return new DownloadsController(context, state, new EventsService(context, NullLogger<EventsService>.Instance, state), NullLogger<DownloadsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static (StatsController Controller, RecordingNotifications Recorder) ExclusionsController(
        AppDbContext context,
        IStateService state)
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        CacheScanGateHarness.SetField(controller, "_context", context);
        CacheScanGateHarness.SetField(controller, "_stateRepository", state);
        CacheScanGateHarness.SetField(controller, "_notifications", notifications);
        return (controller, (RecordingNotifications)(object)notifications);
    }

    private void WriteState(AppState state)
    {
        var directory = Path.Combine(_root, nameof(IPathResolver.GetStateDirectory));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "state.json"), System.Text.Json.JsonSerializer.Serialize(state));
    }

    private AppState SavedState()
        => System.Text.Json.JsonSerializer.Deserialize<AppState>(
            File.ReadAllText(Path.Combine(_root, nameof(IPathResolver.GetStateDirectory), "state.json")))!;

    private static T Property<T>(object target, string name)
        => (T)target.GetType().GetProperty(name)!.GetValue(target)!;
}
