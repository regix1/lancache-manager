using System.Runtime.Versioning;
using System.Text.Json;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Deleting a log file needs no free space and is how a full logs disk gets space back, so the delete runs on a full
/// logs disk while a permission denial still refuses it. The Log Removal card learns a full logs disk from the counts
/// route, so that route names it apart from a read-only folder.
/// </summary>
public sealed class FullLogsDiskTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DeletingALogFileRunsOnAFullLogsDiskAsync()
    {
        var (answer, deletes) = await DeleteWithLogsAccessAsync(DirectoryWriteAccess.DiskFull);

        Assert.True(answer is OkObjectResult,
            $"deleting a log file on a full logs disk answered {FullDiskDeleteRoutesTests.Describe(answer)} instead of running; a delete frees space");
        Assert.Single(deletes);
    }

    [Fact]
    public async Task DeletingALogFileNeedsNoFileInTheOperationsFolderAsync()
    {
        (IActionResult answer, List<string> deletes) = await DeleteWithLogsAccessAsync(DirectoryWriteAccess.DiskFull, operationsFolderRefusesFiles: true);

        Assert.True(answer is OkObjectResult,
            $"deleting a log file while the operations folder takes no file answered {FullDiskDeleteRoutesTests.Describe(answer)}");
        Assert.Single(deletes);
    }

    [Fact]
    public async Task APermissionDenialStillRefusesTheLogFileDeleteAsync()
    {
        var (answer, deletes) = await DeleteWithLogsAccessAsync(DirectoryWriteAccess.ReadOnlyMount);

        Assert.True(answer is BadRequestObjectResult { Value: ErrorResponse { StageKey: "errors.logs.directoryReadOnly" } },
            $"deleting a log file in a folder this app may not write answered {FullDiskDeleteRoutesTests.Describe(answer)}");
        Assert.Empty(deletes);
    }

    [SupportedOSPlatform("linux")]
    [LinuxFact]
    public async Task TheCountsRouteNamesAFullLogsDiskAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-full-logs-" + Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(root, "cache");
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(logs);
        try
        {
            // The count child reads the logs and answers one service, so the row is a counted one.
            var child = Path.Combine(root, "log_service_manager");
            ExecutableFile.Write(child, "#!/bin/sh\nprintf '%s' '{\"service_counts\":{\"steam\":3}}' > \"$3\"\nexit 0\n");
            var paths = new CountingPaths(root, cache, logs, child);
            Directory.CreateDirectory(paths.GetOperationsDirectory());
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:CachePath"] = cache,
                    ["LanCache:DataSources:0:LogPath"] = logs,
                    ["LanCache:DataSources:0:Enabled"] = "true",
                    ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
                })
                .Build();
            var rustHelper = new LogsControllerRustFileOperationsTests.FakeRustProcessHelper(paths);
            var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            await using OperationRepairTests.RepairHarness repairHarness = await OperationRepairTests.RepairHarness.CreateAsync(root);
            var cacheManagement = new CacheManagementService(
                configuration,
                NullLogger<CacheManagementService>.Instance,
                paths,
                rustHelper,
                nginxLogRotationService: null!,
                datasources,
                stateService: null!,
                dbContextFactory: null!,
                gameCacheDetectionService: null!,
                operationTracker: null!,
                notifications: null!,
                envFileReader: null!,
                conflictChecker: null!,
                new DatasourceCapabilityService(datasources),
                CacheScanGateHarness.Idle(),
                repairHarness.Owner,
                logProcessor: null!);
            var controller = new LogsController(
                rustLogProcessorService: null!,
                rustLogRemovalService: null!,
                NullLogger<LogsController>.Instance,
                paths,
                rustHelper,
                datasources,
                stateRepository: null!,
                nginxLogRotationService: null!,
                operationQueue: null!,
                repairHarness.Owner,
                cacheManagement,
                notifications: null!);

            var reply = await controller.GetServiceCountsByDatasourceAsync(CancellationToken.None).WaitAsync(Wait);

            var rows = Assert.IsAssignableFrom<IEnumerable<DatasourceServiceCountsResponse>>(
                Assert.IsType<OkObjectResult>(reply.Result).Value);
            var row = JsonSerializer.SerializeToElement(Assert.Single(rows), JsonSerializerOptions.Web);
            Assert.True(row.GetProperty("countFailed").GetBoolean() == false,
                $"the count child's answer was not read ({row}), so this case proves nothing");
            Assert.True(row.TryGetProperty("logsDiskFull", out var full) && full.GetBoolean(),
                $"the counts route answered {row} for a full logs disk, which the card can only show as a read-only folder");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(IActionResult Answer, List<string> Deletes)> DeleteWithLogsAccessAsync(
        DirectoryWriteAccess logsAccess,
        bool operationsFolderRefusesFiles = false)
    {
        LogsControllerRustFileOperationsTests.ReopenWaitingNginx? nginx = null;
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(
            paths => nginx = new LogsControllerRustFileOperationsTests.ReopenWaitingNginx(paths));
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "x\n");
        nginx!.ReleaseReopen.SetResult();
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            File.Delete(path);
            return Task.FromResult(new LogFileDeletionResult(2));
        };
        // The write probe's answer as the datasource refresh stores it.
        var datasource = fixture.Datasources.GetDatasource("alpha")!;
        datasource.LogsWriteAccess = logsAccess;
        if (operationsFolderRefusesFiles)
        {
            // A file in the folder's place refuses every new file, on each system and for each user.
            Directory.Delete(fixture.OperationsPath, recursive: true);
            await File.WriteAllTextAsync(fixture.OperationsPath, string.Empty);
        }

        var answer = await fixture.Controller.DeleteLogFileAsync("alpha").WaitAsync(Wait);
        return (answer, fixture.RustHelper.DeleteRequests.ToList());
    }

    /// <summary>Folders whose logs disk is full, with the log count child at <c>child</c>.</summary>
    private sealed class CountingPaths(string root, string cache, string logs, string child)
        : FullDiskDeleteRoutesTests.FullDiskPaths(root, cache, logs, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            FullDiskDeleteRoutesTests.Normalize(logs)
        }), IPathResolver
    {
        string IPathResolver.GetRustLogManagerPath() => child;
    }
}
