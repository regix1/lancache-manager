using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A repair that failed three times offers Retry, and a prefill may run before the person presses it. The Retry
/// deletes the prefill "Cached" records of what the removal or clear deleted, so it takes the records saved before
/// that run started and leaves those a prefill saved since: their files are on disk, and without its record a game
/// is downloaded again. Every repair that deletes these records runs here: a service removal (Steam with its depot
/// records, and another platform), a Steam, Epic and named game removal, and a cache clear. The repairs are
/// OperationRepairTests.DispatchHarness's, as RemovalRepairBesideSteamPrefillRunTests.cs sets them up.
/// </summary>
public sealed class RetriedRepairKeepsNewerCachedMarksTests
{
    private enum PrefillTime
    {
        BeforeTheRun,
        AfterItsRepairFailed
    }

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ARetryDeletesOnlyTheCachedRecordsSavedBeforeItsRunAsync()
    {
        // The names each removal's controller stores; a clear has no target.
        var repairs = new (string Name, CacheRepairTarget? Target, RemovalRepair? Names, PrefillPlatform Platform, string AppId)[]
        {
            ("Steam service removal", new() { Service = "steam" },
                new() { EntityKey = "steam", EntityName = "steam", EntityKind = "service" }, PrefillPlatform.Steam, "570"),
            ("Epic service removal", new() { Service = "epicgames" },
                new() { EntityKey = "epicgames", EntityName = "epicgames", EntityKind = "service" }, PrefillPlatform.Epic, "fn-app"),
            ("Steam game removal", new() { SteamAppId = 570 },
                new() { EntityKey = "570", EntityName = "Dota 2", EntityKind = "steam" }, PrefillPlatform.Steam, "570"),
            ("Epic game removal", new() { EpicGame = "Fortnite", GameKey = "fn-app" },
                new() { EntityKey = "fn-app", EntityName = "Fortnite", EntityKind = "epic", EpicAppId = "fn-app", Service = "epicgames" },
                PrefillPlatform.Epic, "fn-app"),
            ("named game removal", new() { GameName = "Halo", Service = "xbox", GameKey = "9N1" },
                new() { EntityKey = "xbox:9N1", EntityName = "Halo", EntityKind = "named", Service = "xbox", GameKey = "9N1" },
                PrefillPlatform.Xbox, "9N1"),
            ("cache clear", null, null, PrefillPlatform.Steam, "570")
        };
        var wrong = new List<string>();
        foreach ((string name, CacheRepairTarget? target, RemovalRepair? names, PrefillPlatform platform, string appId) in repairs)
        {
            foreach (PrefillTime time in Enum.GetValues<PrefillTime>())
            {
                await using RunFixture prefill = await RunFixture.CreateAsync();
                await using OperationRepairTests.DispatchHarness harness =
                    await RemovalRepairBesideSteamPrefillRunTests.CreateHarnessAsync(
                        Path.Combine(Path.GetTempPath(), "lm-retried-repair-marks-" + Guid.NewGuid().ToString("N")), prefill);
                await harness.Owner.StartAsync(CancellationToken.None);
                PrefillCacheService records = RemovalRepairBesideSteamPrefillRunTests.CacheRecords(harness);
                if (time == PrefillTime.BeforeTheRun)
                {
                    await SaveRecordAsync(records, platform, appId);
                }

                Guid runId;
                if (target is null)
                {
                    runId = await EndClearWithFailingRepairAsync(harness);
                }
                else
                {
                    // Every read of the log stops short, so the removal's repair never finishes its log step.
                    harness.Importer.OnRead = _ => Task.FromResult(false);
                    OperationType type = target.Service is not null && target.GameName is null
                        ? OperationType.ServiceRemoval
                        : OperationType.GameRemoval;
                    OperationRepair removal = OperationRepairTests.NewRemovalRepair(type, target);
                    removal.Sources = [harness.RemovalSource()];
                    removal.Removal = names;
                    runId = await RemovalRepairBesideSteamPrefillRunTests.EndWithUnfinishedLogStepAsync(harness, type, removal);
                }
                await OperationRepairTests.WaitForAsync(
                    () => RemovalRepairBesideSteamPrefillRunTests.RepairError(harness, runId) is not null);

                if (time == PrefillTime.AfterItsRepairFailed)
                {
                    await SaveRecordAsync(records, platform, appId);
                }
                harness.Importer.OnRead = _ => Task.FromResult(true);
                Assert.True(await harness.Owner.RetryRepairAsync(runId).WaitAsync(_bound),
                    $"{name}: the Retry found nothing to repair, so this case proves nothing");
                await RemovalRepairBesideSteamPrefillRunTests.WaitForRepairEndAsync(harness, runId);

                List<CachedAppInfo> cached = await records.GetCachedAppsAsync(platform);
                CachedAppInfo? record = cached.SingleOrDefault(app => app.AppId == appId);
                if (time == PrefillTime.BeforeTheRun && record is not null)
                {
                    wrong.Add($"{name}: a game prefilled before it still reads as cached, though its files were deleted");
                }
                if (time == PrefillTime.AfterItsRepairFailed
                    && (record is null || platform == PrefillPlatform.Steam && record.DepotCount == 0))
                {
                    wrong.Add($"{name}: a game prefilled after its repair failed reads as not cached once Retry ran, so the "
                        + "next prefill downloads it again");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>Saves a finished game as the prefill daemons do.</summary>
    private static async Task SaveRecordAsync(PrefillCacheService records, PrefillPlatform platform, string appId)
    {
        if (platform == PrefillPlatform.Steam)
        {
            await records.RecordSteamCacheAsync(
                long.Parse(appId), "Dota 2", 100, null, [new DepotManifestProgressInfo { DepotId = 571, ManifestId = 5710, TotalBytes = 100 }]);
        }
        else
        {
            await records.RecordCachedAppAsync(platform, appId, null, 100, null);
        }
        Assert.Contains(await records.GetCachedAppsAsync(platform), app => app.AppId == appId);
    }

    /// <summary>
    /// A clear that deleted its files ends while a download is running, so its repair rechecks the cache, and that
    /// check fails on each of the repair's three attempts.
    /// </summary>
    private static async Task<Guid> EndClearWithFailingRepairAsync(OperationRepairTests.DispatchHarness harness)
    {
        await using (AppDbContext seed = harness.CreateContext())
        {
            Download running = OperationRepairTests.ClearDownload("alpha", DateTime.UtcNow, 0);
            running.IsActive = true;
            seed.Downloads.Add(running);
            await seed.SaveChangesAsync();
        }
        harness.FailScans = 3;
        OperationRepair clear = OperationRepairTests.NewCacheClearingRepair(Path.Combine(harness.Root, "alpha-cache"));
        OperationRepairSource source = harness.RemovalSource();
        source.ResetLogPositions = false;
        clear.Sources = [source];
        using CancellationTokenSource stop = new();
        clear.Id = harness.Repairs.Tracker.RegisterOperation(
            OperationType.CacheClearing, clear.Name, stop, metadata: clear.CacheClearing, ownerCompletes: true);
        await harness.RunAsync(
            clear, OperationStatus.Completed, operationId => OperationRepairTests.AcceptSourceAsync(harness, operationId));
        harness.Repairs.Tracker.CompleteOperation(clear.Id, success: true);
        return clear.Id;
    }
}
