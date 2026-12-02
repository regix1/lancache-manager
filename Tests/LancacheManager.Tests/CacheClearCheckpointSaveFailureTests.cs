using System.Text.Json;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Once cache_cleaner exits 0 its datasource's files are gone. A failed write of the repair checkpoint after that
/// changes nothing on disk, so the clear still ends cleared and its repair still records the datasource as cleared.
/// </summary>
public sealed class CacheClearCheckpointSaveFailureTests
{
    [Fact]
    public async Task ACheckpointWriteThatFailsAfterTheCleanerExitedZeroStillEndsClearedAsync()
    {
        await using var run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", [], true));
        var alpha = run.Datasources.GetDatasource("alpha")!.CachePath;
        var state = (OperationRepairTests.FailingStateService)run.State;
        run.Rust.Clears[alpha] = (
            JsonSerializer.Serialize(new
            {
                isProcessing = false,
                percentComplete = 100.0,
                status = "completed",
                stageKey = "signalr.cacheClear.progress",
                context = new { processed = 1, totalDirs = 1, activeCount = 0 },
                directoriesProcessed = 1,
                totalDirectories = 1,
                bytesDeleted = 4096,
                filesDeleted = 1,
                activeDirectories = Array.Empty<string>(),
                activeCount = 0,
                timestamp = "2026-10-02T00:00:00Z",
                undeletedFiles = 0
            }),
            0,
            string.Empty);
        // The next repair write is the checkpoint the clear saves once this cleaner has exited 0.
        run.Rust.OnClear = (_, _) =>
        {
            state.FailNextRepairWrite = true;
            return Task.CompletedTask;
        };

        var clearId = Assert.IsType<Guid>(await run.Clearing.StartCacheClearAsync());
        var terminal = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, clearId);

        Assert.False(state.FailNextRepairWrite, "the clear wrote no repair checkpoint after its cleaner exited 0");
        Assert.True(
            terminal.Status == OperationStatus.Completed,
            $"a clear whose files were deleted ended {terminal.Status} ({terminal.Message}) because its repair checkpoint failed to save");
        var repair = await run.WaitForCompletedRepairAsync(clearId);
        Assert.True(
            repair.Sources.Single(source => source.Datasource == "alpha").NativeCompletionAccepted,
            "the repair of a clear whose checkpoint failed to save forgot that the datasource was cleared");
    }
}
