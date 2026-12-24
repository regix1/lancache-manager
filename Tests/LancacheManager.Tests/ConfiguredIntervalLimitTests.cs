using System.Globalization;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two schedules take their default interval from the settings file. The app must start with any whole number there.
/// </summary>
public sealed class ConfiguredIntervalLimitTests
{
    [Theory]
    [InlineData("CacheSizeScan:IntervalHours", 300_000_000, 8760d)]
    [InlineData("CacheSizeScan:IntervalHours", 70_000_000, 8760d)]
    [InlineData("CacheSizeScan:IntervalHours", 1500, 1500d)]
    [InlineData("CacheSizeScan:IntervalHours", -300_000_000, -1d)]
    [InlineData("NginxLogRotation:ScheduleHours", 300_000_000, 8760d)]
    [InlineData("NginxLogRotation:ScheduleHours", 70_000_000, 8760d)]
    [InlineData("NginxLogRotation:ScheduleHours", 1500, 1500d)]
    [InlineData("NginxLogRotation:ScheduleHours", -300_000_000, -1d)]
    public void AConfiguredInterval_StaysWithinTheLimit(string setting, int configuredHours, double expectedHours)
    {
        string root = Path.Combine(Path.GetTempPath(), "configured-interval-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [setting] = configuredHours.ToString(CultureInfo.InvariantCulture)
                })
                .Build();
            IStateService state = StateTestMethods.CreateStateService(root);
            IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;

            ScheduledBackgroundService? service = null;
            Exception? failure = Record.Exception(() => service = setting.StartsWith("CacheSizeScan", StringComparison.Ordinal)
                ? new CacheSizeScanScheduledService(
                    cacheService: null!,
                    paths,
                    operationQueue: null!,
                    state,
                    rustProcessHelper: null!,
                    NullLogger<CacheSizeScanScheduledService>.Instance,
                    configuration)
                : new NginxLogRotationHostedService(
                    rotationService: null!,
                    configuration,
                    NullLogger<NginxLogRotationHostedService>.Instance,
                    paths,
                    state,
                    notifications: null!,
                    operationTracker: null!,
                    operationStateService: null!));

            Assert.Null(failure);
            using ScheduledBackgroundService started = service!;
            Assert.Equal(TimeSpan.FromHours(expectedHours), started.EffectiveInterval);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
