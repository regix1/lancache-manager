using LancacheManager.Configuration;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// A Riot run asks the daemon for bundles in pieces of the cache's slice size only when every datasource is a
/// standard LANCache, whose cache slices Riot files. A bare-metal cache keeps them whole, so its runs get whole bundles.
/// </summary>
public sealed class RiotPieceSizeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-riot-piece-size-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(DatasourceSchemeOverrideValues.Monolithic, null, 1_048_576L)]
    [InlineData(DatasourceSchemeOverrideValues.Monolithic, 8_388_608L, 8_388_608L)]
    [InlineData(DatasourceSchemeOverrideValues.BareMetal, null, null)]
    public async Task ARiotStartSendsTheSliceSizeOnlyWhenEveryCacheSlicesRiotFilesAsync(string scheme, long? sliceSize,
        long? expected)
    {
        await using var fixture = await RunFixture.CreateAsync();
        var datasources = CacheScanGateHarness.DatasourceServiceWith(("alpha",
            Directory.CreateDirectory(Path.Combine(_root, "cache")).FullName,
            Directory.CreateDirectory(Path.Combine(_root, "logs")).FullName, true, scheme));
        using var services = new ServiceCollection()
            .AddSingleton(new DatasourceCapabilityService(datasources))
            .BuildServiceProvider();
        var riot = PrefillRunTests.NewDaemon(fixture, PrefillPlatform.Riot, services);
        var state = CreateStateService(Path.Combine(_root, "state"));
        state.SetCacheSliceSizeBytes(sliceSize);
        PrefillRunTests.SetField(riot, "_stateService", state);
        var (session, client) = PrefillRunTests.AddSession<RunClient>(riot, []);

        // A picked limit, because Auto counts the runs of every daemon the provider holds, and it holds none.
        var started = await riot.PrefillAsync(session.Id, appIds: ["teamfighttactics"], maxConcurrency: 4,
            notificationMode: "silent");

        Assert.Equal(expected, client.Pages[started.RunId!.Value].Options.PieceBytes);
    }
}
