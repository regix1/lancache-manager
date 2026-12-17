using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// Test classes that count the permission changes the monitor sends while a log mount stalls and answers again. The
/// stalls the mount keeps are process-wide, so a class of another collection starting or ending one between two polls
/// would add a change these classes did not cause. A collection with parallelization disabled runs after every
/// parallel collection has finished, one collection at a time.
/// </summary>
[CollectionDefinition(nameof(MountStallCountCollection), DisableParallelization = true)]
public sealed class MountStallCountCollection { }

/// <summary>
/// The permission monitor tells every open page when a datasource's folders change, and the pages re-read what they
/// show. A stalled log mount of one datasource must not hold back another datasource's change, and the end of a stall
/// must reach the pages too, so a row that showed "not answering" clears once the folder answers.
/// </summary>
[Collection(nameof(MountStallCountCollection))]
public sealed class PermissionMonitorAcrossAMountStallTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ADatasourceFirstSeenWhileAnotherStallsIsStoredAndSentOnceAsync()
    {
        await EarlierStallsEndAsync();
        using var scene = new StalledLogMountBackgroundReadsTests.MountScene("alpha", "beta");
        scene.State.SetSetupCompleted(true);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        RecordingNotifications recorded = (RecordingNotifications)(object)notifications;
        var monitor = new StalledLogMountBackgroundReadsTests.MonitorRuns(scene, notifications);
        int PermissionChangesSince(int from) => recorded.Events
            .Skip(from)
            .Count(sentEvent => sentEvent.EventName == SignalREvents.DirectoryPermissionsChanged);

        // Alpha's log folder does not answer at startup, so the monitor starts with nothing stored for alpha.
        TaskCompletionSource<bool> alphaMount = await StalledCacheMountReasonTests.StallAsync(scene.Datasource("alpha").LogPath);
        await Record.ExceptionAsync(() => monitor.RunStartupAsync().WaitAsync(AnswerWindow));
        alphaMount.TrySetResult(true);
        await scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow);

        // Alpha answers now, having lost write access to its cache, while beta's log folder stops answering.
        scene.LoseCacheWriteAccess("alpha");
        TaskCompletionSource<bool> betaMount = await StalledCacheMountReasonTests.StallAsync(scene.Datasource("beta").LogPath);
        try
        {
            int beforeFirst = recorded.Events.Count;
            await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
            int sentByFirst = PermissionChangesSince(beforeFirst);
            bool alphaStored = !scene.Datasources.IsCacheWritable("alpha");

            int beforeSecond = recorded.Events.Count;
            await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
            int sentBySecond = PermissionChangesSince(beforeSecond);

            Assert.True(
                sentByFirst == 1 && alphaStored && sentBySecond == 0,
                "with beta's log folder not answering, the poll that first heard alpha's folders (alpha's cache no longer"
                + $" writable) sent {sentByFirst} permission changes where one is due and stored alpha's lost cache write"
                + $" access: {alphaStored}; the next poll, with nothing new, sent {sentBySecond} where none is due. So the"
                + " pages keep offering writes to alpha's cache for as long as beta's mount stays stalled");
        }
        finally
        {
            betaMount.TrySetResult(true);
        }
    }

    [Fact]
    public async Task TheEndOfALogMountStallIsSentToThePagesAsync()
    {
        await EarlierStallsEndAsync();
        using var scene = new StalledLogMountBackgroundReadsTests.MountScene("alpha");
        scene.State.SetSetupCompleted(true);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        RecordingNotifications recorded = (RecordingNotifications)(object)notifications;
        var monitor = new StalledLogMountBackgroundReadsTests.MonitorRuns(scene, notifications);
        await monitor.RunAsync().WaitAsync(AnswerWindow);

        // Between two polls, a read of alpha's log folder (the config route's, say) stops answering, and the page shows
        // the folder as not answering; then the folder answers. Its write access never changed.
        TaskCompletionSource<bool> alphaMount = await StalledCacheMountReasonTests.StallAsync(scene.Datasource("alpha").LogPath);
        await Record.ExceptionAsync(() =>
            LogMount.AskAsync(() => true, scene.Datasource("alpha").LogPath, CancellationToken.None));
        alphaMount.TrySetResult(true);
        await scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow);

        int before = recorded.Events.Count;
        await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow));
        int sent = recorded.Events
            .Skip(before)
            .Count(sentEvent => sentEvent.EventName == SignalREvents.DirectoryPermissionsChanged);

        Assert.True(
            sent == 1,
            $"the first poll after alpha's log folder answered again sent {sent} permission changes where one is due, so"
            + " no page re-reads its config and alpha's row keeps saying the log folder is not answering");
    }

    /// <summary>
    /// Waits for reads an earlier class left on any mount to end, so their end does not land between this class's polls.
    /// A read that never ends changes nothing later, so the wait is bounded.
    /// </summary>
    internal static async Task EarlierStallsEndAsync() =>
        await Record.ExceptionAsync(() =>
            StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(string.Empty).WaitAsync(AnswerWindow));
}
