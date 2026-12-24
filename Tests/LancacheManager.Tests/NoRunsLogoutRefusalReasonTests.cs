using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A persistent session with no runs that is signing out refuses new work while the daemon's logout is out. What a
/// caller is told in that window must be true: a Start is not "outcome unknown", a sign-in step and a second Logout are
/// not "session was replaced", and a schedule delete is not "active or recovering". The daemon's own signed-out push
/// that lands in that window still counts when the logout is then aborted or fails.
/// </summary>
public sealed class NoRunsLogoutRefusalReasonTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StartAndSignInStepDuringNoRunsLogout_AreNotToldOutcomeUnknownOrSessionReplacedAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var proxy = HoldLogout(fixture);
        var logout = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id, CancellationToken.None);
        await proxy.LogoutEntered.Task.WaitAsync(Bound);

        var startError = await Record.ExceptionAsync(async () =>
            await fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent").WaitAsync(Bound));
        var signInError = await Record.ExceptionAsync(async () =>
            await fixture.Daemon.ProvideCredentialAsync(
                fixture.Session.Id, PersistentLoginSessionPinningTests.NewChallenge("code", "2fa"), "12345").WaitAsync(Bound));

        proxy.ReleaseLogout.TrySetResult();
        await logout.WaitAsync(Bound);

        var wrong = new List<string>();
        if (startError is DaemonCommandException { ErrorCode: "outcome-unknown" })
        {
            wrong.Add("the Start was answered outcome-unknown though no run was added");
        }
        if (startError is null)
        {
            wrong.Add("the Start was admitted during the logout");
        }
        if (IsSessionReplaced(signInError))
        {
            wrong.Add("the sign-in step was answered errors.prefill.sessionReplaced though the session was not replaced");
        }
        Assert.True(wrong.Count == 0, "during a no-runs persistent logout: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task ScheduleDeleteDuringNoRunsLogout_IsNotRefusedAsActiveOrRecoveringAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var proxy = HoldLogout(fixture);
        using var context = new ScheduledPrefillServiceTests.TempStateServiceContext();
        context.StateService.SetScheduledPrefillConfig(ScheduledPrefillConfigFactory.CreateDefault());
        var scheduleId = context.StateService.GetScheduledPrefillConfig().Steam.Schedules[0].Id;
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        await using var services = new ServiceCollection().AddSingleton(fixture.Daemon)
            .AddSingleton<IUnifiedOperationTracker>(tracker)
            .AddSingleton(DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>())
            .BuildServiceProvider();
        using var runtime = new ScheduledPrefillService(NullLogger<ScheduledPrefillService>.Instance,
            services.GetRequiredService<IServiceScopeFactory>(), context.StateService);

        var logout = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id, CancellationToken.None);
        await proxy.LogoutEntered.Task.WaitAsync(Bound);
        var deleteError = Record.Exception(() => runtime.UpdateConfig(config =>
        {
            foreach (var service in config.GetServicesInRunOrder())
            {
                service.Schedules.RemoveAll(schedule => schedule.Id == scheduleId);
            }
            return config;
        }));
        proxy.ReleaseLogout.TrySetResult();
        await logout.WaitAsync(Bound);

        Assert.True(deleteError is not ConflictException,
            "a schedule delete during a no-runs persistent logout was refused: " + deleteError?.Message);
    }

    [Fact]
    public async Task SecondLogoutDuringNoRunsLogout_IsNotToldSessionReplacedAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var proxy = HoldLogout(fixture);
        var first = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id, CancellationToken.None);
        await proxy.LogoutEntered.Task.WaitAsync(Bound);

        var second = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id, CancellationToken.None);
        var settledEarly = await Task.WhenAny(second, Task.Delay(250)) == second;
        proxy.ReleaseLogout.TrySetResult();
        await first.WaitAsync(Bound);
        var secondError = await Record.ExceptionAsync(async () => await second.WaitAsync(Bound));

        Assert.False(IsSessionReplaced(secondError),
            $"a second Logout during a no-runs persistent logout was answered errors.prefill.sessionReplaced "
            + $"(answered while the first was out: {settledEarly}) though the session was not replaced");
    }

    [Fact]
    public async Task DaemonSignedOutPushDuringNoRunsLogout_StillShowsSignedOutWhenTheLogoutAbortsOrFailsAsync()
    {
        var wrong = new List<string>();
        foreach (var aborted in new[] { true, false })
        {
            foreach (var pushFirst in new[] { true, false })
            {
                var label = $"{(aborted ? "aborted" : "failed")} logout, push {(pushFirst ? "before" : "after")} its end";
                await using var fixture = await RunFixture.CreateAsync(persistent: true);
                var proxy = HoldLogout(fixture);
                using var abort = new CancellationTokenSource();
                var logout = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id, abort.Token);
                await proxy.LogoutEntered.Task.WaitAsync(Bound);

                // The daemon has forgotten its account: its push and any later status read both say so.
                var signedOut = proxy.Advertised();
                signedOut.Status = "awaiting-login";
                proxy.Status = signedOut;

                if (pushFirst)
                {
                    await PushAsync(fixture, signedOut);
                }
                if (aborted)
                {
                    await abort.CancelAsync();
                }
                else
                {
                    proxy.ReleaseLogout.TrySetException(new TimeoutException("logout reply not read in time"));
                }
                await Record.ExceptionAsync(async () => await logout.WaitAsync(Bound));
                if (!pushFirst)
                {
                    await PushAsync(fixture, signedOut);
                }

                if (fixture.Session.AuthState == DaemonAuthState.Authenticated)
                {
                    wrong.Add($"{label}: the session is still shown signed in");
                }
            }
        }

        Assert.True(wrong.Count == 0,
            "the daemon signed out during a no-runs persistent logout but the manager kept it signed in: "
            + string.Join("; ", wrong));
    }

    private static LogoutClosesRunAdmissionTests.HeldLogoutRunClient HoldLogout(RunFixture fixture)
    {
        var client = DispatchProxy.Create<IDaemonClient, LogoutClosesRunAdmissionTests.HeldLogoutRunClient>();
        var proxy = (LogoutClosesRunAdmissionTests.HeldLogoutRunClient)(object)client;
        fixture.Session.Client = client;
        fixture.Session.Capabilities = proxy.Advertised();
        return proxy;
    }

    private static Task PushAsync(RunFixture fixture, DaemonStatus status)
        => DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ApplyStatusAsync", fixture.Session, status, null);

    private static bool IsSessionReplaced(Exception? error)
        => error is ConflictException { StageKey: "errors.prefill.sessionReplaced" };
}
