using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A detection scan asked while the start-up Blizzard naming pass runs waits for that pass, so the
/// downloads an upgrade left unnamed are named before the scan reads them. Where the pass is never
/// started (no database, or background services disabled) a scan runs at once. Each scan here fails
/// at once on its missing database when it runs, so its operation leaving Running marks that moment.
/// </summary>
public sealed class GameDetectionStartupPassWaitTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-detect-startup-pass-" + Guid.NewGuid().ToString("N"));
    private readonly ISignalRNotificationService _notifications =
        DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp tree the OS still holds open is not this test's concern.
        }
    }

    [Fact]
    public async Task AScanRunsAtOnceWhenTheStartupPassNeverStartedAsync()
    {
        await using var repairs = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(_root, "state"));
        using var startupPass = NewStartupPass(repairs);

        Assert.True(startupPass.WaitForFirstPassAsync(CancellationToken.None).IsCompletedSuccessfully);

        using var detection = NewDetection(repairs, startupPass);
        var operationId = await detection.StartDetectionAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual));
        await WaitUntilEndedAsync(repairs.Tracker, operationId!.Value);
    }

    [Fact]
    public async Task AScanAskedWhileTheStartupPassRunsWaitsForThePassAsync()
    {
        await using var repairs = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(_root, "state"));
        using var startupPass = NewStartupPass(repairs);
        await startupPass.StartAsync(CancellationToken.None);

        using var detection = NewDetection(repairs, startupPass);
        var operationId = await detection.StartDetectionAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual));

        // The pass sits in its 30 s start delay, so the scan has not run.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.Equal(OperationStatus.Running, repairs.Tracker.GetOperation(operationId!.Value)!.Status);

        // Stopping cancels the pass; the pass's finally releases the waiting scan, which then runs.
        await startupPass.StopAsync(CancellationToken.None);
        await WaitUntilEndedAsync(repairs.Tracker, operationId.Value);
    }

    private BattleNetMappingStartupResolveService NewStartupPass(OperationRepairTests.RepairHarness repairs) =>
        new(
            new BattleNetMappingService(
                null!,
                _notifications,
                repairs.Tracker,
                NullLogger<BattleNetMappingService>.Instance),
            NullLogger<BattleNetMappingStartupResolveService>.Instance);

    /// <summary>
    /// A detection over one log source with an access log, so its capability gate lets a start through.
    /// </summary>
    private GameCacheDetectionService NewDetection(
        OperationRepairTests.RepairHarness repairs,
        BattleNetMappingStartupResolveService startupPass)
    {
        var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        var datasources = new DatasourceService(new ConfigurationBuilder().Build(), paths, NullLogger<DatasourceService>.Instance);
        var datasource = Assert.Single(datasources.GetDatasources());
        Directory.CreateDirectory(datasource.LogPath);
        File.WriteAllText(Path.Combine(datasource.LogPath, "access.log"), string.Empty);
        return new GameCacheDetectionService(
            NullLogger<GameCacheDetectionService>.Instance,
            paths,
            repairs.Owner,
            dbContextFactory: null!,
            detectionDataService: null!,
            evictedDetectionPreservationService: null!,
            unknownGameResolutionService: null!,
            rustProcessHelper: null!,
            _notifications,
            datasources,
            new DatasourceCapabilityService(datasources),
            repairs.Tracker,
            CacheScanGateHarness.Idle(),
            repairs.StateService,
            new OperationConflictChecker(repairs.Tracker, repairs.Owner, NullLogger<OperationConflictChecker>.Instance),
            startupPass);
    }

    private static async Task WaitUntilEndedAsync(UnifiedOperationTracker tracker, Guid operationId)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (tracker.GetOperation(operationId)?.Status == OperationStatus.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.NotEqual(OperationStatus.Running, tracker.GetOperation(operationId)?.Status);
    }
}
