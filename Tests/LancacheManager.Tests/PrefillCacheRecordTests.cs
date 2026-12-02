using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// What the prefill cache records and how its records end: a canceled depot mapping restore stops while another
/// writer holds the mapping table, a fresh prefill keeps its Cached badge when an older eviction was stamped by a
/// database clock running ahead of the app's, and a blank cache revision is never stored.
/// </summary>
public sealed class PrefillCacheRecordTests
{
    [Fact]
    public async Task CancelingTheMappingRestoreWhileAnotherWriterHoldsTheMappingKeyStopsItAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.PrefillCachedDepots.AddRange(Depot(481, DateTime.UtcNow), Depot(482, DateTime.UtcNow));
            await seed.SaveChangesAsync();
        }
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync();
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({PrefillCacheService.DepotOwnerLockKey})", holder))
        {
            await take.ExecuteScalarAsync();
        }
        var service = new PrefillCacheService(database.Factory, NullLogger<PrefillCacheService>.Instance);
        using var stop = new CancellationTokenSource();

        var restore = service.RestoreDepotMappingsAsync(stop.Token);
        await DepotOwnerLockTests.WaitForWaitersAsync(holder, 1);
        stop.Cancel();

        Assert.True(await Task.WhenAny(restore, Task.Delay(TimeSpan.FromSeconds(3))) == restore,
            "The canceled restore kept waiting for the mapping key");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore);
    }

    [Fact]
    public async Task AFreshPrefillKeepsItsCachedBadgeWhenAnOlderEvictionStampRunsAheadOfTheAppClockAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            // Evicted before this prefill, stamped by a database clock a few seconds ahead of the app's.
            seed.Downloads.Add(new Download
            {
                Service = "steam",
                ClientIp = "172.16.2.104",
                SteamAppId = 480,
                StartTimeUtc = DateTime.UtcNow.AddHours(-2),
                EndTimeUtc = DateTime.UtcNow.AddHours(-1),
                CacheMissBytes = 100,
                IsEvicted = true,
                EvictedAtUtc = DateTime.UtcNow.AddSeconds(5)
            });
            seed.PrefillCachedDepots.Add(Depot(481, DateTime.UtcNow));
            await seed.SaveChangesAsync();
        }
        var service = new PrefillCacheService(database.Factory, NullLogger<PrefillCacheService>.Instance);

        await service.RecordCachedAppAsync(PrefillPlatform.Steam, "480", "Spacewar", 100, cachedBy: null);

        Assert.Contains(await service.GetCachedAppsAsync(PrefillPlatform.Steam), app => app.AppId == "480");
        await using var read = new AppDbContext(database.Options);
        Assert.Empty(await PrefillCacheService.EvictedCachedDepots(read).ToListAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ABlankCacheRevisionIsNotStoredAsync(string revision)
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = new PrefillCacheService(database.Factory, NullLogger<PrefillCacheService>.Instance);

        await service.RecordCachedAppAsync(PrefillPlatform.Epic, "fn", "Fortnite", 100, cachedBy: null, revision);

        await using var read = new AppDbContext(database.Options);
        Assert.Null((await read.PrefillCachedApps.SingleAsync()).CacheRevision);
    }

    private static PrefillCachedDepot Depot(long depotId, DateTime cachedAtUtc) => new()
    {
        AppId = 480,
        DepotId = depotId,
        ManifestId = 1,
        AppName = "Spacewar",
        TotalBytes = 100,
        CachedAtUtc = cachedAtUtc
    };
}
