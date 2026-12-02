using LancacheManager.Configuration;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log step whose child stopped still moves nginx onto the logs: it signals each writer to reopen and waits for
/// that signal as long as a signal is allowed. A signal that answers after the log mount's ten-second limit is a slow
/// writer on a healthy mount, so the step waits for it instead of ending as a stalled mount while the signal keeps
/// running unobserved. This holds for each log step that reopens nginx after its child stopped: the log purge and
/// the service log removal.
/// </summary>
public sealed class StoppedLogStepSlowReopenSignalTests
{
    // The cut under test is the log mount's limit; a signal answered this much later is past it.
    private static readonly TimeSpan SlowSignal = LogMount.AnswerLimit + TimeSpan.FromSeconds(3);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private enum LogStep
    {
        LogPurge,
        ServiceLogRemoval
    }

    [Fact]
    public async Task AStoppedLogStepWaitsForItsReopenSignalAsync()
    {
        // The writer search reads /proc of a host nginx, which only a Linux host has.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var wrong = new List<string>();
        foreach (var step in Enum.GetValues<LogStep>())
        {
            foreach (var signalIsSlow in new[] { false, true })
            {
                var outcome = await RunStoppedStepAsync(step, signalIsSlow);
                if (outcome is not null)
                {
                    wrong.Add($"{step}, signal answered {(signalIsSlow ? $"after {SlowSignal.TotalSeconds:0} s" : "at once")}: {outcome}");
                }
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a log step whose child stopped ended before nginx's reopen signal answered, so a slow signal on a healthy"
            + " log mount reads as a stalled mount and the signal goes on unobserved:\n" + string.Join("\n", wrong));
    }

    /// <summary>Runs one stopped step; returns what went wrong, or null when it waited for its signal.</summary>
    private static async Task<string?> RunStoppedStepAsync(LogStep step, bool signalIsSlow)
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-slow-reopen-signal-" + Guid.NewGuid().ToString("N"));
        try
        {
            var logs = Path.Combine(root, "alpha-logs");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(Path.Combine(root, "alpha-cache"));
            await File.WriteAllTextAsync(Path.Combine(logs, "access.log"), "[steam] GET /depot/1 HTTP/1.1\n");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "alpha-cache"),
                    ["LanCache:DataSources:0:LogPath"] = logs,
                    ["LanCache:DataSources:0:Enabled"] = "true",
                    ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
                })
                .Build();
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
            var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            var source = datasources.GetDatasource("alpha")!;
            // Declared inside the try, so the harness is disposed before the folder it writes into is deleted.
            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
            var nginx = new LogsControllerRustFileOperationsTests.ReopenWaitingNginx(paths);
            var stoppedChild = new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths);

            Task stepTask;
            if (step == LogStep.LogPurge)
            {
                var repair = new OperationRepair
                {
                    Id = Guid.NewGuid(),
                    Type = OperationType.EvictionScan,
                    Name = "Eviction Scan",
                    StartedAt = DateTime.UtcNow.AddMinutes(-3),
                    Sources = [new OperationRepairSource { Datasource = source.Name }],
                    EvictionScan = new EvictionScanRepair()
                };
                await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
                await harness.Owner.StartWorkAsync(repair.Id, datasource: null, CancellationToken.None);
                var runner = new LogPurgeRunner(
                    paths, stoppedChild, nginx, harness.StateService, harness.Owner, NullLogger.Instance);
                stepTask = Task.Run(() => runner.RunAsync(
                    repair.Id,
                    source,
                    new LogPurgeTargets(["/depot/1"], [], null),
                    keepUnreadLines: false,
                    null,
                    CancellationToken.None));
            }
            else
            {
                var repair = new OperationRepair
                {
                    Id = Guid.NewGuid(),
                    Type = OperationType.LogRemoval,
                    Name = "Log Removal",
                    StartedAt = DateTime.UtcNow.AddMinutes(-3),
                    LogRemoval = new LogRemovalRepair { Service = "steam" },
                    Sources =
                    [
                        new OperationRepairSource
                        {
                            Datasource = source.Name,
                            LogRoot = source.LogPath,
                            ResetLogPositions = true,
                            RefreshDownloads = true
                        }
                    ]
                };
                await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
                await harness.Owner.StartWorkAsync(repair.Id, datasource: null, CancellationToken.None);
                // The record a restart reads back: the step started rewriting the log and never kept its positions.
                repair.Sources[0].LogRewriteStarted = true;
                var removal = new RustLogRemovalService(
                    NullLogger<RustLogRemovalService>.Instance,
                    paths,
                    notifications: null!,
                    cacheManagementService: null!,
                    stoppedChild,
                    nginx,
                    dbContextFactory: null!,
                    datasources,
                    harness.Tracker,
                    harness.StateService,
                    harness.Owner,
                    conflictChecker: null!);
                stepTask = Task.Run(() => removal.ResumeRepairAsync(repair, CancellationToken.None));
            }

            if (await Task.WhenAny(nginx.ReopenReached.Task, stepTask).WaitAsync(Timeout) != nginx.ReopenReached.Task)
            {
                var early = await Record.ExceptionAsync(() => stepTask);
                return "the step ended without signaling the writer to reopen, so it proves nothing: "
                    + (early?.ToString() ?? "it succeeded");
            }

            // The signal is in flight. A slow one answers past the mount's limit; the step must still be waiting then.
            var endedBeforeSignal = false;
            if (signalIsSlow)
            {
                endedBeforeSignal = await Task.WhenAny(stepTask, Task.Delay(SlowSignal)) == stepTask;
            }
            endedBeforeSignal |= stepTask.IsCompleted;
            nginx.ReleaseReopen.TrySetResult();
            var stepError = await Record.ExceptionAsync(() => stepTask.WaitAsync(Timeout));

            return endedBeforeSignal
                ? "the step ended while the signal was still running, with " + (stepError?.ToString() ?? "no error")
                : null;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
