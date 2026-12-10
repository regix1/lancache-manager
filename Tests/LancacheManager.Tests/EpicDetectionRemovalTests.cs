using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Coverage for active Epic game removal cleaning up the correct detection row.
/// An Epic row is keyed by EpicAppId (not SteamAppId or its title), so the removal must target
/// EpicAppId and must not disturb same-name Epic, Steam or named-service rows.
/// </summary>
public class EpicDetectionRemovalTests
{
    private static DbContextOptions<AppDbContext> NewInMemoryOptions()
        => new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"epic_removal_{Guid.NewGuid():N}")
            .Options;

    private static GameCacheDetectionDataService NewDataService(DbContextOptions<AppDbContext> options)
        => new GameCacheDetectionDataService(
            new TestDbContextFactory(options),
            NullLogger<GameCacheDetectionDataService>.Instance);

    /// <summary>
    /// An ACTIVE named-game detection row (SteamAppId=0, EpicAppId=null, Service+GameName set),
    /// used here as a decoy to confirm that Epic removal leaves named rows intact.
    /// </summary>
    private static CachedGameDetection NamedDetectionRow(string service, string gameName)
        => new CachedGameDetection
        {
            SteamAppId = 0,
            EpicAppId = null,
            Service = service,
            GameName = gameName,
            CacheFilesFound = 1,
            TotalSizeBytes = 1,
            IsEvicted = false,
            LastDetectedUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow
        };

    /// <summary>
    /// Active Epic removal must delete the Epic detection row (keyed by EpicAppId)
    /// without relying on the Epic mapping loop, and must leave same-name Steam/named rows intact
    /// (identity differs).
    /// </summary>
    [Fact]
    public async Task RemoveEpicGameFromCache_DeletesEpicRow_LeavesOthers()
    {
        var options = NewInMemoryOptions();

        await using (var seed = new AppDbContext(options))
        {
            seed.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = 0,
                EpicAppId = "epic-fortnite",
                Service = "epicgames",
                GameName = "Fortnite",
                LastDetectedUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            // Same name on Steam + a named service must survive.
            seed.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = 730,
                EpicAppId = null,
                Service = "steam",
                GameName = "Fortnite",
                LastDetectedUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            seed.CachedGameDetections.Add(NamedDetectionRow("xbox", "Fortnite"));
            await seed.SaveChangesAsync();
        }

        var dataService = NewDataService(options);

        await dataService.RemoveEpicGameFromCacheAsync("epic-fortnite");

        await using var assert = new AppDbContext(options);
        // Epic row gone.
        Assert.False(await assert.CachedGameDetections.AnyAsync(g => g.EpicAppId == "epic-fortnite"));
        // Steam + named decoys survive.
        Assert.True(await assert.CachedGameDetections.AnyAsync(g => g.SteamAppId == 730 && g.GameName == "Fortnite"));
        Assert.True(await assert.CachedGameDetections.AnyAsync(
            g => g.SteamAppId == 0 && g.EpicAppId == null && g.Service == "xbox" && g.GameName == "Fortnite"));
    }

    /// <summary>Two Epic games can share a title; removing one leaves the other's detection row.</summary>
    [Fact]
    public async Task RemoveEpicGameFromCache_LeavesTheOtherEpicGameOfTheSameTitleAsync()
    {
        var options = NewInMemoryOptions();
        await using (var seed = new AppDbContext(options))
        {
            seed.CachedGameDetections.AddRange(EpicDetectionRow("A1"), EpicDetectionRow("A2"));
            await seed.SaveChangesAsync();
        }

        await NewDataService(options).RemoveEpicGameFromCacheAsync("A1");

        await using var assert = new AppDbContext(options);
        Assert.Equal(new[] { "A2" }, await assert.CachedGameDetections.Select(g => g.EpicAppId!).ToListAsync());
    }

    /// <summary>
    /// Two Epic games share the title "Fortnite" (A1 and A2). Removing A1 from the Game Cache page deletes only
    /// A1's cache files, download rows, detection row and prefill record, and the Remove dialog's count is the
    /// number removed. The stand-in Epic remover keeps a file per game named after its app id; it is a shell
    /// script, and the shipped image is Linux.
    /// </summary>
    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public async Task RemovingOneOfTwoEpicGamesSharingATitle_RemovesOnlyThatGameAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(EpicDownload("A1"), EpicDownload("A2"));
            seed.CachedGameDetections.AddRange(EpicDetectionRow("A1"), EpicDetectionRow("A2"));
            seed.PrefillCachedApps.AddRange(EpicCachedApp("A1"), EpicCachedApp("A2"));
            await seed.SaveChangesAsync();
        }
        var root = Path.Combine(Path.GetTempPath(), "lm-epic-removal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            var notifications = (NamedRemovalCountAgreementTests.RemovalEndRecorder)(object)
                DispatchProxy.Create<ISignalRNotificationService, NamedRemovalCountAgreementTests.RemovalEndRecorder>();
            var (manager, controller, operationState) =
                Removal(database, root, processManager, (ISignalRNotificationService)(object)notifications);
            await operationState.StartAsync(CancellationToken.None);
            try
            {
                var cache = Path.Combine(root, "cache");
                foreach (var file in new[] { "A1-a", "A1-b", "A2-a" })
                {
                    await File.WriteAllTextAsync(Path.Combine(cache, file), file);
                }

                var counted = await manager.CountEpicGameCacheFilesAsync(
                    "Fortnite", "A1", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
                // DELETE /api/games/epic/Fortnite?scope=cacheFiles&epicAppId=A1
                var answer = await controller.RemoveEpicGameFromCacheAsync(
                    "Fortnite", CancellationToken.None, CacheRemovalScope.CacheFiles, "A1");
                Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
                var removed = await notifications.Ended.Task.WaitAsync(TimeSpan.FromSeconds(30));

                Assert.True(removed.Success, $"the removal failed: {removed.StageKey}");
                Assert.Equal((2, 2), (counted, removed.FilesDeleted));
                Assert.Equal(new[] { "A2-a" }, Directory.GetFiles(cache).Select(Path.GetFileName).ToArray());
                await using var context = database.Factory.CreateDbContext();
                Assert.Equal(new[] { "A2" }, await context.Downloads.Select(download => download.EpicAppId!).ToListAsync());
                Assert.Equal(new[] { "A2" }, await context.CachedGameDetections.Select(row => row.EpicAppId!).ToListAsync());
                Assert.Equal(new[] { "A2" }, await context.PrefillCachedApps.Select(app => app.AppId).ToListAsync());
            }
            finally
            {
                await NamedRemovalCountAgreementTests.StopStoreAsync(operationState);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A restarted Epic removal's log step deletes the download rows of the stored app id only.</summary>
    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public async Task AStoredEpicRemoval_ResumesItsLogStepOnItsAppIdOnlyAsync()
    {
        var (refusal, remaining) = await ResumeStoredRemovalAsync(
            new CacheRepairTarget { EpicGame = "Fortnite", GameKey = "A1" });

        Assert.Null(refusal);
        Assert.Equal(new[] { "A2" }, remaining);
    }

    /// <summary>
    /// After an Epic removal, the repair drops the prefill record of the removed app id once all its downloads are
    /// evicted. A live download of the other game sharing the title must not keep that record.
    /// </summary>
    [Fact]
    public async Task ARepairRemovesThePrefillRecordOfItsAppIdWhileTheOtherGameOfTheTitleIsCachedAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(database.Options);
        var evicted = EpicDownload("A1");
        evicted.IsEvicted = true;
        evicted.EvictedAtUtc = DateTime.UtcNow;
        context.Downloads.AddRange(evicted, EpicDownload("A2"));
        context.PrefillCachedApps.AddRange(EpicCachedApp("A1"), EpicCachedApp("A2"));
        await context.SaveChangesAsync();

        var removed = await (Task<int>)typeof(CacheReconciliationService)
            .GetMethod("RemoveProvenPrefillAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [context, new CacheRepairTarget { EpicGame = "Fortnite", GameKey = "A1" }, CancellationToken.None])!;

        Assert.Equal(1, removed);
        Assert.Equal(new[] { "A2" }, await context.PrefillCachedApps.Select(app => app.AppId).ToListAsync());
    }

    /// <summary>
    /// Resumes a stored Epic removal that stopped inside its log step, over downloads of the two "Fortnite" games,
    /// and returns what the resume threw and the app ids of the download rows left.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static async Task<(Exception? Refusal, string[] Remaining)> ResumeStoredRemovalAsync(CacheRepairTarget target)
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(EpicDownload("A1"), EpicDownload("A2"));
            await seed.SaveChangesAsync();
        }
        var root = Path.Combine(Path.GetTempPath(), "lm-epic-repair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NamedRemovalCountAgreementTests.RemovalEndRecorder>();
            var (manager, _, operationState) = Removal(database, root, processManager, notifications);
            await operationState.StartAsync(CancellationToken.None);
            var repair = new OperationRepair
            {
                Id = Guid.NewGuid(),
                Type = OperationType.GameRemoval,
                Name = "Epic Game Removal: Fortnite",
                StartedAt = DateTime.UtcNow.AddMinutes(-1),
                Removal = new RemovalRepair { EntityKey = "A1", EntityName = "Fortnite", EntityKind = "epic", Service = "epicgames" },
                Target = target,
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = "alpha",
                        LogRoot = Path.Combine(root, "logs"),
                        CacheRoot = Path.Combine(root, "cache"),
                        KeyScheme = LogSourceLayout.LayoutMonolithic,
                        LogRewriteStarted = true,
                        ResetLogPositions = true,
                        RefreshDownloads = true,
                        RefreshDetection = true,
                        InvalidateCorruption = true
                    }
                ]
            };

            try
            {
                await operationState.PrepareRepairAsync(repair, CancellationToken.None);
                await operationState.StartWorkAsync(repair.Id, "alpha", CancellationToken.None);
                await operationState.MarkLogRewriteStartedAsync(repair.Id, "alpha");

                var refusal = await Record.ExceptionAsync(() => manager.ResumeRepairAsync(repair, CancellationToken.None));

                await using var context = database.Factory.CreateDbContext();
                var remaining = await context.Downloads
                    .Select(download => download.EpicAppId!)
                    .OrderBy(appId => appId)
                    .ToArrayAsync();
                return (refusal, remaining);
            }
            finally
            {
                await operationState.StopAsync(CancellationToken.None);
                operationState.Dispose();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The removal harness of <see cref="NamedRemovalCountAgreementTests"/>, reached by reflection because it is
    /// private there, with an Epic remover that finds the files whose names begin with the app id it is given.
    /// Without an app id it takes every file, as the remover that selected by title did.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal static (CacheManagementService Manager, GamesController Controller, OperationStateService OperationState) Removal(
        TestDatabase database, string root, ProcessManager processManager, ISignalRNotificationService notifications)
    {
        var built = typeof(NamedRemovalCountAgreementTests)
            .GetMethod("Removal", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [database, root, processManager, notifications, new CapturingLogger<GamesController>()])!;
        var (manager, controller, operationState) =
            ((CacheManagementService, GamesController, OperationStateService))built;
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = root;
        var remover = pathResolver.GetRustEpicRemoverPath();
        File.WriteAllText(
            remover,
            "#!/bin/bash\n"
            + "values=(); count=0; appid=''\n"
            + "while (($#)); do\n"
            + "  case \"$1\" in\n"
            + "    --) shift; values+=(\"$@\"); break ;;\n"
            + "    --count-only) count=1 ;;\n"
            + "    --epic-app-id=*) appid=\"${1#--epic-app-id=}\" ;;\n"
            + "    --key-scheme|--slice-size|--datasource|--operation-id|--removal-mode|--key-index) shift ;;\n"
            + "    -*) ;;\n"
            + "    *) values+=(\"$1\") ;;\n"
            + "  esac\n"
            + "  shift\n"
            + "done\n"
            + "files=()\n"
            + "for file in \"${values[1]}\"/*; do\n"
            + "  if [[ $(basename \"$file\") == \"$appid\"* ]]; then files+=(\"$file\"); fi\n"
            + "done\n"
            + "found=${#files[@]}\n"
            + "if ((count)); then\n"
            + "  printf '{\"cache_files_found\":%s,\"bytes_found\":%s}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
            + "else\n"
            + "  rm -f -- \"${files[@]}\"\n"
            + "  printf '{\"steam_app_id\":0,\"cache_files_deleted\":%s,\"total_bytes_freed\":%s}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
            + "fi\n");
        File.SetUnixFileMode(remover, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (manager, controller, operationState);
    }

    internal static CachedGameDetection EpicDetectionRow(string epicAppId) => new()
    {
        SteamAppId = 0,
        EpicAppId = epicAppId,
        Service = "epicgames",
        GameName = "Fortnite",
        CacheFilesFound = 1,
        TotalSizeBytes = 1,
        LastDetectedUtc = DateTime.UtcNow,
        CreatedAtUtc = DateTime.UtcNow
    };

    internal static Download EpicDownload(string epicAppId) => new()
    {
        Service = "epicgames",
        GameName = "Fortnite",
        EpicAppId = epicAppId,
        CacheMissBytes = 100,
        Datasource = "alpha",
        ClientIp = "10.0.0.5",
        StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
        EndTimeUtc = DateTime.UtcNow
    };

    private static PrefillCachedApp EpicCachedApp(string epicAppId) => new()
    {
        Platform = PrefillPlatform.Epic,
        AppId = epicAppId,
        AppName = "Fortnite",
        CachedAtUtc = DateTime.UtcNow.AddHours(-1)
    };
}
