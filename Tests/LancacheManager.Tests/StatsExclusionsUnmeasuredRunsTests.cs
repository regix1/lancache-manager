using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The exclusions read names each service whose last finished prefill run that moved bytes stored
/// no address, once every datasource's ingest has read its logs past that run's end and no tagged
/// request of the run waits to be committed. Prefill rules cannot cover such a run's downloads.
/// </summary>
public sealed class StatsExclusionsUnmeasuredRunsTests : IDisposable
{
    // Host mode: the LANCACHE_IP alias the cache logs. Bridge mode: the gateway of the cache network.
    private const string HostAlias = "172.16.2.104";
    private const string CacheGateway = "172.22.0.1";
    private static readonly DateTime Start = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PassedCursor = Start.AddHours(3);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "unmeasured-runs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task TheServiceWhoseLastRunStoredNoAddressIsListedByItsKeyAndMeasuredServicesAreNot()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database,
            Run("steam-session", Start, Start.AddHours(1), "[]", bytes: 5000),
            Run("epic-session", Start, Start.AddHours(1), $"[\"{HostAlias}\"]", bytes: 5000),
            Run("xbox-session", Start, Start.AddHours(1), $"[\"{CacheGateway}\"]", bytes: 5000));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Equal(new[] { PrefillPlatform.Steam }, response.UnmeasuredPrefillPlatforms);
        Assert.Contains("\"unmeasuredPrefillPlatforms\":[\"Steam\"]",
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task ARunStillGoingIsNeverListed()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database,
            Run("steam-session", Start, Start.AddHours(1), $"[\"{HostAlias}\"]", bytes: 5000),
            Run("steam-session", Start.AddHours(2), null, "[]", bytes: 5000),
            Run("epic-session", Start.AddHours(2), null, "[]", bytes: 5000));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Empty(response.UnmeasuredPrefillPlatforms);
    }

    [Fact]
    public async Task ARunWhoseTaggedRequestWasReadButNotCommittedIsNotListed()
    {
        await using var database = await TestDatabase.CreateAsync();
        var run = Run("steam-session", Start, Start.AddHours(1), "[]", bytes: 5000);
        await SeedAsync(database, run);
        await using (var write = new AppDbContext(database.Options))
        {
            write.PrefillAddressProbes.Add(new PrefillAddressProbe { Token = run.Id, ClientIp = CacheGateway, Datasource = "alpha" });
            await write.SaveChangesAsync();
        }

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Empty(response.UnmeasuredPrefillPlatforms);
    }

    [Fact]
    public async Task ARunNotYetPassedByEveryDatasourceCursorIsNotListed()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Run("steam-session", Start, Start.AddHours(1), "[]", bytes: 5000));

        // One datasource's last full pass started before the run ended, and one datasource has no pass yet.
        var behind = await ExclusionsAsync(database, Cursors(PassedCursor, Start.AddMinutes(30)));
        var unread = await ExclusionsAsync(database, Cursors(PassedCursor, null));

        Assert.Empty(behind.UnmeasuredPrefillPlatforms);
        Assert.Empty(unread.UnmeasuredPrefillPlatforms);
    }

    [Fact]
    public async Task ARunCanceledBeforeItMovedBytesDoesNotHideTheMeasuredRunBeforeIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database,
            Run("steam-session", Start, Start.AddHours(1), $"[\"{CacheGateway}\"]", bytes: 5000),
            Run("steam-session", Start.AddHours(1).AddMinutes(10), Start.AddHours(1).AddMinutes(11), "[]", bytes: 0));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Empty(response.UnmeasuredPrefillPlatforms);
    }

    [Fact]
    public async Task ARunCanceledBeforeItMovedBytesWithNoEarlierRunIsNotListed()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database, Run("steam-session", Start, Start.AddMinutes(1), "[]", bytes: 0));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Empty(response.UnmeasuredPrefillPlatforms);
    }

    [Fact]
    public async Task TheLastRunRecordedBeforeAddressesIsDatedFromThisInstallsOwnRuns()
    {
        await using var database = await TestDatabase.CreateAsync();
        // Two runs from before the install recorded run addresses (a NULL column), then one after.
        await SeedAsync(database,
            Run("steam-session", Start, Start.AddHours(1), null, bytes: 5000),
            Run("epic-session", Start.AddDays(2), Start.AddDays(2).AddHours(1), null, bytes: 5000),
            Run("steam-session", Start.AddDays(5), Start.AddDays(5).AddHours(1), $"[\"{HostAlias}\"]", bytes: 5000));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Contains("\"lastRunBeforeAddressesUtc\":\"2026-10-03T12:00:00Z\"",
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task AnInstallWhoseRunsAllRecordedAddressesSendsNoEarlierRunDate()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database,
            Run("steam-session", Start, Start.AddHours(1), $"[\"{HostAlias}\"]", bytes: 5000),
            Run("epic-session", Start.AddHours(2), Start.AddHours(3), "[]", bytes: 5000));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.DoesNotContain("\"lastRunBeforeAddressesUtc\":\"",
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task AHostModeRunListsTheCacheHostAliasOnceAsTheAddressAPrefillRuleCanMatch()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database,
            Run("steam-session", Start, Start.AddHours(1), $"[\"{HostAlias}\"]", bytes: 5000),
            Run("epic-session", Start.AddHours(2), Start.AddHours(3), $"[\"{HostAlias}\"]", bytes: 5000),
            Run("steam-session", Start.AddDays(-1), Start.AddDays(-1).AddHours(1), null, bytes: 5000));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Contains($"\"prefillRunAddresses\":[\"{HostAlias}\"]",
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task ABridgeModeRunListsTheDockerGatewayAsTheAddressAPrefillRuleCanMatch()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedAsync(database,
            Run("xbox-session", Start, Start.AddHours(1), $"[\"{CacheGateway}\"]", bytes: 5000),
            Run("epic-session", Start.AddHours(2), Start.AddHours(3), "[]", bytes: 5000));

        var response = await ExclusionsAsync(database, Cursors(PassedCursor, PassedCursor));

        Assert.Contains($"\"prefillRunAddresses\":[\"{CacheGateway}\"]",
            JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static Dictionary<string, DateTime?> Cursors(DateTime? alpha, DateTime? beta)
        => new() { ["alpha"] = alpha, ["beta"] = beta };

    private async Task<StatsExclusionsResponse> ExclusionsAsync(TestDatabase database, Dictionary<string, DateTime?> cursors)
    {
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        CacheScanGateHarness.SetField(controller, "_context", new AppDbContext(database.Options));
        CacheScanGateHarness.SetField(controller, "_stateRepository", State(cursors));
        CacheScanGateHarness.SetField(controller, "_capabilityService", new DatasourceCapabilityService(Datasources()));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var result = await controller.GetExcludedClients(CancellationToken.None);
        return Assert.IsType<StatsExclusionsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
    }

    /// <summary>
    /// Answers the members the exclusions read uses; any other member fails the test, so a new state
    /// read shows up here instead of returning a silent default.
    /// </summary>
    private static IStateService State(Dictionary<string, DateTime?> cursors)
        => CacheScanGateHarness.CreateProxy<IStateService>((method, args) => method.Name switch
        {
            nameof(IStateService.GetStatsExcludedOnlyClientIps) => new List<string>(),
            nameof(IStateService.GetExcludedClientRules) => new List<ClientExclusionRule>(),
            nameof(IStateService.GetPrefillMarkingCursorUtc) => cursors[Assert.IsType<string>(args![0])],
            _ => throw new NotSupportedException(method.Name)
        });

    // Two enabled datasources and one disabled one; only the enabled ones are ingested, so only their
    // cursors decide.
    private DatasourceService Datasources()
    {
        var settings = new Dictionary<string, string?>();
        foreach (var (name, index, enabled) in new[] { ("alpha", 0, true), ("beta", 1, true), ("gamma", 2, false) })
        {
            var cache = Path.Combine(_root, "cache", name);
            var logs = Path.Combine(_root, "logs", name);
            Directory.CreateDirectory(cache);
            Directory.CreateDirectory(logs);
            settings[$"LanCache:DataSources:{index}:Name"] = name;
            settings[$"LanCache:DataSources:{index}:LogPath"] = logs;
            settings[$"LanCache:DataSources:{index}:CachePath"] = cache;
            settings[$"LanCache:DataSources:{index}:Enabled"] = enabled ? "true" : "false";
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = _root;
        return new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
    }

    private static async Task SeedAsync(TestDatabase database, params PrefillRun[] runs)
    {
        await using var seed = new AppDbContext(database.Options);
        seed.PrefillSessions.Add(Session("steam-session", PrefillPlatform.Steam));
        seed.PrefillSessions.Add(Session("epic-session", PrefillPlatform.Epic));
        seed.PrefillSessions.Add(Session("xbox-session", PrefillPlatform.Xbox));
        seed.PrefillRuns.AddRange(runs);
        await seed.SaveChangesAsync();
    }

    private static PrefillSession Session(string sessionId, PrefillPlatform platform) => new()
    {
        SessionId = sessionId,
        Platform = platform,
        CreatedAtUtc = Start.AddDays(-3),
        LastLoginAtUtc = Start.AddDays(-3),
        ExpiresAtUtc = Start.AddDays(3)
    };

    private static PrefillRun Run(string sessionId, DateTime startedAtUtc, DateTime? completedAtUtc, string? addressesJson, long bytes)
    {
        var id = Guid.NewGuid();
        return new PrefillRun
        {
            Id = id,
            SessionId = sessionId,
            DaemonInstanceId = Guid.NewGuid().ToString(),
            OptionsJson = "{}",
            SnapshotJson = JsonSerializer.Serialize(new DaemonRunSnapshot
            {
                OperationId = id.ToString(),
                DaemonInstanceId = "daemon",
                State = completedAtUtc is null ? "running" : bytes == 0 ? "canceled" : "completed",
                BytesTransferred = bytes
            }),
            ClientAddressesJson = addressesJson,
            StartedAtUtc = startedAtUtc,
            CompletedAtUtc = completedAtUtc
        };
    }
}
