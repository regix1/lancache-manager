using System.Globalization;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A service removal that falls back to parsing stderr must read the decimal byte count with the
/// invariant culture so a comma-decimal server locale does not multiply freed gigabytes by 100.
/// </summary>
public sealed class ServiceRemovalFreedBytesTests
{
    [Fact]
    public async Task StderrFreedBytesParseWithInvariantCultureUnderGermanLocaleAsync()
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            await using CacheFileCountBackgroundTests.CountRunHarness harness =
                await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync(reportingTracker: false);
            harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
            await NoLogServiceRemovalTests.SeedServiceDetectionAndPrefillAsync(harness.Contexts, "origin");
            harness.Rust.OnLaunch = (_, _, _) => Task.FromResult(new ProcessExecutionResult
            {
                ExitCode = 0,
                Error = "Bytes freed: 1.23 GB"
            });

            CacheManagementService.ServiceCacheRemovalReport report = await RemovalRepairHarness.RemoveServiceTrackedAsync(
                harness.Service,
                harness.Tracker,
                harness.Notifications,
                "origin");

            Assert.Equal(1_320_702_443UL, report.TotalBytesFreed);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }
}
