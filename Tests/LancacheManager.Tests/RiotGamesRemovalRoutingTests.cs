using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A cache-domains list can name Riot <c>riotgames</c>; a game of that service is removed by the
/// Riot remover, the same as a <c>riot</c> game.
/// </summary>
public sealed class RiotGamesRemovalRoutingTests
{
    [Theory]
    [InlineData("riot")]
    [InlineData("riotgames")]
    [InlineData("RiotGames")]
    public void RiotGameRoutesToTheRiotRemover(string service)
    {
        var path = new AuthCredentialFormatTests.TempDirPathResolver("/base").GetRustNamedGameRemoverPath(service);

        Assert.Equal("cache_riot_remove", Path.GetFileName(path));
    }

    [Theory]
    [InlineData("riot")]
    [InlineData("riotgames")]
    public void RiotGameRemovalRepairWaitsForTheRiotRemover(string service)
    {
        var repair = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameRemoval,
            Name = "Cache removal",
            StartedAt = DateTime.UtcNow,
            Target = new CacheRepairTarget { GameName = "League of Legends", Service = service }
        };

        Assert.Equal(
            ["cache_riot_remove", "cache_purge_log_entries", "cache_eviction_scan"],
            OperationStateService.ProcessNames(repair));
    }
}
