using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A full reset clears the User sessions and the log rows together. Once its delete has committed the
/// sessions are gone whatever happens next, so every window has to hear <c>UserSessionsCleared</c> and
/// lose its live connection even when a later step fails. The step that fails here is the save of the
/// cleared log positions to <c>state.json</c> (a full disk or a read-only data folder), which runs right
/// after the commit.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetFailedAfterCommitSignsOutTests
{
    [Fact]
    public async Task ResetThatFailsAfterItsSessionDeleteCommits_StillSignsEveryWindowOutAsync()
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, FailStateWritesAtCleanupProxy>();
        var sent = (FailStateWritesAtCleanupProxy)(object)notifications;
        await using var scene = await DatabaseResetCommitEndingTests.ResetScene.CreateAsync(notifications);
        sent.State = scene.State;

        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var seed = new AppDbContext(scene.Database.Options))
        {
            seed.UserSessions.Add(new UserSession
            {
                Id = sessionId,
                SessionTokenHash = "hash-" + sessionId.ToString("N"),
                SessionType = SessionType.Guest,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddDays(1),
                LastSeenAtUtc = now
            });
            await seed.SaveChangesAsync();
        }

        // The guest's window holds a live connection under its session.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scene.Connections.RegisterConnection(sessionId, "the guest's window", () => closed.TrySetResult());

        await DatabaseResetSessionsClearedTests.RunResetAsync(
            scene.Service,
            scene.OperationId,
            ["UserSessions", "LogEntries"],
            CancellationToken.None);

        Assert.True(sent.Armed, "the reset never reported its file cleanup, so the state write failure was never injected");
        Assert.True(scene.RefusedWrites > 0, "no state write was refused after the commit, so the reset never met the failure");
        await using (var read = new AppDbContext(scene.Database.Options))
            Assert.False(
                await read.UserSessions.AnyAsync(row => row.Id == sessionId),
                "the guest's session row is still there, so the delete did not commit before the failure");

        var wrong = new List<string>();
        if (!sent.Invocations.Any(call =>
                call.Method == nameof(ISignalRNotificationService.NotifyGroupAsync)
                && Equals(call.Args[0], DownloadHub.SessionGroup(sessionId))
                && Equals(call.Args[1], SignalREvents.UserSessionsCleared)))
            wrong.Add("the guest's window was not sent UserSessionsCleared, so the guest's window stays drawn signed in on a deleted session");
        if (!closed.Task.IsCompleted)
            wrong.Add("the guest's live connection is still open");
        Assert.True(
            wrong.Count == 0,
            $"the reset deleted the sessions and then failed ({scene.Tracker.GetOperation(scene.OperationId)?.Status}): {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Makes every state write fail from the reset's file cleanup on. That report is the last step before
    /// the delete commits, and no state write runs between it and the commit.
    /// </summary>
    internal class FailStateWritesAtCleanupProxy : RecordingNotificationProxy
    {
        public ScheduledPrefillServiceTests.TestStateService? State { get; set; }

        public bool Armed { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is [_, DatabaseResetProgress { StageKey: "signalr.dbReset.cleanup" }])
            {
                State!.FailWrites = true;
                Armed = true;
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
