using LancacheManager.Configuration;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A service log removal's repair redoes a log step that started and never kept its positions. When the silence
/// limit stops that redo's child before it publishes its log result, the reopen check fails beside the stop; the
/// step still ends on the stop key, so the repair card says "stopped without progress" in the reader's language.
/// </summary>
public sealed class LogRemovalSilenceStopKeyTests
{
    [Fact]
    public async Task ARedoneLogStepStoppedForSilenceBeforeItPublishesThrowsTheStopKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-log-removal-silence-" + Guid.NewGuid().ToString("N"));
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
                new LogPurgeSilenceStopKeyTests.SilenceStoppedPurge(paths),
                new NginxLogRotationService(
                    NullLogger<NginxLogRotationService>.Instance,
                    configuration,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    paths,
                    TimeProvider.System),
                dbContextFactory: null!,
                datasources,
                harness.Tracker,
                harness.StateService,
                harness.Owner,
                conflictChecker: null!);

            var error = await Assert.ThrowsAnyAsync<Exception>(
                () => removal.ResumeRepairAsync(repair, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

            // The repair card reads the key off this exception (OperationStateService.Repairs.cs, the failed-out branch).
            Assert.Equal(RustProcessHelper.SilenceStopStageKey, Assert.IsAssignableFrom<ApiException>(error).StageKey);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
