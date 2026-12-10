using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

public sealed class ServiceRemovalPathServiceTests : IDisposable
{
    private readonly string _root;

    public ServiceRemovalPathServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-service-removal-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private (ServiceRemovalPathService Service, TestDbContextFactory Contexts, LancacheManager.Infrastructure.Services.StateService State) CreateHarness()
    {
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("service-removal-path-" + Guid.NewGuid().ToString("N"))
            .Options);
        var state = CreateStateService(_root);
        return (new ServiceRemovalPathService(contexts, state), contexts, state);
    }

    [Fact]
    public async Task FastMode_AlwaysDecidesLoggedWithoutReadingLogEntriesAsync()
    {
        var state = CreateStateService(_root);
        var service = new ServiceRemovalPathService(dbContexts: null!, state);

        var path = await service.DecideAsync("steam", CacheRemovalMode.Fast);

        Assert.Equal(ServiceRemovalPath.Logged, path);
    }

    [Fact]
    public async Task ThoroughMode_WithLoggedRow_DecidesLoggedIncludingForRefusedNameAsync()
    {
        var (service, contexts, _) = CreateHarness();
        await using (var db = await contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "wsus",
                Url = "/msdownload/update/test.cab",
                ClientIp = "10.0.0.1",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var path = await service.DecideAsync("wsus", CacheRemovalMode.Thorough);

        Assert.Equal(ServiceRemovalPath.Logged, path);
    }

    [Fact]
    public async Task ThoroughMode_WithoutLoggedRow_DecidesNoLogForRegularServiceAsync()
    {
        var (service, _, _) = CreateHarness();

        var path = await service.DecideAsync("steam", CacheRemovalMode.Thorough);

        Assert.Equal(ServiceRemovalPath.NoLog, path);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("ip-address")]
    [InlineData("localhost")]
    [InlineData("windows-update")]
    [InlineData("a.b")]
    [InlineData("wsus")]
    [InlineData("xbox")]
    [InlineData("xboxlive")]
    [InlineData("microsoft")]
    public async Task ThoroughMode_WithoutLoggedRow_RefusesAmbiguousOrXboxNamesAsync(string refusedName)
    {
        var (service, _, _) = CreateHarness();

        var refusal = await Assert.ThrowsAsync<ConflictException>(
            () => service.DecideAsync(refusedName, CacheRemovalMode.Thorough));

        Assert.Equal("signalr.serviceRemove.noLogRefused", refusal.StageKey);
    }

    [Fact]
    public async Task RequirePath_LoggedOnNoLogServiceThrowsNoLogNeedsCount_AndReturnsModeWhenLoggedAsync()
    {
        var (service, contexts, state) = CreateHarness();
        state.SetCacheRemovalMode(CacheRemovalMode.Thorough);

        var refusal = await Assert.ThrowsAsync<ConflictException>(
            () => service.RequirePathAsync("riot", ServiceRemovalPath.Logged));
        Assert.Equal("signalr.serviceRemove.noLogNeedsCount", refusal.StageKey);

        await using (var db = await contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "riot",
                Url = "/channels/public/riot.bundle",
                ClientIp = "10.0.0.2",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var mode = await service.RequirePathAsync("riot", ServiceRemovalPath.Logged);
        Assert.Equal(CacheRemovalMode.Thorough, mode);
    }

    [Fact]
    public async Task RequirePath_NoLogThrowsCountChangedWhenLoggedOrFast_AndReturnsModeWhenNoLogInThoroughAsync()
    {
        var (service, contexts, state) = CreateHarness();
        state.SetCacheRemovalMode(CacheRemovalMode.Thorough);

        var thoroughMode = await service.RequirePathAsync("origin", ServiceRemovalPath.NoLog);
        Assert.Equal(CacheRemovalMode.Thorough, thoroughMode);

        state.SetCacheRemovalMode(CacheRemovalMode.Fast);
        var fastRefusal = await Assert.ThrowsAsync<ConflictException>(
            () => service.RequirePathAsync("origin", ServiceRemovalPath.NoLog));
        Assert.Equal("signalr.serviceRemove.countChanged", fastRefusal.StageKey);

        state.SetCacheRemovalMode(CacheRemovalMode.Thorough);
        await using (var db = await contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "origin",
                Url = "/content/origin/file.bin",
                ClientIp = "10.0.0.3",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var loggedRefusal = await Assert.ThrowsAsync<ConflictException>(
            () => service.RequirePathAsync("origin", ServiceRemovalPath.NoLog));
        Assert.Equal("signalr.serviceRemove.countChanged", loggedRefusal.StageKey);
    }

    [Fact]
    public async Task HasLoggedServiceUrls_MatchesCaseInsensitivelyAndIgnoresEmptyUrlAsync()
    {
        var (service, contexts, _) = CreateHarness();
        await using (var db = await contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "EmptyUrlSvc",
                Url = string.Empty,
                ClientIp = "10.0.0.4",
                Timestamp = DateTime.UtcNow
            });
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "RiOt",
                Url = "/channels/public/bundle.bin",
                ClientIp = "10.0.0.4",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Assert.False(await service.HasLoggedServiceUrlsAsync("emptyurlsvc"));
        Assert.True(await service.HasLoggedServiceUrlsAsync("riot"));
    }

    private static CacheController CreateNoLogController(
        TestDbContextFactory contexts,
        LancacheManager.Infrastructure.Services.StateService state)
    {
        var cacheService = CacheFileCountContractTests.NewServiceForCountState(
            stateService: state,
            contexts: contexts);
        return new CacheController(
            cacheService: cacheService,
            cacheClearingService: null!,
            corruptionDetectionService: null!,
            logger: NullLogger<CacheController>.Instance,
            pathResolver: null!,
            notifications: null!,
            rustProcessHelper: null!,
            nginxLogRotationService: null!,
            operationTracker: null!,
            datasourceService: null!,
            dbContextFactory: contexts,
            reconciliationService: null!,
            conflictChecker: null!,
            operationQueue: null!,
            capabilityService: null!,
            cacheScanGate: CacheScanGateHarness.Idle(),
            cacheSizeScan: null!,
            operationStateService: null!,
            stateService: state,
            services: null!);
    }

    [Fact]
    public async Task GetNoLogServices_ThoroughMode_OmitsLoggedServiceAndListsNoLogServiceAsync()
    {
        var (_, contexts, state) = CreateHarness();
        state.SetCacheRemovalMode(CacheRemovalMode.Thorough);
        await using (var db = await contexts.CreateDbContextAsync())
        {
            db.LogEntries.Add(new LogEntryRecord
            {
                Service = "steam",
                Url = "/depot/731/chunk/a",
                ClientIp = "10.0.0.5",
                Timestamp = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var controller = CreateNoLogController(contexts, state);
        var result = await controller.GetNoLogServicesAsync(["steam", "riot"], CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<NoLogServicesResponse>(ok.Value);
        Assert.Equal(["riot"], body.Services);
    }

    [Fact]
    public async Task GetNoLogServices_ThoroughMode_OmitsRefusedNamesWithHttp200Async()
    {
        var (_, contexts, state) = CreateHarness();
        state.SetCacheRemovalMode(CacheRemovalMode.Thorough);

        var controller = CreateNoLogController(contexts, state);
        var result = await controller.GetNoLogServicesAsync(
            ["unknown", "wsus", "xboxlive", "epicgames"],
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<NoLogServicesResponse>(ok.Value);
        Assert.Equal(["epicgames"], body.Services);
    }

    [Fact]
    public async Task GetNoLogServices_FastMode_ReturnsEmptyListAsync()
    {
        var (_, contexts, state) = CreateHarness();
        state.SetCacheRemovalMode(CacheRemovalMode.Fast);

        var controller = CreateNoLogController(contexts, state);
        var result = await controller.GetNoLogServicesAsync(["steam", "riot"], CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<NoLogServicesResponse>(ok.Value);
        Assert.Empty(body.Services);
    }
}
