using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that an eviction repair lists a stalled non-target datasource as unknown so the child leaves it unresolved,
/// while a stall on a targeted datasource still fails the repair with that target's mount reason.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class EvictionRepairStalledMountContractTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(25);

    [Fact]
    public async Task NonTargetStallListsUnknownWhileTargetStallFailsWithTargetsMountReasonAsync()
    {
        using var ctx = new CacheScanDetectionPhaseTests.PhaseContext();
        ResolvedDatasource alpha = Assert.Single(ctx.Datasources.GetDatasources());
        string betaLogs = Path.Combine(ctx.Root, "beta-logs");
        string betaCache = Path.Combine(ctx.Root, "beta-cache");
        Directory.CreateDirectory(betaLogs);
        Directory.CreateDirectory(betaCache);
        File.WriteAllText(Path.Combine(betaLogs, "access.log"), string.Empty);

        // Place beta first so Task.WhenAll encounters the non-target stall before the target datasource.
        var datasources = new DatasourceService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "beta",
                ["LanCache:DataSources:0:LogPath"] = betaLogs,
                ["LanCache:DataSources:0:CachePath"] = betaCache,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["LanCache:DataSources:1:Name"] = alpha.Name,
                ["LanCache:DataSources:1:LogPath"] = alpha.LogPath,
                ["LanCache:DataSources:1:CachePath"] = alpha.CachePath,
                ["LanCache:DataSources:1:Enabled"] = "true"
            }).Build(),
            new CacheScanDetectionPhaseTests.TempDirPathResolver(ctx.Root),
            NullLogger<DatasourceService>.Instance);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_datasourceService", datasources);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_capabilityService", new DatasourceCapabilityService(datasources));
        var rust = new CacheScanDetectionPhaseTests.CapturingRepairScanRust();
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_rustProcessHelper", rust);

        OperationRepair nonTargetStallRepair = await PrepareAlphaRepairAsync(ctx, alpha);
        string resolvedBetaLogs = datasources.GetDatasource("beta")!.LogPath;
        TaskCompletionSource<bool> betaMount = await StalledCacheMountReasonTests.StallAsync(resolvedBetaLogs);
        try
        {
            InvalidOperationException captured = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ctx.Scan.ReconcileRepairAsync(nonTargetStallRepair, CancellationToken.None).WaitAsync(AnswerWindow));
            Assert.Equal("captured", captured.Message);

            using JsonDocument listed = JsonDocument.Parse(rust.Datasources);
            Dictionary<string, string?> schemes = listed.RootElement.EnumerateArray().ToDictionary(
                entry => entry.GetProperty("name").GetString()!,
                entry => entry.GetProperty("keyScheme").GetString());
            Assert.Equal(LogSourceLayout.LayoutMonolithic, schemes[alpha.Name]);
            Assert.Equal("unknown", schemes["beta"]);

            // Now stall alpha as well; with beta at index 0 and alpha at index 1, the repair must fail with alpha's mount path.
            OperationRepair bothStalledRepair = await PrepareAlphaRepairAsync(ctx, alpha);
            string resolvedAlphaLogs = datasources.GetDatasource(alpha.Name)!.LogPath;
            TaskCompletionSource<bool> alphaMount = await StalledCacheMountReasonTests.StallAsync(resolvedAlphaLogs);
            try
            {
                ServiceUnavailableException targetFailure = await Assert.ThrowsAsync<ServiceUnavailableException>(
                    () => ctx.Scan.ReconcileRepairAsync(bothStalledRepair, CancellationToken.None).WaitAsync(AnswerWindow));
                Assert.Equal("errors.logs.mountNotAnswering", targetFailure.StageKey);
                Assert.Equal(resolvedAlphaLogs, targetFailure.Context?["path"]);
            }
            finally
            {
                alphaMount.TrySetResult(true);
            }
        }
        finally
        {
            betaMount.TrySetResult(true);
        }
    }

    internal static async Task<OperationRepair> PrepareAlphaRepairAsync(
        CacheScanDetectionPhaseTests.PhaseContext ctx,
        ResolvedDatasource alpha)
    {
        var repair = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.CacheClearing,
            Name = "Cache Clearing",
            StartedAt = DateTime.UtcNow.AddMinutes(-1),
            CacheClearing = new CacheClearingRepair { EntityKey = alpha.Name, DatasourceName = alpha.Name },
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = alpha.Name,
                    CacheRoot = alpha.CachePath,
                    KeyScheme = LogSourceLayout.LayoutMonolithic,
                    ReconcileCache = true
                }
            ]
        };
        await ctx._operationStateService.PrepareRepairAsync(repair, CancellationToken.None);
        repair.Sources[0].NativeLaunchAuthorized = true;
        return repair;
    }
}
