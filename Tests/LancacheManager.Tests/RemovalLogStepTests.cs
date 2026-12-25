using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A game or service removal deletes cache files with no log lock, then gives each datasource its
/// own log step under the Rewrite lock: the access.log purge, the row delete and the kept
/// positions. A cancel before a log step starts records a cancel and keeps the history; a step
/// that started, or a failure after a cache step, is finished by the repair.
/// </summary>
public sealed class RemovalLogStepTests
{
    private const long SteamAppId = 570;

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task EachDatasourceLogStepRunsUnderTheLockRightAfterItsCacheStepAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.PurgeLinesRemoved = 5;
        rust.ReportUrls.Add("/report/url");
        if (type == OperationType.GameRemoval)
        {
            rust.ReportDepotIds.Add(1);
        }
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                // A row of the target whose depot the Steam set covers, and a row of another service.
                AddRow(seed, datasource, "steam", SteamAppId, depotId: 1, "/depot/1/" + datasource);
                AddRow(seed, datasource, "epicgames", steamAppId: null, depotId: null, "/kept/" + datasource);
            }
            await seed.SaveChangesAsync();
        }
        // The live import adds a row of the target while each cache step runs; the log step keeps
        // it and leaves its URL out of the purge.
        rust.OnRemoverRun = async run =>
        {
            await using var live = rust.Contexts.CreateDbContext();
            AddRow(live, run == 1 ? "alpha" : "beta", "steam", SteamAppId, depotId: 2, "/live/" + run);
            await live.SaveChangesAsync();
        };
        var reads = new List<(string Datasource, int PurgesBefore)>();
        harness.Importer.OnRead = datasource =>
        {
            reads.Add((datasource.Name, rust.Launches.Count(launch => launch.Purge)));
            return Task.FromResult(true);
        };
        ulong logEntriesRemoved = 0;
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                logEntriesRemoved = game.LogEntriesRemoved;
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            logEntriesRemoved = service.LogEntriesRemoved;
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.Equal(
            new[] { (false, false), (false, false), (true, true), (true, true) },
            rust.Launches.Select(launch => (launch.Purge, launch.StepHeld)));
        // Each purge counts read lines against the logs as they are now, so the importer reads that
        // datasource to the end right before it.
        Assert.Equal(new[] { ("alpha", 0), ("beta", 1) }, reads);
        // A line past the importer's saved position is a download it has not imported yet, so the
        // purge must leave it in the log. It reads the importer's resume record to place that position
        // after logrotate deleted a log.
        Assert.All(
            rust.Launches.Where(launch => launch.Purge),
            launch => Assert.Matches("--resume \"[^\"]*rust_resume_[^\"]+\\.json\" --keep-unread-lines", launch.Arguments));
        var purges = rust.Launches.Where(launch => launch.Purge).Select(launch => launch.PurgeInput!.Value).ToList();
        for (var index = 0; index < 2; index++)
        {
            var datasource = index == 0 ? "alpha" : "beta";
            var urls = purges[index].GetProperty("urls").EnumerateArray().Select(url => url.GetString()).ToHashSet();
            var depots = purges[index].GetProperty("depot_ids").EnumerateArray().Select(depot => depot.GetInt64()).ToList();
            if (type == OperationType.GameRemoval)
            {
                // The stored depot already covers the lines of its rows, so their URLs stay out.
                Assert.Equal(new HashSet<string?> { "/report/url" }, urls);
                Assert.Equal(new[] { 1L }, depots);
                Assert.False(purges[index].TryGetProperty("service", out _));
            }
            else
            {
                Assert.Equal(new HashSet<string?> { "/report/url", "/depot/1/" + datasource }, urls);
                Assert.Empty(depots);
                Assert.Equal("steam", purges[index].GetProperty("service").GetString());
            }
        }

        await using (var check = rust.Contexts.CreateDbContext())
        {
            // Only the rows the import added while a cache step ran stay of the steam downloads.
            Assert.Equal(2, await check.Downloads.CountAsync(download => download.Service == "steam"));
            Assert.Equal(2, await check.Downloads.CountAsync(download => download.Service == "epicgames"));
            Assert.Equal(4, await check.LogEntries.CountAsync());
        }
        Assert.Equal(10UL, logEntriesRemoved);
        Assert.Equal(10UL, repair.Removal!.LogEntriesRemoved);
        Assert.All(repair.Sources, source =>
        {
            Assert.True(source.NativeCompletionAccepted);
            Assert.True(source.LogRewriteStarted);
            Assert.True(source.LogPositionsKept);
        });
        if (type == OperationType.GameRemoval)
        {
            Assert.Equal(new uint[] { 1 }, repair.Target!.SteamDepotIds);
        }
        Assert.DoesNotContain(
            harness.ReadMessages(),
            message => message.Value is RemovalProgressUpdate { StageKey: var stageKey }
                && stageKey.EndsWith(".complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelDuringTheCacheStepIsACancelAndOwesNoLogStepAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        harness.Rust.ReportUrls.Add("/report/url");
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        try
        {
            await harness.WaitForBetaProgressAsync();
            Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
            var terminal = await harness.WaitForTerminalAsync(operationId);
            var repair = await harness.WaitForCompletedRepairAsync(operationId);

            Assert.Equal(OperationStatus.Canceled, terminal.Status);
            Assert.Equal(OperationStatus.Canceled, repair.Outcome);
            var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
            var beta = repair.Sources.Single(source => source.Datasource == "beta");
            Assert.True(alpha.NativeCompletionAccepted);
            Assert.False(alpha.LogRewriteStarted);
            Assert.False(alpha.LogPositionsKept);
            Assert.True(beta.NativeLaunchAuthorized);
            Assert.False(beta.NativeCompletionAccepted);
            Assert.False(beta.LogRewriteStarted);
            Assert.False(beta.LogPositionsKept);
            Assert.Equal(0, harness.Rust.Launches.Count(launch => launch.Purge));
            Assert.DoesNotContain(
                harness.ReadMessages(),
                message => message.Value is string text && text.Contains("One or more errors", StringComparison.Ordinal));
            Assert.True(Assert.IsType<SignalRNotifications.GameRemovalComplete>(
                await harness.WaitForCompleteMessageAsync()).Canceled);
        }
        finally
        {
            harness.ReleaseRust();
            await harness.WaitForTerminalAsync(operationId);
        }
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task CancelDuringFirstDatasourceDeleteSkipsSubsequentDatasourcesAndLogPurgesAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.ReportUrls.Add("/report/url");
        if (type == OperationType.ServiceRemoval)
        {
            await using var seed = rust.Contexts.CreateDbContext();
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: null, "/report/url");
            await seed.SaveChangesAsync();
        }
        var alphaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rust.OnRemoverRun = async run =>
        {
            if (run == 1)
            {
                alphaStarted.TrySetResult();
                await alphaRelease.Task;
            }
        };
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        try
        {
            await alphaStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
            alphaRelease.TrySetResult();
            var terminal = await harness.WaitForTerminalAsync(operationId);
            var repair = await harness.WaitForCompletedRepairAsync(operationId);

            Assert.Equal(OperationStatus.Canceled, terminal.Status);
            Assert.Equal(OperationStatus.Canceled, repair.Outcome);
            Assert.Single(rust.Launches);
            Assert.Equal(0, rust.Launches.Count(launch => launch.Purge));
            var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
            var beta = repair.Sources.Single(source => source.Datasource == "beta");
            Assert.True(alpha.NativeLaunchAuthorized);
            Assert.False(alpha.NativeCompletionAccepted);
            Assert.False(alpha.LogRewriteStarted);
            Assert.False(beta.NativeLaunchAuthorized);
            Assert.False(beta.NativeCompletionAccepted);
            Assert.False(beta.LogRewriteStarted);
        }
        finally
        {
            alphaRelease.TrySetResult();
            harness.ReleaseRust();
            await harness.WaitForTerminalAsync(operationId);
        }
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task TwoDatasourceRemovalProgressClimbsMonotonicallyAcrossDeleteAndLogStepsAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.ReportUrls.Add("/report/url");
        if (type == OperationType.ServiceRemoval)
        {
            await using var seed = rust.Contexts.CreateDbContext();
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: null, "/report/url");
            await seed.SaveChangesAsync();
        }
        harness.ReleaseRust();
        var percentages = new List<double>();
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            Func<double, string, Dictionary<string, object?>?, int, long, Task> recordProgress =
                (percent, stage, context, files, bytes) =>
                {
                    percentages.Add(percent);
                    return report(new RemovalProgressUpdate(percent, stage, context, files, bytes));
                };

            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    recordProgress,
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                recordProgress,
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.True(percentages.Count >= 3, $"Expected at least 3 progress ticks, got {percentages.Count}.");
        for (var i = 1; i < percentages.Count; i++)
        {
            Assert.True(
                percentages[i] >= percentages[i - 1],
                $"Progress dropped backward from {percentages[i - 1]} to {percentages[i]} at index {i} ({string.Join(", ", percentages)}).");
        }
        Assert.InRange(percentages[0], 0.0, 50.0);
        Assert.Contains(percentages, p => p > 50.0 && p < 100.0);
        Assert.Equal(100.0, percentages[^1]);
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task PostCutUnlinkedLogEntriesStayOutOfLogPurgeTargetsAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.PurgeLinesRemoved = 1;
        rust.ReportUrls.Add("/shared/unlinked/alpha");
        rust.ReportUrls.Add("/report-only/unlinked/alpha");
        rust.ReportUrls.Add("/removable/report/alpha");
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: null, "/shared/unlinked/alpha");
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: null, "/removable/row/alpha");
            await seed.SaveChangesAsync();
        }
        rust.OnRemoverRun = async run =>
        {
            if (run != 1)
            {
                return;
            }
            var now = DateTime.UtcNow;
            await using var live = rust.Contexts.CreateDbContext();
            live.LogEntries.Add(new LogEntryRecord
            {
                DownloadId = null,
                Service = "steam",
                Datasource = "alpha",
                ClientIp = "10.0.0.5",
                Url = "/shared/unlinked/alpha",
                Timestamp = now,
                CreatedAt = now
            });
            live.LogEntries.Add(new LogEntryRecord
            {
                DownloadId = null,
                Service = "steam",
                Datasource = "alpha",
                ClientIp = "10.0.0.5",
                Url = "/report-only/unlinked/alpha",
                Timestamp = now,
                CreatedAt = now
            });
            await live.SaveChangesAsync();
        };
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var alphaPurge = rust.Launches.First(launch => launch.Purge);
        var urls = alphaPurge.PurgeInput!.Value
            .GetProperty("urls")
            .EnumerateArray()
            .Select(url => url.GetString())
            .ToHashSet();
        Assert.DoesNotContain("/shared/unlinked/alpha", urls);
        Assert.DoesNotContain("/report-only/unlinked/alpha", urls);
        Assert.Contains("/removable/report/alpha", urls);
        Assert.Contains("/removable/row/alpha", urls);
    }

    [Fact]
    public async Task CancelWhileTheLogStepWaitsForTheLockKeepsTheHistoryAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            await seed.SaveChangesAsync();
        }
        var other = harness.Tracker.RegisterOperation(
            OperationType.EvictionRemoval,
            "Other removal",
            new CancellationTokenSource());
        LogFileLock? held = null;
        // Another job's step takes the logs while this removal's first cache step runs.
        rust.OnRemoverRun = async run =>
        {
            if (run == 1)
            {
                held = await harness.Owner.LockLogFilesAsync(
                    other,
                    OperationType.EvictionRemoval,
                    LogFileLockKind.Rewrite,
                    CancellationToken.None);
            }
        };
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        await WaitUntilAsync(() => harness.Tracker.GetOperation(operationId)?.BlockedByName == "Other removal");
        Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);
        await held!.DisposeAsync();

        Assert.Equal(OperationStatus.Canceled, terminal.Status);
        var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
        Assert.True(alpha.NativeCompletionAccepted);
        Assert.False(alpha.LogRewriteStarted);
        Assert.False(alpha.LogPositionsKept);
        var beta = repair.Sources.Single(source => source.Datasource == "beta");
        Assert.True(beta.NativeLaunchAuthorized);
        Assert.True(beta.NativeCompletionAccepted);
        Assert.False(beta.LogRewriteStarted);
        Assert.False(beta.LogPositionsKept);
        Assert.Equal(new[] { false, false }, rust.Launches.Select(launch => launch.Purge));
        await using (var check = rust.Contexts.CreateDbContext())
        {
            Assert.Equal(1, await check.Downloads.CountAsync(download => download.SteamAppId == SteamAppId));
        }
        harness.Tracker.CompleteOperation(other, true);
    }

    [Theory]
    [InlineData(OperationType.GameRemoval, true)]
    [InlineData(OperationType.GameRemoval, false)]
    [InlineData(OperationType.ServiceRemoval, true)]
    [InlineData(OperationType.ServiceRemoval, false)]
    public async Task ALogStepPurgesOnlyAfterAnImportThatReadEveryLogAsync(OperationType type, bool betaBehind)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.ReportUrls.Add("/report/url");
        // The repair's redo purges by the rows of the target, as it has no report.
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }
        // The live run's imports stop short on alpha, and on beta too when betaBehind; the repair's read to the end.
        var behind = betaBehind ? 2 : 1;
        var reads = new List<(string Datasource, bool ReadEveryLog, int PurgesBefore)>();
        harness.Importer.OnRead = datasource =>
        {
            var readEveryLog = reads.Count >= behind;
            reads.Add((datasource.Name, readEveryLog, rust.Launches.Count(launch => launch.Purge)));
            return Task.FromResult(readEveryLog);
        };
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        if (betaBehind)
        {
            // No datasource finished its log step, so the run fails with the first refusal.
            Assert.Equal(OperationStatus.Failed, terminal.Status);
            Assert.Equal("errors.unmappedRemoval.logsBehind", terminal.Message);
            Assert.Equal(
                new[] { ("alpha", false, 0), ("beta", false, 0), ("alpha", true, 0), ("beta", true, 1) },
                reads);
        }
        else
        {
            // Beta finished, so the run ends as a partial removal that names alpha.
            Assert.Equal(OperationStatus.Completed, terminal.Status);
            Assert.Equal(
                "alpha",
                Assert.Single(
                    terminal.Warnings,
                    warning => warning.StageKey == "common.notifications.warnings.datasourcesFailed")
                    .Context["datasources"]?.ToString());
            Assert.Equal(new[] { ("alpha", false, 0), ("beta", true, 0), ("alpha", true, 1) }, reads);
        }
        // Each datasource is purged once, and only by the step whose import read every log.
        Assert.Equal(2, rust.Launches.Count(launch => launch.Purge));
        Assert.All(repair.Sources, source =>
        {
            Assert.True(source.LogRewriteStarted);
            Assert.True(source.LogPositionsKept);
        });
    }

    [Fact]
    public async Task CancelDuringTheLogStepImportEndsTheRunWithoutWaitingForThePassAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.ReportUrls.Add("/report/url");
        var pass = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var passStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Importer.OnRead = _ =>
        {
            passStarted.TrySetResult();
            return pass.Task;
        };
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        try
        {
            await passStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
            // The pass is still running when the run ends.
            var terminal = await harness.WaitForTerminalAsync(operationId);
            var repair = await harness.WaitForCompletedRepairAsync(operationId);

            Assert.Equal(OperationStatus.Canceled, terminal.Status);
            Assert.False(pass.Task.IsCompleted);
            Assert.Equal(OperationStatus.Canceled, repair.Outcome);
            var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
            Assert.False(alpha.LogRewriteStarted);
            Assert.DoesNotContain(rust.Launches, launch => launch.Purge);
        }
        finally
        {
            pass.TrySetResult(true);
        }
    }

    [Fact]
    public async Task ALogStepThatStartedIsRedoneByTheRepairWithTheStoredDepotsAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.FailingPurges = 1;
        rust.PurgeLinesRemoved = 5;
        rust.ReportUrls.Add("/report/url");
        rust.ReportDepotIds.Add(1);
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            await seed.SaveChangesAsync();
        }
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        // Beta's cache step fails too, so no datasource finished and the run fails.
        harness.ReleaseRust();
        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.Equal(2, harness.RustCalls);
        Assert.Equal(
            new[] { (false, false), (false, false), (true, true), (true, true) },
            rust.Launches.Select(launch => (launch.Purge, launch.StepHeld)));
        var redo = rust.Launches.Last().PurgeInput!.Value;
        Assert.Equal(new[] { 1L }, redo.GetProperty("depot_ids").EnumerateArray().Select(depot => depot.GetInt64()));
        Assert.Equal(
            new[] { "/depot/2/alpha" },
            redo.GetProperty("urls").EnumerateArray().Select(url => url.GetString()));
        Assert.Equal(new uint[] { 1 }, repair.Target!.SteamDepotIds);
        var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
        Assert.True(alpha.LogRewriteStarted);
        Assert.True(alpha.LogPositionsKept);
        Assert.Equal(5UL, repair.Removal!.LogEntriesRemoved);
        await using var check = rust.Contexts.CreateDbContext();
        Assert.False(await check.Downloads.AnyAsync(download => download.SteamAppId == SteamAppId));
    }

    [Fact]
    public async Task APurgeThatRefusesBeforeItRewritesALogIsRedoneAfterAFreshImportAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        // The binary refuses when a rotation left no log that shows where the importer stopped.
        rust.RefusedPurges = 1;
        rust.PurgeLinesRemoved = 5;
        rust.ReportDepotIds.Add(1);
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            await seed.SaveChangesAsync();
        }
        var purgesBeforeRead = new List<int>();
        harness.Importer.OnRead = _ =>
        {
            purgesBeforeRead.Add(rust.Launches.Count(launch => launch.Purge));
            return Task.FromResult(true);
        };
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        // Beta's cache step fails too, so no datasource finished and the run fails.
        harness.ReleaseRust();
        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        // The redo imports again after the refusal, so its purge has a fresh read point.
        Assert.Equal([0, 1], purgesBeforeRead);
        Assert.Equal(2, rust.Launches.Count(launch => launch.Purge));
        var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
        Assert.True(alpha.LogRewriteStarted);
        Assert.True(alpha.LogPositionsKept);
        Assert.Equal(5UL, repair.Removal!.LogEntriesRemoved);
        await using var check = rust.Contexts.CreateDbContext();
        Assert.False(await check.Downloads.AnyAsync(download => download.SteamAppId == SteamAppId));
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task ADownloadLoggedDuringTheCacheStepKeepsItsRowsAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.PurgeLinesRemoved = 5;
        if (type == OperationType.GameRemoval)
        {
            rust.ReportDepotIds.Add(1);
        }
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                AddRow(seed, datasource, "steam", SteamAppId, depotId: 1, "/old/" + datasource);
            }
            await seed.SaveChangesAsync();
        }
        // The live import logs two more downloads of the target while each cache step runs: one on a
        // depot the record already covers and one with no depot.
        rust.OnRemoverRun = async run =>
        {
            var datasource = run == 1 ? "alpha" : "beta";
            await using var live = rust.Contexts.CreateDbContext();
            AddRow(live, datasource, "steam", SteamAppId, depotId: 1, "/late/covered/" + datasource);
            AddRow(live, datasource, "steam", SteamAppId, depotId: null, "/late/free/" + datasource);
            await live.SaveChangesAsync();
        };
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        await using var check = rust.Contexts.CreateDbContext();
        var keptUrls = await check.LogEntries.Select(logEntry => logEntry.Url).OrderBy(url => url).ToListAsync();
        Assert.Equal(
            new[] { "/late/covered/alpha", "/late/covered/beta", "/late/free/alpha", "/late/free/beta" },
            keptUrls);
        Assert.Equal(4, await check.Downloads.CountAsync(download => download.Service == "steam"));
    }

    [Fact]
    public async Task ARepairedLogStepKeepsRowsLoggedAfterTheMarkAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.FailingPurges = 1;
        rust.PurgeLinesRemoved = 5;
        rust.ReportDepotIds.Add(1);
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/old/alpha");
            await seed.SaveChangesAsync();
        }
        LogDuringAlphasCacheStep(rust, depotId: null, "/late/alpha");
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        harness.ReleaseRust();
        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.True(repair.Sources.Single(source => source.Datasource == "alpha").LogPositionsKept);
        await using var check = rust.Contexts.CreateDbContext();
        Assert.Equal(
            new[] { "/late/alpha" },
            await check.LogEntries.Select(logEntry => logEntry.Url).ToListAsync());
        Assert.Equal(1, await check.Downloads.CountAsync(download => download.SteamAppId == SteamAppId));
    }

    [Fact]
    public async Task AFailedSaveAfterTheCacheStepRollsItsLogStepForwardAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.PurgeLinesRemoved = 5;
        rust.ReportDepotIds.Add(1);
        // The acceptance save right after alpha's cache step is the next repair write.
        rust.OnRemoverRun = run =>
        {
            if (run == 1)
            {
                rust.State.FailNextRepairWrite = true;
            }
            return Task.CompletedTask;
        };
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        // Beta's cache step fails too, so no datasource finished and the run fails.
        harness.ReleaseRust();
        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.Equal(OperationStatus.Failed, repair.Outcome);
        Assert.Equal(
            new[] { (false, false), (false, false), (true, true) },
            rust.Launches.Select(launch => (launch.Purge, launch.StepHeld)));
        Assert.Equal(new uint[] { 1 }, repair.Target!.SteamDepotIds);
        var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
        Assert.True(alpha.NativeCompletionAccepted);
        Assert.True(alpha.LogRewriteStarted);
        Assert.True(alpha.LogPositionsKept);
        Assert.Equal(9, repair.Removal!.FilesDeleted);
        Assert.Equal(5UL, repair.Removal.LogEntriesRemoved);
    }

    [Fact]
    public async Task CancelDuringThePurgeIsStoredAsACancelAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.HeldPurges = 1;
        rust.ReportDepotIds.Add(1);
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        await WaitUntilAsync(() => rust.Launches.Any(launch => launch.Purge));
        Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Canceled, terminal.Status);
        Assert.Equal(OperationStatus.Canceled, repair.Outcome);
        Assert.DoesNotContain(
            harness.ReadMessages(),
            message => message.Value is string text && text.Contains("One or more errors", StringComparison.Ordinal));
        // The repair redoes the step the cancel cut short.
        Assert.Equal(2, rust.Launches.Count(launch => launch.Purge));
        var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
        Assert.True(alpha.LogRewriteStarted);
        Assert.True(alpha.LogPositionsKept);
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task ADatasourceWithNothingToPurgeEndsCleanlyAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            await seed.SaveChangesAsync();
        }
        // Beta's step removes no line, so the lines its import has read stay read.
        rust.State.SetLogSourcePositions("beta", new Dictionary<string, long> { ["access"] = 7 });
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        var purge = Assert.Single(rust.Launches, launch => launch.Purge);
        Assert.Equal(
            new[] { "/depot/2/alpha" },
            purge.PurgeInput!.Value.GetProperty("urls").EnumerateArray().Select(url => url.GetString()));
        var beta = repair.Sources.Single(source => source.Datasource == "beta");
        Assert.True(beta.NativeCompletionAccepted);
        Assert.True(beta.LogRewriteStarted);
        Assert.True(beta.LogPositionsKept);
        Assert.Equal(7, rust.State.GetLogPosition("beta"));
        Assert.Equal(new Dictionary<string, long> { ["access"] = 7 }, rust.State.GetLogSourcePositions("beta"));
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task ARemovalThatFailedOnOneDatasourceEndsAmberAndKeepsItListedAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        // Beta's cache step fails at once: the fake writes its report and exits 17, as a real remover
        // writes its report on a failure exit before the host enforces the exit code
        // (CacheManagementService RunRustRemovalProcessAsync).
        harness.ReleaseRust();
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            if (type == OperationType.GameRemoval)
            {
                seed.CachedGameDetections.Add(new CachedGameDetection { SteamAppId = SteamAppId, GameName = "Dota 2" });
            }
            else
            {
                seed.CachedServiceDetections.Add(new CachedServiceDetection { ServiceName = "steam" });
            }
            await seed.SaveChangesAsync();
        }
        var entityKept = false;
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                entityKept = game.EntityKept;
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            entityKept = service.EntityKept;
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);
        var complete = await harness.WaitForCompleteMessageAsync();

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var warning = Assert.Single(
            terminal.Warnings,
            item => item.StageKey == "common.notifications.warnings.datasourcesFailed");
        Assert.Equal("beta", warning.Context["datasources"]);
        Assert.True(entityKept);
        Assert.False(type == OperationType.GameRemoval
            ? Assert.IsType<SignalRNotifications.GameRemovalComplete>(complete).Canceled
            : Assert.IsType<SignalRNotifications.ServiceRemovalComplete>(complete).Canceled);
        await using (var check = rust.Contexts.CreateDbContext())
        {
            Assert.Equal(0, await check.Downloads.CountAsync(download => download.Datasource == "alpha" && download.Service == "steam"));
            Assert.Equal(1, await check.Downloads.CountAsync(download => download.Datasource == "beta" && download.Service == "steam"));
            Assert.True(type == OperationType.GameRemoval
                ? await check.CachedGameDetections.AnyAsync(detection => detection.SteamAppId == SteamAppId)
                : await check.CachedServiceDetections.AnyAsync(detection => detection.ServiceName == "steam"));
        }
        Assert.Equal(OperationStatus.Completed, repair.Outcome);
        Assert.Contains(repair.Warnings!, item => item.StageKey == "common.notifications.warnings.datasourcesFailed");
        var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
        Assert.True(alpha.NativeCompletionAccepted);
        Assert.True(alpha.LogRewriteStarted);
        Assert.True(alpha.LogPositionsKept);
        var beta = repair.Sources.Single(source => source.Datasource == "beta");
        Assert.True(beta.NativeLaunchAuthorized);
        Assert.False(beta.NativeCompletionAccepted);
    }

    [Fact]
    public async Task ALogStepWithNoLogFileLeftStillRemovesTheHistoryAsync()
    {
        var root = Root();
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            await seed.SaveChangesAsync();
        }
        // Alpha's log folder is emptied while its cache step runs, as a log mount that went empty.
        rust.OnRemoverRun = run =>
        {
            if (run == 1)
            {
                File.Delete(Path.Combine(root, "alpha-logs", "access.log"));
            }
            return Task.CompletedTask;
        };
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);
        Assert.DoesNotContain(rust.Launches, launch => launch.Purge);
        var alpha = repair.Sources.Single(source => source.Datasource == "alpha");
        Assert.True(alpha.LogRewriteStarted);
        Assert.True(alpha.LogPositionsKept);
        await using var check = rust.Contexts.CreateDbContext();
        Assert.False(await check.Downloads.AnyAsync(download => download.SteamAppId == SteamAppId));
    }

    [Fact]
    public async Task AGameRemovalWhosePurgeHitAPermissionErrorNamesTheDatasourceAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.PurgeLinesRemoved = 5;
        rust.PurgePermissionErrors = 1;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                AddRow(seed, datasource, "steam", SteamAppId, depotId: 2, "/depot/2/" + datasource);
            }
            await seed.SaveChangesAsync();
        }
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        var repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var warning = Assert.Single(terminal.Warnings);
        Assert.Equal("common.notifications.warnings.logLinesKept", warning.StageKey);
        Assert.Equal("alpha, beta", warning.Context["datasources"]);
        Assert.Equal("common.notifications.warnings.logLinesKept", Assert.Single(repair.Warnings!).StageKey);
    }

    /// <summary>
    /// The import left one log unread because it refuses the app. The purge leaves that log as it is, so the removal
    /// goes on and its card names the file, also when a repair redoes the step after it reset the position.
    /// </summary>
    [Theory]
    [InlineData(OperationType.GameRemoval, "access.log.1", false)]
    [InlineData(OperationType.GameRemoval, "steam-access.log", false)]
    [InlineData(OperationType.GameRemoval, "steam-access.log", true)]
    [InlineData(OperationType.ServiceRemoval, "access.log.1", false)]
    [InlineData(OperationType.ServiceRemoval, "access.log.1", true)]
    [InlineData(OperationType.ServiceRemoval, "steam-access.log", false)]
    public async Task ARemovalGoesOnBesideALogThatRefusesTheAppAndNamesItAsync(
        OperationType type,
        string refusedLog,
        bool redoneByTheRepair)
    {
        // The refused log links to a Linux kernel path.
        if (!OperatingSystem.IsLinux()) return;

        string root = Root();
        await using RemovalRepairHarness harness = await RemovalRepairHarness.CreateProducerAsync(root, type);
        RemovalRepairHarness.RemovalRustProcessHelper rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.PurgeLinesRemoved = 5;
        rust.FailingPurges = redoneByTheRepair ? 1 : 0;
        await using (AppDbContext seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }
        // The kernel lists this write-only setting as a file and refuses to open it for reading to root too.
        File.CreateSymbolicLink(Path.Combine(root, "alpha-logs", refusedLog), "/proc/sys/vm/compact_memory");
        harness.Importer.OnRead = datasource => Task.FromResult(datasource.Name == "beta");
        harness.Importer.LeftUnread = LogReadOutcome.OnlyRefusedLogsLeft;
        RemovalOperationConfig<(int Files, long Bytes)> config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                CacheManagementService.GameCacheRemovalReport game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId, Progress(report), operationId, cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            CacheManagementService.ServiceCacheRemovalReport service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam", Progress(report), operationId, removalMode: null, cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        Guid operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        OperationInfo terminal = await harness.WaitForTerminalAsync(operationId);
        OperationRepair repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.True(terminal.Status == OperationStatus.Completed, terminal.Message);
        Assert.Equal(redoneByTheRepair ? 3 : 2, rust.Launches.Count(launch => launch.Purge));
        Assert.All(repair.Sources, source => Assert.True(source.LogPositionsKept));
        RunWarning warning = Assert.Single(
            repair.Warnings!, warning => warning.StageKey == "common.notifications.warnings.logLinesKept");
        Assert.Equal($"alpha ({refusedLog})", warning.Context["datasources"]!.ToString());
        await using AppDbContext check = rust.Contexts.CreateDbContext();
        Assert.False(await check.Downloads.AnyAsync());
    }

    /// <summary>
    /// Alpha's purge kept log lines and the delete of its downloads was then refused, so the repair purges its
    /// logs again. The warning names alpha once, also beside beta, whose purge kept lines too.
    /// </summary>
    [Theory]
    [InlineData(OperationType.GameRemoval, false)]
    [InlineData(OperationType.GameRemoval, true)]
    [InlineData(OperationType.ServiceRemoval, false)]
    [InlineData(OperationType.ServiceRemoval, true)]
    public async Task ARepairedRemovalNamesEachDatasourceOnceInItsWarningAsync(OperationType type, bool betaKeepsLines)
    {
        // Alone, alpha keeps its lines through a refused log that links to a Linux kernel path.
        if (!betaKeepsLines && !OperatingSystem.IsLinux()) return;

        string root = Root();
        await using RemovalRepairHarness harness = await RemovalRepairHarness.CreateProducerAsync(root, type);
        RemovalRepairHarness.RemovalRustProcessHelper rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.PurgeLinesRemoved = 5;
        await using (AppDbContext seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
            // A sequence keeps its count when the refused delete rolls back, so only the first one is refused.
            await seed.Database.ExecuteSqlRawAsync("""
                CREATE SEQUENCE refuse_download_delete_count;
                CREATE FUNCTION refuse_download_delete() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF nextval('refuse_download_delete_count') = 1 THEN
                        RAISE EXCEPTION 'the download delete was refused';
                    END IF;
                    RETURN OLD;
                END
                $$;
                CREATE TRIGGER refuse_download_delete BEFORE DELETE ON "Downloads"
                    FOR EACH ROW EXECUTE FUNCTION refuse_download_delete();
                """);
        }
        if (betaKeepsLines)
        {
            rust.PurgePermissionErrors = 1;
        }
        else
        {
            File.CreateSymbolicLink(Path.Combine(root, "alpha-logs", "access.log.1"), "/proc/sys/vm/compact_memory");
            harness.Importer.OnRead = datasource => Task.FromResult(datasource.Name == "beta");
            harness.Importer.LeftUnread = LogReadOutcome.OnlyRefusedLogsLeft;
        }
        RemovalOperationConfig<(int Files, long Bytes)> config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                CacheManagementService.GameCacheRemovalReport game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId, Progress(report), operationId, cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            CacheManagementService.ServiceCacheRemovalReport service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam", Progress(report), operationId, removalMode: null, cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        Guid operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        await harness.WaitForTerminalAsync(operationId);
        OperationRepair repair = await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(3, rust.Launches.Count(launch => launch.Purge));
        Assert.All(repair.Sources, source => Assert.True(source.LogPositionsKept));
        RunWarning warning = Assert.Single(
            repair.Warnings!, warning => warning.StageKey == "common.notifications.warnings.logLinesKept");
        string[] expected = betaKeepsLines ? ["alpha", "beta"] : ["alpha (access.log.1)"];
        Assert.Equal(expected, warning.Context["datasources"]!.ToString()!.Split(", ").Order());
        await using AppDbContext check = rust.Contexts.CreateDbContext();
        Assert.False(await check.Downloads.AnyAsync());
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    public async Task ARemovalCanceledAfterADatasourceFailedNamesItOnItsGrayCardAsync(OperationType type)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), type);
        var rust = harness.Rust;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }
        // Alpha's remover cannot be launched, so its datasource fails; beta's remover then reports
        // progress and waits until the cancel.
        rust.OnRemoverRun = run => run == 1
            ? throw new InvalidOperationException("Injected alpha launch failure.")
            : Task.CompletedTask;
        var config = harness.CreateConfig(type, Metrics(type), async (operationId, cancellationToken, report) =>
        {
            if (type == OperationType.GameRemoval)
            {
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            }

            var service = await harness.Manager.RemoveServiceFromCacheAsync(
                "steam",
                Progress(report),
                operationId,
                removalMode: null,
                cancellationToken);
            return (service.CacheFilesDeleted, checked((long)service.TotalBytesFreed));
        });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        try
        {
            await harness.WaitForBetaProgressAsync();
            Assert.Equal(OperationCancelResult.Requested, harness.Tracker.CancelOperation(operationId));
            var terminal = await harness.WaitForTerminalAsync(operationId);
            var repair = await harness.WaitForCompletedRepairAsync(operationId);

            Assert.Equal(OperationStatus.Canceled, terminal.Status);
            Assert.Equal(OperationStatus.Canceled, repair.Outcome);
            var warning = Assert.Single(terminal.Warnings);
            Assert.Equal("common.notifications.warnings.datasourcesFailed", warning.StageKey);
            Assert.Equal("alpha", warning.Context["datasources"]);
            Assert.Equal(
                "common.notifications.warnings.datasourcesFailed",
                Assert.Single(repair.Warnings!).StageKey);
        }
        finally
        {
            harness.ReleaseRust();
            await harness.WaitForTerminalAsync(operationId);
        }
    }

    [Fact]
    public async Task ARestoredKeptLinesWarningStillNamesItsDatasourceAfterAnotherPermissionErrorAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.PurgeLinesRemoved = 5;
        rust.PurgePermissionErrors = 1;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                AddRow(seed, datasource, "steam", SteamAppId, depotId: 2, "/depot/2/" + datasource);
            }
            await seed.SaveChangesAsync();
        }
        var runId = Guid.Empty;
        // A warning restored after a restart holds its context values as JSON elements. Beta's log
        // step runs after alpha's purge named alpha, so this puts alpha's name back in the restored form.
        harness.Importer.OnRead = async datasource =>
        {
            if (datasource.Name == "beta")
            {
                await harness.Owner.SetRunWarningAsync(runId, new RunWarning(
                    "common.notifications.warnings.logLinesKept",
                    new Dictionary<string, object?> { ["datasources"] = JsonDocument.Parse("\"alpha\"").RootElement }));
            }

            return true;
        };
        var config = harness.CreateConfig(
            OperationType.GameRemoval,
            Metrics(OperationType.GameRemoval),
            async (operationId, cancellationToken, report) =>
            {
                runId = operationId;
                var game = await harness.Manager.RemoveGameFromCacheAsync(
                    SteamAppId,
                    Progress(report),
                    operationId,
                    cancellationToken);
                return (game.CacheFilesDeleted, checked((long)game.TotalBytesFreed));
            });

        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var warning = Assert.Single(terminal.Warnings);
        Assert.Equal("common.notifications.warnings.logLinesKept", warning.StageKey);
        Assert.Equal("alpha, beta", warning.Context["datasources"]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AGameRemovalThatFailedOnOneDatasourceKeepsItsDetectionRowThroughTheControllerAsync(
        bool betaSucceeds,
        int expectedDetectionRemovals)
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.GameRemoval);
        var rust = harness.Rust;
        // Beta's cache step fails at once unless it succeeds: the fake writes its report and exits 17.
        rust.BetaSucceeds = betaSucceeds;
        harness.ReleaseRust();
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }
        var controller = new GamesController(
            gameCacheDetectionService: null!,
            gameDetectionService: null!,
            cacheManagementService: harness.Manager,
            notifications: harness.NotificationService,
            logger: NullLogger<GamesController>.Instance,
            pathResolver: null!,
            operationTracker: harness.Tracker,
            operationQueue: null!,
            capabilityService: null!,
            cacheScanGate: CacheScanGateHarness.Idle(),
            services: null!);
        var detectionRemovals = new List<long>();
        Func<Guid, CancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task>,
            Task<CacheManagementService.GameCacheRemovalReport>> removeFunc =
            (operationId, cancellationToken, onProgress) => harness.Manager.RemoveGameFromCacheAsync(
                SteamAppId,
                onProgress,
                operationId,
                cancellationToken);
        Func<long, Task> onSuccess = appId =>
        {
            detectionRemovals.Add(appId);
            return Task.CompletedTask;
        };

        Func<CancellationToken, Task> preflightAsync = _ => Task.CompletedTask;

        var operationId = await (Task<Guid>)typeof(GamesController)
            .GetMethod("StartRemovalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(
                controller,
                [SteamAppId.ToString(), "Dota 2", "Game Removal: Dota 2", SteamAppId, "steam", null, null, null, removeFunc, preflightAsync, onSuccess])!;
        var terminal = await harness.WaitForTerminalAsync(operationId);
        // The controller's own config names the complete event after the SignalR event, not "complete".
        SignalRNotifications.GameRemovalComplete? complete = null;
        for (var attempt = 0; attempt < 400 && complete is null; attempt++)
        {
            complete = harness.ReadMessages()
                .Select(message => message.Value)
                .OfType<SignalRNotifications.GameRemovalComplete>()
                .SingleOrDefault();
            await Task.Delay(25);
        }

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.Equal(!betaSucceeds, Assert.IsType<SignalRNotifications.GameRemovalComplete>(complete).EntityKept);
        Assert.Equal(expectedDetectionRemovals, detectionRemovals.Count);
    }

    // Both cache steps finish first, so alpha's log step runs first and decides how the run ends
    // (in the "empty" case beta's log step fails, while both cache steps already deleted the files,
    // so the game is not kept listed). The import of alpha
    // never reads every log: its log is behind, or its folder is empty with or without a series
    // read before. A reset to the beginning, while the log is there or
    // after it is gone, once or twice, still leaves the emptied folder's series missing. A reset
    // to the end after that folder empties keeps the series stored at 0. A series stored at 0
    // that disappears while another series remains is still missing.
    [Theory]
    [InlineData("behind", "errors.unmappedRemoval.logsBehind")]
    [InlineData("empty", null)]
    [InlineData("missing", "errors.unmappedRemoval.logsMissing")]
    [InlineData("reset", "errors.unmappedRemoval.logsMissing")]
    [InlineData("resetAll", "errors.unmappedRemoval.logsMissing")]
    [InlineData("resetTwice", "errors.unmappedRemoval.logsMissing")]
    [InlineData("goneAtReset", "errors.unmappedRemoval.logsMissing")]
    [InlineData("ended", "errors.unmappedRemoval.logsMissing")]
    [InlineData("zeroBeside", "errors.unmappedRemoval.logsMissing")]
    public async Task AGameRemovalLogStepThatCannotReadEveryLogEndsByItsKeyAsync(string alphaLogs, string? failureKey)
    {
        var root = Root();
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        rust.ReportUrls.Add("/report/url");
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }
        if (alphaLogs is not ("behind" or "empty"))
        {
            rust.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { [LogSourceLayout.MonolithicStem] = 5 });
        }
        if (alphaLogs == "zeroBeside")
        {
            File.WriteAllText(Path.Combine(root, "alpha-logs", "steam-access.log"), "GET /steam HTTP/1.1\n");
        }
        if (alphaLogs is "reset" or "resetTwice" or "ended" or "zeroBeside")
        {
            await harness.CreateLogProcessor().ResetLogPosition("alpha");
        }
        if (alphaLogs is "reset" or "resetTwice")
        {
            // The reset keeps the series at 0, and a restart reads it back from disk.
            var restarted = OperationRepairTests.CreateFailingStateService(Path.Combine(root, "retained"));
            var kept = Assert.Single(restarted.GetLogSourcePositions("alpha"));
            Assert.Equal((LogSourceLayout.MonolithicStem, 0L), (kept.Key, kept.Value));
        }
        if (alphaLogs == "resetAll")
        {
            await harness.CreateLogProcessor().ResetLogPosition();
        }
        if (alphaLogs is not ("behind" or "zeroBeside"))
        {
            File.Delete(Path.Combine(root, "alpha-logs", LogSourceLayout.MonolithicStem));
        }
        if (alphaLogs == "zeroBeside")
        {
            File.Delete(Path.Combine(root, "alpha-logs", "steam-access.log"));
        }
        if (alphaLogs is "resetTwice" or "goneAtReset")
        {
            await harness.CreateLogProcessor().ResetLogPosition("alpha");
        }
        if (alphaLogs == "ended")
        {
            // The folder is empty, so a count finds no series. The reset-to-end map is the
            // series saved before and not found now, including one stored at 0.
            var positions = RustLogProcessorService.MissingSeriesPositions(
                rust.State.GetLogSourcePositions("alpha"),
                LogSourceLayout.EnumerateStems(Path.Combine(root, "alpha-logs")));
            rust.State.SetLogSourcePositions("alpha", positions);
            rust.State.SetLogPosition("alpha", 0);
            rust.State.SetLogTotalLines("alpha", 0);
            var kept = Assert.Single(rust.State.GetLogSourcePositions("alpha"));
            Assert.Equal((LogSourceLayout.MonolithicStem, 0L), (kept.Key, kept.Value));
        }
        harness.Importer.OnRead = datasource =>
        {
            if (alphaLogs == "zeroBeside"
                && string.Equals(datasource.Name, "alpha", StringComparison.OrdinalIgnoreCase))
            {
                datasource.RefreshLogSources();
                return Task.FromResult(!RustLogProcessorService.LogsOutOfSight(
                    rust.State.GetLogSourcePositions(datasource.Name),
                    datasource.LogSourceStems));
            }

            return Task.FromResult(false);
        };
        var controller = new GamesController(
            gameCacheDetectionService: null!,
            gameDetectionService: null!,
            cacheManagementService: harness.Manager,
            notifications: harness.NotificationService,
            logger: NullLogger<GamesController>.Instance,
            pathResolver: null!,
            operationTracker: harness.Tracker,
            operationQueue: null!,
            capabilityService: null!,
            cacheScanGate: CacheScanGateHarness.Idle(),
            services: null!);
        Func<Guid, CancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task>,
            Task<CacheManagementService.GameCacheRemovalReport>> removeFunc =
            (operationId, cancellationToken, onProgress) => harness.Manager.RemoveGameFromCacheAsync(
                SteamAppId,
                onProgress,
                operationId,
                cancellationToken);
        Func<long, Task> onSuccess = _ => Task.CompletedTask;

        Func<CancellationToken, Task> preflightAsync = _ => Task.CompletedTask;

        var operationId = await (Task<Guid>)typeof(GamesController)
            .GetMethod("StartRemovalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(
                controller,
                [SteamAppId.ToString(), "Dota 2", "Game Removal: Dota 2", SteamAppId, "steam", null, null, null, removeFunc, preflightAsync, onSuccess])!;
        var terminal = await harness.WaitForTerminalAsync(operationId);
        SignalRNotifications.GameRemovalComplete? complete = null;
        for (var attempt = 0; attempt < 400 && complete is null; attempt++)
        {
            complete = harness.ReadMessages()
                .Select(message => message.Value)
                .OfType<SignalRNotifications.GameRemovalComplete>()
                .SingleOrDefault();
            await Task.Delay(25);
        }

        Assert.NotNull(complete);
        if (failureKey is null)
        {
            // Nothing to purge: alpha's step ends, its rows go, and because both cache steps already
            // deleted the files, beta's failed log step does not keep the game listed.
            Assert.Equal(OperationStatus.Completed, terminal.Status);
            Assert.False(complete.EntityKept);
            Assert.DoesNotContain(rust.Launches, launch => launch.Purge);
            var alpha = harness.ReadRepair(operationId).Sources.Single(source => source.Datasource == "alpha");
            Assert.True(alpha.LogRewriteStarted && alpha.LogPositionsKept);
            await using var check = rust.Contexts.CreateDbContext();
            Assert.False(await check.Downloads.AnyAsync(download => download.Datasource == "alpha"));
            return;
        }

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.Equal(failureKey, complete.StageKey);
        // No ending sends an error, which the browser would show ahead of the key.
        Assert.Null(complete.Error);
        // A card drawn from the run after a reload reads the refusal from the run's key.
        Assert.Equal(failureKey, terminal.Message);
        var progress = harness.ReadMessages()
            .Select(message => message.Value)
            .OfType<SignalRNotifications.GameRemovalProgress>()
            .Last();
        Assert.Equal(failureKey, progress.StageKey);
        Assert.DoesNotContain(rust.Launches, launch => launch.Purge);
    }

    [Fact]
    public async Task AServiceRemovalRefusedByItsLogStepEndsByTheRefusalKeyAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(Root(), OperationType.ServiceRemoval);
        var rust = harness.Rust;
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            AddRow(seed, "alpha", "steam", SteamAppId, depotId: 2, "/depot/2/alpha");
            AddRow(seed, "beta", "steam", SteamAppId, depotId: 2, "/depot/2/beta");
            await seed.SaveChangesAsync();
        }
        // Both cache steps finish, then both imports fail to read their logs to the end, so the run
        // fails with alpha's refusal.
        harness.Importer.OnRead = _ => Task.FromResult(false);

        var accepted = Assert.IsType<AcceptedResult>(await harness.CreateCacheController()
            .ClearServiceCacheAsync("steam", CacheRemovalScope.CacheFiles));
        var operationId = Assert.IsType<CacheOperationResponse>(accepted.Value).OperationId!.Value;
        var terminal = await harness.WaitForTerminalAsync(operationId);
        SignalRNotifications.ServiceRemovalComplete? complete = null;
        for (var attempt = 0; attempt < 400 && complete is null; attempt++)
        {
            complete = harness.ReadMessages()
                .Select(message => message.Value)
                .OfType<SignalRNotifications.ServiceRemovalComplete>()
                .SingleOrDefault();
            await Task.Delay(25);
        }

        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.NotNull(complete);
        Assert.Equal("errors.unmappedRemoval.logsBehind", complete.StageKey);
        // A keyed refusal sends no English error, which the browser would show ahead of the key.
        Assert.Null(complete.Error);
        var progress = harness.ReadMessages()
            .Select(message => message.Value)
            .OfType<SignalRNotifications.ServiceRemovalProgress>()
            .Last();
        Assert.Equal("errors.unmappedRemoval.logsBehind", progress.StageKey);
        Assert.Equal("errors.unmappedRemoval.logsBehind", terminal.Message);
    }

    [Fact]
    public async Task ALogStepWaitingForAnotherPassLogsNoRefusedStartAsync()
    {
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var logger = new CapturingLogger<RustLogProcessorService>();
        using var context = new ScheduledPrefillServiceTests.TempStateServiceContext();
        var processor = new RustLogProcessorService(
            logger,
            pathResolver: null!,
            notifications: null!,
            context.StateService,
            serviceProvider: null!,
            rustProcessHelper: null!,
            datasourceService: null!,
            tracker,
            TimeProvider.System);
        LogsControllerRustFileOperationsTests.SetRunFlag(processor, true);
        using CancellationTokenSource wait = new();
        wait.CancelAfter(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ReadToEndAsync(
            new ResolvedDatasource { Name = "alpha", LogPath = Root() },
            wait.Token));

        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("already running", StringComparison.Ordinal));
    }

    private static string Root() =>
        Path.Combine(Path.GetTempPath(), "lm-removal-log-step-" + Guid.NewGuid().ToString("N"));

    internal static RemovalMetrics Metrics(OperationType type) => type == OperationType.ServiceRemoval
        ? new RemovalMetrics { EntityKey = "steam", EntityName = "steam", EntityKind = "service" }
        : new RemovalMetrics { EntityKey = SteamAppId.ToString(), EntityName = "Dota 2", EntityKind = "steam" };

    internal static Func<double, string, Dictionary<string, object?>?, int, long, Task> Progress(
        Func<RemovalProgressUpdate, Task> report) =>
        (percent, stage, context, files, bytes) => report(new RemovalProgressUpdate(percent, stage, context, files, bytes));

    internal static void AddRow(
        AppDbContext context,
        string datasource,
        string service,
        long? steamAppId,
        long? depotId,
        string url)
    {
        var now = DateTime.UtcNow;
        var download = new Download
        {
            Service = service,
            ClientIp = "10.0.0.5",
            Datasource = datasource,
            SteamAppId = steamAppId,
            DepotId = depotId,
            StartTimeUtc = now.AddMinutes(-1),
            EndTimeUtc = now
        };
        context.LogEntries.Add(new LogEntryRecord
        {
            Download = download,
            Service = service,
            Datasource = datasource,
            ClientIp = "10.0.0.5",
            Url = url,
            Timestamp = now,
            CreatedAt = now
        });
    }

    /// <summary>The live import logs a Steam download of the app while alpha's cache step runs.</summary>
    internal static void LogDuringAlphasCacheStep(
        RemovalRepairHarness.RemovalRustProcessHelper rust,
        long? depotId,
        string url)
    {
        rust.OnRemoverRun = async run =>
        {
            if (run != 1)
            {
                return;
            }
            await using var live = rust.Contexts.CreateDbContext();
            AddRow(live, "alpha", "steam", SteamAppId, depotId, url);
            await live.SaveChangesAsync();
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 400 && !condition(); attempt++)
        {
            await Task.Delay(25);
        }
        Assert.True(condition());
    }
}
