using System.Text.Json;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A clear whose checkpoint write fails goes on, and a later checkpoint of the same clear saves. The
/// stored record of the finished clear is its newest checkpoint: the failed older one never lands on top
/// of it when the outcome is saved.
/// </summary>
public sealed class FailedClearCheckpointOrderTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AFailedCheckpointNeverReplacesTheNewerOneTheClearSavedAsync(int failedClear)
    {
        await using var run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
            ("alpha", [], true),
            ("beta", [], true));
        var state = (OperationRepairTests.FailingStateService)run.State;
        foreach (var name in new[] { "alpha", "beta" })
        {
            run.Rust.Clears[run.Datasources.GetDatasource(name)!.CachePath] = (ClearedProgress(name), 0, string.Empty);
        }
        // The next repair write after a cleaner starts is the checkpoint the clear saves once it exits 0.
        var clears = 0;
        run.Rust.OnClear = (_, _) =>
        {
            if (clears++ == failedClear)
            {
                state.FailNextRepairWrite = true;
            }
            return Task.CompletedTask;
        };

        var clearId = Assert.IsType<Guid>(await run.Clearing.StartCacheClearAsync());
        var terminal = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, clearId);

        Assert.False(state.FailNextRepairWrite, "no checkpoint write followed the chosen cleaner, so the test proves nothing");
        Assert.True(terminal.Status == OperationStatus.Completed, $"the clear ended {terminal.Status} ({terminal.Message})");
        // Read once the outcome save has landed, or failed and left the run waiting on its retry.
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() =>
            run.ReadRepair(clearId).Outcome.HasValue || run.Tracker.GetOperation(clearId)?.Repairing == true);
        var record = run.ReadRepair(clearId);
        var stored = record.CacheClearing!;
        Assert.True(
            record.Outcome.HasValue && stored.Duration.HasValue && stored.DatasourcesCleared == 2 && stored.CurrentStageKey is null,
            "the finished two-datasource clear's stored record is wrong once the checkpoint whose write failed is replayed"
            + $" at the outcome save: outcome {record.Outcome?.ToString() ?? "not saved"} (phase {record.Phase}),"
            + $" DatasourcesCleared {stored.DatasourcesCleared}, Duration {stored.Duration?.ToString() ?? "none"},"
            + $" stage {stored.CurrentStageKey ?? "none"}, where the clear's last saved checkpoint has 2, a duration and no stage");
    }

    /// <summary>The final progress file of a cache_cleaner run that deleted one file.</summary>
    private static string ClearedProgress(string datasource) => JsonSerializer.Serialize(new
    {
        isProcessing = false,
        percentComplete = 100.0,
        status = "completed",
        stageKey = "signalr.cacheClear.progress",
        context = new { processed = 1, totalDirs = 1, activeCount = 0, datasource },
        directoriesProcessed = 1,
        totalDirectories = 1,
        bytesDeleted = 4096,
        filesDeleted = 1,
        activeDirectories = Array.Empty<string>(),
        activeCount = 0,
        timestamp = "2026-10-02T00:00:00Z",
        undeletedFiles = 0
    });
}
