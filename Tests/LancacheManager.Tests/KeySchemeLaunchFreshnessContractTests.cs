namespace LancacheManager.Tests;

public sealed class KeySchemeLaunchFreshnessContractTests
{
    [Fact]
    public void SharedRemovalRunnerBuildsArgumentsAfterExecutionTimeRevalidation()
    {
        var source = ReadSource("Cache/CacheManagementService.cs");
        var runner = source.IndexOf("private async Task<TReport> RunRustRemovalProcessAsync", StringComparison.Ordinal);
        var revalidation = source.IndexOf("_capabilityService.CheckAllCanMapLogicalObjects()", runner, StringComparison.Ordinal);
        var factoryInvocation = source.IndexOf("var startInfo = createStartInfo()", revalidation, StringComparison.Ordinal);
        var launch = source.IndexOf("ExecuteTrackedProcessWithProgressEventsAsync", factoryInvocation, StringComparison.Ordinal);

        Assert.True(runner >= 0, "shared removal runner is missing");
        Assert.True(revalidation > runner, "shared removal runner must revalidate capabilities");
        Assert.True(factoryInvocation > revalidation, "process arguments must be built after revalidation");
        Assert.True(launch > factoryInvocation, "freshly built process arguments must be used for launch");
    }

    [Theory]
    // The Steam/Epic/named game flavors share one per-datasource loop (GameRemovalCore), and all
    // three remover launch lists (game removal, service removal, cache file count) build their
    // prefix through RemoverArguments(datasource) inside the deferred ProcessStartInfo factory.
    [InlineData("Cache/CacheManagementService.GameRemovalCore.cs")]
    [InlineData("Cache/CacheManagementService.ServiceRemoval.cs")]
    [InlineData("Cache/CacheManagementService.CacheFileCount.cs")]
    public void RemovalFlavorsResolveKeySchemeInsideDeferredLaunchFactory(string fileName)
    {
        var source = ReadSource(fileName);
        var runnerCall = source.IndexOf("RunRustRemovalProcessAsync", StringComparison.Ordinal);
        var factory = source.IndexOf("() =>", runnerCall, StringComparison.Ordinal);
        var prefix = source.IndexOf("RemoverArguments(datasource, ", factory, StringComparison.Ordinal);

        Assert.True(runnerCall >= 0, $"{fileName} does not use the shared removal runner");
        Assert.True(factory > runnerCall, $"{fileName} must pass a deferred ProcessStartInfo factory");
        Assert.True(prefix > factory, $"{fileName} must build RemoverArguments inside the deferred factory");

        var helperSource = ReadSource("Cache/CacheManagementService.CacheFileCount.cs");
        var helper = helperSource.IndexOf("RemoverArguments(ResolvedDatasource datasource, CacheRemovalMode mode)", StringComparison.Ordinal);
        var scheme = helperSource.IndexOf("_capabilityService.GetKeySchemeWireValue(datasource)", helper, StringComparison.Ordinal);
        Assert.True(helper >= 0, "RemoverArguments helper is missing");
        Assert.True(scheme > helper, "RemoverArguments must resolve --key-scheme when invoked");
    }

    [Fact]
    public void CorruptionDetectionResolvesSchemeAfterAwaitedStartingNotification()
    {
        var source = ReadSource("Corruption/CorruptionDetectionService.cs");
        var reportMethod = source.IndexOf("private async Task<DatasourceCorruptionReport> GetReportForDatasourceAsync", StringComparison.Ordinal);
        var startingNotification = source.IndexOf("await ReportProgressAsync", reportMethod, StringComparison.Ordinal);
        var scheme = source.IndexOf("_capabilityService.GetKeySchemeWireValue(datasource)", startingNotification, StringComparison.Ordinal);
        var startInfo = source.IndexOf("var startInfo = detectionMethod switch", scheme, StringComparison.Ordinal);
        var launch = source.IndexOf("ExecuteTrackedProcessWithProgressAsync", startInfo, StringComparison.Ordinal);

        Assert.True(reportMethod >= 0, "corruption datasource launch method is missing");
        Assert.True(startingNotification > reportMethod, "corruption detection must emit its starting notification");
        Assert.True(scheme > startingNotification, "scheme must be resolved after the awaited notification");
        Assert.True(startInfo > scheme, "corruption ProcessStartInfo must use the fresh scheme");
        Assert.True(launch > startInfo, "corruption process must launch from the fresh ProcessStartInfo");
    }

    [Fact]
    public void GameDetectionResolvesSchemeWithoutAwaitBeforeLaunch()
    {
        var source = ReadSource("Detection/GameCacheDetectionService.cs");
        var datasourceLoop = source.IndexOf("foreach (var datasource in datasources)", StringComparison.Ordinal);
        var scheme = source.IndexOf("var keyScheme = _capabilityService.GetKeySchemeWireValue(datasource)", datasourceLoop, StringComparison.Ordinal);
        var startInfo = source.IndexOf("var startInfo = _rustProcessHelper.CreateProcessStartInfo", scheme, StringComparison.Ordinal);
        var launchStatement = source.IndexOf("var result = await _rustProcessHelper.ExecuteTrackedProcessWithProgressEventsAsync", startInfo, StringComparison.Ordinal);

        Assert.True(datasourceLoop >= 0, "game detection datasource loop is missing");
        Assert.True(scheme > datasourceLoop, "game detection must resolve each datasource's current scheme");
        Assert.True(startInfo > scheme, "game detection ProcessStartInfo must use the fresh scheme");
        Assert.True(launchStatement > startInfo, "game detection process launch is missing");
        Assert.DoesNotContain("await ", source[scheme..launchStatement], StringComparison.Ordinal);
    }

    [Fact]
    public void EvictionScanResolvesSchemeAfterItsRepairWait()
    {
        var source = ReadSource("Cache/CacheReconciliationService.cs");
        var scan = source.IndexOf("private async Task<EvictionScanRunOutcome> ReconcileCacheFilesAsync", StringComparison.Ordinal);
        var wait = source.IndexOf("datasource: null", scan, StringComparison.Ordinal);
        var scheme = source.IndexOf("keyScheme = _capabilityService.GetKeySchemeWireValue(ds)", scan, StringComparison.Ordinal);
        int authorize = source.IndexOf("await repairOwner.StartWorkAsync(operationId, source.Datasource, cancellationToken);", scan, StringComparison.Ordinal);
        var launch = source.IndexOf("_rustProcessHelper.RunEvictionScanAsync(", scan, StringComparison.Ordinal);

        Assert.True(scan >= 0, "eviction scan runner is missing");
        Assert.True(wait > scan, "eviction scan must wait for blocking repairs");
        Assert.True(scheme > wait, "the scan's key scheme must be read after the repair wait");
        Assert.True(authorize > scheme, "each source is marked launched only after the scan's scheme is read");
        Assert.True(launch > authorize, "the scan must launch with the freshly read scheme");
    }

    private static string ReadSource(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "lancache-manager.sln")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found");
        return File.ReadAllText(Path.Combine(root, "Api", "LancacheManager", "Core", "Services", fileName));
    }
}
