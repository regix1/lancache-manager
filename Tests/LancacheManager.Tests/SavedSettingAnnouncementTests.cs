using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// A setting or auth change saved in one window shows in the other open windows only when the save
/// is announced to the right audience (account holders for admin-only settings, all clients for the
/// shared dashboard cache total).
/// </summary>
public sealed class SavedSettingAnnouncementTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lm-saved-setting-").FullName;
    private readonly ISignalRNotificationService _notifications =
        DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();

    private RecordingNotificationProxy Recorder => (RecordingNotificationProxy)(object)_notifications;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private List<(string Method, string EventName, object? Body)> SentCalls() =>
        Recorder.Invocations
            .Where(call => call.Method is nameof(ISignalRNotificationService.NotifyAdminAsync)
                or nameof(ISignalRNotificationService.NotifyAllAsync))
            .Select(call => (call.Method, (string)call.Args[0]!, call.Args.Length > 1 ? call.Args[1] : null))
            .ToList();

    [Fact]
    public void ASavedCacheDeleteModeIsAnnouncedToAdminsOnly()
    {
        using var clearing = new CacheClearingRsyncAvailabilityTests();
        (CacheClearingService service, _) = clearing.CreateService((_, _) =>
            Task.FromResult(new ProcessExecutionResult { ExitCode = 0 }));
        StateService state = CreateStateService(_root);
        var controller = new SystemController(
            state,
            new ConfigurationBuilder().Build(),
            NullLogger<SystemController>.Instance,
            new AuthCredentialFormatTests.TempDirPathResolver(_root),
            service,
            steamKit2Service: null!,
            datasourceService: null!,
            _notifications,
            userPreferencesService: null!,
            capabilityService: null!,
            nginxLogRotationService: null!,
            cacheManagementService: null!,
            dbContextFactory: null!,
            claimWindow: null!);

        ActionResult<CacheDeleteModeResponse> response = controller.SetCacheDeleteMode(
            new SetCacheDeleteModeRequest { DeleteMode = CacheDeleteMode.Full });

        Assert.IsType<OkObjectResult>(response.Result);
        Assert.Equal(CacheDeleteMode.Full, service.GetDeleteMode());
        (string method, string eventName, object? body) = Assert.Single(SentCalls());
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), method);
        Assert.Equal("CacheDeleteModeChanged", eventName);
        Assert.Null(body);
    }

    [Fact]
    public void ASavedResolverModeIsAnnouncedToAdminsOnlyWithItsValue()
    {
        StatusCheckService service = StatusCheckTests.CreateService(
            new CapturingLogger<StatusCheckService>(), notifications: _notifications, state: CreateStateService(_root));

        Assert.Throws<ArgumentException>(() => service.SetResolverMode("elsewhere"));
        Assert.Empty(SentCalls());
        service.SetResolverMode(StatusCheckResolverModes.Host);

        (string method, string eventName, object? body) = Assert.Single(SentCalls());
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), method);
        Assert.Equal("StatusCheckResolverModeChanged", eventName);
        Assert.Equal("""{"resolverMode":"host"}""", JsonSerializer.Serialize(body));
        Assert.Equal(StatusCheckResolverModes.Host, service.GetResolverMode());
    }

    [Fact]
    public void ASavedMetricsSettingIsAnnouncedToAdminsOnlyAndARefusedOneIsNot()
    {
        using ServiceProvider services = CacheScanGateHarness.MetricsServices();
        using var metrics = new LancacheMetricsService(
            services,
            NullLogger<LancacheMetricsService>.Instance,
            new ConfigurationBuilder().Build(),
            Stopwatch.GetTimestamp,
            () => new DownloadSpeedSnapshot { StreamId = "saved-setting-tests" });
        var controller = new MetricsController(
            new ConfigurationBuilder().Build(), metrics, CreateStateService(_root), _notifications,
            NullLogger<MetricsController>.Instance);

        controller.SetInterval(new SetIntervalRequest { Interval = 61 });
        controller.SetGameLimit(new SetGameLimitRequest { GameLimit = 0 });
        Assert.Empty(SentCalls());

        controller.SetInterval(new SetIntervalRequest { Interval = metrics.GetUpdateInterval() });
        controller.SetGameLimit(new SetGameLimitRequest { GameLimit = 200 });

        List<(string Method, string EventName, object? Body)> sent = SentCalls();
        Assert.Equal(2, sent.Count);
        Assert.All(sent, call =>
        {
            Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), call.Method);
            Assert.Equal("MetricsSettingsChanged", call.EventName);
            Assert.Null(call.Body);
        });
    }

    [Fact]
    public async Task ASavedDatasourceCacheSizeIsAnnouncedToAllAfterInvalidatingTheBatchAsync()
    {
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(CorruptionDetectionMethod.Structural);
        var datasourceService = (DatasourceService)typeof(CacheController)
            .GetField("_datasourceService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Controller)!;
        var cacheService = (CacheManagementService)typeof(CacheController)
            .GetField("_cacheService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Controller)!;
        typeof(CacheManagementService)
            .GetField("_dockerClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cacheService, null);
        var events = new List<string>();
        IDashboardBatchService batchService = CacheScanGateHarness.CreateProxy<IDashboardBatchService>((method, _) =>
        {
            if (method.Name == nameof(IDashboardBatchService.InvalidateLiveCache))
            {
                events.Add("invalidate");
            }
            return null;
        });
        Recorder.OnInvoked = (method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync) && args.Length > 0)
            {
                events.Add($"all:{args[0]}");
            }
        };
        await using ServiceProvider datasourceServices = new ServiceCollection()
            .AddSingleton<IStateService>(fixture.State)
            .AddSingleton(datasourceService)
            .AddSingleton(cacheService)
            .AddSingleton(batchService)
            .AddSingleton(_notifications)
            .BuildServiceProvider();
        DatasourceConfigurationController controller =
            ActivatorUtilities.CreateInstance<DatasourceConfigurationController>(datasourceServices);

        ActionResult<DatasourceCacheSizeResponse> response = await controller.SetCacheSizeAsync(
            fixture.Datasources[0].Name,
            new SetDatasourceCacheSizeRequest { Size = "2g" });

        Assert.IsType<OkObjectResult>(response.Result);
        Assert.Equal(["invalidate", "all:DatasourceCacheSizeChanged"], events);
        (string method, string eventName, object? body) = Assert.Single(SentCalls());
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), method);
        Assert.Equal("DatasourceCacheSizeChanged", eventName);
        Assert.Null(body);
    }

    [Fact]
    public async Task ADeletedCorruptionScanIsAnnouncedToAdminsOnlyOnceAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using var fixture = new CorruptionRemovalContractTests.RemovalRun(
            CorruptionDetectionMethod.Structural,
            notificationService: _notifications,
            databaseContexts: database.Factory);

        IActionResult deleted = await fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId);

        Assert.IsType<NoContentResult>(deleted);
        (string method, string eventName, object? body) = Assert.Single(SentCalls());
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), method);
        Assert.Equal("CorruptionScanDeleted", eventName);
        Assert.Equal($$$"""{"scanId":"{{{fixture.ScanId}}}"}""", JsonSerializer.Serialize(body));

        await Assert.ThrowsAsync<NotFoundException>(
            () => fixture.Controller.DeleteCorruptionHistoryAsync(fixture.ScanId));
        Assert.Single(SentCalls());
    }

    [Fact]
    public void ASavedDepotCrawlModeIsAnnouncedToAdminsOnlyAndARefusedOneIsNot()
    {
        using var fixture = new IntegrationFixture();
        using var steamKit = new SteamKit2Service(
            NullLogger<SteamKit2Service>.Instance,
            scopeFactory: null!,
            steamService: null!,
            picsDataService: null!,
            fixture.State,
            httpClientFactory: null!,
            _notifications,
            steamWebApiService: null!,
            fixture.Storage,
            operationTracker: null!,
            prefillCache: null!);
        var controller = new DepotsController(
            steamKit,
            picsDataService: null!,
            fixture.State,
            NullLogger<DepotsController>.Instance,
            conflictChecker: null!,
            operationQueue: null!);

        ActionResult<CrawlModeResponse> refused = controller.SetCrawlMode(JsonSerializer.SerializeToElement("invalid"));
        Assert.IsType<BadRequestObjectResult>(refused.Result);
        Assert.Empty(SentCalls());

        ActionResult<CrawlModeResponse> saved = controller.SetCrawlMode(JsonSerializer.SerializeToElement("github"));
        Assert.IsType<OkObjectResult>(saved.Result);
        (string method, string eventName, object? body) = Assert.Single(SentCalls());
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), method);
        Assert.Equal("DepotCrawlModeChanged", eventName);
        Assert.Null(body);
    }

    [Fact]
    public async Task SteamModeChangeAndLogoutAreAnnouncedToAdminsOnlyAsync()
    {
        using var fixture = new IntegrationFixture();
        await using ServiceProvider scopeServices = new ServiceCollection().BuildServiceProvider();
        using SteamKit2Service steamKit = NewSteamKit(fixture, scopeServices);
        var shared = new IntegrationCaller(null, null, AuthenticationEnabled: false);

        await Assert.ThrowsAsync<ConflictException>(() => steamKit.SetModeAsync(shared, SteamAuthMode.Authenticated));
        Assert.Empty(SentCalls());

        await steamKit.SetModeAsync(shared, SteamAuthMode.Anonymous);
        fixture.Storage.SaveAuthData(new SteamAuthData
        {
            Username = "steam-user",
            RefreshToken = "steam-token",
            Mode = SteamAuthMode.Authenticated.ToWireString()
        });
        await steamKit.LogoutAsync(shared);

        List<(string Method, string EventName, object? Body)> sent = SentCalls();
        Assert.Equal(2, sent.Count);
        Assert.All(sent, call =>
        {
            Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), call.Method);
            Assert.Equal("SteamAuthStatusChanged", call.EventName);
            Assert.Null(call.Body);
        });
    }

    [Fact]
    public async Task EpicLogoutIsAnnouncedToAdminsOnlyAsync()
    {
        using var fixture = new IntegrationFixture();
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using ServiceProvider scopeServices = new ServiceCollection().BuildServiceProvider();
        using var http = new HttpClient();
        using var epic = new EpicMappingService(
            NullLogger<EpicMappingService>.Instance,
            new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
            fixture.Epic,
            _notifications,
            database.Factory,
            DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
            scopeServices.GetRequiredService<IServiceScopeFactory>(),
            fixture.State);

        fixture.Epic.SaveAuthData(new EpicAuthData
        {
            RefreshToken = "epic-token",
            DisplayName = "owner"
        });
        await epic.LogoutAsync(new IntegrationCaller(null, null, AuthenticationEnabled: false));

        (string method, string eventName, object? body) = Assert.Single(SentCalls());
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), method);
        Assert.Equal("EpicAuthStatusChanged", eventName);
        Assert.Null(body);
    }

    [Fact]
    public async Task XboxLogoutIsAnnouncedToAdminsOnlyAndARefusedOneIsNotAsync()
    {
        using var fixture = new IntegrationFixture();
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var processes = new SignedOutProcesses(database.Factory, notifications: _notifications);
        XboxCatalogMappingService xbox = processes.XboxOver(fixture.Xbox);
        fixture.Xbox.SaveAuthData(new XboxAuthData
        {
            OwnerAccountId = fixture.Owner.AccountId,
            RefreshToken = "xbox-token"
        });

        await Assert.ThrowsAsync<ForbiddenException>(() => xbox.LogoutAsync(fixture.Other with { OwnsInstallation = false }));
        Assert.Empty(SentCalls());

        // A page reads the status when the message arrives, so the sign-out has to be over by then.
        bool canSignInAtSend = false;
        Recorder.OnInvoked = (_, _) => canSignInAtSend = xbox.GetAuthStatus(fixture.Owner).CanSignIn;
        await xbox.LogoutAsync(fixture.Owner);

        (string method, string eventName, object? body) = Assert.Single(SentCalls());
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), method);
        Assert.Equal("XboxAuthStatusChanged", eventName);
        Assert.Null(body);
        Assert.True(canSignInAtSend);
    }

    /// <summary>The running service signs out even when the login file cannot be changed, so open pages are told then too.</summary>
    [Fact]
    public async Task ASteamLogoutWhoseFileWriteFailsIsStillAnnouncedAsync()
    {
        using var fixture = new IntegrationFixture();
        await using ServiceProvider scopeServices = new ServiceCollection().BuildServiceProvider();
        using SteamKit2Service steamKit = NewSteamKit(fixture, scopeServices);
        fixture.Seed();
        fixture.Storage.FailActiveWrite = true;

        await Assert.ThrowsAsync<IOException>(() => steamKit.LogoutAsync(fixture.Owner));

        Assert.Equal("SteamAuthStatusChanged", Assert.Single(SentCalls()).EventName);
    }

    /// <summary>
    /// A deleted account takes its game login with it, so the card of an open page has to be read again. The delete of
    /// an account that is not signed in to the store changes nothing the page shows.
    /// </summary>
    [Fact]
    public async Task ADeletedAccountsGameLoginsAreAnnouncedToAdminsOnlyAsync()
    {
        using var fixture = new IntegrationFixture();
        await using ServiceProvider scopeServices = new ServiceCollection().BuildServiceProvider();
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using SteamKit2Service steamKit = NewSteamKit(fixture, scopeServices);
        using var processes = new SignedOutProcesses(database.Factory, notifications: _notifications);
        processes.EpicOver(fixture.Epic);
        processes.XboxOver(fixture.Xbox);
        fixture.Seed();
        fixture.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = fixture.Owner.AccountId, RefreshToken = "epic-token" });
        fixture.Xbox.SaveAuthData(new XboxAuthData { OwnerAccountId = fixture.Owner.AccountId, RefreshToken = "xbox-token" });

        async Task DeleteLoginsOfAsync(IntegrationCaller caller)
        {
            var ids = new HashSet<Guid> { caller.AccountId!.Value };
            await fixture.Storage.ClearAccountLoginsAsync(ids, CancellationToken.None);
            await fixture.Epic.ClearAccountLoginsAsync(ids, CancellationToken.None);
            await fixture.Xbox.ClearAccountLoginsAsync(ids, CancellationToken.None);
        }

        await DeleteLoginsOfAsync(fixture.Other);
        Assert.Empty(SentCalls());

        await DeleteLoginsOfAsync(fixture.Owner);

        List<(string Method, string EventName, object? Body)> sent = SentCalls();
        Assert.Equal(["SteamAuthStatusChanged", "EpicAuthStatusChanged", "XboxAuthStatusChanged"], sent.Select(call => call.EventName));
        Assert.All(sent, call => Assert.Equal(nameof(ISignalRNotificationService.NotifyAdminAsync), call.Method));
    }

    private SteamKit2Service NewSteamKit(IntegrationFixture fixture, ServiceProvider scopeServices) => new(
        NullLogger<SteamKit2Service>.Instance,
        scopeServices.GetRequiredService<IServiceScopeFactory>(),
        steamService: null!,
        picsDataService: null!,
        fixture.State,
        httpClientFactory: null!,
        _notifications,
        steamWebApiService: null!,
        fixture.Storage,
        operationTracker: null!,
        prefillCache: null!);
}
