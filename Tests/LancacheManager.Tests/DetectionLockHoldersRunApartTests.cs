using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

/// <summary>
/// The eviction-removal tests in CacheScanDetectionPhaseTests bound their waits at 5 seconds, and the removal they
/// wait on takes the process-wide GameCacheDetectionDataService.DetectionRowWriteLock. With that lock held for 6
/// seconds those waits time out, while they pass when it is free. A test class that holds the lock itself must
/// therefore never run at the same time: either both sit in one collection, or one of the two collections runs
/// with parallelization disabled.
/// </summary>
public sealed class DetectionLockHoldersRunApartTests
{
    [Fact]
    public void TheScanPhaseTestsNeverRunBesideATestThatHoldsTheDetectionRowLock()
    {
        var testsDir = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Tests", "LancacheManager.Tests");
        var assembly = typeof(CacheScanDetectionPhaseTests).Assembly;
        var takesLock = nameof(GameCacheDetectionDataService.DetectionRowWriteLock) + ".WaitAsync(";
        var holders = Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.TopDirectoryOnly)
            .Where(path => File.ReadAllText(path).Contains(takesLock, StringComparison.Ordinal))
            .Select(path => Path.GetFileNameWithoutExtension(path).Split('.')[0])
            .Distinct(StringComparer.Ordinal)
            .Select(name => assembly.GetType("LancacheManager.Tests." + name)
                ?? throw new InvalidOperationException($"{name}.cs holds the detection-row lock but declares no class of that name"))
            .Where(type => type != typeof(CacheScanDetectionPhaseTests))
            .ToList();
        Assert.True(holders.Count > 0, "no test class holds the detection-row lock, so the test proves nothing");
        // These classes never take the lock in their own file: each pauses a product call while that call holds
        // it, so the file search above cannot find them.
        holders.AddRange(
        [
            typeof(NamedRemovalBesideEvictedRecoveryTests),
            typeof(GameDetectionDuplicateRowTests),
            typeof(NoLogServiceRemovalCommitWindowTests),
            typeof(PrefillCacheOverlappingClearTests),
            typeof(DiskSummaryRefreshBesideScanSaveTests),
            typeof(UnmappedSaveConcurrentEmptyRefreshTests)
        ]);

        var nonParallel = NonParallelCollections();
        var waiterCollection = CollectionOf(typeof(CacheScanDetectionPhaseTests));

        var beside = holders
            .Where(holder =>
            {
                var holderCollection = CollectionOf(holder);
                var shared = waiterCollection is not null && waiterCollection == holderCollection;
                var eitherAlone = (waiterCollection is not null && nonParallel.Contains(waiterCollection))
                    || (holderCollection is not null && nonParallel.Contains(holderCollection));
                return !shared && !eitherAlone;
            })
            .Select(holder => $"{holder.Name} ({CollectionOf(holder) ?? "no collection"})")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(
            beside.Count == 0,
            $"CacheScanDetectionPhaseTests ({waiterCollection ?? "no collection"}) runs at the same time as test classes that hold the detection-row lock for seconds, "
            + "so its 5-second eviction-removal waits time out at random in the full suite: " + string.Join(", ", beside));
    }

    /// <summary>The collections whose definition disables parallelization, which run alone after every parallel one.</summary>
    internal static HashSet<string> NonParallelCollections()
        => typeof(DetectionLockHoldersRunApartTests).Assembly.GetTypes()
            .SelectMany(type => type.GetCustomAttributesData())
            .Where(attribute => attribute.AttributeType == typeof(CollectionDefinitionAttribute)
                && attribute.NamedArguments.Any(argument => argument.MemberName == nameof(CollectionDefinitionAttribute.DisableParallelization)
                    && argument.TypedValue.Value is true))
            .Select(attribute => (string)attribute.ConstructorArguments[0].Value!)
            .ToHashSet(StringComparer.Ordinal);

    private static string? CollectionOf(Type type)
        => type.GetCustomAttributesData()
            .Where(attribute => attribute.AttributeType == typeof(CollectionAttribute))
            .Select(attribute => attribute.ConstructorArguments[0].Value as string)
            .FirstOrDefault();
}
