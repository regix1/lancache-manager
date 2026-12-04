using System.Collections;
using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that a stale download-watch callback from an earlier count never deletes a newer
/// count's saved sweep file, so the subsequent removal still receives --sweep-file and avoids a
/// second full sweep.
/// </summary>
public sealed class SavedSweepStaleWatchTests
{
    private static readonly MethodInfo DisarmSavedSweepMethod =
        typeof(CacheManagementService).GetMethod("DisarmSavedSweepAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("DisarmSavedSweepAsync was not found on CacheManagementService.");

    [Fact]
    public async Task StaleWatchCallback_LeavesNewerNamedGameAndServiceSweepFilesForRemovalReuseAsync()
    {
        // Named game: Count 1 finishes, Count 2 replaces it and writes its sweep file, then Count 1's
        // stale watch callback arrives with expected = armed1.
        await using (var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(reportingTracker: true))
        {
            ConfigureCountAndRemovalStandIn(harness);

            await harness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
            var armed1 = ReadArmedSweep(harness.Service, "named:riot:valorant");
            Assert.NotNull(armed1);

            await harness.Service.CountNamedGameCacheFilesAsync(
                "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
            var secondCountLaunch = harness.Rust.Launches[^1];
            var sweepIndex = secondCountLaunch.ArgumentList.IndexOf("--sweep-file");
            Assert.True(sweepIndex >= 0, "second named count must pass --sweep-file");
            var sweepPath = secondCountLaunch.ArgumentList[sweepIndex + 1];
            Assert.True(File.Exists(sweepPath), "second named count must leave its sweep file on disk");

            var armed2 = ReadArmedSweep(harness.Service, "named:riot:valorant");
            Assert.NotNull(armed2);
            Assert.False(ReferenceEquals(armed1, armed2), "second count must register a distinct armed entry");

            await InvokeDisarmSavedSweepAsync(harness.Service, "named:riot:valorant", armed1);

            Assert.True(
                File.Exists(sweepPath),
                "stale watch callback for an earlier named count must not delete the newer count's sweep file");
            Assert.Same(armed2, ReadArmedSweep(harness.Service, "named:riot:valorant"));

            await harness.Service.RemoveNamedGameFromCacheAsync("riot", "Valorant", "valorant");
            var removalLaunch = harness.Rust.Launches[^1];
            var removalSweepIndex = removalLaunch.ArgumentList.IndexOf("--sweep-file");
            Assert.True(removalSweepIndex >= 0, "named removal must still reuse the newer count's sweep file");
            Assert.Equal(sweepPath, removalLaunch.ArgumentList[removalSweepIndex + 1]);
            Assert.False(File.Exists(sweepPath), "named removal must delete the sweep file in finally");
        }

        // Service count: same stale-watch interleaving for a service removal.
        await using (var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(reportingTracker: true))
        {
            ConfigureCountAndRemovalStandIn(harness);

            await harness.Service.CountServiceCacheFilesAsync(
                "riot", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
            var armed1 = ReadArmedSweep(harness.Service, "service:riot");
            Assert.NotNull(armed1);

            await harness.Service.CountServiceCacheFilesAsync(
                "riot", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
            var secondCountLaunch = harness.Rust.Launches[^1];
            var sweepIndex = secondCountLaunch.ArgumentList.IndexOf("--sweep-file");
            Assert.True(sweepIndex >= 0, "second service count must pass --sweep-file");
            var sweepPath = secondCountLaunch.ArgumentList[sweepIndex + 1];
            Assert.True(File.Exists(sweepPath), "second service count must leave its sweep file on disk");

            var armed2 = ReadArmedSweep(harness.Service, "service:riot");
            Assert.NotNull(armed2);
            Assert.False(ReferenceEquals(armed1, armed2), "second service count must register a distinct armed entry");

            await InvokeDisarmSavedSweepAsync(harness.Service, "service:riot", armed1);

            Assert.True(
                File.Exists(sweepPath),
                "stale watch callback for an earlier service count must not delete the newer count's sweep file");
            Assert.Same(armed2, ReadArmedSweep(harness.Service, "service:riot"));

            await harness.Service.RemoveServiceFromCacheAsync("riot");
            var removalLaunch = harness.Rust.Launches[^1];
            var removalSweepIndex = removalLaunch.ArgumentList.IndexOf("--sweep-file");
            Assert.True(removalSweepIndex >= 0, "service removal must still reuse the newer count's sweep file");
            Assert.Equal(sweepPath, removalLaunch.ArgumentList[removalSweepIndex + 1]);
            Assert.False(File.Exists(sweepPath), "service removal must delete the sweep file in finally");
        }
    }

    [Fact]
    public async Task MatchingWatchAndUnconditionalDisarm_StillDeleteSavedSweepFileAsync()
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(reportingTracker: true);
        ConfigureCountAndRemovalStandIn(harness);

        await harness.Service.CountNamedGameCacheFilesAsync(
            "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
        var countLaunch = harness.Rust.Launches[^1];
        var sweepPath = countLaunch.ArgumentList[countLaunch.ArgumentList.IndexOf("--sweep-file") + 1];
        var armed = ReadArmedSweep(harness.Service, "named:riot:valorant");
        Assert.NotNull(armed);
        Assert.True(File.Exists(sweepPath));

        // Current watch firing (expected matches armed): must disarm and delete the file.
        await InvokeDisarmSavedSweepAsync(harness.Service, "named:riot:valorant", armed);
        Assert.False(harness.HasArmedSweep("named:riot:valorant"));
        Assert.False(File.Exists(sweepPath));

        // Unconditional disarm (expected == null) when _armedSweeps is already empty must still
        // clean up a late file written after the watch ran.
        await File.WriteAllTextAsync(sweepPath, "{\"files\":[]}");
        await InvokeDisarmSavedSweepAsync(harness.Service, "named:riot:valorant", expected: null);
        Assert.False(File.Exists(sweepPath));
    }

    internal static void ConfigureCountAndRemovalStandIn(CacheFileCountBackgroundTests.CountRunHarness harness)
    {
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            if (launch.ArgumentList.Contains("--count-only"))
            {
                var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
                if (sweepIndex >= 0)
                {
                    File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                }
                CacheFileCountBackgroundTests.WriteCountOutput(launch, 2);
            }
            else
            {
                CacheFileCountBackgroundTests.WriteRemovalOutput(launch, 2);
            }

            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
    }

    internal static object? ReadArmedSweep(CacheManagementService service, string sweepKey)
    {
        var armedSweeps = (IDictionary)CacheScanGateHarness.GetField(service, "_armedSweeps")!;
        return armedSweeps.Contains(sweepKey) ? armedSweeps[sweepKey] : null;
    }

    private static Task InvokeDisarmSavedSweepAsync(CacheManagementService service, string sweepKey, object? expected) =>
        (Task)DisarmSavedSweepMethod.Invoke(service, [sweepKey, expected])!;
}
