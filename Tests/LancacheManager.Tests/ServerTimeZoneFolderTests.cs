using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Scheduling;
using Microsoft.Extensions.Configuration;

namespace LancacheManager.Tests;

/// <summary>
/// A TZ value that names a zoneinfo directory such as "Europe" fails on Linux with SecurityException
/// instead of being treated as an unknown zone and falling back to the machine's own zone.
/// </summary>
public sealed class ServerTimeZoneFolderTests
{
    [Fact]
    public void ZoneFolderName_FallsBackToMachineZoneWithoutThrowing()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        IConfiguration configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TZ"] = "Europe" })
            .Build();
        IConfiguration unconfigured = new ConfigurationBuilder().Build();

        string? reported = null;
        Exception? thrown = Record.Exception(() => reported = ServerTimeZone.IanaId(configured));

        Assert.Null(thrown);
        Assert.NotEqual("Europe", reported);
        Assert.Equal(ServerTimeZone.IanaId(unconfigured), reported);
        Assert.NotNull(ScheduleTiming.ResolveTimeZone(reported!));
        Assert.Null(ScheduleTiming.ResolveTimeZone("Europe"));
    }
}
