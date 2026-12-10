using LancacheManager.Controllers;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// A removal that the datasource preflight refuses deletes no file, so it leaves the Cache Size figure
/// and the cache generation as they were, on every removal route.
/// </summary>
public sealed class RefusedRemovalCacheSizeMarkTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ARemovalRefusedByTheDatasourcePreflightLeavesTheCacheSizeFigureAndGenerationAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(false, "alpha", "beta");
        // Fast mode sends the service route down the logged path without seeding log rows.
        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Fast);
        // Beta's log folder is gone, so every removal plan skips beta and refuses before a delete.
        Directory.Delete(harness.Datasources.GetDatasources().Single(source => source.Name == "beta").LogPath, recursive: true);
        var games = new GamesController(
            harness.Detection,
            gameDetectionService: null!,
            harness.Service,
            harness.Notifications,
            NullLogger<GamesController>.Instance,
            harness.Paths,
            harness.Tracker,
            harness.Queue,
            harness.Capability,
            harness.Gate,
            new ServiceCollection().BuildServiceProvider());
        var routes = new List<(string Route, Func<Task<IActionResult>> Start)>
        {
            ("service removal", () => harness.Controller.ClearServiceCacheAsync(
                "riot", CancellationToken.None, CacheRemovalScope.CacheFiles)),
            ("Steam game removal", () => games.RemoveGameFromCacheAsync(
                570, CancellationToken.None, CacheRemovalScope.CacheFiles)),
            ("Epic game removal", () => games.RemoveEpicGameFromCacheAsync(
                "Fortnite", CancellationToken.None, CacheRemovalScope.CacheFiles, epicAppId: "fn")),
            ("named game removal", () => games.RemoveNamedGameFromCacheAsync(
                "riot", "Valorant", CancellationToken.None, CacheRemovalScope.CacheFiles, gameKey: "valorant"))
        };
        Assert.NotEmpty(routes);

        var wrong = new List<string>();
        foreach (var (route, start) in routes)
        {
            var generation = harness.StateService.GetCacheGeneration();
            var outdatedBefore = harness.Notifications.Events.Count(item => item.EventName == SignalREvents.CacheSizeOutdated);
            var launchesBefore = harness.Rust.Launches.Count;

            await start();
            if (!SpinWait.SpinUntil(() => !harness.Tracker.GetActiveOperations().Any(), Bound))
            {
                wrong.Add($"{route}: the run did not end within {Bound.TotalSeconds} s");
                continue;
            }

            if (harness.Rust.Launches.Count > launchesBefore)
                wrong.Add($"{route}: the preflight did not refuse (a remover was launched), so this case proves nothing");
            else if (harness.StateService.GetCacheGeneration() != generation
                     || harness.Notifications.Events.Count(item => item.EventName == SignalREvents.CacheSizeOutdated) != outdatedBefore)
                wrong.Add($"{route}: refused before any delete, yet it changed the cache generation and marked the Cache Size figure outdated");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
