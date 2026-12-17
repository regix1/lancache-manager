using System.Reflection;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// A persistent session's logout closes run admission under <c>PrefillLock</c> even when <c>session.Runs</c> starts
/// empty, so a Start that arrives while the logout round-trip is out is refused before adding a run that the daemon's
/// logout would immediately end, and admission reopens after the logout finishes.
/// </summary>
public sealed class LogoutClosesRunAdmissionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AStartDuringAnIdlePersistentLogout_IsRefusedBeforeAddingARun_AndAdmissionReopensAfterwardsAsync()
    {
        var failures = new List<string>();
        await CheckOrderAsync(logoutSucceeds: true, failures);
        await CheckOrderAsync(logoutSucceeds: false, failures);

        Assert.True(failures.Count == 0,
            "a persistent logout with no active runs left run admission open while the daemon logout was in flight: "
            + string.Join("; ", failures));
    }

    private static async Task CheckOrderAsync(bool logoutSucceeds, List<string> failures)
    {
        var label = logoutSucceeds ? "confirmed logout" : "unconfirmed logout";
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var client = DispatchProxy.Create<IDaemonClient, HeldLogoutRunClient>();
        var proxy = (HeldLogoutRunClient)(object)client;
        proxy.LogoutSucceeds = logoutSucceeds;
        fixture.Session.Client = client;
        fixture.Session.Capabilities = proxy.Advertised();

        var logoutTask = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id, CancellationToken.None);
        await proxy.LogoutEntered.Task.WaitAsync(Bound);

        var startTask = fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent");
        // Without AdmissionClosed, Start adds its run synchronously under PrefillLock and then waits on
        // PersistentChangeGate or sends PrefillAsync; with AdmissionClosed, Start is refused immediately with
        // session.Runs still empty, for the logout and not as an unknown outcome.
        var completedEarly = await Task.WhenAny(startTask, Task.Delay(250)) == startTask;
        var runsDuringLogout = fixture.Session.Runs.Count;
        var closedDuringLogout = fixture.Session.AdmissionClosed;

        proxy.ReleaseLogout.TrySetResult();
        var logoutResult = await logoutTask.WaitAsync(Bound);
        Assert.Equal(logoutSucceeds, logoutResult.LoggedOut);

        var startError = await Record.ExceptionAsync(async () => await startTask.WaitAsync(Bound));

        if (!closedDuringLogout || runsDuringLogout > 0 || !completedEarly
            || startError is not ConflictException { StageKey: "errors.prefill.persistentContainerBusy" })
        {
            failures.Add(
                $"{label}: AdmissionClosed={closedDuringLogout}, RunsDuringLogout={runsDuringLogout}, "
                + $"CompletedDuringLogout={completedEarly}, StartOutcome={startError?.GetType().Name ?? "succeeded"} "
                + $"({(startError as DaemonCommandException)?.ErrorCode ?? startError?.Message ?? "sent"})");
        }

        if (fixture.Session.AdmissionClosed)
        {
            failures.Add($"{label}: AdmissionClosed stayed true after logout returned");
        }
    }

    internal class HeldLogoutRunClient : RunClient
    {
        public bool LogoutSucceeds { get; set; }
        public TaskCompletionSource LogoutEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseLogout { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDaemonClient.LogoutWithReasonAsync))
            {
                return RunLogoutAsync((CancellationToken)args![0]!);
            }

            return base.Invoke(targetMethod, args);
        }

        private async Task<LogoutOutcome> RunLogoutAsync(CancellationToken cancellationToken)
        {
            LogoutEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await ReleaseLogout.Task.WaitAsync(cancellationToken);
            return new LogoutOutcome(LogoutSucceeds, false);
        }
    }
}
