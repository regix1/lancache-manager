using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// An app that stops inside a log step redoes the step at its next start. A step that began before the first start had
/// counted the logs had no position to lower, so its repair resets none: the count can run before the repair, and a
/// reset of the start line it saved would import every line from before the install. A later try drops that start line
/// before it rewrites the log, so the log is counted again.
/// </summary>
public sealed class FirstStartSeedRepairTests : IDisposable
{
    private static readonly Dictionary<string, long> _counted = new() { ["access.log"] = 4 };
    private static readonly Dictionary<string, long> _countedAfterTheRewrite = new() { ["access.log"] = 3 };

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
    [InlineData(false, true, 4)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    public async Task ARepairLowersOnlyAPositionItsStepBeganWithAsync(
        bool countedBeforeTheStep, bool begunAgainAfterTheCount, long expectedStart)
    {
        Guid removalId = await StopInsideTheLogStepAsync(countedBeforeTheStep, begunAgainAfterTheCount);

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        // The count of the next start ends before the repair gets its turn.
        harness.State.SetLogSourcePositions("alpha", _counted);
        List<long> starts = RecordStarts(harness);
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        Assert.Equal(expectedStart, starts[0]);
    }

    /// <summary>The redone step fails twice after the count, and each try is a step that begins again.</summary>
    [Theory]
    [InlineData(false, 4, 3)]
    [InlineData(true, 0, 0)]
    public async Task ARepairWhoseLogStepFailsTwiceKeepsItsFirstAnswerAsync(
        bool countedBeforeTheStep, long expectedStart, long expectedLaterStart)
    {
        Guid removalId = await StopInsideTheLogStepAsync(countedBeforeTheStep);

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        harness.State.SetLogSourcePositions("alpha", _counted);
        harness.RemovalRust.FailingPurges = 2;
        List<long> starts = RecordStartsAfterTheCount(harness);
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        Assert.Equal([expectedStart, expectedLaterStart, expectedLaterStart], starts);
    }

    /// <summary>The app stops inside the step before the count, and again inside the redone step after it.</summary>
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    public async Task ARepairStoppedTwiceKeepsItsFirstAnswerAsync(bool countedBeforeTheStep, long expectedStart)
    {
        Guid removalId = await StopInsideTheLogStepAsync(countedBeforeTheStep);
        await using (OperationRepairTests.DispatchHarness stoppedAgain =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false))
        {
            stoppedAgain.State.SetLogSourcePositions("alpha", _counted);
            stoppedAgain.RemovalRust.HeldPurges = 1;
            await stoppedAgain.Owner.StartAsync(CancellationToken.None);
            await OperationRepairTests.WaitForAsync(() => stoppedAgain.RemovalRust.Launches.Any(launch => launch.Purge));
        }

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        List<long> starts = RecordStartsAfterTheCount(harness);
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        Assert.Equal([expectedStart], starts);
    }

    /// <summary>A person resets the log to its beginning after the count, and the redone step begins after that.</summary>
    [Fact]
    public async Task ARedoneStepKeepsAResetToTheBeginningAsync()
    {
        Guid removalId = await StopInsideTheLogStepAsync(countedBeforeTheStep: false);

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        harness.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 0 });
        harness.State.SetLogPosition("alpha", 0);
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        Assert.False(harness.State.IsLogStartUnset("alpha"), "the import no longer starts at the first line");
    }

    /// <summary>
    /// A repair file that cannot be read gives every datasource a full repair. A datasource with no saved position has
    /// none to set back: a 0 saved for it would settle its first start, and its whole old log would be imported.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADamagedRepairFileSetsNoUnsavedPositionToZeroAsync(bool alreadyListed)
    {
        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        harness.State.StartLogSeed(alreadyListed ? ["alpha"] : [], foundBySearch: true);
        await RunTheFullRepairAsync(harness);
        // Nothing makes the live monitor list the datasources before the repair ends.
        harness.State.StartLogSeed(["alpha"], foundBySearch: true);

        Assert.True(
            harness.State.IsLogStartUnset("alpha"),
            "the full repair saved line 0 as the start position, so every line from before the install is imported");
    }

    [Fact]
    public async Task ADamagedRepairFileSetsASavedPositionToZeroAsync()
    {
        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        harness.State.SetLogSourcePositions("alpha", _counted);
        await RunTheFullRepairAsync(harness);

        Assert.Equal(0, harness.State.GetLogSourcePositions("alpha")["access.log"]);
    }

    /// <summary>An unreadable repair file gives every datasource a full repair at startup; waits for each one's end.</summary>
    internal static async Task RunTheFullRepairAsync(OperationRepairTests.DispatchHarness harness)
    {
        string repairFile = OperationRepairTests.RepairFilePath(Path.Combine(harness.Root, "state"));
        Directory.CreateDirectory(Path.GetDirectoryName(repairFile)!);
        await File.WriteAllTextAsync(repairFile, "not-json", CancellationToken.None);
        await harness.Owner.StartAsync(CancellationToken.None);
        await OperationRepairTests.WaitForAsync(() => harness.State.LoadOperationRepairs() is { Count: > 0 } repairs
            && repairs.All(repair => repair is { CacheClearing.FullRepair: true, Phase: OperationRepairPhase.Completed }));
    }

    /// <summary>The start line of each read of the log that a redone step begins with.</summary>
    internal static List<long> RecordStarts(OperationRepairTests.DispatchHarness harness)
    {
        var starts = new List<long>();
        harness.Importer.OnRead = _ =>
        {
            starts.Add(harness.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));
            return Task.FromResult(true);
        };
        return starts;
    }

    /// <summary>The same, where the live monitor counts a log that waits for its start line before it is read.</summary>
    private static List<long> RecordStartsAfterTheCount(OperationRepairTests.DispatchHarness harness)
    {
        List<long> starts = RecordStarts(harness);
        Func<ResolvedDatasource, Task<bool>> read = harness.Importer.OnRead;
        harness.Importer.OnRead = datasource =>
        {
            if (harness.State.IsLogStartUnset("alpha"))
            {
                harness.State.SetLogSourcePositions("alpha", _countedAfterTheRewrite);
            }
            return read(datasource);
        };
        return starts;
    }

    /// <summary>The app stops after a removal's log step began, on an install that seeds its log.</summary>
    private async Task<Guid> StopInsideTheLogStepAsync(bool countedBeforeTheStep, bool begunAgainAfterTheCount = false)
    {
        await using OperationRepairTests.DispatchHarness stopped = await OperationRepairTests.DispatchHarness.CreateAsync(_root);
        stopped.State.StartLogSeed(["alpha"]);
        if (countedBeforeTheStep)
        {
            stopped.State.SetLogSourcePositions("alpha", _counted);
        }
        Guid removalId = await stopped.BeginGameRemovalLogStepAsync();
        if (begunAgainAfterTheCount)
        {
            stopped.State.SetLogSourcePositions("alpha", _counted);
            await stopped.Owner.MarkLogRewriteStartedAsync(removalId, "alpha");
        }
        return removalId;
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
