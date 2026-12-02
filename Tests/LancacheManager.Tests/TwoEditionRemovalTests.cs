using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two Xbox editions share the title "Halo" (9N1 and 9N2), and a keyless download carries a title whose
/// keyed downloads are all 9N1. Removing 9N1 from the Game Cache page, which the single Remove and the bulk
/// removal both send to the named route with the edition's key, deletes only the rows and files of 9N1, and
/// the Remove dialog's count is the number removed. The stand-in named remover keeps a file per edition named
/// after its key and a file for keyless downloads; it is a shell script, and the shipped image is Linux.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class TwoEditionRemovalTests
{
    private const string Service = "xbox";

    [LinuxFact]
    public async Task RemovingOneEdition_KeepsTheOtherEditionAndKeylessRowsAndRemovesWhatTheDialogCountedAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.Downloads.AddRange(Row("Halo", "9N1"), Row("Halo", "9N2"), Row("Halo 5", "9N1"), Row("Halo 5", null));
            await seed.SaveChangesAsync();
        }
        var root = Path.Combine(Path.GetTempPath(), "lm-two-edition-removal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        try
        {
            var notifications = (ProgressRecorder)(object)
                DispatchProxy.Create<ISignalRNotificationService, ProgressRecorder>();
            var (manager, controller, operationState) = Removal(database, root, processManager, (ISignalRNotificationService)(object)notifications);
            await operationState.StartAsync(CancellationToken.None);
            try
            {
                var cache = Path.Combine(root, "cache");
                foreach (var file in new[] { "9N1-a", "9N1-b", "9N2-a", "keyless-a" })
                {
                    await File.WriteAllTextAsync(Path.Combine(cache, file), file);
                }

                var counted = await manager.CountNamedGameCacheFilesAsync(
                    Service, "Halo", "9N1", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None);
                // DELETE /api/games/named/xbox/Halo?scope=cacheFiles&gameKey=9N1
                var answer = await controller.RemoveNamedGameFromCacheAsync(
                    Service, "Halo", CancellationToken.None, CacheRemovalScope.CacheFiles, "9N1");
                Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
                var removed = await notifications.Ended.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.NotEmpty(notifications.Progress);
                Assert.All(notifications.Progress, progress => Assert.Equal("9N1", progress.GameKey));

                Assert.True(removed.Success, $"the removal failed: {removed.StageKey}");
                Assert.Equal((2, 2), (counted, removed.FilesDeleted));
                Assert.Equal(
                    new[] { "9N2-a", "keyless-a" },
                    Directory.GetFiles(cache).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
                await using var context = database.Factory.CreateDbContext();
                Assert.Equal(
                    new[] { "Halo 5/", "Halo/9N2" },
                    (await context.Downloads.Select(download => download.GameName + "/" + download.XboxAppId).ToListAsync())
                        .Order(StringComparer.Ordinal));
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
    /// private there, with its named remover replaced by one that finds the files of the key it is given, plus
    /// the keyless file once it is handed any other selector.
    /// </summary>
    private static (CacheManagementService Manager, GamesController Controller, OperationStateService OperationState) Removal(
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
        File.WriteAllText(
            pathResolver.GetRustNamedGameRemoverPath(Service),
            "#!/bin/bash\n"
            + "values=(); count=0; key=''; keyless=0\n"
            + "while (($#)); do\n"
            + "  case \"$1\" in\n"
            + "    --) shift; values+=(\"$@\"); break ;;\n"
            + "    --count-only) count=1 ;;\n"
            + "    --game-key=*) key=\"${1#--game-key=}\" ;;\n"
            + "    --newest-log-entry-id=*|--service=*) ;;\n"
            + "    --key-scheme|--slice-size|--datasource|--operation-id) shift ;;\n"
            + "    --progress|-p|--skip-db-delete) ;;\n"
            // Any other selector the launch adds beside the key widens the set to the keyless downloads.
            + "    -*) keyless=1 ;;\n"
            + "    *) values+=(\"$1\") ;;\n"
            + "  esac\n"
            + "  shift\n"
            + "done\n"
            + "files=()\n"
            + "for file in \"${values[1]}\"/*; do\n"
            + "  name=$(basename \"$file\")\n"
            + "  if [[ -n $key && $name == \"$key-\"* ]] || { ((keyless)) && [[ $name == keyless-* ]]; }; then files+=(\"$file\"); fi\n"
            + "done\n"
            + "found=${#files[@]}\n"
            + "if ((count)); then\n"
            + "  printf '{\"cache_files_found\":%s,\"bytes_found\":%s}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
            + "else\n"
            + "  rm -f -- \"${files[@]}\"\n"
            + "  printf '{\"steam_app_id\":0,\"cache_files_deleted\":%s,\"total_bytes_freed\":%s}' \"$found\" \"$((found * 1024))\" > \"${values[3]}\"\n"
            + "fi\n");
        return (manager, controller, operationState);
    }

    private static Download Row(string gameName, string? xboxAppId) => new()
    {
        Service = Service,
        GameName = gameName,
        XboxAppId = xboxAppId,
        CacheMissBytes = 100,
        Datasource = "alpha",
        ClientIp = "10.0.0.5",
        StartTimeUtc = DateTime.UtcNow.AddMinutes(-1),
        EndTimeUtc = DateTime.UtcNow
    };

    /// <summary>Also keeps every progress event the removal announces to all clients.</summary>
    private class ProgressRecorder : NamedRemovalCountAgreementTests.RemovalEndRecorder
    {
        public ConcurrentQueue<SignalRNotifications.GameRemovalProgress> Progress { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                && args is [_, SignalRNotifications.GameRemovalProgress progress, ..])
            {
                Progress.Enqueue(progress);
            }
            return base.Invoke(targetMethod, args);
        }
    }
}
