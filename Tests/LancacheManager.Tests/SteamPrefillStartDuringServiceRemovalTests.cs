using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam service removal deletes every Steam prefill "Cached" record when it ends, so a Steam prefill must not run
/// while it runs: an app the prefill finished meanwhile would keep its files on disk but show as not cached, and an
/// uncached-only pick would download it again. A Steam prefill start that arrives while the removal runs is refused or
/// held until the removal ends; one that arrives after the removal ended is sent to the daemon as usual. The removal
/// is a tracked Steam service removal held in its first cache step (the setup of RemovalLogStepTests.cs), and the
/// prefill daemon sees running operations through the operation tracker the app gives it
/// (PrefillDaemonServiceBase.cs, its operationTracker parameter), which is the removal's tracker here.
/// </summary>
public sealed class SteamPrefillStartDuringServiceRemovalTests
{
    private enum StartOrder
    {
        WhileTheRemovalRuns,
        AfterTheRemovalEnds
    }

    [Fact]
    public async Task ASteamPrefillStartIsNotSentWhileASteamServiceRemovalRunsAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<StartOrder>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-prefill-start-during-removal-" + Guid.NewGuid().ToString("N"));
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
            await using (var db = harness.Rust.Contexts.CreateDbContext())
            {
                db.LogEntries.Add(new LogEntryRecord
                {
                    Service = "steam",
                    Url = "/depot/730/chunk/prefill",
                    ClientIp = "10.0.0.1",
                    Timestamp = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
            await using var prefill = await RunFixture.CreateAsync();
            PrefillRunTests.SetField(prefill.Daemon, "_operationTracker", harness.Tracker);
            var rust = harness.Rust;
            rust.BetaSucceeds = true;
            var inCacheStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rust.OnRemoverRun = async run =>
            {
                if (run == 1)
                {
                    inCacheStep.TrySetResult();
                    await release.Task;
                }
            };
            var config = harness.CreateConfig(
                OperationType.ServiceRemoval,
                new RemovalMetrics { EntityKey = "steam", EntityName = "steam", EntityKind = "service" },
                async (operationId, cancellationToken, report) =>
                {
                    var service = await harness.Manager.RemoveServiceFromCacheAsync(
                        "steam",
                        (percent, stage, context, files, bytes) =>
                            report(new RemovalProgressUpdate(percent, stage, context, files, bytes)),
                        operationId,
                        removalMode: null,
                        cancellationToken);
                    return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
                });
            var operationId = await TrackedRemovalOperationRunner.StartAsync(
                harness.Tracker,
                harness.NotificationService,
                config);
            await inCacheStep.Task.WaitAsync(TimeSpan.FromSeconds(30));

            if (order == StartOrder.WhileTheRemovalRuns)
            {
                var start = prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: ["730"]);
                // A start the removal holds is not answered until the removal ends; the bounded wait lets the test
                // end the removal and see that start go out afterwards.
                await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(10)));
                var sentDuringTheRemoval = prefill.Client.StartCount;
                var acceptedDuringTheRemoval = start.IsCompletedSuccessfully;
                release.TrySetResult();
                var terminal = await harness.WaitForTerminalAsync(operationId);
                Assert.True(terminal.Status == OperationStatus.Completed,
                    $"{order}: the service removal ended {terminal.Status}, so the test proves nothing");
                await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(10)));
                if (sentDuringTheRemoval > 0 || acceptedDuringTheRemoval)
                    wrong.Add($"{order}: a Steam prefill start was accepted while the Steam service removal ran "
                        + $"({sentDuringTheRemoval} start(s) sent to the daemon), so the app it finishes keeps its files "
                        + "but loses its Cached record when the removal ends");
            }
            else
            {
                release.TrySetResult();
                var terminal = await harness.WaitForTerminalAsync(operationId);
                Assert.True(terminal.Status == OperationStatus.Completed,
                    $"{order}: the service removal ended {terminal.Status}, so the test proves nothing");
                // The repair after the removal deletes its records once more and holds a start back until it ends.
                await OperationRepairTests.WaitForAsync(() => !terminal.Repairing);
                var exception = await Record.ExceptionAsync(() =>
                    prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: ["730"]).WaitAsync(TimeSpan.FromSeconds(30)));
                if (exception is not null || prefill.Client.StartCount != 1)
                    wrong.Add($"{order}: a Steam prefill start after the removal ended was not sent to the daemon "
                        + $"({prefill.Client.StartCount} start(s) sent; {exception?.GetType().Name} {exception?.Message})");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASteamPrefillStartIsRefusedDuringScopedSteamUnmappedRemovalAndAllowedDuringUnscopedAsync()
    {
        // Scoped "steam" unmapped removal must refuse a Steam prefill start with overlappingEntity.
        await using (var run = await NoLogServiceRemovalTests.ScopedRunFixture.CreateAsync())
        await using (var prefill = await RunFixture.CreateAsync())
        {
            PrefillRunTests.SetField(prefill.Daemon, "_operationTracker", run.Repairs.Tracker);
            var inChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            run.Rust.OnRun = async (process, _, _, _) =>
            {
                inChild.TrySetResult();
                await release.Task;
                await UnmappedFileRemovalTests.Run.WriteReportAsync(process, UnmappedFileRemovalTests.Run.RemoveReport());
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var operationId = (await run.Service.StartUnmappedFileRemovalAsync(
                new UnmappedFilesLimits(10, 1_000_000),
                service: "steam"))!.Value;
            await inChild.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var refusal = await Assert.ThrowsAsync<ConflictException>(() =>
                prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: ["730"]));
            Assert.Equal("errors.conflict.overlappingEntity", refusal.StageKey);
            Assert.Equal(0, prefill.Client.StartCount);

            release.TrySetResult();
            await run.Notifications.WhenEventAsync(LancacheManager.Hubs.SignalREvents.UnmappedFileRemovalComplete)
                .WaitAsync(TimeSpan.FromSeconds(10));
            var terminal = run.Repairs.Tracker.GetOperation(operationId)!;
            Assert.Equal(OperationStatus.Completed, terminal.Status);
        }

        // Unscoped unmapped removal has no target platform and must not refuse a Steam prefill start.
        await using (var run = await NoLogServiceRemovalTests.ScopedRunFixture.CreateAsync())
        await using (var prefill = await RunFixture.CreateAsync())
        {
            PrefillRunTests.SetField(prefill.Daemon, "_operationTracker", run.Repairs.Tracker);
            var inChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            run.Rust.OnRun = async (process, _, _, _) =>
            {
                inChild.TrySetResult();
                await release.Task;
                await UnmappedFileRemovalTests.Run.WriteReportAsync(process, UnmappedFileRemovalTests.Run.RemoveReport());
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var operationId = (await run.Service.StartUnmappedFileRemovalAsync(
                new UnmappedFilesLimits(10, 1_000_000)))!.Value;
            await inChild.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: ["730"]).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, prefill.Client.StartCount);

            release.TrySetResult();
            await run.Notifications.WhenEventAsync(LancacheManager.Hubs.SignalREvents.UnmappedFileRemovalComplete)
                .WaitAsync(TimeSpan.FromSeconds(10));
            var terminal = run.Repairs.Tracker.GetOperation(operationId)!;
            Assert.Equal(OperationStatus.Completed, terminal.Status);
        }
    }
}
