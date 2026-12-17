using System.Diagnostics;
using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A repair's log purge whose child the silence limit stops ends on the stop key, so the repair card shows it in the
/// reader's language. The child is stopped before it publishes its log result, so the reopen check fails beside the
/// stop; the stop is still the step's error, and the reopen failure goes to the log.
/// </summary>
public sealed class LogPurgeSilenceStopKeyTests
{
    [Fact]
    public async Task APurgeStoppedForSilenceBeforeItPublishesThrowsTheStopKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-purge-silence-" + Guid.NewGuid().ToString("N"));
        try
        {
            var logs = Path.Combine(root, "alpha-logs");
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(Path.Combine(root, "alpha-cache"));
            await File.WriteAllTextAsync(Path.Combine(logs, "access.log"), "GET /alpha HTTP/1.1\n");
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
            var source = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance)
                .GetDatasource("alpha")!;
            // Declared inside the try, so the harness is disposed before the folder it writes into is deleted.
            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "repairs"));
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
                paths,
                new SilenceStoppedPurge(paths),
                new NginxLogRotationService(
                    NullLogger<NginxLogRotationService>.Instance,
                    configuration,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    paths,
                    TimeProvider.System),
                harness.StateService,
                harness.Owner,
                NullLogger.Instance);

            var error = await Assert.ThrowsAnyAsync<Exception>(() => runner.RunAsync(
                repair.Id,
                source,
                new LogPurgeTargets(["/alpha"], [], null),
                keepUnreadLines: false,
                null,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

            // The repair card reads the key off this exception (OperationStateService.Repairs.cs, the failed-out branch).
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, Assert.IsAssignableFrom<ApiException>(error).StageKey);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Ends every purge the way the silence limit ends a child that printed nothing and used no CPU time: before
    /// it published anything, with the keyed stop the process helper throws.
    /// </summary>
    internal sealed class SilenceStoppedPurge(IPathResolver paths) : RustProcessHelper(
        NullLogger<RustProcessHelper>.Instance,
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        paths,
        operationTracker: null!)
    {
        public override Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo start,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<ProcessExecutionResult>(new ServiceUnavailableException(
                $"{processLabel} wrote no progress and used no CPU time for 30 minutes, so it was stopped")
            {
                StageKey = SilenceStopStageKey
            });
        }
    }
}
