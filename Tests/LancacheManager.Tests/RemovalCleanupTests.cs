using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that every removal gives the cache lock back even when its cleanup cannot reach the
/// operations folder.
/// </summary>
public sealed class RemovalCleanupTests
{
    /// <summary>Every removal entry point that takes the cache lock, keyed by its method name.</summary>
    private static readonly Dictionary<string, Func<CacheFileCountBackgroundTests.CountRunHarness, Task>> Removals = new()
    {
        [nameof(CacheManagementService.RemoveServiceFromCacheAsync)] =
            harness => RemovalRepairHarness.RemoveServiceTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "riot"),
        [nameof(CacheManagementService.RemoveNamedGameFromCacheAsync)] =
            harness => RemovalRepairHarness.RemoveNamedGameTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "riot", "Valorant", "valorant"),
        [nameof(CacheManagementService.RemoveGameFromCacheAsync)] =
            harness => RemovalRepairHarness.RemoveSteamGameTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, 570),
        [nameof(CacheManagementService.RemoveEpicGameFromCacheAsync)] =
            harness => RemovalRepairHarness.RemoveEpicGameTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "Fortnite", "fn-app")
    };

    [Fact]
    public async Task EveryRemoval_GivesTheCacheLockBackWhenItsCleanupCannotReachTheOperationsFolderAsync()
    {
        var found = typeof(CacheManagementService)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => method.Name.StartsWith("Remove", StringComparison.Ordinal)
                && method.Name.EndsWith("FromCacheAsync", StringComparison.Ordinal))
            .Select(method => method.Name)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(found);
        Assert.Equal(Removals.Keys.Order(StringComparer.Ordinal).ToList(), found);

        var held = new List<string>();
        foreach (var (name, removeAsync) in Removals)
        {
            if (!await LaterCountRunsAfterFailedCleanupAsync(removeAsync))
            {
                held.Add(name);
            }
        }

        Assert.True(
            held.Count == 0,
            "A removal whose cleanup could not reach the operations folder kept the cache lock, so a count started " +
            "afterwards never ran and every later count and removal waits until a restart: " + string.Join(", ", held));
    }

    private static async Task<bool> LaterCountRunsAfterFailedCleanupAsync(
        Func<CacheFileCountBackgroundTests.CountRunHarness, Task> removeAsync)
    {
        await using var harness = await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();
        await using (var db = await harness.Contexts.CreateDbContextAsync())
        {
            db.LogEntries.AddRange(
                new LancacheManager.Models.LogEntryRecord
                {
                    Service = "riot",
                    Url = "/channels/public/riot.bundle",
                    ClientIp = "10.0.0.1",
                    Timestamp = DateTime.UtcNow
                },
                new LancacheManager.Models.LogEntryRecord
                {
                    Service = "blizzard",
                    Url = "/tpr/blizzard/data",
                    ClientIp = "10.0.0.1",
                    Timestamp = DateTime.UtcNow
                });
            await db.SaveChangesAsync();
        }
        var operations = harness.Paths.GetOperationsDirectory();
        harness.Rust.OnLaunch = (_, _, _) =>
        {
            // The operations folder is deleted while the removal runs and a file takes its name, so
            // every later attempt to create it again fails.
            Directory.Delete(operations, recursive: true);
            File.WriteAllText(operations, string.Empty);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };
        await Record.ExceptionAsync(() => removeAsync(harness).WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit));

        File.Delete(operations);
        Directory.CreateDirectory(operations);
        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            CacheFileCountBackgroundTests.WriteCountOutput(launch, 2);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        using var stopCount = new CancellationTokenSource();
        var laterCount = harness.Service.CountServiceCacheFilesAsync(
            "blizzard", Guid.NewGuid(), (_, _) => Task.CompletedTask, stopCount.Token);
        var ran = await Record.ExceptionAsync(() => laterCount.WaitAsync(CacheFileCountAliasAndWaiterTests.StepLimit)) is null;
        await stopCount.CancelAsync();
        await Record.ExceptionAsync(() => laterCount);
        return ran;
    }
}
