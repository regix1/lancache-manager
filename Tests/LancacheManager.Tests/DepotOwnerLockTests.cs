using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

// The owner-row advisory key is database-wide, so another class's mapping write would show up as a
// second waiter on it.
[CollectionDefinition(nameof(DepotOwnerLockCollection), DisableParallelization = true)]
public sealed class DepotOwnerLockCollection { }

[Collection(nameof(DepotOwnerLockCollection))]
public sealed class DepotOwnerLockTests
{
    // classid and objid of the bigint key in pg_locks: its high and low 32 bits.
    private static string KeyWaiters(long key) => $"""
        SELECT count(*) FROM pg_locks
        WHERE locktype = 'advisory' AND NOT granted
          AND classid = {key >> 32}::oid
          AND objid = {key & 0xFFFFFFFF}::oid
          AND objsubid = 1
        """;

    [Fact]
    public async Task TwoConcurrentMappingWritesForOneDepotLeaveOneOwner()
    {
        await using var database = await TestDatabase.CreateAsync();
        var pause = new ReadPause();
        var options = new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(pause).Options;
        var service = NewService(options);

        await using var first = new AppDbContext(options);
        await using var second = new AppDbContext(options);
        var inserted = await Task.WhenAll(
            Task.Run(() => service.EnsureDepotMappingExistsAsync(first, 100, 1000, "First game")),
            Task.Run(() => service.EnsureDepotMappingExistsAsync(second, 200, 1000, "Second game")))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { true, true }, inserted);
        await using var check = database.Factory.CreateDbContext();
        Assert.Single(await check.SteamDepotMappings.Where(row => row.DepotId == 1000 && row.IsOwner).ToListAsync());
    }

    [Fact]
    public async Task AMappingWriteStartedDuringAnOpenImportWaitsAndLeavesOneOwner()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.SteamDepotMappings.Add(new SteamDepotMapping
            {
                DepotId = 1000, AppId = 1, AppName = "Old owner", IsOwner = true, Source = "SteamKit2-PICS"
            });
            await seed.SaveChangesAsync();
        }
        using var files = new PicsFiles(database.Options);
        var service = NewService(database.Options);
        Task<bool>? write = null;

        await files.ImportAsync(Snapshot(1000, 2, "Newer owner"), CancellationToken.None,
            async percent =>
            {
                // Above 20 percent the import is writing mapping batches (the processing phase ends at 20).
                if (write != null || percent <= 20) return;
                // The import names a new owner for the depot but has not committed.
                write = Task.Run(async () =>
                {
                    await using var context = database.Factory.CreateDbContext();
                    return await service.EnsureDepotMappingExistsAsync(context, 5, 1000, "Prefill game");
                });
                await WaitForWaiterOrCompletionAsync(database, write);
            });

        Assert.True(await write!.WaitAsync(TimeSpan.FromSeconds(10)));
        await using var check = database.Factory.CreateDbContext();
        var rows = await check.SteamDepotMappings.Where(row => row.DepotId == 1000).ToListAsync();
        // The import's owner wins, the older owner and the prefill row stay as references.
        Assert.Equal(new long[] { 1, 2, 5 }, rows.Select(row => row.AppId).Order());
        Assert.Equal(2, Assert.Single(rows, row => row.IsOwner).AppId);
    }

    [Fact]
    public async Task AFirstImportWaitingForTheKeySeesAPrefillRowCommittedMeanwhile()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var files = new PicsFiles(database.Options);
        await using var holder = await HoldKeyAsync(database);

        var import = Task.Run(() => files.ImportAsync(Snapshot(1000, 7, "Snapshot name"), CancellationToken.None));
        await WaitForWaiterOrCompletionAsync(database, import);
        Assert.False(import.IsCompleted);
        await using (var other = await OpenSecondPoolAsync(database))
        await using (var insert = other.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO "SteamDepotMappings" ("DepotId", "AppId", "AppName", "IsOwner", "DiscoveredAt", "Source")
                VALUES (1000, 7, 'Prefill name', true, now(), 'Prefill')
                """;
            await insert.ExecuteNonQueryAsync();
        }
        await holder.Transaction.CommitAsync();
        await import.WaitAsync(TimeSpan.FromSeconds(10));

        await using var check = database.Factory.CreateDbContext();
        var row = await check.SteamDepotMappings.SingleAsync(row => row.DepotId == 1000 && row.AppId == 7);
        Assert.Equal("SteamKit2-PICS", row.Source);
        Assert.Equal("Snapshot name", row.AppName);
    }

    [Fact]
    public async Task ARetriedImportReleasesTheKey()
    {
        await using var database = await TestDatabase.CreateAsync();
        var failure = new FirstInsertFails();
        using var files = new PicsFiles(RetryOptions(database, failure));
        var service = NewService(database.Options);

        await files.ImportAsync(Snapshot(1000, 7, "Snapshot name"), CancellationToken.None);

        Assert.True(failure.Thrown);
        await using var context = database.Factory.CreateDbContext();
        Assert.True(await service.EnsureDepotMappingExistsAsync(context, 8, 1001, "Prefill game")
            .WaitAsync(TimeSpan.FromSeconds(5)));
        await using var check = database.Factory.CreateDbContext();
        Assert.Equal(7, (await check.SteamDepotMappings.SingleAsync(row => row.DepotId == 1000)).AppId);
    }

    [Fact]
    public async Task AMappingWriteRetriedAfterATransientFailureLeavesOneRow()
    {
        await using var database = await TestDatabase.CreateAsync();
        var failure = new FirstSaveFails();
        var options = RetryOptions(database, failure);
        var service = NewService(options);

        await using (var context = new AppDbContext(options))
        {
            Assert.True(await service.EnsureDepotMappingExistsAsync(context, 100, 1000, "Prefill game"));
        }

        Assert.True(failure.Thrown);
        await using var check = database.Factory.CreateDbContext();
        var row = Assert.Single(await check.SteamDepotMappings.ToListAsync());
        Assert.True(row.IsOwner);
    }

    [Fact]
    public async Task APrefillRecordReturnsWhileAnImportHoldsTheKeyAndMapsAfterIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewService(database.Options);
        await using var holder = await HoldKeyAsync(database);

        Assert.True(await service.RecordSteamCacheAsync(100, "Prefill game", 1, null, [Depot(1000)])
            .WaitAsync(TimeSpan.FromSeconds(1)));

        await using (var context = database.Factory.CreateDbContext())
        {
            Assert.Single(await context.PrefillCachedDepots.ToListAsync());
            Assert.Empty(await context.SteamDepotMappings.ToListAsync());
        }
        await holder.Transaction.CommitAsync();
        var rows = await WaitForMappingsAsync(database, 1);
        Assert.True(Assert.Single(rows).IsOwner);
    }

    [Fact]
    public async Task PrefillRecordsWaitingForTheKeyHoldOneConnectionBetweenThem()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewService(database.Options);
        await using var holder = await HoldKeyAsync(database);

        foreach (var appId in new long[] { 100, 200, 300 })
        {
            Assert.True(await service.RecordSteamCacheAsync(appId, $"Game {appId}", 1, null, [Depot(appId * 10)])
                .WaitAsync(TimeSpan.FromSeconds(1)));
        }
        await using (var reader = await OpenSecondPoolAsync(database))
        {
            await WaitForWaitersAsync(reader, 1);
            // Give any further loop time to reach the key before counting again.
            await Task.Delay(500);
            Assert.Equal(1L, await CountWaitersAsync(reader, PrefillCacheService.DepotOwnerLockKey));
        }

        await holder.Transaction.CommitAsync();
        var rows = await WaitForMappingsAsync(database, 3);
        Assert.Equal(new long[] { 100, 200, 300 }, rows.Where(row => row.IsOwner).Select(row => row.AppId).Order());
    }

    [Fact]
    public async Task APrefillRecordWhoseFirstDepotFailsStillMapsTheSecond()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.Factory.CreateDbContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"SteamDepotMappings\" ADD CONSTRAINT reject_depot CHECK (\"DepotId\" <> 1000)");
        }
        var service = NewService(database.Options);

        Assert.True(await service.RecordSteamCacheAsync(100, "Prefill game", 1, null, [Depot(1000), Depot(1001)]));

        var row = Assert.Single(await WaitForMappingsAsync(database, 1));
        Assert.Equal(1001, row.DepotId);
    }

    [Theory]
    [InlineData(null)]
    public async Task AMappingWithNoNameStoresNoName(string? appName)
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewService(database.Options);

        await using (var context = database.Factory.CreateDbContext())
        {
            Assert.True(await service.EnsureDepotMappingExistsAsync(context, 5, 1000, appName));
        }

        await using var check = database.Factory.CreateDbContext();
        Assert.Null((await check.SteamDepotMappings.SingleAsync(row => row.DepotId == 1000)).AppName);
    }

    // A stored name is replaced only when it is missing.
    [Theory]
    [InlineData("App Store Pro", "Prefill game", "App Store Pro")]
    [InlineData(null, "App Store Pro", "App Store Pro")]
    public async Task AnIncomingNameReplacesOnlyAMissingName(
        string? stored, string incoming, string? expected)
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.SteamDepotMappings.Add(new SteamDepotMapping
            {
                DepotId = 1000, AppId = 5, AppName = stored, IsOwner = true, Source = "SteamKit2-PICS"
            });
            await seed.SaveChangesAsync();
        }
        var service = NewService(database.Options);

        await using (var context = database.Factory.CreateDbContext())
        {
            await service.EnsureDepotMappingExistsAsync(context, 5, 1000, incoming);
        }

        await using var check = database.Factory.CreateDbContext();
        Assert.Equal(expected, (await check.SteamDepotMappings.SingleAsync(row => row.DepotId == 1000)).AppName);
    }

    // The prefill daemon sends "App 5" for an app it has no name for; that is no name to cache.
    [Fact]
    public async Task APrefillRecordKeepsNoPlaceholderAsTheCachedAppName()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewService(database.Options);

        Assert.True(await service.RecordSteamCacheAsync(5, "App 5", 1, null, [Depot(1000)]));
        Assert.Null(await CachedAppNameAsync(database, "5"));

        await service.RecordSteamCacheAsync(5, "Prefill game", 1, null, [new() { DepotId = 1000, ManifestId = 2, TotalBytes = 1 }]);
        await service.RecordSteamCacheAsync(5, "App 5", 1, null, [new() { DepotId = 1000, ManifestId = 3, TotalBytes = 1 }]);
        Assert.Equal("Prefill game", await CachedAppNameAsync(database, "5"));
    }

    // Apps 100 and 200 list the new depot, each with its type and the app it names as the owner (0 for none). App 300 is
    // a game; 500 and 600 are tools.
    [Theory]
    [InlineData("game", 0u, "game", 0u, 100u)]
    [InlineData("game", 600u, "game", 500u, 500u)]
    [InlineData("game", 0u, "game", 300u, 300u)]
    [InlineData("tool", 0u, "game", 0u, 200u)]
    [InlineData("tool", 0u, "tool", 0u, 100u)]
    public async Task ANewDepotGetsTheSameOwnerInBothOrdersAsync(
        string lowerType, uint lowerNames, string higherType, uint higherNames, uint expected)
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();

        uint lowerFirst = await OwnerAfterAsync(fixture, storedOwner: null, (100, lowerType, lowerNames), (200, higherType, higherNames));
        uint higherFirst = await OwnerAfterAsync(fixture, storedOwner: null, (200, higherType, higherNames), (100, lowerType, lowerNames));

        Assert.Equal((expected, expected), (lowerFirst, higherFirst));
    }

    [Fact]
    public async Task AStoredOwnerStaysInBothOrdersAsync()
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();

        uint lowerFirst = await OwnerAfterAsync(fixture, storedOwner: 700, (100, "game", 0), (200, "game", 300));
        uint higherFirst = await OwnerAfterAsync(fixture, storedOwner: 700, (200, "game", 300), (100, "game", 0));

        Assert.Equal((700u, 700u), (lowerFirst, higherFirst));
    }

    /// <summary>The owner of depot 101 after a scan read these apps in this order.</summary>
    private static async Task<uint> OwnerAfterAsync(
        DepotImportTests.Fixture fixture, uint? storedOwner, params (uint Id, string Type, uint Names)[] apps)
    {
        ConcurrentDictionary<uint, uint> owners = DepotImportTests.Get<ConcurrentDictionary<uint, uint>>(fixture.Service, "_depotOwners");
        ConcurrentDictionary<uint, string> types = DepotImportTests.Get<ConcurrentDictionary<uint, string>>(fixture.Service, "_appTypes");
        owners.Clear();
        types.Clear();
        DepotImportTests.Get<ConcurrentDictionary<uint, HashSet<uint>>>(fixture.Service, "_depotToAppMappings").Clear();
        DepotImportTests.Get<System.Collections.IDictionary>(fixture.Service, "_scanDepotListings").Clear();
        if (storedOwner is { } owner) owners[101] = owner;
        types[300] = "game";
        types[500] = "tool";
        types[600] = "tool";

        foreach ((uint id, string type, uint names) in apps)
        {
            string depot = names == 0 ? "\"101\" { }" : $"\"101\" {{ \"depotfromapp\" \"{names}\" }}";
            DepotImportTests.Invoke(fixture.Service, "ProcessAppDepots",
                DepotImportTests.PicsApp(id, DepotImportTests.AppText(id, $"App of {id}", type, depot)));
        }

        await (Task)DepotImportTests.Invoke(fixture.Service, "ApplyOwnerRuleAsync", new HashSet<uint>(), CancellationToken.None)!;
        return owners[101];
    }

    private static async Task<string?> CachedAppNameAsync(TestDatabase database, string appId)
    {
        await using var context = database.Factory.CreateDbContext();
        return (await context.PrefillCachedApps.SingleAsync(app => app.AppId == appId)).AppName;
    }

    internal static PrefillCacheService NewService(DbContextOptions<AppDbContext> options) =>
        new(new TestDbContextFactory(options), NullLogger<PrefillCacheService>.Instance);

    internal static DepotManifestProgressInfo Depot(long depotId) =>
        new() { DepotId = depotId, ManifestId = 1, TotalBytes = 1 };

    internal static string Snapshot(long depotId, long appId, string appName) => $$$"""
        {"metadata":{"lastChangeNumber":200,"version":"2.8","lastUpdated":"2026-01-01T00:00:00Z"},
         "depotMappings":{"{{{depotId}}}":{"ownerId":{{{appId}}},"appIds":[{{{appId}}}],"appNames":["{{{appName}}}"],
           "source":"SteamKit2-PICS","discoveredAt":"2026-01-01T00:00:00Z"} } }
        """;

    internal static DbContextOptions<AppDbContext> RetryOptions(TestDatabase database, IInterceptor failure) =>
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString, options => options.EnableRetryOnFailure(3, TimeSpan.Zero, null))
            .AddInterceptors(failure)
            .Options;

    // A pool of its own, so the key holder and the pg_locks reader leave the service's three connections free.
    internal static async Task<NpgsqlConnection> OpenSecondPoolAsync(TestDatabase database)
    {
        var connection = new NpgsqlConnection(database.ConnectionString +";Application Name=depot-lock-test");
        await connection.OpenAsync();
        return connection;
    }

    internal static async Task<KeyHolder> HoldKeyAsync(TestDatabase database, long key = PrefillCacheService.DepotOwnerLockKey)
    {
        var connection = await OpenSecondPoolAsync(database);
        var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT pg_advisory_xact_lock({key})";
        await command.ExecuteNonQueryAsync();
        return new KeyHolder(connection, transaction);
    }

    internal static async Task<long> CountWaitersAsync(NpgsqlConnection connection, long key)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = KeyWaiters(key);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    internal static async Task WaitForWaitersAsync(NpgsqlConnection connection, long count)
    {
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (await CountWaitersAsync(connection, PrefillCacheService.DepotOwnerLockKey) < count)
            await Task.Delay(10, timeout.Token);
    }

    // Returns once the task waits on the key, or once it finished without waiting.
    internal static async Task WaitForWaiterOrCompletionAsync(
        TestDatabase database, Task task, long key = PrefillCacheService.DepotOwnerLockKey)
    {
        await using var reader = await OpenSecondPoolAsync(database);
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!task.IsCompleted && await CountWaitersAsync(reader, key) < 1)
            await Task.Delay(10, timeout.Token);
    }

    internal static async Task<List<SteamDepotMapping>> WaitForMappingsAsync(TestDatabase database, int count)
    {
        using CancellationTokenSource deadline = new();
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            await using var context = database.Factory.CreateDbContext();
            var rows = await context.SteamDepotMappings.ToListAsync();
            if (rows.Count >= count) return rows;
            await Task.Delay(50, deadline.Token);
        }
    }

    internal sealed class KeyHolder(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public NpgsqlTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    internal sealed class PicsFiles : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "depot-owner-lock-" + Guid.NewGuid().ToString("N"));

        public PicsFiles(DbContextOptions<AppDbContext> options)
        {
            Directory.CreateDirectory(_root);
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = _root;
            Directory.CreateDirectory(paths.GetPicsDirectory());
            var registrations = new ServiceCollection();
            registrations.AddScoped(_ => new AppDbContext(options));
            _services = registrations.BuildServiceProvider();
            Pics = new PicsDataService(NullLogger<PicsDataService>.Instance,
                _services.GetRequiredService<IServiceScopeFactory>(), paths, StateTestMethods.CreateStateService(_root));
        }

        public PicsDataService Pics { get; }

        // Imports through the depot file, the path every crawl and local import takes.
        public Task ImportAsync(string snapshot, CancellationToken cancellationToken,
            Func<int, Task>? progressCallback = null)
        {
            Pics.WritePicsJsonFile(snapshot);
            return Pics.ImportToDatabaseAsync(progressCallback, cancellationToken);
        }

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    // Holds each of the first two depot-mapping reads until the other arrives, or for one second,
    // so two unserialized writers both read the table before either inserts.
    private sealed class ReadPause : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData commandEvent, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"SteamDepotMappings\"", StringComparison.Ordinal))
            {
                var arrived = Interlocked.Increment(ref _arrived);
                if (arrived == 2) _bothArrived.TrySetResult();
                if (arrived <= 2)
                {
                    // TaskCompletionSource.Task takes no token
                    try { await _bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken); }
                    catch (TimeoutException) { }
                }
            }
            return result;
        }
    }

    private sealed class FirstInsertFails : DbCommandInterceptor
    {
        public bool Thrown { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData commandEvent, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Thrown && command.CommandText.Contains("UNNEST", StringComparison.Ordinal))
            {
                Thrown = true;
                throw new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01");
            }
            return base.NonQueryExecutingAsync(command, commandEvent, result, cancellationToken);
        }
    }

    internal sealed class FirstSaveFails : SaveChangesInterceptor
    {
        public bool Thrown { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saveEvent, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Thrown)
            {
                Thrown = true;
                throw new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01");
            }
            return base.SavingChangesAsync(saveEvent, result, cancellationToken);
        }
    }
}
