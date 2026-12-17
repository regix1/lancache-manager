using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// How a game or service removal ends when its log steps or its detection row delete fail after the cache steps ran.
/// </summary>
public sealed class RemovalLogStepOutcomeTests
{
    private const long SteamAppId = 570;

    [Fact]
    public async Task AKeyedLogRefusalFailsTheRunWhateverTheDatasourceOrderAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(
            CanceledClearCacheScanTests.NewRoot("keyed-log-refusal-order"),
            OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            RemovalLogStepTests.AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }

        // Alpha's log step meets an unkeyed fault first, then beta's import cannot read every log,
        // which is refused by its key.
        harness.Importer.OnRead = datasource => string.Equals(datasource.Name, "alpha", StringComparison.OrdinalIgnoreCase)
            ? Task.FromException<bool>(new InvalidOperationException("Injected database fault in alpha's log step."))
            : Task.FromResult(false);

        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            RemovalLogStepTests.Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    RemovalLogStepTests.Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);

        Assert.True(
            terminal.Status == OperationStatus.Failed && terminal.Message == "errors.unmappedRemoval.logsBehind",
            $"both cache steps deleted the files, alpha's log step faulted and beta's was refused as logs behind, yet the run ended {terminal.Status} ({terminal.Message}) instead of Failed by beta's key");
    }

    [Fact]
    public async Task AGameRemovalWhoseCacheStepFaultsOnEveryDatasourceEndsByTheFatalKeyAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(
            CanceledClearCacheScanTests.NewRoot("cache-step-fatal-ending"),
            OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            RemovalLogStepTests.AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }

        // Both cache steps fail with an error that has no key of its own.
        rust.OnRemoverRun = _ => throw new InvalidOperationException("Injected cache step failure.");

        var controller = new GamesController(
            gameCacheDetectionService: null!,
            gameDetectionService: null!,
            cacheManagementService: harness.Manager,
            notifications: harness.NotificationService,
            logger: NullLogger<GamesController>.Instance,
            pathResolver: null!,
            operationTracker: harness.Tracker,
            operationQueue: null!,
            capabilityService: null!,
            cacheScanGate: CacheScanGateHarness.Idle(),
            services: null!);
        Func<Guid, CancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task>,
            Task<CacheManagementService.GameCacheRemovalReport>> removeFunc =
            (operationId, cancellationToken, onProgress) => harness.Manager.RemoveGameFromCacheAsync(
                SteamAppId,
                onProgress,
                operationId,
                cancellationToken);
        Func<long, Task> onSuccess = _ => Task.CompletedTask;
        Func<CancellationToken, Task> preflightAsync = _ => Task.CompletedTask;

        var operationId = await (Task<Guid>)typeof(GamesController)
            .GetMethod("StartRemovalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(
                controller,
                [SteamAppId.ToString(), "Dota 2", "Game Removal: Dota 2", SteamAppId, "steam", null, null, null, removeFunc, preflightAsync, onSuccess])!;
        var terminal = await harness.WaitForTerminalAsync(operationId);
        SignalRNotifications.GameRemovalComplete? complete = null;
        for (var attempt = 0; attempt < 400 && complete is null; attempt++)
        {
            complete = harness.ReadMessages()
                .Select(message => message.Value)
                .OfType<SignalRNotifications.GameRemovalComplete>()
                .SingleOrDefault();
            await Task.Delay(25);
        }

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.NotNull(complete);
        Assert.Equal("signalr.gameRemove.error.fatal", complete.StageKey);
        Assert.Null(complete.Error);
        Assert.Equal("Injected cache step failure.", complete.Context!["errorDetail"]?.ToString());
        Assert.Equal("signalr.generic.failedWithDetail", terminal.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AServiceRemovalWhoseDetectionDeleteFaultedHealsInItsRepairOrLeavesTheRepairCompletedAsync(int refusedDeletes)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(
            CanceledClearCacheScanTests.NewRoot("service-detection-delete-repair"),
            OperationType.ServiceRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            RemovalLogStepTests.AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            seed.CachedServiceDetections.Add(new CachedServiceDetection { ServiceName = "steam" });
            await seed.SaveChangesAsync();
        }

        // With one refusal the run's own delete meets a database fault and the repair's repeat
        // delete succeeds; with two, the repair's repeat delete meets one too.
        var refusal = $$"""
            CREATE SEQUENCE refuse_service_detection_delete_count;
            CREATE FUNCTION refuse_service_detection_delete() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('refuse_service_detection_delete_count') <= {{refusedDeletes}} THEN
                    RAISE EXCEPTION 'the service detection row delete was refused';
                END IF;
                RETURN OLD;
            END
            $$;
            CREATE TRIGGER refuse_service_detection_delete BEFORE DELETE ON "CachedServiceDetections"
                FOR EACH ROW EXECUTE FUNCTION refuse_service_detection_delete();
            """;
        await using (var triggerContext = rust.Contexts.CreateDbContext())
        {
            await triggerContext.Database.ExecuteSqlRawAsync(refusal);
        }

        var config = harness.CreateConfig(
            OperationType.ServiceRemoval,
            RemovalLogStepTests.Metrics(OperationType.ServiceRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var service = await harness.Manager.RemoveServiceFromCacheAsync(
                    "steam",
                    RemovalLogStepTests.Progress(report),
                    operationId,
                    removalMode: null,
                    cancellationToken);
                return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.True(
            terminal.Status == OperationStatus.Completed,
            $"the service's files and history were gone and only the detection row delete faulted, yet the run ended {terminal.Status} ({terminal.Message})");
        Assert.Equal(OperationRepairPhase.Completed, repair.Phase);
        await using var check = rust.Contexts.CreateDbContext();
        var listed = await check.CachedServiceDetections.AnyAsync(detection => detection.ServiceName == "steam");
        if (refusedDeletes == 1)
        {
            Assert.False(listed, "the detection row delete faulted once in the run and the repair after it did not delete the row again, so the removed service stays listed");
        }
        else
        {
            Assert.True(listed, "the trigger refused both deletes, so the row must still be there; this case proves nothing otherwise");
        }
    }
}
