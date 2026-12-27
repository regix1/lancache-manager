using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A failed clear of one game or all games keeps unwritten prefill cache records so the next pass
/// writes them instead of reporting those games as not cached.
/// </summary>
public sealed class FailedPrefillCacheClearKeepsRecordsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedClearKeepsUnwrittenRecordsForTheNextWriteAsync(bool everyGame)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        bool refused = false;
        var gate = new CleanupCommandGate
        {
            NonQueryStarting = (command, _) =>
            {
                if (refused
                    || !command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                    || !command.CommandText.Contains("\"PrefillCachedApps\"", StringComparison.Ordinal))
                {
                    return Task.CompletedTask;
                }

                refused = true;
                throw new IOException("The database refused the clear.");
            }
        };
        PrefillCacheService records = DepotOwnerLockTests.NewService(DepotOwnerLockTests.RetryOptions(database, gate));
        DateTime runStarted = DateTime.UtcNow.AddMinutes(-2);
        var first = new PrefillCacheService.UnwrittenRecord(
            PrefillPlatform.Steam, "10", "First", 100, null, null,
            [DepotOwnerLockTests.Depot(1001)], runStarted, runStarted.AddMinutes(1), null);
        var second = new PrefillCacheService.UnwrittenRecord(
            PrefillPlatform.Steam, "20", "Second", 200, null, null,
            [DepotOwnerLockTests.Depot(2001)], runStarted, runStarted.AddMinutes(1), null);
        PrefillCacheService.UnwrittenRecord epic = first with { Platform = PrefillPlatform.Epic, AppId = "epic-1", AppName = "Epic", Depots = null };

        records.KeepUnwritten(first);
        if (everyGame)
        {
            records.KeepUnwritten(second);
        }
        records.KeepUnwritten(epic);

        await Assert.ThrowsAsync<IOException>(() => everyGame
            ? records.ClearAllCacheAsync(PrefillPlatform.Steam)
            : records.ClearAppCacheAsync(PrefillPlatform.Steam, "10"));
        Assert.True(refused);

        var writtenSteam = new List<PrefillCacheService.UnwrittenRecord>();
        bool wroteSteam = await records.WriteKeptRecordsAsync(PrefillPlatform.Steam, () => null, record =>
        {
            writtenSteam.Add(record);
            return Task.CompletedTask;
        }, CancellationToken.None);

        PrefillCacheService.UnwrittenRecord[] expectedSteam = everyGame ? [first, second] : [first];
        Assert.True(wroteSteam);
        Assert.Equal(expectedSteam, writtenSteam.OrderBy(record => record.AppId, StringComparer.Ordinal).ToArray());

        var writtenEpic = new List<PrefillCacheService.UnwrittenRecord>();
        bool wroteEpic = await records.WriteKeptRecordsAsync(PrefillPlatform.Epic, () => null, record =>
        {
            writtenEpic.Add(record);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(wroteEpic);
        Assert.Equal([epic], writtenEpic);
    }
}
