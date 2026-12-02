using System.Globalization;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// The unmapped-files count shows "N files (X GB) so far" while it walks the cache. With two datasources the walk of
/// the second starts its own count from zero, so the figures shown have to add the datasources walked before it, as
/// the detection card does, and never fall back when the second walk starts.
/// </summary>
public sealed class UnmappedCountAcrossDatasourcesTests
{
    private const double BytesPerGigabyte = 1_073_741_824.0;

    [Fact]
    public async Task TheUnmappedCountSoFarNeverDropsWhenTheNextDatasourceIsWalkedAsync()
    {
        await using var run = await UnmappedFileRemovalTests.Run.CreateAsync(datasourceCount: 2);
        var operationId = Guid.NewGuid();
        // Each datasource's walk ticks as the cache walk writes them: files and bytes walked so far in that datasource.
        var walks = new[]
        {
            new[] { (Files: 10L, Bytes: (long)(0.5 * BytesPerGigabyte)), (Files: 20L, Bytes: (long)(1.0 * BytesPerGigabyte)) },
            new[] { (Files: 5L, Bytes: (long)(0.2 * BytesPerGigabyte)), (Files: 15L, Bytes: (long)(0.6 * BytesPerGigabyte)) }
        };
        var shown = new List<(double Files, double Gigabytes)>();
        var launch = 0;
        run.Rust.OnRun = async (process, _, _, onProgress) =>
        {
            var walk = walks[launch++];
            foreach (var (files, bytes) in walk)
            {
                await UnmappedFileRemovalTests.WriteProgressAsync(process, "signalr.gameDetect.scan.counting", 50, new Dictionary<string, object>
                {
                    ["filesScanned"] = files,
                    ["gbScanned"] = Math.Round(bytes / BytesPerGigabyte * 10.0, MidpointRounding.AwayFromZero) / 10.0,
                    ["bytesScanned"] = bytes
                });
                await onProgress!(new RustProgressEvent { Event = "progress", StageKey = "signalr.gameDetect.scan.counting" });
                var context = run.Service.GetCacheFileCount(operationId)?.Context;
                Assert.NotNull(context);
                shown.Add((Number(context["filesScanned"]), Number(context["gbScanned"])));
            }
            await UnmappedFileRemovalTests.Run.WriteReportAsync(process, new Dictionary<string, object?>
            {
                ["total_games_detected"] = 0,
                ["total_services_detected"] = 0,
                ["indexed_cache_files"] = walk[^1].Files,
                ["scanned_files"] = walk[^1].Files,
                ["scanned_bytes"] = walk[^1].Bytes,
                ["games"] = Array.Empty<GameCacheInfo>(),
                ["services"] = Array.Empty<ServiceCacheInfo>(),
                ["unmapped_services"] = Array.Empty<UnmappedService>(),
                ["unmapped_eligible"] = Array.Empty<UnmappedService>()
            });
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        await run.Service
            .CountUnmappedCacheFilesAsync(operationId, (_, _) => Task.CompletedTask, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, launch);
        var drops = shown.Zip(shown.Skip(1), (before, after) => (before, after))
            .Where(pair => pair.after.Files < pair.before.Files || pair.after.Gigabytes < pair.before.Gigabytes)
            .ToList();
        Assert.True(
            drops.Count == 0,
            "the count so far dropped when the second datasource's walk started; shown in order: "
            + string.Join(", ", shown.Select(value => string.Create(CultureInfo.InvariantCulture, $"{value.Files} files ({value.Gigabytes} GB)"))));
    }

    private static double Number(object? value) =>
        double.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);
}
