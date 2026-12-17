using LancacheManager.Infrastructure.Utilities;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

public sealed class CacheManagementServiceCacheFileCountCancelTests
{
    [Fact]
    public async Task RunCacheFileCountAsync_StopsReadingOutputJsonWhenCanceledAfterChildExitsAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync();
        using CancellationTokenSource cts = new();
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            WriteCountOutput(launch, 6);
            cts.Cancel();
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Service.CountNamedGameCacheFilesAsync(
                "riot",
                "Valorant",
                "valorant",
                Guid.NewGuid(),
                (_, _) => Task.CompletedTask,
                cts.Token));
    }
}
