using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An eviction repair scans only the datasources it repairs; every other enabled datasource is listed for the scan, not
/// scanned. A stalled log mount of a datasource outside the repair must therefore not hold the repair back or put that
/// mount's reason on the repair's card.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class EvictionRepairBesideAStalledLogMountTests
{
    /// <summary>One mount answer limit for beta's stalled folder, with room for the repair around it.</summary>
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(25);

    [Fact]
    public async Task ARepairOfAlphaRunsWhileOnlyBetasLogMountStallsAsync()
    {
        using var ctx = new CacheScanDetectionPhaseTests.PhaseContext();
        // Alpha is the context's one datasource, with a monolithic log folder; beta is added beside it.
        ResolvedDatasource alpha = Assert.Single(ctx.Datasources.GetDatasources());
        string betaLogs = Path.Combine(ctx.Root, "beta-logs");
        string betaCache = Path.Combine(ctx.Root, "beta-cache");
        Directory.CreateDirectory(betaLogs);
        Directory.CreateDirectory(betaCache);
        File.WriteAllText(Path.Combine(betaLogs, "access.log"), string.Empty);
        var datasources = new DatasourceService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = alpha.Name,
                ["LanCache:DataSources:0:LogPath"] = alpha.LogPath,
                ["LanCache:DataSources:0:CachePath"] = alpha.CachePath,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["LanCache:DataSources:1:Name"] = "beta",
                ["LanCache:DataSources:1:LogPath"] = betaLogs,
                ["LanCache:DataSources:1:CachePath"] = betaCache,
                ["LanCache:DataSources:1:Enabled"] = "true"
            }).Build(),
            new CacheScanDetectionPhaseTests.TempDirPathResolver(ctx.Root),
            NullLogger<DatasourceService>.Instance);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_datasourceService", datasources);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_capabilityService", new DatasourceCapabilityService(datasources));
        var rust = new CacheScanDetectionPhaseTests.CapturingRepairScanRust();
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_rustProcessHelper", rust);

        // The repair clears alpha's cache only.
        OperationRepair repair = await EvictionRepairStalledMountContractTests.PrepareAlphaRepairAsync(ctx, alpha);

        TaskCompletionSource<bool> betaMount = await StalledCacheMountReasonTests.StallAsync(datasources.GetDatasource("beta")!.LogPath);
        Exception? ended;
        try
        {
            ended = await Record.ExceptionAsync(
                () => ctx.Scan.ReconcileRepairAsync(repair, CancellationToken.None).WaitAsync(AnswerWindow));
        }
        finally
        {
            betaMount.TrySetResult(true);
        }

        string endedWith = ended switch
        {
            ApiException keyed => $"{keyed.GetType().Name} {keyed.StageKey}",
            null => "no error",
            _ => ended.GetType().Name
        };
        Assert.True(
            rust.Datasources.Length > 0,
            $"with only beta's log folder not answering (beta is not part of the repair), the repair of '{alpha.Name}' ended"
            + $" with {endedWith} before its scan started, so the repair is retried and then fails with beta's"
            + $" \"logs not answering\" reason on the repair card of '{alpha.Name}'");

        using JsonDocument listed = JsonDocument.Parse(rust.Datasources);
        Dictionary<string, string?> schemes = listed.RootElement.EnumerateArray().ToDictionary(
            entry => entry.GetProperty("name").GetString()!,
            entry => entry.GetProperty("keyScheme").GetString());
        Assert.True(
            schemes.GetValueOrDefault(alpha.Name) == LogSourceLayout.LayoutMonolithic,
            $"the repair scan was given the key scheme '{schemes.GetValueOrDefault(alpha.Name)}' for '{alpha.Name}' instead of"
            + $" '{LogSourceLayout.LayoutMonolithic}', so it cannot find that datasource's cache files");
    }
}
