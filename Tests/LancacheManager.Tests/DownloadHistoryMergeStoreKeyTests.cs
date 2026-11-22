using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The download-history upgrade folds the rows of one download into one. Two unnamed Blizzard rows of one client a
/// few seconds apart are one download; the Blizzard mapping pass can name either from its URL, writing the title and
/// the product code together. Whether the pass runs before the fold or after it, the download that remains carries
/// both, so key-based removal, eviction and detection find it.
/// </summary>
public sealed class DownloadHistoryMergeStoreKeyTests
{
    private static readonly DateTime SessionStart = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task AFoldedBlizzardDownloadKeepsTheProductCodeTheMappingPassWroteAsync()
    {
        var wrong = new List<string>();
        foreach (var passBeforeTheFold in new[] { true, false })
        {
            await using var database = await TestDatabase.CreateAsync();
            await using (var seed = database.Factory.CreateDbContext())
            {
                // The row the pass cannot name is older, so it is the one the fold keeps.
                seed.Downloads.Add(Row(SessionStart, "/zzunknown/data/aa/bb"));
                await seed.SaveChangesAsync();
                seed.Downloads.Add(Row(SessionStart.AddSeconds(20), "/fenris/data/cc/dd"));
                await seed.SaveChangesAsync();
            }
            await using (var plan = database.Factory.CreateDbContext())
                await plan.Database.ExecuteSqlRawAsync(DownloadHistoryUpgradeSql.CreatePlan);

            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance,
                notifications);
            var checker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
            var upgrade = new DownloadHistoryUpgradeService(
                database.Factory,
                notifications,
                tracker,
                new OperationWaitlistService(tracker, checker, NullLogger<OperationWaitlistService>.Instance),
                new OperationStateService(
                    NullLogger<OperationStateService>.Instance,
                    new ConfigurationBuilder().Build(),
                    stateService: null!,
                    scopes: null!,
                    applicationLifetime: null!,
                    new ProcessManager(NullLogger<ProcessManager>.Instance),
                    tracker),
                Task.CompletedTask,
                NullLogger<DownloadHistoryUpgradeService>.Instance,
                checker);
            var pass = new BattleNetMappingService(
                database.Factory, notifications, tracker, NullLogger<BattleNetMappingService>.Instance);
            var fold = () => upgrade.RunAsync(
                tracker.RegisterOperation(OperationType.DownloadHistoryUpgrade, DownloadHistoryUpgradeService.OperationName,
                    new CancellationTokenSource()),
                DownloadHistoryUpgradeSql.BatchSize,
                replan: false,
                CancellationToken.None);
            var name = () => pass.ResolveDownloadsAsync(new RunNotice(NotificationMode.Hidden, RunTrigger.Startup),
                CancellationToken.None);

            if (passBeforeTheFold)
            {
                await name();
                await fold();
            }
            else
            {
                await fold();
                await name();
            }

            await using var check = database.Factory.CreateDbContext();
            var left = await check.Downloads.OrderBy(download => download.Id)
                .Select(download => new { download.GameName, download.BattleNetAppId })
                .ToListAsync();
            var order = passBeforeTheFold ? "pass before the fold" : "pass after the fold";
            if (left.Count != 1 || left[0].GameName is null || left[0].BattleNetAppId != "fenris")
                wrong.Add($"{order}: the rows left read "
                    + string.Join(", ", left.Select(row => $"(\"{row.GameName}\", product code \"{row.BattleNetAppId}\")")));
        }

        Assert.True(wrong.Count == 0,
            "the folded Blizzard download is named but lost the product code the mapping pass wrote: "
            + string.Join("; ", wrong));
    }

    private static Download Row(DateTime start, string lastUrl) => new()
    {
        Service = "blizzard",
        ClientIp = "10.0.0.5",
        Datasource = "default",
        StartTimeUtc = start,
        EndTimeUtc = start.AddSeconds(10),
        CacheHitBytes = 10,
        CacheMissBytes = 20,
        IsActive = false,
        LastUrl = lastUrl
    };
}
