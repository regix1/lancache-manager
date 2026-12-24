using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // "Use my saved login" that is refused, or gets no answer, before its sign-in begins ends its run as failed with a
    // reason. Nobody canceled it, so the run never ends as canceled, also after a person's earlier Cancel that worked.
    [Theory]
    [InlineData("the earlier sign-in's cancel goes unanswered")]
    [InlineData("the earlier sign-in's cancel goes unanswered after a Cancel that worked")]
    [InlineData("the daemon reports a sign-in running")]
    [InlineData("the saved login is gone")]
    [InlineData("the status read times out")]
    [InlineData("the status read loses the connection")]
    public async Task ASavedLogInRefusedBeforeItsSignInNeverEndsAsCanceledAsync(string refusal)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient();
        using var s = await StartSignedInSteamAsync(client, operationTracker: tracker);
        if (refusal == "the earlier sign-in's cancel goes unanswered after a Cancel that worked")
        {
            await CancelAPersonsSignInAsync(s, client);
        }
        else
        {
            await client.RaiseStatusAsync(LogOffStatus(s.Instance));
        }
        Assert.Equal(DaemonAuthState.NotAuthenticated, s.Session.AuthState);
        s.Daemon.HeldSavedLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first read of the press answers; the one that decides whether a saved login may start is the second.
        var reads = 0;
        switch (refusal)
        {
            case "the daemon reports a sign-in running":
                client.StatusHandler = _ =>
                {
                    var status = LogOffStatus(s.Instance);
                    status.Status = "logging-in";
                    return Task.FromResult<DaemonStatus?>(status);
                };
                break;
            case "the saved login is gone":
                s.Daemon.HeldSavedLogin = null;
                break;
            case "the status read times out":
                client.StatusHandler = _ => ++reads == 1
                    ? Task.FromResult<DaemonStatus?>(LogOffStatus(s.Instance))
                    : Task.FromException<DaemonStatus?>(new OperationCanceledException("No answer in time.", new TimeoutException()));
                break;
            case "the status read loses the connection":
                client.StatusHandler = _ => ++reads == 1
                    ? Task.FromResult<DaemonStatus?>(LogOffStatus(s.Instance))
                    : Task.FromException<DaemonStatus?>(new IOException("The daemon connection was lost."));
                break;
            default:
                client.CancelAcknowledged = false;
                break;
        }
        var ended = new List<OperationInfo>();
        tracker.OperationCompleting += ended.Add;

        var refused = await Record.ExceptionAsync(() => s.Daemon.ReusePersistentIntegrationLoginAsync(
            s.Session.Id, null, () => { }, Guid.NewGuid(),
            lease: new IntegrationLease(s.Daemon, 0, null, () => { }, () => { }),
            loginId: Guid.NewGuid()).WaitAsync(TestTimeout));

        Assert.NotNull(refused);
        Assert.False(s.Daemon.SavedLoginEntered.Task.IsCompleted);
        var run = Assert.Single(ended);
        Assert.Equal(OperationType.PrefillLogin, run.Type);
        Assert.True(run.Status == OperationStatus.Failed,
            $"{refusal}: nobody canceled this Log in, but its run ended as {run.Status} (the press was answered with {refused.GetType().Name} '{(refused as ConflictException)?.StageKey}')");
        Assert.False(string.IsNullOrEmpty(run.FailureReason?.StageKey), $"{refusal}: the failed run names no reason");
    }
}
