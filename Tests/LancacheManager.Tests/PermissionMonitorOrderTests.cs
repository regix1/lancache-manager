using System.Reflection;
using System.Text.RegularExpressions;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;

namespace LancacheManager.Tests;

/// <summary>
/// The stored write access of a datasource's folders decides whether a clear or a removal is let through, and the
/// permission monitor tells every open page when it changes. The stored answer must be the newest one read, a change
/// must reach the pages while the datasource's log folder does not answer, and a request that stops waiting for a read
/// that answers a moment later is no stall the pages need to hear about.
/// </summary>
[Collection(nameof(MountStallCountCollection))]
public sealed partial class PermissionMonitorOrderTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private enum OlderStores
    {
        BeforeTheFolderChanges,
        BeforeTheNewerCheckReads,
        AfterTheNewerCheckStores
    }

    [Fact]
    public async Task AnOlderWriteCheckNeverReplacesANewerOneAsync()
    {
        var writers = new (string Site, string Name, Func<MountScene, MonitorRuns, Task> Run)[]
        {
            ("DirectoryPermissionMonitorService", "the permission monitor's poll", (_, monitor) => monitor.RunAsync()),
            ("DatasourceService", "a route's permission refresh", (scene, _) => scene.Datasources.RefreshPermissionsAsync())
        };
        Assert.NotEmpty(writers);

        List<string> found = PushOrderSenderCoverageTests.ApiFilesMatching(WriteAccessStore());
        Assert.NotEmpty(found);
        string[] notDriven = found
            .Except(writers.Select(writer => writer.Site), StringComparer.Ordinal)
            .ToArray();
        Assert.True(
            notDriven.Length == 0,
            $"these files store a folder's write access with no writer here to check: {string.Join(", ", notDriven)}");

        var problems = new List<string>();
        for (int olderIndex = 0; olderIndex < writers.Length; olderIndex++)
        {
            for (int newerIndex = 0; newerIndex < writers.Length; newerIndex++)
            {
                // The monitor runs its polls one after another, so two of its polls never overlap.
                if (olderIndex == 0 && newerIndex == 0)
                {
                    continue;
                }

                foreach (bool writableBefore in new[] { false, true })
                {
                    foreach (OlderStores order in Enum.GetValues<OlderStores>())
                    {
                        string? problem = await CheckAsync(writers[olderIndex], writers[newerIndex], writableBefore, order);
                        if (problem is not null)
                        {
                            problems.Add(problem);
                        }
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task ACacheChangeWhileTheLogsStallSinceStartupReachesThePagesAsync()
    {
        await PermissionMonitorAcrossAMountStallTests.EarlierStallsEndAsync();
        var problems = new List<string>();
        foreach (bool changeBeforeFirstPoll in new[] { true, false })
        {
            string when = changeBeforeFirstPoll ? "before the first poll" : "after the first poll";
            using var scene = new MountScene("alpha", "beta");
            scene.State.SetSetupCompleted(true);
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
            RecordingNotifications recorded = (RecordingNotifications)(object)notifications;
            var monitor = new MonitorRuns(scene, notifications);

            // Beta's log folder does not answer from before startup on, so the monitor starts with nothing stored for beta.
            TaskCompletionSource<bool> betaLogs = await StalledCacheMountReasonTests.StallAsync(scene.Datasource("beta").LogPath);
            try
            {
                await Record.ExceptionAsync(() => monitor.RunStartupAsync().WaitAsync(AnswerWindow));
                if (!changeBeforeFirstPoll)
                {
                    await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
                }

                int before = recorded.Events.Count;
                scene.LoseCacheWriteAccess("beta");
                await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
                int sent = recorded.Events
                    .Skip(before)
                    .Count(sentEvent => sentEvent.EventName == SignalREvents.DirectoryPermissionsChanged);
                bool stored = !scene.Datasources.IsCacheWritable("beta");
                if (sent == 0 || !stored)
                {
                    problems.Add(
                        $"(beta's cache lost its write access {when}) with beta's log folder not answering since startup,"
                        + $" the poll after the change sent {sent} permission changes where one is due and stored the lost"
                        + $" write access: {stored}, so every open page keeps offering writes to beta's cache while the"
                        + " server refuses them");
                }
            }
            finally
            {
                betaLogs.TrySetResult(true);
                await Record.ExceptionAsync(() => scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow));
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task ARequestThatStopsWaitingForAReadThatAnswersSendsNoChangeAsync()
    {
        await PermissionMonitorAcrossAMountStallTests.EarlierStallsEndAsync();
        var problems = new List<string>();
        foreach (bool canceledFirst in new[] { true, false })
        {
            string order = canceledFirst
                ? "the request is canceled, then the read answers"
                : "the read answers, then the request is canceled";
            using var scene = new MountScene("alpha");
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
            RecordingNotifications recorded = (RecordingNotifications)(object)notifications;
            var monitor = new MonitorRuns(scene, notifications);
            await monitor.RunAsync().WaitAsync(AnswerWindow);
            int before = recorded.Events.Count;

            // A page asks for the folders' write access and leaves while the read of alpha's log folder is still out.
            scene.StallLogsWriteCheck("alpha", 1);
            using var request = new CancellationTokenSource();
            Task refresh = Task.Run(() => scene.Datasources.RefreshPermissionsAsync(request.Token));
            if (!SpinWait.SpinUntil(() => scene.WaitingReads == 1, AnswerWindow))
            {
                problems.Add($"({order}) the refresh never read alpha's log folder");
                continue;
            }

            if (canceledFirst)
            {
                await request.CancelAsync();
                await Record.ExceptionAsync(() => refresh.WaitAsync(AnswerWindow));
                scene.MountAnswers();
                await scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow);
            }
            else
            {
                scene.MountAnswers();
                await refresh.WaitAsync(AnswerWindow);
                await request.CancelAsync();
            }

            await monitor.RunAsync().WaitAsync(AnswerWindow);
            int sent = recorded.Events
                .Skip(before)
                .Count(sentEvent => sentEvent.EventName == SignalREvents.DirectoryPermissionsChanged);
            if (sent != 0)
            {
                problems.Add(
                    $"({order}) with no folder stalled and no write access changed, the next poll sent {sent} permission"
                    + " changes where none is due, so every open page reloads its config, permissions, log positions and"
                    + " Log Removal counts for nothing");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// The older writer reads alpha's cache folder and holds its answer; the folder's write access then changes and the
    /// newer writer reads and stores it. Null when the stored access ends as the folder is, else what was stored.
    /// </summary>
    private static async Task<string?> CheckAsync(
        (string Site, string Name, Func<MountScene, MonitorRuns, Task> Run) older,
        (string Site, string Name, Func<MountScene, MonitorRuns, Task> Run) newer,
        bool writableBefore,
        OlderStores order)
    {
        using var scene = new MountScene("alpha");
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        var monitor = new MonitorRuns(scene, notifications);
        if (!writableBefore)
        {
            scene.LoseCacheWriteAccess("alpha");
        }

        // Every poll before this one learned the folder as it was.
        await monitor.RunAsync().WaitAsync(AnswerWindow);

        scene.HoldNextCacheAnswer("alpha");
        Task olderRun = Task.Run(() => older.Run(scene, monitor));
        try
        {
            await scene.CacheAnswerRead.WaitAsync(AnswerWindow);
            if (order == OlderStores.BeforeTheFolderChanges)
            {
                scene.ReleaseCacheAnswer();
                await olderRun.WaitAsync(AnswerWindow);
            }

            if (writableBefore)
            {
                scene.LoseCacheWriteAccess("alpha");
            }
            else
            {
                scene.RegainCacheWriteAccess("alpha");
            }

            if (order == OlderStores.BeforeTheNewerCheckReads)
            {
                scene.ReleaseCacheAnswer();
                await olderRun.WaitAsync(AnswerWindow);
            }

            await Task.Run(() => newer.Run(scene, monitor)).WaitAsync(AnswerWindow);
            scene.ReleaseCacheAnswer();
            await olderRun.WaitAsync(AnswerWindow);
        }
        finally
        {
            scene.ReleaseCacheAnswer();
            await Record.ExceptionAsync(() => olderRun.WaitAsync(AnswerWindow));
        }

        bool storedWritable = scene.Datasources.IsCacheWritable("alpha");
        if (storedWritable == !writableBefore)
        {
            return null;
        }

        string change = writableBefore ? "lost" : "regained";
        string stored = order switch
        {
            OlderStores.BeforeTheFolderChanges => "before the folder changed",
            OlderStores.BeforeTheNewerCheckReads => $"before {newer.Name} read the folder",
            _ => $"after {newer.Name} had read and stored the folder"
        };
        string effect = writableBefore
            ? "a clear or removal is let through on a cache it cannot write"
            : "removals are refused with the PUID/PGID advice although the folder was fixed";
        return $"{older.Name} read alpha's cache folder before it {change} its write access and stored that answer {stored};"
            + $" alpha's cache is stored as {(storedWritable ? "writable" : "not writable")} while the folder is"
            + $" {(writableBefore ? "not writable" : "writable")}, so {effect}";
    }

    [GeneratedRegex(@"\.(CacheWriteAccess|LogsWriteAccess)\s*=[^=>]")]
    private static partial Regex WriteAccessStore();
}
