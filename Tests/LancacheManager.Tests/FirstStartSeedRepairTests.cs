using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// An app that stops inside a log step redoes the step at its next start. A step that began before the first start had
/// counted the logs had no position to lower, so its repair resets none: the count can run before the repair, and a
/// reset of the start line it saved would import every line from before the install.
/// </summary>
public sealed class FirstStartSeedRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-first-start-seed-repair-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, 4)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    public async Task ARepairLowersOnlyAPositionItsStepBeganWithAsync(
        bool countedBeforeTheStep, bool begunAgainAfterTheCount, long expectedStart)
    {
        var counted = new Dictionary<string, long> { ["access.log"] = 4 };
        Guid removalId;
        await using (OperationRepairTests.DispatchHarness stopped = await OperationRepairTests.DispatchHarness.CreateAsync(_root))
        {
            stopped.State.StartLogSeed(["alpha"]);
            if (countedBeforeTheStep)
            {
                stopped.State.SetLogSourcePositions("alpha", counted);
            }
            OperationRepair removal = stopped.NewRemoval(OperationType.GameRemoval);
            removal.Target!.SteamDepotIds = [1];
            removalId = removal.Id;
            await stopped.Owner.PrepareRepairAsync(removal, CancellationToken.None);
            await stopped.Owner.StartWorkAsync(removal.Id, "alpha", CancellationToken.None);
            await stopped.Owner.MarkLogRewriteStartedAsync(removal.Id, "alpha");
            if (begunAgainAfterTheCount)
            {
                stopped.State.SetLogSourcePositions("alpha", counted);
                await stopped.Owner.MarkLogRewriteStartedAsync(removal.Id, "alpha");
            }
        }

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        // The count of the next start ends before the repair gets its turn.
        harness.State.SetLogSourcePositions("alpha", counted);
        long? startAtTheRedo = null;
        harness.Importer.OnRead = _ =>
        {
            startAtTheRedo ??= harness.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log");
            return Task.FromResult(true);
        };
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        Assert.Equal(expectedStart, startAtTheRedo);
    }

    /// <summary>
    /// An eviction removal began on two datasources before the count and stopped after it saved the first as finished.
    /// Its redo purges the first one again when more of its downloads were evicted since.
    /// </summary>
    [Fact]
    public async Task AnEvictionRemovalsRedoPurgesAFinishedDatasourceAgainAndCompletesAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
            ("alpha", ["access.log"], false), ("beta", ["access.log"], false));
        run.State.StartLogSeed(["alpha", "beta"]);
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.EvictionRemoval,
            Name = "Eviction Removal",
            StartedAt = DateTime.UtcNow.AddMinutes(-1),
            Sources = run.Datasources.GetDatasources()
                .Select(datasource => new OperationRepairSource
                {
                    Datasource = datasource.Name,
                    LogRoot = datasource.LogPath,
                    CacheRoot = datasource.CachePath,
                    ResetLogPositions = true,
                    RefreshDownloads = true,
                    RefreshDetection = true,
                    InvalidateCorruption = true
                })
                .ToList(),
            EvictionRemoval = new EvictionRemovalRepair
            {
                Selection = new EvictionRemovalMetadata(),
                StageKey = "signalr.evictionRemove.starting.bulk"
            }
        };
        await run.Repairs.PrepareRepairAsync(removal, CancellationToken.None);
        foreach (string? datasource in new[] { "alpha", "beta", null })
        {
            await run.Repairs.StartWorkAsync(removal.Id, datasource, CancellationToken.None);
        }
        await run.Repairs.MarkLogRewriteStartedAsync(removal.Id, "alpha");
        await run.Repairs.MarkLogRewriteStartedAsync(removal.Id, "beta");
        await run.Repairs.MarkLogPositionsKeptAsync(removal.Id, "alpha");
        foreach (string name in new[] { "alpha", "beta" })
        {
            run.State.SetLogSourcePositions(name, new Dictionary<string, long> { ["access.log"] = 10 });
        }
        await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/alpha-evicted-later");

        await run.Repairs.FinishRepairAsync(removal.Id, success: false, canceled: true, error: null);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => run.ReadRepair(removal.Id) is
            { Phase: OperationRepairPhase.Completed } or { RetryAtUtc: not null });

        Assert.Equal(OperationRepairPhase.Completed, run.ReadRepair(removal.Id).Phase);
        // A bulk removal purges each datasource's logs of every evicted download's address.
        Assert.Equal(["alpha", "beta"], run.Rust.Runs.Select(purge => Path.GetFileName(purge.Logs)));
        // Moved by the purge's one removed line, not set back to the beginning.
        Assert.Equal(9, run.State.GetLogSourcePositions("alpha")["access.log"]);
    }
}
