using System.Net;
using System.Reflection;
using System.Text;
using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SteamKit2;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// Background scans, removals, and catalog refreshes that fail on a keyed exception must end their
/// live event, tracked operation, and saved repair on that key and its interpolation context instead
/// of falling back to a generic fatal key with English prose. Log steps that hold count-blocking log
/// locks must also broadcast <see cref="SignalREvents.ServiceCountsChanged"/> once the lock is free.
/// </summary>
public sealed class KeyedFailureStageKeyTests
{
    private const string LogsMountNotAnswering = "errors.logs.mountNotAnswering";
    private const string EpicRefreshRejected = "errors.epic.refreshRejected";
    private const string SteamLoginFailed = "signalr.steamSession.loginFailed";
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task EvictionScan_SilenceStop_EndsLiveAndRestoredOnStopKeyAsync()
    {
        string root = CreateTempRoot("eviction-scan-silence");
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            (IConfiguration configuration, DatasourceService datasources, IPathResolver paths, string _) =
                await CreateDatasourceSetupAsync(root, schemeOverride: DatasourceSchemeOverrideValues.Monolithic);
            string scanBinary = paths.GetRustEvictionScanPath();
            Directory.CreateDirectory(Path.GetDirectoryName(scanBinary)!);
            await File.WriteAllTextAsync(scanBinary, string.Empty);

            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            var rustHelper = new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths);
            await using ServiceProvider container = BuildReconciliationContainer(database.Options, harness, notifications);
            using CacheReconciliationService service = CreateReconciliationService(
                container, database.Factory, configuration, datasources, harness, notifications, rustHelper, paths);

            Task<ScheduledRunReporterTests.CapturedEvent> completedEventTask =
                notifications.WhenEventAsync(SignalREvents.EvictionScanComplete);
            Guid? scanId = service.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual));
            Assert.True(scanId.HasValue, "Eviction scan did not start.");

            ScheduledRunReporterTests.CapturedEvent captured = await completedEventTask.WaitAsync(AnswerWindow);
            EvictionScanComplete complete = Assert.IsType<EvictionScanComplete>(captured.Payload);
            Assert.False(complete.Success);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, complete.StageKey);
            Assert.Null(complete.Error);
            Assert.False(complete.Context?.ContainsKey("errorDetail") == true);

            OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, scanId.Value, AnswerWindow);
            Assert.NotNull(tracked);
            Assert.Equal(OperationStatus.Failed, tracked!.Status);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, tracked.Message);

            OperationRepair savedRepair = harness.StateService.LoadOperationRepairs()
                .Single(repair => repair.Id == scanId.Value);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, savedRepair.Error);
            Assert.Null(savedRepair.FailureReason);

            // Restoring the saved repair after a restart must emit the same silence-stop key.
            using var restartedProcesses = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var restartedTracker = new UnifiedOperationTracker(restartedProcesses, NullLogger<UnifiedOperationTracker>.Instance);
            var restartedNotifications = new ScheduledRunReporterTests.CapturingNotificationService();
            using var restartedService = new CacheReconciliationService(
                container,
                NullLogger<CacheReconciliationService>.Instance,
                configuration,
                datasources,
                harness.StateService,
                restartedNotifications,
                restartedTracker,
                rustHelper,
                new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance, configuration, restartedProcesses, paths),
                paths,
                gameCacheDetectionDataService: null!,
                gameCacheDetectionService: CreateGameDetectionService(
                    paths, harness, database.Factory, rustHelper, restartedNotifications, datasources, restartedTracker),
                evictedDetectionPreservationService: null!,
                operationQueue: container.GetRequiredService<IOperationWaitlist>(),
                applicationLifetime: DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
                capabilityService: new DatasourceCapabilityService(datasources),
                cacheScanGate: Idle());

            Task<ScheduledRunReporterTests.CapturedEvent> restoredCompleteTask =
                restartedNotifications.WhenEventAsync(SignalREvents.EvictionScanComplete);
            await restartedService.RestoreRepairAsync(savedRepair, CancellationToken.None);
            restartedTracker.CompleteOperation(
                savedRepair.Id,
                success: false,
                error: savedRepair.Error,
                canceled: false,
                onCompleting: operation =>
                {
                    if (savedRepair.FailureReason is { } reason && reason.StageKey == savedRepair.Error)
                    {
                        operation.FailureReason = reason;
                    }
                });

            EvictionScanComplete restored = Assert.IsType<EvictionScanComplete>(
                (await restoredCompleteTask.WaitAsync(AnswerWindow)).Payload);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, restored.StageKey);
            Assert.Null(restored.Error);
            Assert.False(restored.Context?.ContainsKey("errorDetail") == true);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task EvictionScan_StalledLogMount_EndsLiveAndRestoredOnMountKeyWithPathAsync()
    {
        string root = CreateTempRoot("eviction-scan-mount");
        TaskCompletionSource<bool>? mount = null;
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            (IConfiguration configuration, DatasourceService datasources, IPathResolver paths, string logPath) =
                await CreateDatasourceSetupAsync(root, schemeOverride: DatasourceSchemeOverrideValues.Monolithic);

            // Stall the log mount right when the scan begins after its repair has been prepared.
            bool stalled = false;
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            ISignalRNotificationService hookedNotifications = CreateProxy<ISignalRNotificationService>((method, args) =>
            {
                if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                    && args is [string eventName, ..]
                    && eventName == SignalREvents.EvictionScanStarted
                    && !stalled)
                {
                    stalled = true;
                    mount = StalledCacheMountReasonTests.StallAsync(logPath).GetAwaiter().GetResult();
                }

                return method.Invoke(notifications, args);
            });

            var rustHelper = new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths);
            await using ServiceProvider container = BuildReconciliationContainer(database.Options, harness, hookedNotifications);
            using CacheReconciliationService service = CreateReconciliationService(
                container, database.Factory, configuration, datasources, harness, hookedNotifications, rustHelper, paths);

            Task<ScheduledRunReporterTests.CapturedEvent> completedEventTask =
                notifications.WhenEventAsync(SignalREvents.EvictionScanComplete);
            Guid? scanId = service.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual));
            Assert.True(scanId.HasValue, "Eviction scan did not start.");

            EvictionScanComplete complete = Assert.IsType<EvictionScanComplete>(
                (await completedEventTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(complete.Success);
            Assert.Equal(LogsMountNotAnswering, complete.StageKey);
            Assert.Null(complete.Error);
            Assert.NotNull(complete.Context);
            Assert.Equal(logPath, complete.Context!["path"]);

            OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, scanId.Value, AnswerWindow);
            Assert.NotNull(tracked?.FailureReason);
            Assert.Equal(LogsMountNotAnswering, tracked!.FailureReason!.StageKey);
            Assert.Equal(logPath, tracked.FailureReason.Context["path"]);

            OperationRepair savedRepair = harness.StateService.LoadOperationRepairs()
                .Single(repair => repair.Id == scanId.Value);
            Assert.Equal(LogsMountNotAnswering, savedRepair.Error);
            Assert.NotNull(savedRepair.FailureReason);
            Assert.Equal(LogsMountNotAnswering, savedRepair.FailureReason!.StageKey);
            Assert.Equal(logPath, savedRepair.FailureReason.Context["path"]?.ToString());
        }
        finally
        {
            mount?.TrySetResult(true);
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task EvictionRemoval_BulkScopedAndPreStart_PreserveKeyedStageKeyAndContextAsync()
    {
        string root = CreateTempRoot("eviction-removal-keyed");
        TaskCompletionSource<bool>? mount = null;
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            (IConfiguration configuration, DatasourceService datasources, IPathResolver paths, string logPath) =
                await CreateDatasourceSetupAsync(root, schemeOverride: DatasourceSchemeOverrideValues.Monolithic);
            string purgeBinary = paths.GetRustLogPurgePath();
            Directory.CreateDirectory(Path.GetDirectoryName(purgeBinary)!);
            await File.WriteAllTextAsync(purgeBinary, string.Empty);

            await using (AppDbContext seed = await database.Factory.CreateDbContextAsync())
            {
                var download = new Download
                {
                    Service = "steam",
                    ClientIp = "10.0.0.1",
                    StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
                    EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
                    CacheHitBytes = 0,
                    CacheMissBytes = 1024,
                    IsActive = false,
                    IsEvicted = true,
                    SteamAppId = 730,
                    Datasource = "alpha"
                };
                seed.Downloads.Add(download);
                await seed.SaveChangesAsync();
                seed.LogEntries.Add(new LogEntryRecord
                {
                    Timestamp = DateTime.UtcNow.AddMinutes(-6),
                    ClientIp = "10.0.0.1",
                    Service = "steam",
                    Method = "GET",
                    Url = "/depot/731/chunk/a",
                    StatusCode = 200,
                    BytesServed = 1024,
                    CacheStatus = "MISS",
                    Datasource = "alpha",
                    DownloadId = download.Id
                });
                await seed.SaveChangesAsync();
            }

            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            var rustHelper = new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths);
            await using ServiceProvider container = BuildReconciliationContainer(database.Options, harness, notifications);
            using CacheReconciliationService service = CreateReconciliationService(
                container, database.Factory, configuration, datasources, harness, notifications, rustHelper, paths);

            // Bulk removal with a silence-stopped log purge must unwrap and preserve the stop key.
            Task<ScheduledRunReporterTests.CapturedEvent> bulkCompleteTask =
                notifications.WhenEventAsync(SignalREvents.EvictionRemovalComplete);
            Guid bulkOpId = await service.StartBulkEvictionRemovalAsync(CancellationToken.None);
            EvictionRemovalComplete bulkComplete = Assert.IsType<EvictionRemovalComplete>(
                (await bulkCompleteTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(bulkComplete.Success);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, bulkComplete.StageKey);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, bulkComplete.Error);

            OperationInfo? bulkOp = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, bulkOpId, AnswerWindow);
            Assert.NotNull(bulkOp?.FailureReason);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, bulkOp!.FailureReason!.StageKey);
            Assert.Null(bulkOp.ErrorDetail);

            OperationRepair bulkRepair = harness.StateService.LoadOperationRepairs()
                .Single(repair => repair.Id == bulkOpId);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, bulkRepair.Error);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, bulkRepair.FailureReason?.StageKey);

            // Scoped removal with a silence-stopped log purge must also unwrap and preserve the stop key.
            var scopedNotifications = new ScheduledRunReporterTests.CapturingNotificationService();
            await using ServiceProvider scopedContainer = BuildReconciliationContainer(database.Options, harness, scopedNotifications);
            using CacheReconciliationService scopedService = CreateReconciliationService(
                scopedContainer, database.Factory, configuration, datasources, harness, scopedNotifications, rustHelper, paths);

            Task<ScheduledRunReporterTests.CapturedEvent> scopedCompleteTask =
                scopedNotifications.WhenEventAsync(SignalREvents.EvictionRemovalComplete);
            Guid scopedOpId = await scopedService.StartScopedEvictionRemovalAsync(
                EvictionScope.Steam,
                "730",
                "Counter-Strike 2",
                "730",
                CancellationToken.None);
            EvictionRemovalComplete scopedComplete = Assert.IsType<EvictionRemovalComplete>(
                (await scopedCompleteTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(scopedComplete.Success);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, scopedComplete.StageKey);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, scopedComplete.Error);

            OperationInfo? scopedOp = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, scopedOpId, AnswerWindow);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, scopedOp?.FailureReason?.StageKey);
            Assert.Null(scopedOp?.ErrorDetail);

            // Pre-start stalled log mount in StartBulkEvictionRemovalAsync must preserve Context["path"].
            var mountNotifications = new ScheduledRunReporterTests.CapturingNotificationService();
            await using ServiceProvider mountContainer = BuildReconciliationContainer(database.Options, harness, mountNotifications);
            using CacheReconciliationService mountService = CreateReconciliationService(
                mountContainer, database.Factory, configuration, datasources, harness, mountNotifications, rustHelper, paths);

            mount = await StalledCacheMountReasonTests.StallAsync(logPath);
            Task<ScheduledRunReporterTests.CapturedEvent> mountCompleteTask =
                mountNotifications.WhenEventAsync(SignalREvents.EvictionRemovalComplete);
            Guid mountOpId = await mountService.StartBulkEvictionRemovalAsync(CancellationToken.None);
            EvictionRemovalComplete mountComplete = Assert.IsType<EvictionRemovalComplete>(
                (await mountCompleteTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(mountComplete.Success);
            Assert.Equal(LogsMountNotAnswering, mountComplete.StageKey);
            Assert.NotNull(mountComplete.Context);
            Assert.Equal(logPath, mountComplete.Context!["path"]);

            OperationInfo? mountOp = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, mountOpId, AnswerWindow);
            Assert.Equal(LogsMountNotAnswering, mountOp?.FailureReason?.StageKey);
            Assert.Equal(logPath, mountOp?.FailureReason?.Context["path"]);
        }
        finally
        {
            mount?.TrySetResult(true);
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task CorruptionDetection_StalledLogMountDuringRun_EndsOnMountKeyWithPathAsync()
    {
        string root = CreateTempRoot("corruption-detect-mount");
        TaskCompletionSource<bool>? mount = null;
        try
        {
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            (IConfiguration configuration, DatasourceService datasources, IPathResolver basePaths, string logPath) =
                await CreateDatasourceSetupAsync(root, schemeOverride: DatasourceSchemeOverrideValues.Monolithic);
            string corruptionBinary = basePaths.GetRustCorruptionManagerPath();
            Directory.CreateDirectory(Path.GetDirectoryName(corruptionBinary)!);
            await File.WriteAllTextAsync(corruptionBinary, string.Empty);

            bool stalled = false;
            IPathResolver hookedPaths = CreateProxy<IPathResolver>((method, args) =>
            {
                if (method.Name == nameof(IPathResolver.GetRustCorruptionManagerPath) && !stalled)
                {
                    stalled = true;
                    mount = StalledCacheMountReasonTests.StallAsync(logPath).GetAwaiter().GetResult();
                }

                return method.Invoke(basePaths, args);
            });

            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var detection = new CorruptionDetectionService(
                NullLogger<CorruptionDetectionService>.Instance,
                configuration,
                hookedPaths,
                new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processes, hookedPaths, harness.Tracker),
                notifications,
                datasources,
                dbContextFactory: null!,
                harness.Owner,
                harness.Tracker,
                new DatasourceCapabilityService(datasources),
                Idle(),
                new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance, configuration, processes, hookedPaths),
                harness.StateService,
                new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance));

            Task<ScheduledRunReporterTests.CapturedEvent> completeTask =
                notifications.WhenEventAsync(SignalREvents.CorruptionDetectionComplete);
            Guid? opId = await detection.StartDetectionAsync(cancellationToken: CancellationToken.None);
            Assert.True(opId.HasValue, "Corruption detection did not start.");

            CorruptionDetectionComplete complete = Assert.IsType<CorruptionDetectionComplete>(
                (await completeTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(complete.Success);
            Assert.Equal(LogsMountNotAnswering, complete.StageKey);
            Assert.NotNull(complete.Context);
            Assert.Equal(logPath, complete.Context!["path"]);

            OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, opId.Value, AnswerWindow);
            Assert.NotNull(tracked?.FailureReason);
            Assert.Equal(LogsMountNotAnswering, tracked!.FailureReason!.StageKey);
            Assert.Equal(logPath, tracked.FailureReason.Context["path"]);
        }
        finally
        {
            mount?.TrySetResult(true);
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task EpicScheduledRefresh_RejectedRefreshToken_EndsOnRefreshRejectedKeyWithStatusAsync()
    {
        using var fixture = new IntegrationFixture();
        using var handler = new RejectingRefreshEpicHandler();
        using var http = new HttpClient(handler);
        using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance);
        OperationConflictChecker checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var notifications = new ScheduledRunReporterTests.CapturingNotificationService();

        var services = new ServiceCollection();
        services.AddSingleton<IOperationConflictChecker>(checker);
        await using ServiceProvider container = services.BuildServiceProvider();

        var databases = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"epic_refresh_rejected_{Guid.NewGuid():N}").Options);
        using var service = new EpicMappingService(
            NullLogger<EpicMappingService>.Instance,
            new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
            fixture.Epic,
            notifications,
            databases,
            tracker,
            container.GetRequiredService<IServiceScopeFactory>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>());

        // Complete an initial sign-in so saved credentials and tokens exist.
        Task<ScheduledRunReporterTests.CapturedEvent> loginEnded =
            notifications.WhenEventAsync(SignalREvents.IntegrationLoginEnded);
        EpicLoginUrlResponse start = await service.GetAuthorizationUrl(fixture.Owner);
        await service.OnAuthCodeReceivedAsync("code", caller: fixture.Owner, attemptId: start.AttemptId);
        await loginEnded.WaitAsync(AnswerWindow);

        // Wait for the sign-in mapping background task to release _isProcessingInt before scheduling a refresh.
        DateTime releaseDeadline = DateTime.UtcNow + AnswerWindow;
        while (GetField(service, "_isProcessingInt") is int busy && busy != 0)
        {
            Assert.True(DateTime.UtcNow < releaseDeadline, "Epic sign-in mapping did not release.");
            await Task.Delay(25);
        }

        // Expire the access token so RefreshCatalogAsync must call RefreshTokenAsync, which returns 401.
        var activeTokens = (EpicOAuthTokens)GetField(service, "_currentTokens")!;
        activeTokens.ExpiresAt = DateTime.UtcNow.AddMinutes(-5);
        handler.RejectRefresh = true;

        var refreshNotifications = new ScheduledRunReporterTests.CapturingNotificationService();
        SetField(service, "_notifications", refreshNotifications);

        Task<ScheduledRunReporterTests.CapturedEvent> completeTask =
            refreshNotifications.WhenEventAsync(SignalREvents.EpicMappingComplete);
        Assert.True(service.TryStartRefresh(
            RunTrigger.Manual,
            new RunNotice(NotificationMode.All, RunTrigger.Manual)));

        ScheduledRunCompleteEvent complete = Assert.IsType<ScheduledRunCompleteEvent>(
            (await completeTask.WaitAsync(AnswerWindow)).Payload);
        Assert.False(complete.Success);
        Assert.Equal(EpicRefreshRejected, complete.StageKey);
        Assert.Null(complete.Error);
        Assert.NotNull(complete.Context);
        Assert.Equal("Unauthorized", complete.Context!["status"]);

        OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(tracker, complete.OperationId, AnswerWindow);
        Assert.NotNull(tracked?.FailureReason);
        Assert.Equal(EpicRefreshRejected, tracked!.FailureReason!.StageKey);
        Assert.Equal("Unauthorized", tracked.FailureReason.Context["status"]);
    }

    [Fact]
    public async Task SteamPicsCrawl_SessionFatalLogonException_EndsOnLogonStageKeyWithResultAsync()
    {
        string root = CreateTempRoot("steam-logon-keyed");
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            Directory.CreateDirectory(paths.GetPicsDirectory());

            using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var tracker = new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance);
            OperationConflictChecker checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
            var queue = new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance);
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();

            var services = new ServiceCollection();
            services.AddScoped(_ => new AppDbContext(database.Options));
            services.AddTransient<IOperationWaitlist>(_ => queue);
            services.AddSingleton<IOperationConflictChecker>(checker);
            await using ServiceProvider container = services.BuildServiceProvider();
            IServiceScopeFactory scopes = container.GetRequiredService<IServiceScopeFactory>();

            var clients = new SingleHandlerHttpClients(new HttpClientHandler());
            using var steamStore = new SteamService(clients.CreateClient(string.Empty), NullLogger<SteamService>.Instance);
            StateService state = StateTestMethods.CreateStateService(root);
            var storage = (SteamAuthStorageService)GetField(state, "_steamAuthStorage")!;
            var pics = new PicsDataService(NullLogger<PicsDataService>.Instance, scopes, paths, state);
            state.UpdateState(saved => saved.SetupCompleted = true);

            using var service = new SteamKit2Service(
                NullLogger<SteamKit2Service>.Instance,
                scopes,
                steamStore,
                pics,
                state,
                clients,
                notifications,
                new SteamWebApiService(NullLogger<SteamWebApiService>.Instance, clients, storage),
                storage,
                tracker,
                new PrefillCacheService(database.Factory, NullLogger<PrefillCacheService>.Instance));

            SetField(service, "_initialized", true);
            SetField(service, "_isRunning", true);
            typeof(SteamKit2Service)
                .GetMethod("InitializeSteamClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(service, null);
            var client = (SteamClient)GetField(service, "_steamClient")!;
            typeof(SteamKit2.Internal.CMClient)
                .GetProperty(nameof(SteamKit2.Internal.CMClient.IsConnected))!
                .SetValue(client, true);
            SetField(service, "_isLoggedOn", false);

            Task<ScheduledRunReporterTests.CapturedEvent> completeTask =
                notifications.WhenEventAsync(SignalREvents.DepotMappingComplete);
            Assert.True(service.TryStartRebuild(incrementalOnly: false, notice: new RunNotice(NotificationMode.All, RunTrigger.Manual), cancellationToken: CancellationToken.None));

            // Wait until LogonLockedAsync creates _loggedOnTcs, then fault it with a session-fatal SteamLogonException.
            TaskCompletionSource? logonTcs = null;
            DateTime waitDeadline = DateTime.UtcNow + AnswerWindow;
            while (logonTcs is null && DateTime.UtcNow < waitDeadline)
            {
                logonTcs = GetField(service, "_loggedOnTcs") as TaskCompletionSource;
                if (logonTcs is null)
                {
                    await Task.Delay(20);
                }
            }
            Assert.NotNull(logonTcs);
            logonTcs!.TrySetException(new SteamLogonException(
                "Unable to log into Steam: AccountLogonDenied.",
                "AuthenticationRequired",
                SteamLoginFailed,
                "AccountLogonDenied",
                "Invalid",
                isTransient: false));

            DepotMappingComplete complete = Assert.IsType<DepotMappingComplete>(
                (await completeTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(complete.Success);
            Assert.Equal(SteamLoginFailed, complete.StageKey);
            Assert.Null(complete.Error);
            Assert.NotNull(complete.Context);
            Assert.Equal("AccountLogonDenied", complete.Context!["result"]);

            OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(tracker, complete.OperationId!.Value, AnswerWindow);
            Assert.NotNull(tracked?.FailureReason);
            Assert.Equal(SteamLoginFailed, tracked!.FailureReason!.StageKey);
            Assert.Equal("AccountLogonDenied", tracked.FailureReason.Context["result"]);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteamPicsCrawl_ConnectFailure_EndsOnHostUnreachableWithHostAndToastAsync(bool timedOut)
    {
        string root = CreateTempRoot("steam-connect-unreachable");
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            Directory.CreateDirectory(paths.GetPicsDirectory());

            using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var tracker = new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance);
            OperationConflictChecker checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
            var queue = new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance);
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();

            var services = new ServiceCollection();
            services.AddScoped(_ => new AppDbContext(database.Options));
            services.AddTransient<IOperationWaitlist>(_ => queue);
            services.AddSingleton<IOperationConflictChecker>(checker);
            await using ServiceProvider container = services.BuildServiceProvider();
            IServiceScopeFactory scopes = container.GetRequiredService<IServiceScopeFactory>();

            var clients = new SingleHandlerHttpClients(new HttpClientHandler());
            using var steamStore = new SteamService(clients.CreateClient(string.Empty), NullLogger<SteamService>.Instance);
            StateService state = StateTestMethods.CreateStateService(root);
            var storage = (SteamAuthStorageService)GetField(state, "_steamAuthStorage")!;
            var pics = new PicsDataService(NullLogger<PicsDataService>.Instance, scopes, paths, state);
            state.UpdateState(saved => saved.SetupCompleted = true);

            using var service = new SteamKit2Service(
                NullLogger<SteamKit2Service>.Instance,
                scopes,
                steamStore,
                pics,
                state,
                clients,
                notifications,
                new SteamWebApiService(NullLogger<SteamWebApiService>.Instance, clients, storage),
                storage,
                tracker,
                new PrefillCacheService(database.Factory, NullLogger<PrefillCacheService>.Instance));

            SetField(service, "_initialized", true);
            SetField(service, "_isRunning", true);
            typeof(SteamKit2Service)
                .GetMethod("InitializeSteamClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(service, null);
            SteamConfiguration configuration = SteamConfiguration.Create(config => config.WithDirectoryFetch(false));
            var client = new SteamClient(configuration);
            SetField(service, "_steamClient", client);
            SetField(service, "_steamApps", client.GetHandler<SteamApps>());
            SetField(service, "_steamUser", client.GetHandler<SteamUser>());
            SetField(service, "_isLoggedOn", false);

            Task<ScheduledRunReporterTests.CapturedEvent> completeTask =
                notifications.WhenEventAsync(SignalREvents.DepotMappingComplete);
            Assert.True(service.TryStartRebuild(incrementalOnly: false, notice: new RunNotice(NotificationMode.All, RunTrigger.Manual), cancellationToken: CancellationToken.None));

            try
            {
                int attempts = await SteamLoginOperationLifetimeTests.FailConnectAttemptsAsync(service, completeTask, timedOut);

                DepotMappingComplete complete = Assert.IsType<DepotMappingComplete>(
                    (await completeTask.WaitAsync(AnswerWindow)).Payload);
                Assert.Equal(timedOut ? 1 : 3, attempts);
                Assert.False(complete.Success);
                Assert.Equal("errors.http.hostUnreachable", complete.StageKey);
                Assert.Null(complete.Error);
                Assert.NotNull(complete.Context);
                Assert.Equal("Steam", complete.Context!["host"]);

                OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(tracker, complete.OperationId!.Value, AnswerWindow);
                Assert.NotNull(tracked?.FailureReason);
                Assert.Equal("errors.http.hostUnreachable", tracked!.FailureReason!.StageKey);
                Assert.Equal("Steam", tracked.FailureReason.Context["host"]);

                Assert.Contains(notifications.Events, captured =>
                    captured.EventName == SignalREvents.SteamSessionError
                    && captured.Payload is not null
                    && captured.Payload.GetType().GetProperty("stageKey")?.GetValue(captured.Payload) as string == "errors.http.hostUnreachable"
                    && captured.Payload.GetType().GetProperty("context")?.GetValue(captured.Payload) is Dictionary<string, object?> toastContext
                    && toastContext.TryGetValue("host", out object? host)
                    && Equals(host, "Steam"));
            }
            finally
            {
                client.Disconnect();
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteamPicsCrawl_FullRebuildAppListFailure_EndsOnKeyedReasonAsync(bool dnsFailure)
    {
        string root = CreateTempRoot(dnsFailure ? "steam-applist-dns" : "steam-applist-503");
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            Directory.CreateDirectory(paths.GetPicsDirectory());

            using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var tracker = new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance);
            OperationConflictChecker checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
            var queue = new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance);
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();

            var services = new ServiceCollection();
            services.AddScoped(_ => new AppDbContext(database.Options));
            services.AddTransient<IOperationWaitlist>(_ => queue);
            services.AddSingleton<IOperationConflictChecker>(checker);
            await using ServiceProvider container = services.BuildServiceProvider();
            IServiceScopeFactory scopes = container.GetRequiredService<IServiceScopeFactory>();

            HttpMessageHandler handler = dnsFailure
                ? new StubHttpMessageHandler((_, _) => throw StubHttpMessageHandler.UnreachableException(timeout: false, "api.steampowered.com"))
                : new StubHttpMessageHandler((_, _) => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
            var clients = new SingleHandlerHttpClients(handler);
            using var steamStore = new SteamService(clients.CreateClient(string.Empty), NullLogger<SteamService>.Instance);
            StateService state = StateTestMethods.CreateStateService(root);
            var storage = (SteamAuthStorageService)GetField(state, "_steamAuthStorage")!;
            var pics = new PicsDataService(NullLogger<PicsDataService>.Instance, scopes, paths, state);
            state.UpdateState(saved => saved.SetupCompleted = true);

            using var service = new SteamKit2Service(
                NullLogger<SteamKit2Service>.Instance,
                scopes,
                steamStore,
                pics,
                state,
                clients,
                notifications,
                new SteamWebApiService(NullLogger<SteamWebApiService>.Instance, clients, storage),
                storage,
                tracker,
                new PrefillCacheService(database.Factory, NullLogger<PrefillCacheService>.Instance));

            SetField(service, "_initialized", true);
            SetField(service, "_isRunning", true);
            typeof(SteamKit2Service)
                .GetMethod("InitializeSteamClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(service, null);
            LogOnAnonymously(service);

            Task<ScheduledRunReporterTests.CapturedEvent> completeTask =
                notifications.WhenEventAsync(SignalREvents.DepotMappingComplete);
            Assert.True(service.TryStartRebuild(incrementalOnly: false, notice: new RunNotice(NotificationMode.All, RunTrigger.Manual), cancellationToken: CancellationToken.None));

            DepotMappingComplete complete = Assert.IsType<DepotMappingComplete>(
                (await completeTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(complete.Success);
            string expectedKey = dnsFailure
                ? "errors.http.hostUnreachable"
                : "management.depotMapping.modes.fullWebApiRequiredHelp";
            Assert.Equal(expectedKey, complete.StageKey);
            Assert.Null(complete.Error);
            if (dnsFailure)
            {
                Assert.NotNull(complete.Context);
                Assert.Equal("api.steampowered.com", complete.Context!["host"]);
            }

            OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(tracker, complete.OperationId!.Value, AnswerWindow);
            Assert.NotNull(tracked?.FailureReason);
            Assert.Equal(expectedKey, tracked!.FailureReason!.StageKey);
            if (dnsFailure)
            {
                Assert.Equal("api.steampowered.com", tracked.FailureReason.Context["host"]);
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RustLogRemoval_SilenceStopAndStalledLogMount_EndsLiveAndSavedRepairOnKeyAndContextAsync()
    {
        string root = CreateTempRoot("rust-log-removal-keyed");
        TaskCompletionSource<bool>? mount = null;
        try
        {
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            (IConfiguration configuration, DatasourceService datasources, IPathResolver paths, string logPath) =
                await CreateDatasourceSetupAsync(root, schemeOverride: DatasourceSchemeOverrideValues.Monolithic);

            // Case 1: silence stop from ExecuteTrackedProcessWithProgressEventsAsync.
            var silenceNotifications = new ScheduledRunReporterTests.CapturingNotificationService();
            CacheManagementService cacheManager = OperationRepairTests.NewCacheScanService(
                Path.Combine(root, "cached_cache_scan_1.json"),
                harness.Owner,
                harness.StateService,
                silenceNotifications);
            SetField(cacheManager, "_cacheLock", new SemaphoreSlim(1, 1));
            using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var silenceRemoval = new RustLogRemovalService(
                NullLogger<RustLogRemovalService>.Instance,
                paths,
                silenceNotifications,
                cacheManager,
                new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths),
                new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance, configuration, processes, paths),
                dbContextFactory: null!,
                datasources,
                harness.Tracker,
                harness.StateService,
                harness.Owner,
                new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance));

            Task<ScheduledRunReporterTests.CapturedEvent> silenceCompleteTask =
                silenceNotifications.WhenEventAsync(SignalREvents.LogRemovalComplete);
            Guid? silenceOpId = await silenceRemoval.StartRemovalForDatasourceInBackgroundAsync("steam", "alpha");
            Assert.True(silenceOpId.HasValue, "Log removal did not start.");

            LogRemovalComplete silenceComplete = Assert.IsType<LogRemovalComplete>(
                (await silenceCompleteTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(silenceComplete.Success);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, silenceComplete.StageKey);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, silenceComplete.Message);

            OperationInfo? silenceOp = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, silenceOpId.Value, AnswerWindow);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, silenceOp?.FailureReason?.StageKey);
            OperationRepair silenceRepair = harness.StateService.LoadOperationRepairs()
                .Single(repair => repair.Id == silenceOpId.Value);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, silenceRepair.Error);
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, silenceRepair.FailureReason?.StageKey);

            // Case 2: stalled log mount during RunLogRemovalStepAsync.
            var mountNotifications = new ScheduledRunReporterTests.CapturingNotificationService();
            CacheManagementService mountCacheManager = OperationRepairTests.NewCacheScanService(
                Path.Combine(root, "cached_cache_scan_2.json"),
                harness.Owner,
                harness.StateService,
                mountNotifications);
            SetField(mountCacheManager, "_cacheLock", new SemaphoreSlim(1, 1));
            var mountRemoval = new RustLogRemovalService(
                NullLogger<RustLogRemovalService>.Instance,
                paths,
                mountNotifications,
                mountCacheManager,
                new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths),
                new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance, configuration, processes, paths),
                dbContextFactory: null!,
                datasources,
                harness.Tracker,
                harness.StateService,
                harness.Owner,
                new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance));

            mount = await StalledCacheMountReasonTests.StallAsync(logPath);
            Task<ScheduledRunReporterTests.CapturedEvent> mountCompleteTask =
                mountNotifications.WhenEventAsync(SignalREvents.LogRemovalComplete);
            Guid? mountOpId = await mountRemoval.StartRemovalForDatasourceInBackgroundAsync("steam", "alpha");
            Assert.True(mountOpId.HasValue, "Log removal did not start on stalled log mount.");

            LogRemovalComplete mountComplete = Assert.IsType<LogRemovalComplete>(
                (await mountCompleteTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(mountComplete.Success);
            Assert.Equal(LogsMountNotAnswering, mountComplete.StageKey);
            Assert.NotNull(mountComplete.Context);
            Assert.Equal(logPath, mountComplete.Context!["path"]);

            OperationInfo? mountOp = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, mountOpId.Value, AnswerWindow);
            Assert.Equal(LogsMountNotAnswering, mountOp?.FailureReason?.StageKey);
            Assert.Equal(logPath, mountOp?.FailureReason?.Context["path"]);
            OperationRepair mountRepair = harness.StateService.LoadOperationRepairs()
                .Single(repair => repair.Id == mountOpId.Value);
            Assert.Equal(LogsMountNotAnswering, mountRepair.Error);
            Assert.Equal(LogsMountNotAnswering, mountRepair.FailureReason?.StageKey);
            Assert.Equal(logPath, mountRepair.FailureReason?.Context["path"]?.ToString());
        }
        finally
        {
            mount?.TrySetResult(true);
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task GameCacheDetection_StalledLogMount_PreservesContextPathAndFailureReasonAsync()
    {
        string root = CreateTempRoot("game-detect-mount");
        TaskCompletionSource<bool>? mount = null;
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            (IConfiguration _, DatasourceService datasources, IPathResolver basePaths, string logPath) =
                await CreateDatasourceSetupAsync(root, schemeOverride: DatasourceSchemeOverrideValues.Monolithic);

            bool stalled = false;
            var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
            ISignalRNotificationService hookedNotifications = CreateProxy<ISignalRNotificationService>((method, args) =>
            {
                if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                    && args is [string eventName, ..]
                    && eventName == SignalREvents.GameDetectionStarted
                    && !stalled)
                {
                    stalled = true;
                    mount = StalledCacheMountReasonTests.StallAsync(logPath).GetAwaiter().GetResult();
                }

                return method.Invoke(notifications, args);
            });

            using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var rustHelper = new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processes, basePaths, harness.Tracker);
            using GameCacheDetectionService detection = CreateGameDetectionService(
                basePaths, harness, database.Factory, rustHelper, hookedNotifications, datasources, harness.Tracker);

            Task<ScheduledRunReporterTests.CapturedEvent> completeTask =
                notifications.WhenEventAsync(SignalREvents.GameDetectionComplete);
            Guid? opId = await detection.StartDetectionAsync(
                new RunNotice(NotificationMode.All, RunTrigger.Manual),
                incremental: false);
            Assert.True(opId.HasValue, "Game cache detection did not start.");

            GameDetectionComplete complete = Assert.IsType<GameDetectionComplete>(
                (await completeTask.WaitAsync(AnswerWindow)).Payload);
            Assert.False(complete.Success);
            Assert.Equal(LogsMountNotAnswering, complete.StageKey);
            Assert.NotNull(complete.Context);
            Assert.Equal(logPath, complete.Context!["path"]);

            OperationInfo? tracked = await StalledCacheMountReasonTests.EndedAsync(harness.Tracker, opId.Value, AnswerWindow);
            Assert.NotNull(tracked?.FailureReason);
            Assert.Equal(LogsMountNotAnswering, tracked!.FailureReason!.StageKey);
            Assert.Equal(logPath, tracked.FailureReason.Context["path"]);

            OperationRepair savedRepair = harness.StateService.LoadOperationRepairs()
                .Single(repair => repair.Id == opId.Value);
            Assert.Equal(LogsMountNotAnswering, savedRepair.Error);
            Assert.NotNull(savedRepair.FailureReason);
            Assert.Equal(LogsMountNotAnswering, savedRepair.FailureReason!.StageKey);
            Assert.Equal(logPath, savedRepair.FailureReason.Context["path"]?.ToString());
        }
        finally
        {
            mount?.TrySetResult(true);
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task CorruptionLogStepAndOrphanedDownloadRemoval_BroadcastServiceCountsChangedAfterReleasingLockAsync()
    {
        string root = CreateTempRoot("log-lock-service-counts");
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            (IConfiguration configuration, DatasourceService datasources, IPathResolver paths, string _) =
                await CreateDatasourceSetupAsync(root, schemeOverride: DatasourceSchemeOverrideValues.Monolithic);
            ResolvedDatasource datasource = datasources.GetDatasource("alpha")!;

            // Part 1: RunCorruptionLogStepAsync releases the Rewrite lock before broadcasting ServiceCountsChanged (even on failure).
            int corruptionBroadcasts = 0;
            bool lockFreeDuringCorruptionBroadcast = false;
            ISignalRNotificationService corruptionNotifier = CreateProxy<ISignalRNotificationService>((method, args) =>
            {
                if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                    && args is [string eventName, ..]
                    && eventName == SignalREvents.ServiceCountsChanged)
                {
                    Interlocked.Increment(ref corruptionBroadcasts);
                    return VerifyReadLockFreeAsync(harness.Owner, value => lockFreeDuringCorruptionBroadcast = value);
                }

                return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
            });

            Guid corruptionOpId = Guid.NewGuid();
            Guid scanId = Guid.NewGuid();
            await harness.Owner.PrepareRepairAsync(new OperationRepair
            {
                Id = corruptionOpId,
                Type = OperationType.CorruptionRemoval,
                Name = "Corruption Removal",
                StartedAt = DateTime.UtcNow,
                Corruption = new CorruptionRepair
                {
                    ScanId = scanId,
                    ContractVersion = CorruptionReport.SupportedContractVersion,
                    DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
                    Service = "steam"
                },
                Removal = new RemovalRepair
                {
                    EntityKey = "steam",
                    EntityName = "steam",
                    EntityKind = "service",
                    Service = "steam",
                    DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
                    CorruptionScanId = scanId
                },
                Target = new CacheRepairTarget { Service = "steam" },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = datasource.Name,
                        LogRoot = datasource.LogPath,
                        CacheRoot = datasource.CachePath,
                        KeyScheme = "monolithic",
                        ApplyCorruptionCandidates = true
                    }
                ]
            }, CancellationToken.None);

            string evidence = Path.Combine(root, "evidence.json");
            await File.WriteAllTextAsync(evidence, "{}");
            using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var corruptionService = new CorruptionDetectionService(
                NullLogger<CorruptionDetectionService>.Instance,
                configuration,
                paths,
                new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths),
                corruptionNotifier,
                datasources,
                dbContextFactory: null!,
                harness.Owner,
                harness.Tracker,
                new DatasourceCapabilityService(datasources),
                Idle(),
                new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance, configuration, processes, paths),
                harness.StateService,
                new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance));

            await Assert.ThrowsAnyAsync<Exception>(() => corruptionService.RunCorruptionLogStepAsync(
                corruptionOpId, datasource, "steam", evidence, "monolithic",
                onProgress: null, CancellationToken.None).WaitAsync(AnswerWindow));

            Assert.Equal(1, corruptionBroadcasts);
            Assert.True(lockFreeDuringCorruptionBroadcast,
                "ServiceCountsChanged fired while the Rewrite log lock was still held.");

            // Part 2: RemoveOrphanedDownloadsAsync broadcasts ServiceCountsChanged after releasing the Rows lock (success and failure).
            int orphanBroadcasts = 0;
            bool lockFreeDuringOrphanBroadcast = false;
            ISignalRNotificationService orphanNotifier = CreateProxy<ISignalRNotificationService>((method, args) =>
            {
                if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                    && args is [string eventName, ..]
                    && eventName == SignalREvents.ServiceCountsChanged)
                {
                    Interlocked.Increment(ref orphanBroadcasts);
                    return VerifyReadLockFreeAsync(harness.Owner, value => lockFreeDuringOrphanBroadcast = value);
                }

                return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
            });

            var rustHelper = new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths);
            await using ServiceProvider container = BuildReconciliationContainer(database.Options, harness, orphanNotifier);
            using CacheReconciliationService reconciliation = CreateReconciliationService(
                container, database.Factory, configuration, datasources, harness, orphanNotifier, rustHelper, paths);

            await using (AppDbContext db = await database.Factory.CreateDbContextAsync())
            {
                await reconciliation.RemoveOrphanedDownloadsAsync(db, Array.Empty<long>(), CancellationToken.None);
            }

            Assert.Equal(1, orphanBroadcasts);
            Assert.True(lockFreeDuringOrphanBroadcast,
                "ServiceCountsChanged fired while the Rows log lock was still held after success.");

            // Failure path: disposed context throws inside the lock scope, lock must still release before broadcast.
            lockFreeDuringOrphanBroadcast = false;
            AppDbContext disposedContext = await database.Factory.CreateDbContextAsync();
            await disposedContext.DisposeAsync();
            await Assert.ThrowsAnyAsync<Exception>(() =>
                reconciliation.RemoveOrphanedDownloadsAsync(disposedContext, [999999L], CancellationToken.None));

            Assert.Equal(2, orphanBroadcasts);
            Assert.True(lockFreeDuringOrphanBroadcast,
                "ServiceCountsChanged fired while the Rows log lock was still held after failure.");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static async Task VerifyReadLockFreeAsync(OperationStateService owner, Action<bool> record)
    {
        using var checkCts = new CancellationTokenSource();
        checkCts.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using IAsyncDisposable readLock = await owner.LockLogFilesAsync(
                operationId: null,
                OperationType.LogRemoval,
                LogFileLockKind.Read,
                checkCts.Token);
            record(true);
        }
        catch (OperationCanceledException) when (checkCts.IsCancellationRequested)
        {
            record(false);
        }
    }

    private static async Task<(IConfiguration Configuration, DatasourceService Datasources, IPathResolver Paths, string LogPath)>
        CreateDatasourceSetupAsync(string root, string schemeOverride)
    {
        string logs = Path.Combine(root, "alpha-logs");
        string cache = Path.Combine(root, "alpha-cache");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(cache);
        await File.WriteAllTextAsync(Path.Combine(logs, "access.log"), "[steam] GET /depot/731/chunk/a HTTP/1.1\n");

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cache,
                ["LanCache:DataSources:0:LogPath"] = logs,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["LanCache:DataSources:0:SchemeOverride"] = schemeOverride,
                ["NginxLogRotation:Enabled"] = "false"
            })
            .Build();
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
        Directory.CreateDirectory(paths.GetOperationsDirectory());
        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
        return (configuration, datasources, paths, logs);
    }

    private static ServiceProvider BuildReconciliationContainer(
        DbContextOptions<AppDbContext> dbOptions,
        OperationRepairTests.RepairHarness harness,
        ISignalRNotificationService notifications)
    {
        var checker = new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(harness.Tracker, checker, NullLogger<OperationWaitlistService>.Instance);
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(dbOptions));
        services.AddSingleton(harness.Owner);
        services.AddSingleton<IOperationConflictChecker>(checker);
        services.AddSingleton<IOperationWaitlist>(queue);
        services.AddSingleton(notifications);
        return services.BuildServiceProvider();
    }

    private static CacheReconciliationService CreateReconciliationService(
        ServiceProvider container,
        IDbContextFactory<AppDbContext> contexts,
        IConfiguration configuration,
        DatasourceService datasources,
        OperationRepairTests.RepairHarness harness,
        ISignalRNotificationService notifications,
        RustProcessHelper rustHelper,
        IPathResolver paths)
    {
        var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
        GameCacheDetectionService detection = CreateGameDetectionService(
            paths, harness, contexts, rustHelper, notifications, datasources, harness.Tracker);
        return new CacheReconciliationService(
            container,
            NullLogger<CacheReconciliationService>.Instance,
            configuration,
            datasources,
            harness.StateService,
            notifications,
            harness.Tracker,
            rustHelper,
            new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance, configuration, processes, paths),
            paths,
            gameCacheDetectionDataService: null!,
            gameCacheDetectionService: detection,
            evictedDetectionPreservationService: null!,
            operationQueue: container.GetRequiredService<IOperationWaitlist>(),
            applicationLifetime: DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
            capabilityService: new DatasourceCapabilityService(datasources),
            cacheScanGate: Idle());
    }

    private static GameCacheDetectionService CreateGameDetectionService(
        IPathResolver paths,
        OperationRepairTests.RepairHarness harness,
        IDbContextFactory<AppDbContext> contexts,
        RustProcessHelper rustHelper,
        ISignalRNotificationService notifications,
        DatasourceService datasources,
        UnifiedOperationTracker tracker)
    {
        return new GameCacheDetectionService(
            NullLogger<GameCacheDetectionService>.Instance,
            paths,
            harness.Owner,
            contexts,
            detectionDataService: null!,
            evictedDetectionPreservationService: null!,
            unknownGameResolutionService: null!,
            rustHelper,
            notifications,
            datasources,
            new DatasourceCapabilityService(datasources),
            tracker,
            Idle(),
            harness.StateService,
            new OperationConflictChecker(tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance),
            new BattleNetMappingStartupResolveService(
                new BattleNetMappingService(
                    contexts,
                    notifications,
                    tracker,
                    NullLogger<BattleNetMappingService>.Instance),
                NullLogger<BattleNetMappingStartupResolveService>.Instance));
    }

    private static string CreateTempRoot(string label)
    {
        string root = Path.Combine(Path.GetTempPath(), $"lm-keyed-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class RejectingRefreshEpicHandler : HttpMessageHandler
    {
        public bool RejectRefresh { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                string body = request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                if (RejectRefresh && body.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("""{"errorCode":"invalid_grant"}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"access_token":"access","refresh_token":"refresh","expires_at":"{{DateTime.UtcNow.AddHours(1):O}}","refresh_expires":28800,"expires_in":3600,"displayName":"owner","account_id":"epic-1"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path.EndsWith("/launcher/api/public/assets/Windows", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
