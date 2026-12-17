using LancacheManager.Models;

namespace LancacheManager.Tests;

// The startup recovery keeps running after the startup run that launched it has ended, so a host stop that
// comes after that run must still end it, wherever the recovery is waiting.
public sealed class StartupRecoveryShutdownTests : IDisposable
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private readonly string _root;

    public StartupRecoveryShutdownTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-recovery-stop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // false: the host stops while the recovery still waits for setup to finish.
    // true: setup is finished and the host stops while the recovery's orphaned corruption cleanup runs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostStopAfterTheStartupRunEndsTheStartupRecoveryAsync(bool setupCompleted)
    {
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(
            Path.Combine(_root, setupCompleted ? "cleanup" : "setup"),
            start: false,
            clearOrphaned: async cancellationToken =>
            {
                cleanupEntered.TrySetResult();
                // The cleanup step holds until its token is canceled.
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });
        harness.StateService.SetSetupCompleted(setupCompleted);

        var startupRunEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopRunEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Owner.RunCompleted = (notice, _, _, _, _, _) =>
        {
            if (notice.Trigger == RunTrigger.Startup)
            {
                startupRunEnded.TrySetResult();
            }
            else if (notice.Trigger == RunTrigger.Manual)
            {
                loopRunEnded.TrySetResult();
            }
        };

        await harness.Owner.StartAsync(CancellationToken.None);
        await startupRunEnded.Task.WaitAsync(AnswerWindow);
        // A Run Now asked after the startup run ended is run by the schedule's loop, which the service reaches
        // only once it has left the startup run behind.
        await harness.Owner.TryTriggerImmediateRunAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual));
        await loopRunEnded.Task.WaitAsync(AnswerWindow);
        if (setupCompleted)
        {
            await cleanupEntered.Task.WaitAsync(AnswerWindow);
        }

        // A host stop: the application's stopping token fires, then every hosted service stops.
        harness.Lifetime.StopApplication();
        await harness.Owner.StopAsync(CancellationToken.None);

        Exception? outcome = await Record.ExceptionAsync(
            () => KeylessRepairUpgradeStartTests.WaitForRecoveryAsync(harness.Owner));
        Assert.False(
            outcome is TimeoutException,
            "the host stopped after its startup run had ended, and the startup recovery, "
            + (setupCompleted ? "running its orphaned corruption cleanup" : "waiting for setup to finish")
            + ", was still running 10 seconds later");
        Assert.True(outcome is null or OperationCanceledException, outcome?.ToString());
    }
}
