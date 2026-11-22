using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The Blizzard and Epic naming passes load their unnamed downloads, name them, then save. The one-time
/// download-history merge deletes absorbed rows in the background, so one loaded row can be gone by the
/// save. Whenever that delete lands, before the pass, between its load and its save, or after it, every
/// download still in the table that the catalog can name must come out of the pass named.
/// </summary>
public sealed class MappingPassDeletedCandidateTests
{
    private const string BlizzardUrl = "/tpr/wow/data/aa/bb/hash";
    private const string EpicUrl = "http://epicgames-download1.akamaized.net/Builds/fortnite/CloudDir/ChunksV4/00.chunk";

    private enum DeletePoint
    {
        BeforeThePass,
        BetweenLoadAndSave,
        AfterThePass
    }

    /// <summary>Deletes one download from a second connection the first time a save that names downloads begins.</summary>
    private sealed class DeleteRowBeforeNamingSave(TestDatabase database, long downloadId) : SaveChangesInterceptor
    {
        private bool _deleted;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var namesDownloads = saving.Context!.ChangeTracker.Entries<Download>()
                .Any(entry => entry.State == EntityState.Modified);
            if (!_deleted && namesDownloads)
            {
                _deleted = true;
                await DeleteDownloadAsync(database, downloadId, cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task EveryDownloadLeftAfterAMergeDeleteIsNamedByTheMappingPassAsync()
    {
        var wrong = new List<string>();
        foreach (var pass in new[] { "Blizzard", "Epic" })
        {
            foreach (var point in Enum.GetValues<DeletePoint>())
            {
                await using var database = await TestDatabase.CreateAsync();
                var url = pass == "Blizzard" ? BlizzardUrl : EpicUrl;
                var service = pass == "Blizzard" ? "blizzard" : "epicgames";
                var absorbed = ResolverUnmatchedScanTests.NewDownload(service, url, active: false);
                var kept = ResolverUnmatchedScanTests.NewDownload(service, url, active: false);
                await using (var seed = database.Factory.CreateDbContext())
                {
                    if (pass == "Epic")
                    {
                        seed.EpicCdnPatterns.Add(new EpicCdnPattern
                        {
                            AppId = "Fortnite",
                            Name = "Fortnite",
                            ChunkBaseUrl = "/Builds/fortnite/",
                            LastSeenAtUtc = DateTime.UtcNow
                        });
                    }

                    seed.Downloads.AddRange(absorbed, kept);
                    await seed.SaveChangesAsync();
                }

                var options = new DbContextOptionsBuilder<AppDbContext>()
                    .UseNpgsql(database.ConnectionString);
                if (point == DeletePoint.BetweenLoadAndSave)
                {
                    options.AddInterceptors(new DeleteRowBeforeNamingSave(database, absorbed.Id));
                }

                if (point == DeletePoint.BeforeThePass)
                {
                    await DeleteDownloadAsync(database, absorbed.Id, CancellationToken.None);
                }

                if (pass == "Blizzard")
                {
                    await ResolverUnmatchedScanTests
                        .NewBattleNetService(options.Options, ResolverUnmatchedScanTests.NewTracker())
                        .ResolveDownloadsAsync(
                            new RunNotice(NotificationMode.Hidden, RunTrigger.Startup),
                            CancellationToken.None);
                }
                else
                {
                    await ResolverUnmatchedScanTests
                        .NewEpicService(options.Options, NullLogger<EpicMappingService>.Instance)
                        .ResolveDownloadsAsync(CancellationToken.None);
                }

                if (point == DeletePoint.AfterThePass)
                {
                    await DeleteDownloadAsync(database, absorbed.Id, CancellationToken.None);
                }

                await using var check = database.Factory.CreateDbContext();
                var left = await check.Downloads.OrderBy(download => download.Id)
                    .Select(download => new { download.Id, download.GameName })
                    .ToListAsync();
                if (left.Count != 1 || left[0].Id != kept.Id || left[0].GameName is null)
                {
                    wrong.Add($"{pass} pass, delete {point}: the downloads left read "
                        + string.Join(", ", left.Select(row => $"(id {row.Id}, name \"{row.GameName}\")")));
                }
            }
        }

        Assert.True(wrong.Count == 0,
            "a download the catalog can name was left unnamed after the merge deleted another loaded download: "
            + string.Join("; ", wrong));
    }

    private static async Task DeleteDownloadAsync(TestDatabase database, long downloadId, CancellationToken cancellationToken)
    {
        await using var context = database.Factory.CreateDbContext();
        await context.Downloads
            .Where(download => download.Id == downloadId)
            .ExecuteDeleteAsync(cancellationToken);
    }
}
