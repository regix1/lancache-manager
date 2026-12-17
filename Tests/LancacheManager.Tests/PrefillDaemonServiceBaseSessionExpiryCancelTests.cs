using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

[Collection(nameof(AutoShareCollection))]
public sealed class PrefillDaemonServiceBaseSessionExpiryCancelTests
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task ProcessSessionExpiryAsync_OverdueCancelLockWait_StopsWhenCallerCancelsAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        fixture.Client.CompleteCancellation = false;
        DaemonRun run = await fixture.StartAsync("10");
        await fixture.Daemon.CancelPrefillRunAsync(fixture.Session.Id, run.PrefillRunId, true);
        run.CancelDeadlineUtc = DateTime.UtcNow - TimeSpan.FromSeconds(1);
        fixture.Session.NextRecoveryAtUtc = DateTime.MaxValue;

        await run.PrefillWork.WaitAsync();
        try
        {
            using var hostStop = new CancellationTokenSource();
            hostStop.Cancel();

            Task<PrefillSessionExpiryResult> pass = fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow, hostStop.Token);
            Task completed = await Task.WhenAny(pass, Task.Delay(WaitBound));
            Assert.True(completed == pass, "Overdue cancel sweep kept waiting on PrefillWork after the caller canceled.");
            Exception? stopped = await Record.ExceptionAsync(() => pass);
            Assert.IsAssignableFrom<OperationCanceledException>(stopped);
            Assert.False(run.Completion.Task.IsCompleted);
        }
        finally
        {
            run.PrefillWork.Release();
        }
    }

    [Fact]
    public async Task ProcessSessionExpiryAsync_AbandonedLoginCancel_StopsWhenCallerCancelsAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) =
            PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        session.AuthState = DaemonAuthState.UsernameRequired;
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;

        using var hostStop = new CancellationTokenSource();
        Task<PrefillSessionExpiryResult> pass = daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1), hostStop.Token);
        try
        {
            await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            hostStop.Cancel();

            Task completed = await Task.WhenAny(pass, Task.Delay(WaitBound));
            Assert.True(completed == pass, "Abandoned login cancel kept waiting on the daemon after the caller canceled.");
            Exception? stopped = await Record.ExceptionAsync(() => pass);
            Assert.IsAssignableFrom<OperationCanceledException>(stopped);
        }
        finally
        {
            client.ReleaseCancelLogin.TrySetResult();
            await Record.ExceptionAsync(() => pass);
        }
    }
}
