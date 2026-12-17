using LancacheManager.Core.Services.SteamKit2;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A depot import writes its mappings in one database transaction, which the database's retry runs again from its
/// first batch when a step inside it meets a transient failure. The write phase reports 20 to 95 percent by the
/// batches written, so the attempt that runs again must report its own batches, not the failed attempt's on top.
/// </summary>
public sealed class RetriedDepotImportProgressTests
{
    // The write phase's share of the bar ends here; the import reports 95 itself once the transaction commits.
    private const int WritePhaseEnd = 95;

    [Fact]
    public async Task AnImportRetriedAfterATransientFailureNeverReportsPastItsWritePhaseAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        var failure = new DepotOwnerLockTests.FirstSaveFails();
        using var files = new DepotOwnerLockTests.PicsFiles(DepotOwnerLockTests.RetryOptions(database, failure));
        var reported = new List<int>();

        await files.Pics.ImportToDatabaseAsync(
            new PicsJsonData
            {
                Metadata = new PicsMetadata { LastChangeNumber = 200 },
                DepotMappings = new Dictionary<string, PicsDepotMapping>
                {
                    ["1000"] = new()
                    {
                        OwnerId = 7,
                        AppIds = [7],
                        AppNames = ["Snapshot name"],
                        DiscoveredAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    }
                }
            },
            CancellationToken.None,
            percent =>
            {
                reported.Add(percent);
                return Task.CompletedTask;
            },
            // Saves inside the import's transaction after every batch is written, as the GitHub import's depot
            // restore does. The first save meets a deadlock, so the whole transaction runs again.
            async context => await context.SaveChangesAsync());

        Assert.True(failure.Thrown);
        await using (var check = database.Factory.CreateDbContext())
        {
            Assert.Equal(7, (await check.SteamDepotMappings.SingleAsync(row => row.DepotId == 1000)).AppId);
        }

        Assert.True(
            reported.All(percent => percent <= WritePhaseEnd),
            $"the import was retried after a transient failure and reported {reported.Max()}% while it wrote its one"
            + $" batch, past the {WritePhaseEnd}% its write phase ends at; reported in order: {string.Join(", ", reported)}");
    }
}
