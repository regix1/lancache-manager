using System.Globalization;
using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

/// <summary>
/// During an eviction scan's detection step the "GB scanned" a person watches is the running sum across datasources:
/// when detection moves on to the next datasource, each walk tick shows the GB of the datasources walked before it plus
/// its own walk so far, so it never drops. Each
/// datasource's walk writes its own running count, as GB rounded to a tenth and as exact bytes, and the host adds the
/// datasources walked before it from their reports.
/// </summary>
public sealed class GigabytesScannedAcrossDatasourcesTests
{
    private const double BytesPerGigabyte = 1_073_741_824.0;

    [Fact]
    public void TheGigabytesScannedNeverDropWhenDetectionMovesToTheNextDatasource()
    {
        // Three datasources whose walks index 0.08 GB, 0.06 GB and 0.5 GB, each tick at the bytes walked so far.
        var walks = new[]
        {
            new[] { 0.04, 0.08 },
            new[] { 0.03, 0.06 },
            new[] { 0.0, 0.25, 0.5 }
        };
        var shown = new List<double>();
        long earlierFiles = 0;
        long earlierBytes = 0;
        foreach (var walk in walks)
        {
            var files = 0;
            foreach (var gigabytes in walk)
            {
                files += 10;
                var bytes = (long)(gigabytes * BytesPerGigabyte);
                var context = GameCacheDetectionService.AddEarlierDatasourceWalks(
                    CacheScanDetectionPhaseTests.ProgressContext(WalkTick(files, bytes)), earlierFiles, earlierBytes, out _)!;
                shown.Add(Assert.IsType<double>(context["gbScanned"]));
            }
            // The next datasource starts from this one's report: every file and byte its walk counted.
            earlierFiles += files;
            earlierBytes += (long)(walk[^1] * BytesPerGigabyte);
        }

        // Each tick shows the datasources walked before it plus its own walk so far, rounded to a tenth: 0.04 and 0.08,
        // then 0.08 + 0.03 and 0.08 + 0.06, then 0.14 + 0.0, 0.14 + 0.25 and 0.14 + 0.5.
        var expected = new[] { 0.0, 0.1, 0.1, 0.1, 0.1, 0.4, 0.6 };
        Assert.True(
            shown.Count == expected.Length && shown.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) < 0.001),
            "the GB scanned is not the running sum across datasources; shown in order: "
            + string.Join(", ", shown.Select(value => value.ToString(CultureInfo.InvariantCulture))));
    }

    /// <summary>
    /// A walk tick's context as the cache walk writes it (<c>write_walk_progress</c>): the files walked, the GB
    /// rounded to a tenth, and the exact bytes walked.
    /// </summary>
    private static string WalkTick(int files, long bytes) => string.Create(
        CultureInfo.InvariantCulture,
        $"{{\"filesScanned\":{files},\"gbScanned\":{Math.Round(bytes / BytesPerGigabyte * 10.0, MidpointRounding.AwayFromZero) / 10.0},\"bytesScanned\":{bytes}}}");
}
