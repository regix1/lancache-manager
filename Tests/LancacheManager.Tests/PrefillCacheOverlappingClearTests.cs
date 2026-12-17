using System.Data.Common;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// "Clear all cached" can be sent again while an earlier clear is still on the server: from a
/// reopened game picker, or from another admin's browser. Whichever clear deletes a row first, the
/// other finds it already gone. Neither clear may fail for that, because the person who sent it then
/// reads "Failed to clear the prefill cache" for a cache that was cleared.
/// </summary>
public class PrefillCacheOverlappingClearTests
{
    /// <summary>The clear running on this flow; its first delete waits until the test releases it.</summary>
    private static readonly AsyncLocal<HeldDelete?> _held = new();

    /// <summary>Every order of the two clears' starts and commits, each clear started before it commits.</summary>
    private static readonly (string Clear, bool Commit)[][] _orders =
    [
        [("first", false), ("first", true), ("second", false), ("second", true)],
        [("first", false), ("second", false), ("first", true), ("second", true)],
        [("first", false), ("second", false), ("second", true), ("first", true)],
        [("second", false), ("first", false), ("first", true), ("second", true)],
        [("second", false), ("first", false), ("second", true), ("first", true)],
        [("second", false), ("second", true), ("first", false), ("first", true)]
    ];

    private sealed record HeldDelete(TaskCompletionSource Reached, TaskCompletionSource Release);

    [Theory]
    [InlineData("a second clear all")]
    [InlineData("a clear of one game")]
    public async Task AClearOverlappingAClearAll_NeitherFailsAndTheCacheEndsEmptyAsync(string second)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        var gate = new CleanupCommandGate { ReaderStarting = HoldFirstDeleteAsync, NonQueryStarting = HoldFirstDeleteAsync };
        DbContextOptions<AppDbContext> gatedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(gate)
            .Options;
        var service = new PrefillCacheService(new TestDbContextFactory(gatedOptions), NullLogger<PrefillCacheService>.Instance);
        var wrong = new List<string>();

        foreach ((string Clear, bool Commit)[] order in _orders)
        {
            string steps = string.Join(" -> ", order.Select(step => $"{(step.Commit ? "commit" : "start")} {step.Clear}"));
            await SeedCacheAsync(database);
            var clears = new Dictionary<string, (HeldDelete Held, Func<Task> Send)>
            {
                ["first"] = (NewHeldDelete(), () => service.ClearAllCacheAsync(PrefillPlatform.Steam)),
                ["second"] = (NewHeldDelete(), second == "a second clear all"
                    ? () => service.ClearAllCacheAsync(PrefillPlatform.Steam)
                    : () => service.ClearAppCacheAsync(PrefillPlatform.Steam, "10"))
            };
            var running = new Dictionary<string, Task>();

            foreach ((string clear, bool commit) in order)
            {
                (HeldDelete held, Func<Task> send) = clears[clear];
                if (!commit)
                {
                    running[clear] = Task.Run(() =>
                    {
                        _held.Value = held;
                        return send();
                    });
                    // The clear has read its rows and waits at its first delete, or ended with nothing to delete.
                    await Task.WhenAny(held.Reached.Task, running[clear]);
                }
                else
                {
                    held.Release.TrySetResult();
                    Exception? failure = await Record.ExceptionAsync(() => running[clear]);
                    if (failure is not null)
                    {
                        wrong.Add($"{steps}: the {clear} clear failed with {failure.GetType().Name}: {failure.Message}");
                    }
                }
            }

            await using AppDbContext check = database.Factory.CreateDbContext();
            int appsLeft = await check.PrefillCachedApps.CountAsync(app => app.Platform == PrefillPlatform.Steam);
            int depotsLeft = await check.PrefillCachedDepots.CountAsync();
            if (appsLeft + depotsLeft > 0)
            {
                wrong.Add($"{steps}: {appsLeft} cached games and {depotsLeft} cached depots are left after the clear all");
            }
        }

        Assert.True(wrong.Count == 0, $"{second} beside a clear all: " + string.Join("; ", wrong));
    }

    private static HeldDelete NewHeldDelete() => new(
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private static async Task HoldFirstDeleteAsync(DbCommand command, CancellationToken cancellationToken)
    {
        HeldDelete? held = _held.Value;
        if (held is null
            || held.Reached.Task.IsCompleted
            || !command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        held.Reached.TrySetResult();
        // TaskCompletionSource.Task takes no token
        await held.Release.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Two cached Steam games, each with one cached depot, and nothing a failed clear of the last order left.</summary>
    private static async Task SeedCacheAsync(TestDatabase database)
    {
        await using AppDbContext context = database.Factory.CreateDbContext();
        await context.PrefillCachedApps.ExecuteDeleteAsync();
        await context.PrefillCachedDepots.ExecuteDeleteAsync();
        foreach (long appId in new long[] { 10, 20 })
        {
            context.PrefillCachedApps.Add(new PrefillCachedApp
            {
                Platform = PrefillPlatform.Steam,
                AppId = appId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                CacheRevision = PrefillCacheService.SteamCacheReceipt,
                CachedAtUtc = DateTime.UtcNow
            });
            context.PrefillCachedDepots.Add(new PrefillCachedDepot
            {
                AppId = appId,
                DepotId = appId + 1,
                ManifestId = (ulong)appId * 100,
                CachedAtUtc = DateTime.UtcNow
            });
        }

        await context.SaveChangesAsync();
    }
}
