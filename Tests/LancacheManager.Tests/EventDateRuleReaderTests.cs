using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An event covers the downloads whose time overlaps its start and end, both inclusive, worked out
/// on every read. No test here stores a link between an event and a download: one inside the
/// event, one running over its start, one running over its end and one after it, and every reader
/// that starts from the event must answer the first three.
/// </summary>
public sealed class EventDateRuleReaderTests
{
    private const long EventId = 7;
    private static readonly DateTime EventStart = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

    private const long Inside = 1;
    private const long OverStart = 2;
    private const long OverEnd = 3;
    private const long After = 4;
    private static readonly long[] Covered = [Inside, OverStart, OverEnd];

    [Fact]
    public async Task TheDashboardBatchCountsTheDownloadsInsideTheEventsDates()
    {
        await using var database = await SeedAsync();

        var batch = await BatchOver(database).GetBatchAsync(null, null, EventId, "UTC", false, includeClientNicknames: true,CancellationToken.None);

        var totals = Assert.IsType<DownloadTotals>(batch.DownloadTotals);
        Assert.Equal(3, totals.Count);
        Assert.Equal(100 + 200 + 400, totals.CacheHitBytes);
    }

    [Fact]
    public async Task TheServiceStatsCountTheDownloadsInsideTheEventsDates()
    {
        await using var database = await SeedAsync();
        var context = new AppDbContext(database.Options);
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        CacheScanGateHarness.SetField(controller, "_context", context);
        CacheScanGateHarness.SetField(controller, "_stateRepository", State());
        CacheScanGateHarness.SetField(controller, "_eventsService", new EventsService(context, NullLogger<EventsService>.Instance, State()));

        ActionResult<List<ServiceStats>> result = await controller.GetServicesAsync(eventId: EventId, cancellationToken: CancellationToken.None);

        var steam = Assert.Single(Assert.IsType<List<ServiceStats>>(Assert.IsType<OkObjectResult>(result.Result).Value));
        Assert.Equal(3, steam.TotalDownloads);
        Assert.Equal(100 + 200 + 400, steam.TotalCacheHitBytes);
    }

    [Fact]
    public async Task TheBatchLabelsNameTheEventOnTheDownloadsItsDatesCover()
    {
        await using var database = await SeedAsync();

        var result = await DownloadsOver(database).GetBatchEventsAsync(
            new BatchDownloadEventsRequest { DownloadIds = [Inside, OverStart, OverEnd, After] });

        var entries = Assert.IsType<Dictionary<long, DownloadEventBatchEntry>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new[] { Inside, OverStart, OverEnd, After }, entries.Keys.Order());
        foreach (var id in Covered)
        {
            Assert.Equal(EventId, Assert.Single(entries[id].Events).Id);
        }
        Assert.Empty(entries[After].Events);
        // The browser reads the camelCase body, so that is the text checked.
        var body = JsonSerializer.Serialize(entries, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("autoTagged", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheListAndSingleLabelsAgreeWithTheBatchLabels()
    {
        await using var database = await SeedAsync();

        var list = await DownloadsOver(database).GetWithEventsAsync(
            count: 10,
            startTime: new DateTimeOffset(EventStart.AddDays(-1)).ToUnixTimeSeconds(),
            endTime: new DateTimeOffset(EventStart.AddDays(1)).ToUnixTimeSeconds());

        var rows = Assert.IsType<List<DownloadWithEventTags>>(Assert.IsType<OkObjectResult>(list.Result).Value);
        Assert.Equal(4, rows.Count);
        foreach (var row in rows)
        {
            var expected = Covered.Contains(row.Download.Id) ? new[] { EventId } : Array.Empty<long>();
            Assert.Equal(expected, row.Events.Select(tag => tag.Id));

            var single = await DownloadsOver(database).GetByIdAsync(row.Download.Id);
            var detail = Assert.IsType<DownloadWithEventsResponse>(Assert.IsType<OkObjectResult>(single.Result).Value);
            Assert.Equal(expected, detail.Events.Select(association => association.Id));
        }
    }

    [Fact]
    public async Task TheDownloadRowsFilterKeepsTheDownloadsInsideTheEventsDates()
    {
        await using var database = await SeedAsync();
        var controller = new DownloadRowsController(new AppDbContext(database.Options), State())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.GetAllAsync(eventId: EventId);

        var rows = Assert.IsType<List<Download>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(Covered, rows.Select(row => row.Id).Order());
    }

    /// <summary>
    /// The filter is a time test against the events table, never a list of download ids read
    /// first, so it compiles to one statement that names Events and compares the bare columns.
    /// </summary>
    [Fact]
    public void TheEventFilterComparesTheDownloadsTimesWithTheEventsTable()
    {
        using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=localhost;Database=event_date_rule_translation")
                .Options);

        var sql = context.Downloads.ApplyEventFilter([EventId], context.Events).ToQueryString();

        Assert.Contains("\"Events\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"StartTimeUtc\" <=", sql, StringComparison.Ordinal);
        Assert.Contains("\"EndTimeUtc\" >=", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("EventDownloads", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<TestDatabase> SeedAsync()
    {
        var database = await TestDatabase.CreateAsync();
        await using var seed = new AppDbContext(database.Options);
        seed.Events.Add(new Event
        {
            Id = EventId,
            Name = "LAN Party",
            StartTimeUtc = EventStart,
            EndTimeUtc = EventStart.AddHours(2),
            CreatedAtUtc = EventStart,
            ColorIndex = 1
        });
        seed.Downloads.AddRange(
            Row(Inside, EventStart.AddMinutes(30), EventStart.AddMinutes(40), 100),
            Row(OverStart, EventStart.AddMinutes(-10), EventStart.AddMinutes(10), 200),
            Row(OverEnd, EventStart.AddMinutes(115), EventStart.AddMinutes(130), 400),
            Row(After, EventStart.AddHours(3), EventStart.AddHours(3).AddMinutes(10), 800));
        await seed.SaveChangesAsync();
        return database;
    }

    private static Download Row(long id, DateTime start, DateTime end, long hitBytes) => new()
    {
        Id = id,
        Service = "steam",
        ClientIp = "10.0.0.1",
        StartTimeUtc = start,
        EndTimeUtc = end,
        CacheHitBytes = hitBytes,
        CacheMissBytes = 0,
        SteamAppId = 730,
        Datasource = "default"
    };

    /// <summary>
    /// No hidden or excluded clients, no prefill rules, evicted rows shown.
    /// </summary>
    private static IStateService State()
        => CacheScanGateHarness.CreateProxy<IStateService>((method, _) => method.ReturnType switch
        {
            var type when type == typeof(string) => "show",
            var type when type == typeof(List<string>) => new List<string>(),
            var type when type == typeof(List<ClientExclusionRule>) => new List<ClientExclusionRule>(),
            _ => throw new NotSupportedException(method.Name)
        });

    private static DownloadsController DownloadsOver(TestDatabase database)
    {
        var context = new AppDbContext(database.Options);
        return new DownloadsController(context, State(), new EventsService(context, NullLogger<EventsService>.Instance, State()), NullLogger<DownloadsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    /// <summary>
    /// The batch service without its cache, detection and snapshot collaborators: those sections
    /// fail and come back empty, and the download sections still read the database. Field
    /// initializers do not run on an uninitialized object, so the in-flight table and the two
    /// eviction sources are set here too.
    /// </summary>
    private static DashboardBatchService BatchOver(TestDatabase database)
    {
        var service = (DashboardBatchService)RuntimeHelpers.GetUninitializedObject(typeof(DashboardBatchService));
        CacheScanGateHarness.SetField(service, "_dbContextFactory", database.Factory);
        CacheScanGateHarness.SetField(service, "_readActivity", new Func<DownloadSpeedSnapshot>(() => new DownloadSpeedSnapshot { StreamId = "event-date-tests" }));
        CacheScanGateHarness.SetField(service, "_stateRepository", State());
        CacheScanGateHarness.SetField(service, "_logger", NullLogger<DashboardBatchService>.Instance);
        CacheScanGateHarness.SetField(service, "_configuration", new ConfigurationBuilder().Build());
        CacheScanGateHarness.SetField(service, "_memoryCache", new MemoryCache(new MemoryCacheOptions()));
        CacheScanGateHarness.SetField(service, "_wireJsonOptions", new JsonSerializerOptions(JsonSerializerDefaults.Web));
        CacheScanGateHarness.SetField(service, "_inflight", Activator.CreateInstance(
            typeof(DashboardBatchService).GetField("_inflight", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType));
        CacheScanGateHarness.SetField(service, "_liveCacheEviction", new CancellationTokenSource());
        CacheScanGateHarness.SetField(service, "_detectionCacheEviction", new CancellationTokenSource());
        return service;
    }
}
