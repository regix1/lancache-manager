using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Platform;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The permission monitor keeps each datasource's write access fresh between restarts. When a cache or logs folder
/// stays unwritable but for a new reason (a full disk whose mount went away, or a mount that came back on a full
/// disk), the next run must store the new reason and tell the pages to reload, or every refusal and the permissions
/// route keep naming the old reason until a restart.
/// </summary>
public sealed class PermissionMonitorCauseChangeTests
{
    private enum Folder
    {
        Cache,
        Logs
    }

    [Fact]
    public async Task AFolderThatStaysUnwritableForANewReasonIsStoredAndSentAsync()
    {
        var changes = new[]
        {
            (Before: DirectoryWriteAccess.DiskFull, After: DirectoryWriteAccess.DirectoryMissing),
            (Before: DirectoryWriteAccess.DirectoryMissing, After: DirectoryWriteAccess.DiskFull)
        };
        var wrong = new List<string>();
        foreach (var folder in Enum.GetValues<Folder>())
        {
            foreach (var (before, after) in changes)
            {
                var root = CanceledClearCacheScanTests.NewRoot("permission-cause");
                var cache = Path.Combine(root, "alpha-cache");
                var logs = Path.Combine(root, "alpha-logs");
                Directory.CreateDirectory(cache);
                Directory.CreateDirectory(logs);
                try
                {
                    var full = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var paths = new FullDiskDeleteRoutesTests.FullDiskPaths(root, cache, logs, full);
                    var configuration = new ConfigurationBuilder()
                        .AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            ["LanCache:DataSources:0:Name"] = "alpha",
                            ["LanCache:DataSources:0:CachePath"] = cache,
                            ["LanCache:DataSources:0:LogPath"] = logs,
                            ["LanCache:DataSources:0:Enabled"] = "true"
                        })
                        .Build();
                    var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
                    var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
                    var recorded = (RecordingNotifications)(object)notifications;
                    var monitor = new StalledLogMountBackgroundReadsTests.MonitorRuns(
                        configuration, paths, datasources, notifications, StateTestMethods.CreateStateService(root));
                    var target = folder == Folder.Cache ? cache : logs;

                    SetCause(target, before, full);
                    // The first run learns the datasource and stores its reasons.
                    await monitor.RunAsync();
                    var sentBefore = recorded.Events.Count;
                    SetCause(target, after, full);
                    await monitor.RunAsync();

                    var source = datasources.GetDatasource("alpha")!;
                    var stored = folder == Folder.Cache ? source.CacheWriteAccess : source.LogsWriteAccess;
                    var sent = recorded.Events
                        .Skip(sentBefore)
                        .Count(sentEvent => sentEvent.EventName == SignalREvents.DirectoryPermissionsChanged);
                    if (stored != after || sent != 1)
                    {
                        wrong.Add($"{folder} folder went from {before} to {after}: the monitor stored {stored} and sent "
                            + $"{sent} permission changes where one is due");
                    }
                }
                finally
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a folder that stayed unwritable for a new reason kept its old reason:\n" + string.Join("\n", wrong));
    }

    /// <summary>A full disk keeps the folder and answers the write probe "disk full"; a missing folder is deleted.</summary>
    private static void SetCause(string folder, DirectoryWriteAccess cause, HashSet<string> full)
    {
        if (cause == DirectoryWriteAccess.DiskFull)
        {
            Directory.CreateDirectory(folder);
            full.Add(FullDiskDeleteRoutesTests.Normalize(folder));
            return;
        }

        full.Remove(FullDiskDeleteRoutesTests.Normalize(folder));
        Directory.Delete(folder, recursive: true);
    }
}
