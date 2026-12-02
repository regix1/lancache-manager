using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A log removal restored after a restart runs its unfinished log step again. When that step finds another
/// service's log deleted outside the app, the restored run keeps the same "other logs deleted" warning the live
/// run sets, so its ending names the log that will be read again.
/// </summary>
public sealed class LogRemovalRestoredRunWarningTests
{
    [Fact]
    public async Task ARestoredLogStepThatFindsAnotherLogDeletedKeepsTheOtherLogsGoneWarningAsync()
    {
        await using var harness = await LogRemovalProgressTests.LogStepHarness.CreateAsync();
        // A bare-metal folder: the removed service, the service whose log disappears, and one left alone.
        File.Delete(Path.Combine(harness.LogPath, "access.log"));
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "steam-access.log"), "s1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "blizzard-access.log"), "b1\n");
        await File.WriteAllTextAsync(Path.Combine(harness.LogPath, "epicgames-access.log"), "e1\ne2\n");
        harness.State.SetLogSourcePositions("default", new Dictionary<string, long>
        {
            ["steam-access.log"] = 1,
            ["blizzard-access.log"] = 1,
            ["epicgames-access.log"] = 2
        });
        harness.Rust.GoneAtLaunch = "blizzard-access.log";
        var repairId = Guid.NewGuid();
        await harness.Owner.PrepareRepairAsync(
            new OperationRepair
            {
                Id = repairId,
                Type = OperationType.LogRemoval,
                Name = "Log Removal",
                StartedAt = DateTime.UtcNow,
                LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = "default" },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = "default",
                        LogRoot = harness.LogPath,
                        ResetLogPositions = true,
                        RefreshDownloads = true
                    }
                ]
            },
            CancellationToken.None);
        await harness.Owner.StartWorkAsync(repairId, "default", CancellationToken.None);
        // A restart inside the rewrite leaves the source started with its positions not kept.
        await harness.Owner.MarkLogRewriteStartedAsync(repairId, "default");
        var repair = Assert.Single(harness.Owner.GetPendingRepairs(), pending => pending.Id == repairId);

        await harness.Removal.ResumeRepairAsync(repair, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(harness.Rust.Launches);
        var warnings = harness.ReadRepair(repairId).Warnings ?? [];
        var warning = Assert.Single(
            warnings,
            stored => stored.StageKey == "signalr.logRemoval.otherLogsGone");
        // The repair is read back from disk, so the stored value is JSON, read here as its text.
        Assert.Equal("blizzard-access.log", warning.Context["fileNames"]?.ToString());
    }
}
