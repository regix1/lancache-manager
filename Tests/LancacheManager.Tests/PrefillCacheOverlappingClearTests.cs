using System.Data.Common;
using System.Globalization;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// "Clear all cached" can be sent again while an earlier clear is still on the server: from a
/// reopened game picker, or from another admin's browser. Whichever clear deletes a row first, the
/// other finds it already gone. Neither clear may fail for that, because the person who sent it then
/// reads "Failed to clear the prefill cache" for a cache that was cleared.
/// </summary>
[Collection(nameof(DetectionRowLockCollection))]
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

    private sealed record HeldDelete(string Table, TaskCompletionSource Reached, TaskCompletionSource Release);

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
        // One service lets one clear in at a time. Each clear here has its own, so their statements overlap in the
        // database, whose isolation then decides alone.
        PrefillCacheService firstService = DepotOwnerLockTests.NewService(gatedOptions);
        PrefillCacheService secondService = DepotOwnerLockTests.NewService(gatedOptions);
        var wrong = new List<string>();

        foreach ((string Clear, bool Commit)[] order in _orders)
        {
            string steps = string.Join(" -> ", order.Select(step => $"{(step.Commit ? "commit" : "start")} {step.Clear}"));
            await SeedCacheAsync(database);
            var clears = new Dictionary<string, (HeldDelete Held, Func<Task> Send)>
            {
                ["first"] = (NewHeldDelete("\"PrefillCachedApps\""), () => firstService.ClearAllCacheAsync(PrefillPlatform.Steam)),
                ["second"] = (NewHeldDelete("\"PrefillCachedApps\""), second == "a second clear all"
                    ? () => secondService.ClearAllCacheAsync(PrefillPlatform.Steam)
                    : () => secondService.ClearAppCacheAsync(PrefillPlatform.Steam, "10"))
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

    [Fact]
    public async Task ClearAppCacheOverlappingRecordKeepsTablesConsistentAsync()
    {
        const long appId = 110;
        const long depotId = 1101;
        string appIdText = appId.ToString(CultureInfo.InvariantCulture);
        long appLockKey = PrefillCacheService.SteamAppLockKey(appId);

        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, appId, depotId, manifestId: 100);

        HeldDelete gateState = NewHeldDelete("\"PrefillCachedDepots\"");
        var gate = new CleanupCommandGate { NonQueryStarting = HoldFirstDeleteAsync };
        PrefillCacheService clearService = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, gate));
        PrefillCacheService recordService = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));

        Task clearTask = Task.Run(() =>
        {
            _held.Value = gateState;
            return clearService.ClearAppCacheAsync(PrefillPlatform.Steam, appIdText);
        });
        await gateState.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task recordTask = Task.Run(() => recordService.RecordSteamCacheAsync(
            appId, "App 110", 10, null, [DepotOwnerLockTests.Depot(depotId)]));
        await DepotOwnerLockTests.WaitForWaiterOrCompletionAsync(database, recordTask, appLockKey);

        gateState.Release.TrySetResult();
        await Task.WhenAll(clearTask, recordTask).WaitAsync(TimeSpan.FromSeconds(20));

        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, appId);
        Assert.Equal(hasApp, hasDepot);
    }

    [Fact]
    public async Task ClearAllCacheOverlappingNewAppRecordKeepsTablesConsistentAsync()
    {
        const long seededAppId = 210;
        const long seededDepotId = 2101;
        const long newAppId = 211;
        const long newDepotId = 2111;

        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, seededAppId, seededDepotId, manifestId: 1);

        HeldDelete gateState = NewHeldDelete("\"PrefillCachedDepots\"");
        var gate = new CleanupCommandGate { NonQueryStarting = HoldFirstDeleteAsync };
        PrefillCacheService clearService = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, gate));
        PrefillCacheService recordService = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));

        Task clearTask = Task.Run(() =>
        {
            _held.Value = gateState;
            return clearService.ClearAllCacheAsync(PrefillPlatform.Steam);
        });
        await gateState.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await recordService.RecordSteamCacheAsync(
            newAppId, "App 211", 10, null, [DepotOwnerLockTests.Depot(newDepotId)])
            .WaitAsync(TimeSpan.FromSeconds(10));

        gateState.Release.TrySetResult();
        await clearTask.WaitAsync(TimeSpan.FromSeconds(20));

        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, newAppId);
        Assert.Equal(hasApp, hasDepot);
    }

    [Fact]
    public async Task ClearAllCacheRetriesOnConflictWhenRecordUpdatesSharedDepotAsync()
    {
        const long seededAppId = 220;
        const long sharedDepotId = 2201;
        const long newAppId = 221;

        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, seededAppId, sharedDepotId, manifestId: 1);

        HeldDelete gateState = NewHeldDelete("\"PrefillCachedDepots\"");
        int depotDeleteAttempts = 0;
        var gate = new CleanupCommandGate
        {
            NonQueryStarting = (command, cancellationToken) =>
            {
                if (command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("\"PrefillCachedDepots\"", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref depotDeleteAttempts);
                }

                return HoldFirstDeleteAsync(command, cancellationToken);
            }
        };
        PrefillCacheService clearService = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, gate));
        PrefillCacheService recordService = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));

        Task clearTask = Task.Run(() =>
        {
            _held.Value = gateState;
            return clearService.ClearAllCacheAsync(PrefillPlatform.Steam);
        });
        await gateState.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await recordService.RecordSteamCacheAsync(
            newAppId, "App 221", 10, null, [DepotOwnerLockTests.Depot(sharedDepotId)])
            .WaitAsync(TimeSpan.FromSeconds(10));

        gateState.Release.TrySetResult();
        await clearTask.WaitAsync(TimeSpan.FromSeconds(20));

        await using AppDbContext verify = database.Factory.CreateDbContext();
        int appsLeft = await verify.PrefillCachedApps.CountAsync(app => app.Platform == PrefillPlatform.Steam);
        int depotsLeft = await verify.PrefillCachedDepots.CountAsync();
        Assert.Equal(appsLeft, depotsLeft);
        Assert.True(depotDeleteAttempts >= 2, $"expected retry after serialization conflict, saw {depotDeleteAttempts} depot delete attempt(s)");
    }

    [Fact]
    public async Task ClearAppCacheRollsBackWhenSecondDeleteFailsAsync()
    {
        const long appId = 310;
        const long depotId = 3101;
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, appId, depotId, manifestId: 1);
        await TestDatabase.RefuseDeletesAsync(database.Factory, "PrefillCachedDepots");
        PrefillCacheService service = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));

        await Assert.ThrowsAsync<PostgresException>(() =>
            service.ClearAppCacheAsync(PrefillPlatform.Steam, appId.ToString(CultureInfo.InvariantCulture)));

        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, appId);
        Assert.True(hasApp);
        Assert.True(hasDepot);
    }

    [Fact]
    public async Task ClearAllCacheRollsBackWhenSecondDeleteFailsAsync()
    {
        const long appId = 320;
        const long depotId = 3201;
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, appId, depotId, manifestId: 1);
        await TestDatabase.RefuseDeletesAsync(database.Factory, "PrefillCachedDepots");
        PrefillCacheService service = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));

        await Assert.ThrowsAsync<PostgresException>(() =>
            service.ClearAllCacheAsync(PrefillPlatform.Steam));

        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, appId);
        Assert.True(hasApp);
        Assert.True(hasDepot);
    }

    [Fact]
    public async Task SteamRemovalPrefillPairRollsBackWhenSecondDeleteFailsAsync()
    {
        const long appId = 330;
        const long depotId = 3301;
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, appId, depotId, manifestId: 1);
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            seed.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = appId,
                GameName = "Removed 330",
                Service = "steam",
                LastDetectedUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }
        await TestDatabase.RefuseDeletesAsync(database.Factory, "PrefillCachedApps");

        var contexts = new TestDbContextFactory(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));
        CacheManagementService service = CacheFileCountContractTests.NewServiceForCountState(contexts: contexts);
        MethodInfo deleteDetection = typeof(CacheManagementService)
            .GetMethod("DeleteSteamGameDetectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await Assert.ThrowsAsync<PostgresException>(() => (Task)deleteDetection.Invoke(service, [appId, null])!);

        await using AppDbContext verify = database.Factory.CreateDbContext();
        Assert.False(await verify.CachedGameDetections.AnyAsync(game => game.SteamAppId == appId));
        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, appId);
        Assert.True(hasDepot);
        Assert.True(hasApp);
    }

    [Fact]
    public async Task ClearAppCacheWhenAppKeyIsHeldThrowsConflictAndKeepsRowsAsync()
    {
        const long appId = 410;
        const long depotId = 4101;
        long appLockKey = PrefillCacheService.SteamAppLockKey(appId);

        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, appId, depotId, manifestId: 1);
        PrefillCacheService service = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));
        DepotOwnerLockTests.KeyHolder holder = await DepotOwnerLockTests.HoldKeyAsync(database, appLockKey);

        Task clearTask = Task.Run(() => service.ClearAppCacheAsync(PrefillPlatform.Steam, appId.ToString(CultureInfo.InvariantCulture)));
        bool ended = await DepotKeyWaitBoundTests.EndsWithinTheBoundAsync(clearTask, holder);
        Exception? failure = await Record.ExceptionAsync(() => clearTask);

        Assert.True(ended, "clearing an app whose lock key is held did not end within the wait bound");
        ConflictException conflict = Assert.IsType<ConflictException>(failure);
        Assert.Equal("errors.conflict.overlappingEntity", conflict.StageKey);
        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, appId);
        Assert.True(hasApp);
        Assert.True(hasDepot);
    }

    [Fact]
    public async Task SteamRemovalPrefillPairOverlappingRecordKeepsTablesConsistentAsync()
    {
        const long appId = 510;
        const long depotId = 5101;
        long appLockKey = PrefillCacheService.SteamAppLockKey(appId);

        await using TestDatabase database = await TestDatabase.CreateAsync();
        HeldDelete gateState = NewHeldDelete("\"PrefillCachedApps\"");
        var gate = new CleanupCommandGate { NonQueryStarting = HoldFirstDeleteAsync };
        var gatedContexts = new TestDbContextFactory(DepotOwnerLockTests.RetryOptions(database, gate));
        CacheManagementService removalService = CacheFileCountContractTests.NewServiceForCountState(contexts: gatedContexts);
        PrefillCacheService recordService = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));
        MethodInfo deleteDetection = typeof(CacheManagementService)
            .GetMethod("DeleteSteamGameDetectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        Task removalTask = Task.Run(() =>
        {
            _held.Value = gateState;
            return (Task)deleteDetection.Invoke(removalService, [appId, null])!;
        });
        await gateState.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task recordTask = Task.Run(() => recordService.RecordSteamCacheAsync(
            appId, "Removed 510", 10, null, [DepotOwnerLockTests.Depot(depotId)]));
        await DepotOwnerLockTests.WaitForWaiterOrCompletionAsync(database, recordTask, appLockKey);

        gateState.Release.TrySetResult();
        await Task.WhenAll(removalTask, recordTask).WaitAsync(TimeSpan.FromSeconds(20));

        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, appId);
        Assert.Equal(hasApp, hasDepot);
    }

    [Fact]
    public async Task DatabaseResetOverlappingRecordKeepsTablesConsistentAsync()
    {
        const long seededAppId = 610;
        const long seededDepotId = 6101;
        const long newAppId = 611;
        const long newDepotId = 6111;

        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, seededAppId, seededDepotId, manifestId: 1);

        HeldDelete gateState = NewHeldDelete("\"PrefillCachedApps\"");
        var gate = new CleanupCommandGate { NonQueryStarting = HoldFirstDeleteAsync };
        DbContextOptions<AppDbContext> gatedOptions = DepotOwnerLockTests.RetryOptions(database, gate);
        await using var resetContext = new AppDbContext(gatedOptions);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        PrefillCacheService recordService = DepotOwnerLockTests.NewService(
            DepotOwnerLockTests.RetryOptions(database, new CleanupCommandGate()));
        var service = new DatabaseService(
            resetContext,
            notifications,
            NullLogger<DatabaseService>.Instance,
            null!,
            new TestDbContextFactory(gatedOptions),
            null!,
            null!,
            null!,
            new ServiceCollection().AddSingleton(recordService).BuildServiceProvider(),
            null!,
            null!,
            null!,
            tracker);
        using CancellationTokenSource cancellationSource = new();
        Guid operationId = tracker.RegisterOperation(OperationType.DatabaseReset, "reset", cancellationSource);
        MethodInfo doReset = typeof(DatabaseService)
            .GetMethod("DoResetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        Task resetTask = Task.Run(() =>
        {
            _held.Value = gateState;
            return (Task)doReset.Invoke(
                service,
                [operationId, new List<string> { "PrefillCachedDepots", "PrefillCachedApps" }, false, cancellationSource.Token])!;
        });
        await gateState.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task recordTask = Task.Run(() => recordService.RecordSteamCacheAsync(
            newAppId, "App 611", 10, null, [DepotOwnerLockTests.Depot(newDepotId)], cancellationToken: cancellationSource.Token));
        await Task.WhenAny(
            recordTask,
            DownloadHistoryUpgradeTests.WaitForWaitingLockAsync(database.ConnectionString, "PrefillCachedApps"))
            .WaitAsync(TimeSpan.FromSeconds(10));

        gateState.Release.TrySetResult();
        await Task.WhenAll(resetTask, recordTask).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        (bool hasApp, bool hasDepot) = await ReadAppPresenceAsync(database, newAppId);
        Assert.Equal(hasApp, hasDepot);
    }

    /// <summary>
    /// A record whose write failed is kept for the pass of the next minute. Neither that pass, nor one whose write is on
    /// its way to the database while the reset starts, may put a game back into the list the reset emptied. A reset of
    /// the Steam depots alone leaves the kept records of the other services.
    /// </summary>
    [Theory]
    [InlineData("PrefillCachedApps", false)]
    [InlineData("PrefillCachedApps", true)]
    [InlineData("PrefillCachedDepots", false)]
    [InlineData("PrefillCachedDepots", true)]
    public async Task DatabaseResetLeavesNoKeptRecordForALaterWriteAsync(string table, bool writeOnItsWay)
    {
        const string epicAppId = "epic-game";

        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedAppAsync(database, appId: 710, depotId: 7101, manifestId: 1);
        await using var resetContext = new AppDbContext(database.Options);

        HeldDelete laterWrite = NewHeldDelete("\"PrefillCachedApps\"");
        var gate = new CleanupCommandGate
        {
            NonQueryStarting = async (command, cancellationToken) =>
            {
                if (!command.CommandText.Contains($"INSERT INTO {laterWrite.Table}", StringComparison.Ordinal)) return;
                laterWrite.Reached.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await laterWrite.Release.Task.WaitAsync(cancellationToken);
            }
        };
        PrefillCacheService records = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, gate));
        DateTime runStarted = DateTime.UtcNow.AddMinutes(-2);
        PrefillCacheService.UnwrittenRecord steam = new(PrefillPlatform.Steam, "720", "Kept 720", 1, null, null,
            [DepotOwnerLockTests.Depot(7201)], runStarted, runStarted.AddMinutes(1), null);
        records.KeepUnwritten(steam);
        records.KeepUnwritten(steam with { Platform = PrefillPlatform.Epic, AppId = epicAppId, Depots = null });
        Task<bool> WriteKeptAsync(PrefillPlatform platform) => records.WriteKeptRecordsAsync(platform, () => null,
            record => platform == PrefillPlatform.Steam
                ? records.RecordSteamCacheAsync(long.Parse(record.AppId, CultureInfo.InvariantCulture), record.AppName,
                    record.TotalBytes, record.CachedBy, record.Depots, record.RunStartedAtUtc, record.CachedAtUtc)
                : records.RecordCachedAppAsync(platform, record.AppId, record.AppName, record.TotalBytes, record.CachedBy,
                    record.CacheRevision, record.RunStartedAtUtc, record.CachedAtUtc),
            CancellationToken.None);

        await using ServiceProvider app = new ServiceCollection().AddSingleton(records).BuildServiceProvider();
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, resetContext, app, DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>());

        Task heldPass = Task.CompletedTask;
        if (writeOnItsWay)
        {
            heldPass = WriteKeptAsync(PrefillPlatform.Steam);
            await laterWrite.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Task reset = DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, [table], CancellationToken.None);
        // A reset that does not wait for the write on its way ends within this time.
        await Task.WhenAny(reset, Task.Delay(TimeSpan.FromSeconds(1)));
        laterWrite.Release.TrySetResult();
        await Task.WhenAll(heldPass, reset).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);

        await WriteKeptAsync(PrefillPlatform.Steam);
        await WriteKeptAsync(PrefillPlatform.Epic);

        List<string> expected = table == "PrefillCachedDepots" ? [epicAppId] : [];
        await using AppDbContext verify = database.Factory.CreateDbContext();
        Assert.Equal(expected, await verify.PrefillCachedApps.Select(cached => cached.AppId).ToListAsync());
    }

    private static async Task SeedAppAsync(TestDatabase database, long appId, long depotId, ulong manifestId)
    {
        await using AppDbContext context = database.Factory.CreateDbContext();
        context.PrefillCachedApps.Add(new PrefillCachedApp
        {
            Platform = PrefillPlatform.Steam,
            AppId = appId.ToString(CultureInfo.InvariantCulture),
            CacheRevision = PrefillCacheService.SteamCacheReceipt,
            CachedAtUtc = DateTime.UtcNow
        });
        context.PrefillCachedDepots.Add(new PrefillCachedDepot
        {
            AppId = appId,
            DepotId = depotId,
            ManifestId = manifestId,
            CachedAtUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
    }

    private static async Task<(bool HasApp, bool HasDepot)> ReadAppPresenceAsync(TestDatabase database, long appId)
    {
        string appIdText = appId.ToString(CultureInfo.InvariantCulture);
        await using AppDbContext verify = database.Factory.CreateDbContext();
        bool hasApp = await verify.PrefillCachedApps.AnyAsync(app => app.Platform == PrefillPlatform.Steam && app.AppId == appIdText);
        bool hasDepot = await verify.PrefillCachedDepots.AnyAsync(depot => depot.AppId == appId);
        return (hasApp, hasDepot);
    }

    private static HeldDelete NewHeldDelete(string table) => new(
        table,
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private static async Task HoldFirstDeleteAsync(DbCommand command, CancellationToken cancellationToken)
    {
        HeldDelete? held = _held.Value;
        if (held is null
            || held.Reached.Task.IsCompleted
            || !command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
            || !command.CommandText.Contains(held.Table, StringComparison.Ordinal))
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
        await using (AppDbContext context = database.Factory.CreateDbContext())
        {
            await context.PrefillCachedApps.ExecuteDeleteAsync();
            await context.PrefillCachedDepots.ExecuteDeleteAsync();
        }

        foreach (long appId in new long[] { 10, 20 })
        {
            await SeedAppAsync(database, appId, appId + 1, (ulong)appId * 100);
        }
    }
}
