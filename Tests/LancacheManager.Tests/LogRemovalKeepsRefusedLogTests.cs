using System.Diagnostics;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log the app may not look at keeps its place in the import: a removal that changed nothing because of it leaves
/// the saved position alone, and one that lost sight of a log after its rewrite does not take that log for deleted.
/// </summary>
public sealed class LogRemovalKeepsRefusedLogTests : IDisposable
{
    private const string LogUnread = "signalr.logRemoval.error.logUnread";
    private const string ResumeRecord = "{\"stems\":{}}";

    // What log_service_manager leaves when logs that can hold the service refuse their status.
    private const string RefusedProgress =
        "{\"status\":\"failed\",\"stage_key\":\"" + LogUnread + "\","
        + "\"message\":\"FAILED: No steam entries were removed, because access.log.1, access.log.2 could not be read.\","
        + "\"unreadable_sources\":[\"access.log.1\",\"access.log.2\"]}";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-removal-refused-log-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ARemovalThatChangedNothingNamesTheLogsAndKeepsThePositionAndTheResumeRecordAsync()
    {
        int launches = 0;
        (OperationRepairTests.DispatchHarness created, RustLogRemovalService removal) = await CreateAsync((launch, cancellationToken) =>
        {
            launches++;
            return RefuseAsync(launch, cancellationToken);
        });
        await using OperationRepairTests.DispatchHarness harness = created;
        harness.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 7 });
        string resumePath = RustLogProcessorService.ResumePath(harness.Paths, "alpha");
        await File.WriteAllTextAsync(resumePath, ResumeRecord, CancellationToken.None);

        OperationInfo ended = await RemoveAsync(harness, removal);

        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal(LogUnread, ended.FailureReason!.StageKey);
        Assert.Equal("steam", ended.FailureReason.Context["service"]);
        Assert.Equal("alpha", ended.FailureReason.Context["datasource"]);
        Assert.Equal("access.log.1, access.log.2", ended.FailureReason.Context["fileNames"]);

        OperationRepair repair = await harness.WaitForCompletedAsync(ended.Id);

        Assert.Equal(LogUnread, repair.FailureReason!.StageKey);
        Assert.Equal(1, launches);
        Assert.Equal(new Dictionary<string, long> { ["access.log"] = 7 }, harness.State.GetLogSourcePositions("alpha"));
        Assert.Equal(ResumeRecord, await File.ReadAllTextAsync(resumePath, CancellationToken.None));
    }

    [Fact]
    public async Task AStepTheRepairRunsAgainKeepsFailingOnTheSameRefusalAsync()
    {
        (OperationRepairTests.DispatchHarness created, RustLogRemovalService removal) = await CreateAsync(RefuseAsync);
        await using OperationRepairTests.DispatchHarness harness = created;
        ResolvedDatasource alpha = harness.Datasources.GetDatasource("alpha")!;
        Guid removalId = Guid.NewGuid();
        await harness.Owner.PrepareRepairAsync(
            new OperationRepair
            {
                Id = removalId,
                Type = OperationType.LogRemoval,
                Name = "Log Removal",
                StartedAt = DateTime.UtcNow,
                LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = alpha.Name },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = alpha.Name,
                        LogRoot = alpha.LogPath,
                        ResetLogPositions = true,
                        RefreshDownloads = true
                    }
                ]
            },
            CancellationToken.None);
        await harness.Owner.StartWorkAsync(removalId, alpha.Name, CancellationToken.None);
        // The first attempt may have rewritten a log before it stopped.
        await harness.Owner.MarkLogRewriteStartedAsync(removalId, alpha.Name);
        OperationRepair started = harness.State.LoadOperationRepairs().Single(repair => repair.Id == removalId);

        await Assert.ThrowsAsync<RustProcessException>(() => removal.ResumeRepairAsync(started, CancellationToken.None));

        OperationRepair stored = harness.State.LoadOperationRepairs().Single(repair => repair.Id == removalId);
        Assert.False(Assert.Single(stored.Sources).LogPositionsKept);
    }

    [LinuxFact]
    public async Task ALogTheAppMayNotLookAtAfterTheRewriteIsNotReportedAsGoneAndNginxReopensAsync()
    {
        string logs = Path.Combine(_root, "alpha-logs");
        string aside = Path.Combine(_root, "alpha-logs-aside");
        LogsControllerRustFileOperationsTests.ReopenWaitingNginx? nginx = null;
        (OperationRepairTests.DispatchHarness created, RustLogRemovalService removal) = await CreateAsync(
            async (launch, cancellationToken) =>
            {
                await LogRemovalProgressTests.WriteUnchangedLogResultAsync(launch, cancellationToken);
                await File.WriteAllTextAsync(
                    launch.ArgumentList[^1],
                    "{\"status\":\"completed\",\"stage_key\":\"signalr.logRemoval.complete\",\"lines_removed\":1}",
                    cancellationToken);
                Directory.Move(logs, aside);
                RefusedFileLink.Create(logs);
                return new ProcessExecutionResult { ExitCode = 0 };
            },
            paths =>
            {
                nginx = new LogsControllerRustFileOperationsTests.ReopenWaitingNginx(paths);
                nginx.ReleaseReopen.SetResult();
                return nginx;
            });
        await using OperationRepairTests.DispatchHarness harness = created;
        await File.WriteAllTextAsync(Path.Combine(logs, "blizzard-access.log"), "one\n", CancellationToken.None);
        var positions = new Dictionary<string, long> { ["access.log"] = 1, ["blizzard-access.log"] = 1 };
        harness.State.SetLogSourcePositions("alpha", positions);

        OperationInfo ended = await RemoveAsync(harness, removal);
        try
        {
            Assert.False(File.Exists(Path.Combine(logs, "blizzard-access.log")),
                "the log can still be looked at, so this case proves nothing");
            Assert.Equal(OperationStatus.Completed, ended.Status);
            Assert.True(nginx!.ReopenReached.Task.IsCompletedSuccessfully);
            OperationRepair repair = await harness.WaitForCompletedAsync(ended.Id);
            Assert.True(repair.Warnings is null or { Count: 0 },
                $"the removal ended with {string.Join(", ", (repair.Warnings ?? []).Select(warning => warning.StageKey))}");
            Assert.Equal(positions, harness.State.GetLogSourcePositions("alpha"));
        }
        finally
        {
            File.Delete(logs);
            Directory.Move(aside, logs);
        }
    }

    private static async Task<ProcessExecutionResult> RefuseAsync(ProcessStartInfo launch, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(launch.ArgumentList[^1], RefusedProgress, cancellationToken);
        return new ProcessExecutionResult { ExitCode = 1 };
    }

    /// <summary>A removal service and its repair over one datasource, with <paramref name="child"/> as log_service_manager.</summary>
    private async Task<(OperationRepairTests.DispatchHarness Harness, RustLogRemovalService Removal)> CreateAsync(
        Func<ProcessStartInfo, CancellationToken, Task<ProcessExecutionResult>> child,
        Func<IPathResolver, NginxLogRotationService>? nginx = null)
    {
        RustLogRemovalService? removal = null;
        OperationRepairTests.DispatchHarness harness = await OperationRepairTests.DispatchHarness.CreateAsync(
            _root,
            registrations: services => services.AddSingleton(_ => removal!));
        var cache = (CacheManagementService)typeof(OperationRepairTests.DispatchHarness)
            .GetField("_management", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(harness)!;
        // The removal runs inside the cache lock, which the repairs of this harness never take.
        typeof(CacheManagementService)
            .GetField("_cacheLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cache, new SemaphoreSlim(1, 1));
        removal = new RustLogRemovalService(
            NullLogger<RustLogRemovalService>.Instance,
            harness.Paths,
            harness.Notifications,
            cache,
            new LogsControllerRustFileOperationsTests.FakeRustProcessHelper(harness.Paths)
            {
                TrackedProgressEventHandler = child
            },
            nginx?.Invoke(harness.Paths) ?? new NginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                harness.Configuration,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                harness.Paths),
            dbContextFactory: null!,
            harness.Datasources,
            harness.Repairs.Tracker,
            harness.State,
            harness.Owner,
            new OperationConflictChecker(
                harness.Repairs.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance));
        return (harness, removal);
    }

    private static async Task<OperationInfo> RemoveAsync(
        OperationRepairTests.DispatchHarness harness, RustLogRemovalService removal)
    {
        Guid? id = await removal.StartRemovalForDatasourceInBackgroundAsync("steam", "alpha");
        return await CacheScanDetectionPhaseTests.WaitForTerminalAsync(harness.Repairs.Tracker, id!.Value);
    }
}
