using System.Reflection;
using System.Runtime.Versioning;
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
/// A corruption removal's log step runs corruption_manager remove-logs, which publishes its log result for the nginx
/// reopen check. When that child hangs before it publishes, the silence limit stops it, and the repair card must say
/// "stopped without progress" by the stoppedWithoutProgress key, which the repair takes from the step's refusal key
/// (OperationStateService.Repairs.cs, "a refusal's key reaches the card"); any other failure is shown as
/// "repair failed". The stand-in child is a shell script that sleeps without writing anything, as in
/// CorruptionRemovalSilenceStopKeyTests.cs, and the shipped image is Linux. The repair record comes from
/// OperationRepairTests.RepairHarness; the full repair fixture of CorruptionRemovalContractTests.cs (RemovalRun,
/// RemovalPipe) is private to that file.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class CorruptionLogStepSilentBeforePublishingTests
{
    [LinuxFact]
    public async Task ALogStepStoppedForSilenceBeforePublishingShowsTheStopKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-silent-log-step-" + Guid.NewGuid().ToString("N"));
        var cachePath = Path.Combine(root, "default", "cache");
        var logPath = Path.Combine(root, "default", "logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);
        await File.WriteAllTextAsync(Path.Combine(logPath, "access.log"), "[steam] fixture\n");
        var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = root;
        Directory.CreateDirectory(paths.GetOperationsDirectory());
        var binary = paths.GetRustCorruptionManagerPath();
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        await File.WriteAllTextAsync(binary, "#!/bin/bash\nexec sleep 30\n");
        File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:Enabled"] = "false",
            ["LanCache:DataSources:0:Name"] = "default",
            ["LanCache:DataSources:0:CachePath"] = cachePath,
            ["LanCache:DataSources:0:LogPath"] = logPath,
            ["LanCache:DataSources:0:Enabled"] = "true",
            ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
        }).Build();
        var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
        var datasource = datasources.GetDatasources().Single();
        var harness = await OperationRepairTests.RepairHarness.CreateAsync(Path.Combine(root, "state"));
        var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var operationId = harness.Tracker.RegisterOperation(OperationType.CorruptionRemoval, "Corruption removal: steam",
            new CancellationTokenSource());
        var scanId = Guid.NewGuid();
        await harness.Owner.PrepareRepairAsync(new OperationRepair
        {
            Id = operationId,
            Type = OperationType.CorruptionRemoval,
            Name = "Corruption removal: steam",
            StartedAt = DateTime.UtcNow,
            Corruption = new CorruptionRepair
            {
                ScanId = scanId,
                ContractVersion = CorruptionReport.SupportedContractVersion,
                DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
                Service = "steam"
            },
            Removal = new RemovalRepair
            {
                EntityKey = "steam",
                EntityName = "steam",
                EntityKind = "service",
                Service = "steam",
                DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
                CorruptionScanId = scanId
            },
            Target = new CacheRepairTarget { Service = "steam" },
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = datasource.Name,
                    LogRoot = datasource.LogPath,
                    CacheRoot = datasource.CachePath,
                    KeyScheme = "monolithic",
                    ApplyCorruptionCandidates = true
                }
            ]
        }, CancellationToken.None);
        var evidence = Path.Combine(root, "evidence.json");
        await File.WriteAllTextAsync(evidence, "{}");
        var detection = new CorruptionDetectionService(
            NullLogger<CorruptionDetectionService>.Instance,
            configuration,
            paths,
            new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processes, paths, harness.Tracker),
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            datasources,
            dbContextFactory: null!,
            harness.Owner,
            harness.Tracker,
            new DatasourceCapabilityService(datasources),
            CacheScanGateHarness.Idle(),
            new NginxLogRotationService(NullLogger<NginxLogRotationService>.Instance, configuration, processes, paths),
            harness.StateService,
            conflictChecker: null!);
        RustProcessHelper.ChildSilenceLimit.Value = TimeSpan.FromSeconds(2);
        Exception? failure = null;
        try
        {
            // Well under the script's own 30 s, so only the silence stop ends the child in time.
            await detection.RunCorruptionLogStepAsync(operationId, datasource, "steam", evidence, "monolithic",
                onProgress: null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(25));
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            RustProcessHelper.ChildSilenceLimit.Value = null;
        }

        try
        {
            Assert.True(failure is not null, "the silent child's log step ended without a failure, so this case proves nothing");
            Assert.False(failure is TimeoutException, "the silent child's log step was never stopped, so this case proves nothing");
            Assert.True(failure is ApiException { StageKey: RustProcessHelper.SilenceStopStageKey },
                "the repair stopped the remove-logs child that went silent before publishing its log result, but the step "
                + $"failed with {failure!.GetType().Name} ({failure.Message}) and no stoppedWithoutProgress key, so the repair "
                + "card reads errors.operations.repairFailed instead of signalr.generic.stoppedWithoutProgress");
        }
        finally
        {
            await harness.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
