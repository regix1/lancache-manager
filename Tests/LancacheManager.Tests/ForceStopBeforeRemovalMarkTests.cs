using System.Diagnostics;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A removal whose work is already final must not be ended Canceled by a Force stop. An eviction removal's delete is
/// final once its commit is sent, and a log removal's rewrite is final once the child has published the new logs.
/// A Force stop that lands while the commit's answer is still out, or while the child's result is still being read,
/// lands on finished work, so the card and the stored repair end Completed.
/// </summary>
public sealed class ForceStopBeforeRemovalMarkTests
{
    [Fact]
    public async Task AnEvictionRemovalForceStoppedWhileItsCommitIsOutCompletesAsync()
    {
        var wrong = new List<string>();
        foreach (var bulk in new[] { true, false })
        {
            var label = bulk ? "bulk eviction removal" : "scoped eviction removal";
            await using var run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
            await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/remove");
            var cancellation = new OperationCancellationService(
                run.Tracker,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                run.Repairs,
                NullLogger<OperationCancellationService>.Instance);

            // A deferred check on the removed rows runs inside COMMIT, and it waits on a lock this test holds, so
            // the commit is sent and its answer stays out until the test lets it finish.
            var key = Random.Shared.Next(1_000_000, int.MaxValue);
            await using var holder = new NpgsqlConnection(run.Database.ConnectionString);
            await holder.OpenAsync();
            await DepotKeyWaitBoundTests.ExecuteAsync(holder, $"""
                CREATE FUNCTION "{run.Database.Schema}".hold_commit_{key}() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_lock({key});
                    PERFORM pg_advisory_unlock({key});
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER hold_commit_{key} AFTER DELETE ON "{run.Database.Schema}"."Downloads"
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION "{run.Database.Schema}".hold_commit_{key}();
                SELECT pg_advisory_lock({key});
                """);

            Task<Guid> startTask;
            Guid removalId;
            try
            {
                startTask = bulk
                    ? run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
                    : run.Scan.StartScopedEvictionRemovalAsync(EvictionScope.Service, "steam", null, null, CancellationToken.None);

                var waiting = false;
                for (var attempt = 0; attempt < 600 && !waiting; attempt++)
                {
                    waiting = await DepotOwnerLockTests.CountWaitersAsync(holder, key) > 0;
                    if (!waiting)
                    {
                        await Task.Delay(25);
                    }
                }
                Assert.True(waiting, $"{label}: the removal never sent its commit, so the test proves nothing");

                removalId = Assert.Single(run.Tracker.GetActiveOperations(OperationType.EvictionRemoval)).Id;
                await cancellation.ForceKillAsync(removalId);
            }
            finally
            {
                await DepotKeyWaitBoundTests.ExecuteAsync(holder, $"SELECT pg_advisory_unlock({key});");
            }

            await Record.ExceptionAsync(() => startTask.WaitAsync(ForceStoppedOwnerHost.Timeout));
            var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId)).Status;
            OperationRepair? repair = null;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                repair = run.State.LoadOperationRepairs().FirstOrDefault(r => r.Id == removalId);
                if (repair?.Outcome is not null)
                {
                    break;
                }
                await Task.Delay(25);
            }

            await using var check = new AppDbContext(run.Database.Options);
            Assert.True(!await check.Downloads.AnyAsync(download => download.IsEvicted),
                $"{label}: the held commit did not go through, so the test proves nothing");
            if (ended != OperationStatus.Completed || repair?.Outcome != OperationStatus.Completed)
            {
                wrong.Add($"{label}: the evicted rows are gone, but the card ended {ended} and the repair {repair?.Outcome}");
            }
        }

        Assert.True(wrong.Count == 0,
            "a force stop while an eviction removal's commit was out ended finished work as stopped:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public async Task ALogRemovalForceStoppedAfterItsChildPublishedCompletesAsync()
    {
        await using var harness = await LogRemovalProgressTests.LogStepHarness.CreateAsync();
        harness.Rust.DeletesWholeAccessLog = true;
        var paths = (IPathResolver)typeof(RustLogRemovalService)
            .GetField("_pathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(harness.Removal)!;
        var child = new PausedAfterPublish(harness.Rust, paths, harness.Tracker);
        typeof(RustLogRemovalService)
            .GetField("_rustProcessHelper", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(harness.Removal, child);
        var cancellation = new OperationCancellationService(
            harness.Tracker,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            harness.Owner,
            NullLogger<OperationCancellationService>.Instance);

        var removal = harness.RunRemovalAsync();
        Guid removalId;
        try
        {
            await child.Published.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
            removalId = Assert.Single(harness.Tracker.GetActiveOperations(OperationType.LogRemoval)).Id;
            await cancellation.ForceKillAsync(removalId);
        }
        finally
        {
            child.Release.TrySetResult();
        }
        await Record.ExceptionAsync(() => removal.WaitAsync(ForceStoppedOwnerHost.Timeout));

        Assert.False(File.Exists(Path.Combine(harness.LogPath, "access.log")),"the child did not rewrite the log, so the test proves nothing");
        var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(harness.Tracker, removalId)).Status;
        var repair = await harness.WaitForOutcomeAsync(removalId);
        Assert.True(ended == OperationStatus.Completed && repair.Outcome == OperationStatus.Completed,
            $"the log removal's child had published the rewritten logs, but a force stop ended the card {ended} "
            + $"and the repair {repair.Outcome}");
    }

    /// <summary>
    /// The log child as the harness fakes it, except that after it has published the rewritten logs and exited, its
    /// result is not read back until the test releases it.
    /// </summary>
    private sealed class PausedAfterPublish(
        LogRemovalProgressTests.StepRustProcessHelper inner,
        IPathResolver paths,
        IUnifiedOperationTracker tracker)
        : RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            paths,
            tracker)
    {
        public TaskCompletionSource Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo start,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            var result = await inner.ExecuteTrackedProcessWithProgressEventsAsync(
                start, operationId, onProgressEvent, processLabel, cancellationToken);
            Published.TrySetResult();
            // An exited child's result comes back after a cancel, so the wait takes no token.
            await Release.Task;
            return result;
        }
    }
}
