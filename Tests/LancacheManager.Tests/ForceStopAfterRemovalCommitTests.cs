using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A force stop that lands after an eviction removal, game/service removal, or log removal has committed its work
/// must leave the run Completed with a Completed repair outcome instead of marking the finished removal Canceled.
/// </summary>
public sealed class ForceStopAfterRemovalCommitTests
{
    [Fact]
    public async Task ARemovalForceStoppedAfterItsCommitCompletesAsync()
    {
        var wrong = new List<string>();
        var members = 0;

        foreach (var bulk in new[] { true, false })
        {
            var label = bulk ? "bulk eviction removal" : "scoped eviction removal";
            foreach (var afterCommit in new[] { false, true })
            {
                await using var run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("alpha", ["access.log"], false));
                await CacheScanDetectionPhaseTests.SeedEvictedDownloadAsync(run.Database, "alpha", "/remove");
                await CorruptionScanInvalidationTests.SeedScanAsync(run.Database.Options, candidateCount: 1);
                var cancellation = new OperationCancellationService(
                    run.Tracker,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    run.Repairs,
                    NullLogger<OperationCancellationService>.Instance);

                var stopAt = !afterCommit
                    ? "signalr.evictionRemove.removingDownloads"
                    : bulk
                        ? "signalr.evictionRemove.refreshingDetection"
                        : "signalr.evictionRemove.updatingStatus";
                var entered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run.Notifications.OnSent = (_, value) =>
                {
                    if (value is EvictionRemovalProgress progress
                        && progress.StageKey == stopAt
                        && entered.TrySetResult(progress.OperationId))
                    {
                        release.Task.GetAwaiter().GetResult();
                    }
                };

                var startTask = bulk
                    ? run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
                    : run.Scan.StartScopedEvictionRemovalAsync(
                        EvictionScope.Service, "steam", null, null, CancellationToken.None);
                var heldId = await entered.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
                await cancellation.ForceKillAsync(heldId);
                release.TrySetResult();

                var removalId = await startTask.WaitAsync(ForceStoppedOwnerHost.Timeout);
                var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId)).Status;
                OperationRepair? repair = null;
                for (var attempt = 0; attempt < 200; attempt++)
                {
                    repair = run.ReadRepair(removalId);
                    if (repair.Outcome.HasValue)
                    {
                        break;
                    }
                    await Task.Delay(25);
                }

                await using var check = new AppDbContext(run.Database.Options);
                var deleted = !await check.Downloads.AnyAsync(download => download.IsEvicted);
                var currentScans = await check.CachedCorruptionScans.CountAsync(scan => scan.IsCurrent);

                if (afterCommit)
                {
                    Assert.True(deleted, $"{label}: delete did not commit before force stop");
                    if (ended != OperationStatus.Completed || repair?.Outcome != OperationStatus.Completed || currentScans != 0)
                    {
                        wrong.Add($"{label}, force stopped after commit: ended={ended}, repair={repair?.Outcome}, scansCurrent={currentScans}");
                    }
                }
                else if (ended != OperationStatus.Canceled || deleted || currentScans != 1)
                {
                    wrong.Add($"{label}, force stopped before commit: ended={ended}, deleted={deleted}, scansCurrent={currentScans}");
                }

                members++;
            }
        }

        foreach (var kind in new[]
            {
                ForceStoppedRemovalRequestWaitsTests.Removals.GameRemoval,
                ForceStoppedRemovalRequestWaitsTests.Removals.ServiceRemoval
            })
        {
            foreach (var afterCommit in new[] { false, true })
            {
                await using var host = await ForceStoppedOwnerHost.CreateAsync();
                var removals = new ForceStoppedRemovalRequestWaitsTests.Removals(host);
                var work = new ForceStoppedRemovalRequestWaitsTests.HeldWork();
                var removalId = await removals.StartAsync(kind, work);
                await work.Entered.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);

                if (afterCommit)
                {
                    host.Notifications.Hold(kind.ProgressEvent);
                    work.Release.TrySetResult();
                    await host.Notifications.Entered.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
                    await host.ForceStopAsync(removalId);
                    host.Notifications.Release();
                }
                else
                {
                    await host.ForceStopAsync(removalId);
                    work.Release.TrySetResult();
                }

                var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(host.Tracker, removalId)).Status;
                var state = (StateService)host.Services.GetService(typeof(StateService))!;
                OperationRepair? repair = null;
                for (var attempt = 0; attempt < 200; attempt++)
                {
                    repair = state.LoadOperationRepairs().FirstOrDefault(item => item.Id == removalId);
                    if (repair?.Outcome is not null)
                    {
                        break;
                    }
                    await Task.Delay(25);
                }

                if (afterCommit)
                {
                    if (ended != OperationStatus.Completed || repair?.Outcome != OperationStatus.Completed)
                    {
                        wrong.Add($"{kind.Label}, force stopped after commit: ended={ended}, repair={repair?.Outcome}");
                    }
                }
                else if (ended != OperationStatus.Canceled || repair?.Outcome != OperationStatus.Canceled)
                {
                    wrong.Add($"{kind.Label}, force stopped before commit: ended={ended}, repair={repair?.Outcome}");
                }

                members++;
            }
        }

        foreach (var afterCommit in new[] { false, true })
        {
            await using var logHarness = await LogRemovalProgressTests.LogStepHarness.CreateAsync();
            var logCancellation = new OperationCancellationService(
                logHarness.Tracker,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                logHarness.Owner,
                NullLogger<OperationCancellationService>.Instance);

            if (afterCommit)
            {
                logHarness.Rust.DeletesWholeAccessLog = true;
                var countsHold = (ForceStoppedOwnerHost.HeldNotifications)(object)DispatchProxy
                    .Create<ISignalRNotificationService, ForceStoppedOwnerHost.HeldNotifications>();
                countsHold.Hold(SignalREvents.ServiceCountsChanged);
                typeof(CacheManagementService)
                    .GetField("_notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(logHarness.Cache, (ISignalRNotificationService)(object)countsHold);

                var logTask = logHarness.RunRemovalAsync();
                await countsHold.Entered.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
                var active = Assert.Single(logHarness.Tracker.GetActiveOperations(OperationType.LogRemoval));
                await logCancellation.ForceKillAsync(active.Id);
                countsHold.Release();
                await logTask.WaitAsync(ForceStoppedOwnerHost.Timeout);

                var logEnded = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(logHarness.Tracker, active.Id)).Status;
                var logRepair = await logHarness.WaitForOutcomeAsync(active.Id);
                if (logEnded != OperationStatus.Completed || logRepair.Outcome != OperationStatus.Completed)
                {
                    wrong.Add($"log removal, force stopped after commit: ended={logEnded}, repair={logRepair.Outcome}");
                }
            }
            else
            {
                logHarness.Rust.HeldLaunches = 1;
                var logTask = logHarness.RunRemovalAsync();
                for (var attempt = 0; attempt < 200 && logHarness.Rust.Launches.IsEmpty; attempt++)
                {
                    await Task.Delay(25);
                }
                var active = Assert.Single(logHarness.Tracker.GetActiveOperations(OperationType.LogRemoval));
                await logCancellation.ForceKillAsync(active.Id);
                await logTask.WaitAsync(ForceStoppedOwnerHost.Timeout);

                var logEnded = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(logHarness.Tracker, active.Id)).Status;
                var logRepair = await logHarness.WaitForOutcomeAsync(active.Id);
                if (logEnded != OperationStatus.Canceled || logRepair.Outcome != OperationStatus.Canceled)
                {
                    wrong.Add($"log removal, force stopped before commit: ended={logEnded}, repair={logRepair.Outcome}");
                }
            }

            members++;
        }

        Assert.True(members > 0);
        Assert.True(
            wrong.Count == 0,
            "force stopping a removal after its deletes or log rewrites committed ended the card or repair Canceled:\n"
            + string.Join("\n", wrong));
    }
}
