using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The startup recovery of evicted services holds the detection-row lock from its read of the Downloads history to
/// its save of the service rows it found missing. A service removal that deletes the service's history inside that
/// window must delete the service's detection row only after that save, or the saved row outlives the removal.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
public sealed class ServiceRemovalBesideEvictedRecoveryTests
{
    private const string Service = "steam";

    [Fact]
    public async Task AServiceRemovedWhileRecoveryIsSavingDoesNotComeBackAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-service-removal-recovery-" + Guid.NewGuid().ToString("N"));
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        harness.ReleaseRust();
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                RemovalLogStepTests.AddRow(seed, datasource, Service, steamAppId: null, depotId: null, "/service/" + datasource);
            }
            await seed.SaveChangesAsync();
        }
        var config = harness.CreateConfig(
            OperationType.ServiceRemoval,
            RemovalLogStepTests.Metrics(OperationType.ServiceRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var removed = await harness.Manager.RemoveServiceFromCacheAsync(
                    Service,
                    RemovalLogStepTests.Progress(report),
                    operationId,
                    removalMode: null,
                    cancellationToken);
                return (removed.CacheFilesDeleted, checked((long)removed.TotalBytesFreed));
            });

        // Recovery has read the history and found no service row; its save is still to come.
        await GameCacheDetectionDataService.DetectionRowWriteLock.WaitAsync();
        Guid operationId;
        try
        {
            operationId = await TrackedRemovalOperationRunner.StartAsync(
                harness.Tracker,
                harness.NotificationService,
                config);
            for (var attempt = 0; attempt < 400; attempt++)
            {
                await using var history = rust.Contexts.CreateDbContext();
                if (!await history.Downloads.AnyAsync(download => download.Service == Service))
                {
                    break;
                }
                await Task.Delay(25);
            }
            // A removal that does not wait for the lock ends here; one that waits is still at its delete.
            for (var attempt = 0; attempt < 80 && harness.Tracker.GetOperation(operationId)?.Status.IsTerminal() != true; attempt++)
            {
                await Task.Delay(25);
            }

            await using var save = rust.Contexts.CreateDbContext();
            var savedAt = DateTime.UtcNow;
            save.CachedServiceDetections.Add(new CachedServiceDetection
            {
                ServiceName = Service,
                DatasourcesJson = "[\"alpha\"]",
                IsEvicted = true,
                LastDetectedUtc = savedAt,
                CreatedAtUtc = savedAt
            });
            await save.SaveChangesAsync();
        }
        finally
        {
            GameCacheDetectionDataService.DetectionRowWriteLock.Release();
        }

        var terminal = await harness.WaitForTerminalAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        await using var check = rust.Contexts.CreateDbContext();
        Assert.False(await check.CachedServiceDetections.AnyAsync(row => row.ServiceName == Service),
            "a service removed while the startup recovery was saving came back as an evicted service");
    }
}
