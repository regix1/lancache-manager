using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

// The first start after an upgrade from 1.10.7 finds removals saved by title alone. Each one is dropped,
// its datasource gets a full repair, and its root receipt and scan checkpoint must go with it.
public sealed class KeylessRepairUpgradeStartTests : IDisposable
{
    private readonly string _root;

    public KeylessRepairUpgradeStartTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-keyless-upgrade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // Every place the app can stop on the upgrade start: before the drop's cleanup runs, after it ran,
    // and after it ran and failed because the cache folder was not mounted yet and the database refused.
    [Theory]
    [InlineData("restart-before-recovery")]
    [InlineData("restart-after-recovery")]
    [InlineData("cleanup-fails-then-restart")]
    public async Task ADroppedRemovalLeavesNoReceiptOrScanCheckpointWhereverTheUpgradeStartStopsAsync(string order)
    {
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(
            Path.Combine(_root, order),
            start: false);
        var scanId = Guid.NewGuid();
        var cacheRoot = Path.Combine(harness.Root, "epic-cache");
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameRemoval,
            Name = "Cache removal",
            StartedAt = harness.Now.AddHours(-1),
            Phase = OperationRepairPhase.Repairing,
            Outcome = OperationStatus.Failed,
            EvictionScanId = scanId,
            Target = new CacheRepairTarget { EpicGame = "Fortnite" },
            Removal = new RemovalRepair
            {
                EntityKey = "selected",
                EntityName = "Selected cache",
                EntityKind = "game"
            }
        };
        var source = harness.RemovalSource();
        source.CacheRoot = cacheRoot;
        source.ReceiptPath = Path.Combine(cacheRoot, $".lancache-repair-{removal.Id:N}.json");
        removal.Sources = [source];
        OperationRepairTests.WriteKeylessRepairFile(
            OperationRepairTests.RepairFilePath(Path.Combine(harness.Root, "state")),
            [removal],
            [0]);
        await using (var seed = harness.CreateContext())
        {
            seed.EvictionScanCheckpoints.Add(new EvictionScanCheckpoint
            {
                OperationId = scanId,
                StartedAtUtc = harness.Now.AddHours(-1)
            });
            await seed.SaveChangesAsync();
        }

        var cleanupFails = order == "cleanup-fails-then-restart";
        if (cleanupFails)
        {
            harness.SaveFault = new ExternalSignInLateCleanupFailurePageTests.LateDatabaseFailure(
                saving: context => context.ChangeTracker.Entries<EvictionScanCheckpoint>()
                    .Any(entry => entry.State == EntityState.Deleted),
                reading: _ => false);
        }
        else
        {
            OperationRepairTests.WriteRootReceipt(source.ReceiptPath, removal.Id, cacheRoot);
        }
        if (order == "restart-before-recovery")
        {
            // Recovery waits for setup, so the app stops after the load saved the file and before any cleanup.
            harness.State.SetSetupCompleted(false);
        }

        using (var host = harness.Repairs.CreateHost())
        {
            await host.StartAsync(CancellationToken.None);
            if (order != "restart-before-recovery")
            {
                await WaitForRecoveryAsync(harness.Owner);
            }
            await host.StopAsync(CancellationToken.None);
        }
        if (cleanupFails)
        {
            // The cache folder is mounted by the next start, and the receipt is in it.
            OperationRepairTests.WriteRootReceipt(source.ReceiptPath, removal.Id, cacheRoot);
        }

        await using var restarted = await OperationRepairTests.RepairHarness.CreateAsync(
            Path.Combine(harness.Root, "state"),
            start: false,
            registrations: services =>
            {
                services.AddScoped(_ => harness.CreateContext());
                services.AddSingleton(harness.Datasources);
                services.AddSingleton(harness.Capabilities);
            });
        using var restartedHost = restarted.CreateHost();
        await restartedHost.StartAsync(CancellationToken.None);
        await WaitForRecoveryAsync(restarted.Owner);

        Assert.False(
            File.Exists(source.ReceiptPath),
            $"The dropped removal's root receipt is still in the cache folder after the restart ({order}).");
        await using var check = harness.CreateContext();
        Assert.False(
            await check.EvictionScanCheckpoints.AnyAsync(checkpoint => checkpoint.OperationId == scanId),
            $"The dropped removal's unfinalized scan checkpoint is still in the database after the restart ({order}).");
    }

    // The host stops just before the start deletes a dropped removal's scan checkpoint. A stop is not a failed
    // delete: nothing is logged as one, and the checkpoint stays for the next start to delete.
    [Fact]
    public async Task AHostStopBeforeTheDroppedRemovalCheckpointDeleteLogsNoFailureAndKeepsTheCheckpointAsync()
    {
        await using OperationRepairTests.DispatchHarness harness = await OperationRepairTests.DispatchHarness.CreateAsync(
            Path.Combine(_root, "stop-before-checkpoint-delete"),
            start: false);
        Guid scanId = Guid.NewGuid();
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameRemoval,
            Name = "Cache removal",
            StartedAt = harness.Now.AddHours(-1),
            Phase = OperationRepairPhase.Repairing,
            Outcome = OperationStatus.Failed,
            EvictionScanId = scanId,
            Sources = [harness.RemovalSource()],
            Target = new CacheRepairTarget { EpicGame = "Fortnite" },
            Removal = new RemovalRepair
            {
                EntityKey = "selected",
                EntityName = "Selected cache",
                EntityKind = "game"
            }
        };
        OperationRepairTests.WriteKeylessRepairFile(
            OperationRepairTests.RepairFilePath(Path.Combine(harness.Root, "state")),
            [removal],
            [0]);
        await using (AppDbContext seed = harness.CreateContext())
        {
            seed.EvictionScanCheckpoints.Add(new EvictionScanCheckpoint
            {
                OperationId = scanId,
                StartedAtUtc = harness.Now.AddHours(-1)
            });
            await seed.SaveChangesAsync();
        }

        var log = new CapturingLogger<OperationStateService>();
        OperationRepairTests.RepairHarness? started = null;
        await using OperationRepairTests.RepairHarness restarted = await OperationRepairTests.RepairHarness.CreateAsync(
            Path.Combine(harness.Root, "state"),
            start: false,
            registrations: services =>
            {
                services.AddScoped(_ => harness.CreateContext());
                services.AddSingleton(harness.Datasources);
                services.AddSingleton(harness.Capabilities);
            },
            logger: log,
            // The step right before the checkpoint delete: the host starts stopping here.
            clearOrphaned: _ =>
            {
                started!.Lifetime.StopApplication();
                return Task.CompletedTask;
            });
        started = restarted;
        using IHost host = restarted.CreateHost();
        await host.StartAsync(CancellationToken.None);

        Exception? outcome = await Record.ExceptionAsync(() => WaitForRecoveryAsync(restarted.Owner));
        Assert.True(outcome is null or OperationCanceledException, outcome?.ToString());
        Assert.DoesNotContain(
            log.Entries,
            entry => entry.Level >= LogLevel.Warning && entry.Exception is OperationCanceledException);
        await using AppDbContext check = harness.CreateContext();
        Assert.True(
            await check.EvictionScanCheckpoints.AnyAsync(checkpoint => checkpoint.OperationId == scanId),
            "the host stopped before the start deleted the dropped removal's scan checkpoint, and the start deleted it anyway");
    }

    [Fact]
    public async Task AnUpgradeStartQueuesNoSecondFullRepairForADatasourceWhoseSavedFileAlreadyHoldsOneAsync()
    {
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(
            Path.Combine(_root, "stored-full-repair"),
            start: false);
        var alpha = harness.Datasources.GetDatasource("alpha")!;
        // The unfinished full repair 1.10.7 kept on disk for this datasource.
        var stored = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.CacheClearing,
            Name = "Full cache repair",
            StartedAt = harness.Now.AddHours(-2),
            Phase = OperationRepairPhase.Repairing,
            Outcome = OperationStatus.Canceled,
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = alpha.Name,
                    LogRoot = alpha.LogPath,
                    CacheRoot = alpha.CachePath,
                    KeyScheme = harness.Capabilities.GetKeySchemeWireValue(alpha),
                    NativeLaunchAuthorized = true,
                    LogRewriteStarted = true,
                    ResetLogPositions = true,
                    RefreshDownloads = true,
                    ReconcileCache = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                }
            ],
            CacheClearing = new CacheClearingRepair
            {
                EntityKey = alpha.Name,
                FullRepair = true
            }
        };
        // An unfinished Epic removal on the same datasource, saved by title alone.
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameRemoval,
            Name = "Cache removal",
            StartedAt = harness.Now.AddHours(-1),
            Phase = OperationRepairPhase.Repairing,
            Outcome = OperationStatus.Failed,
            Sources = [harness.RemovalSource()],
            Target = new CacheRepairTarget { EpicGame = "Fortnite" },
            Removal = new RemovalRepair
            {
                EntityKey = "selected",
                EntityName = "Selected cache",
                EntityKind = "game"
            }
        };
        var path = OperationRepairTests.RepairFilePath(Path.Combine(harness.Root, "state"));
        OperationRepairTests.WriteKeylessRepairFile(path, [stored, removal], [1]);
        // Recovery waits for setup, so what the start queued is still pending when the test looks.
        harness.State.SetSetupCompleted(false);

        using var host = harness.Repairs.CreateHost();
        await host.StartAsync(CancellationToken.None);

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "operation_repairs.json.unreadable-*"));
        Assert.DoesNotContain(harness.Owner.GetPendingRepairs(), repair => repair.Id == removal.Id);
        Assert.Single(
            harness.Owner.GetPendingRepairs(),
            repair => repair.CacheClearing?.FullRepair == true && repair.Sources.Single().Datasource == alpha.Name);
        Assert.Single(
            harness.State.LoadOperationRepairs(),
            repair => repair.CacheClearing?.FullRepair == true
                && repair.Phase != OperationRepairPhase.Completed
                && repair.Sources.Single().Datasource == alpha.Name);
    }

    // Waits for the start's whole recovery step, its cleanup of dropped records and the repairs it resumed,
    // which runs in the background after the host has started. Saved records alone cannot show this: after a
    // start whose repairs all finished, every record is already Completed before the next recovery begins.
    internal static async Task WaitForRecoveryAsync(OperationStateService owner)
    {
        var field = typeof(OperationStateService).GetField("_recoveryTask", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Task? recovery = null;
        for (var attempt = 0; attempt < 400 && recovery is null; attempt++)
        {
            recovery = (Task?)field.GetValue(owner);
            if (recovery is null)
            {
                await Task.Delay(25);
            }
        }
        Assert.NotNull(recovery);
        await recovery.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
