using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A cache-domains list can name Blizzard's service `blizzard-eu` or `battlenet`, and detection keeps that name on the
/// game. Removing such a game from its card sends the name as given, so the removal has to reach the Blizzard remover
/// with it, and a restart that finishes the removal has to wait for that remover, as for a game under `blizzard`.
/// </summary>
public sealed class BlizzardServiceRemovalPathsTests
{
    [Theory]
    [InlineData("blizzard-eu")]
    [InlineData("battlenet")]
    public void AGameUnderAnotherBlizzardServiceNameReachesTheBlizzardRemover(string service)
    {
        var paths = new CacheScanDetectionPhaseTests.TempDirPathResolver(
            Path.Combine(Path.GetTempPath(), "lm-blizzard-removal-paths-" + Guid.NewGuid().ToString("N")));
        var blizzardRemover = paths.GetRustNamedGameRemoverPath("blizzard");
        var removal = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameRemoval,
            Name = "Game Removal: World of Warcraft",
            StartedAt = DateTime.UtcNow,
            Target = new CacheRepairTarget { Service = service, GameName = "World of Warcraft", GameKey = "wow" }
        };

        string? remover = null;
        var launchRefusal = Record.Exception(() => remover = paths.GetRustNamedGameRemoverPath(service));
        IReadOnlyCollection<string> restartWaitsFor = [];
        var restartRefusal = Record.Exception(() => restartWaitsFor = OperationStateService.ProcessNames(removal));

        Assert.True(
            launchRefusal is null && remover == blizzardRemover,
            $"removing a '{service}' game launches {remover ?? launchRefusal?.Message}, not {blizzardRemover}");
        Assert.True(
            restartRefusal is null && restartWaitsFor.Contains("cache_blizzard_remove"),
            $"a restart finishing a '{service}' game removal waits for [{string.Join(", ", restartWaitsFor)}] "
            + $"{restartRefusal?.Message}, not cache_blizzard_remove");
    }
}
