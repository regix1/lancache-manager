using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A persistent logout closes admission and marks itself as a logout in one step under <c>PrefillLock</c>. A reader that
/// decides on that pair while the logout is still inside the lock, having stored the first but not yet the second, must
/// not answer as if an image replace had closed admission: a schedule delete is not refused as "active or recovering",
/// a Start is refused for the logout, the daemon's own signed-out push still counts when the logout then fails, and
/// the sign-in state push still goes out.
/// </summary>
public sealed class LogoutPairReadersTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadWindow = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task ReadersOfTheLogoutPairWhileTheLogoutHoldsTheLockSeeTheWholeLogoutAsync()
    {
        var wrong = new List<string>();

        await using (var fixture = await RunFixture.CreateAsync(persistent: true))
        {
            using var context = new ScheduledPrefillServiceTests.TempStateServiceContext();
            context.StateService.SetScheduledPrefillConfig(ScheduledPrefillConfigFactory.CreateDefault());
            var scheduleId = context.StateService.GetScheduledPrefillConfig().Steam.Schedules[0].Id;
            await using var services = new ServiceCollection().AddSingleton(fixture.Daemon)
                .AddSingleton<IUnifiedOperationTracker>(
                    new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance))
                .AddSingleton(DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>())
                .BuildServiceProvider();
            using var runtime = new ScheduledPrefillService(NullLogger<ScheduledPrefillService>.Instance,
                services.GetRequiredService<IServiceScopeFactory>(), context.StateService);

            var logout = new HalfStoredLogout(fixture.Session);
            var delete = Task.Run(() => Record.Exception(() => runtime.UpdateConfig(config =>
            {
                foreach (var service in config.GetServicesInRunOrder())
                {
                    service.Schedules.RemoveAll(schedule => schedule.Id == scheduleId);
                }
                return config;
            })));
            await Task.WhenAny(delete, Task.Delay(ReadWindow));
            logout.FinishStores();
            var deleteError = await delete.WaitAsync(Bound);
            logout.Fail();

            if (deleteError is ConflictException)
            {
                wrong.Add("schedule delete: refused as \"" + deleteError.Message + "\"");
            }
        }

        await using (var fixture = await RunFixture.CreateAsync(persistent: true))
        {
            // The daemon has forgotten its account: its push and any later status read both say so.
            var signedOut = fixture.Client.Advertised();
            signedOut.Status = "awaiting-login";
            fixture.Client.Status = signedOut;

            var logout = new HalfStoredLogout(fixture.Session);
            var push = Task.Run(() => DaemonTestMethods.InvokePrivateHandlerAsync(
                fixture.Daemon, "ApplyStatusAsync", fixture.Session, signedOut, null));
            await Task.WhenAny(push, Task.Delay(ReadWindow));
            logout.FinishStores();
            await push.WaitAsync(Bound);
            logout.Fail();

            if (fixture.Session.AuthState == DaemonAuthState.Authenticated)
            {
                wrong.Add("signed-out push: dropped, so the failed logout leaves the session shown signed in");
            }
        }

        await using (var fixture = await RunFixture.CreateAsync(persistent: true))
        {
            // A session whose capabilities are not read yet: its Start reads the daemon's status, then waits for the
            // recovery pass the test holds, and decides on the pair once that pass lets go.
            fixture.Client.Status = fixture.Client.Advertised();
            fixture.Session.Capabilities = null;
            await fixture.Session.RecoveryWork.WaitAsync();
            var start = Task.Run(() => fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent"));
            await Task.WhenAny(start, Task.Delay(ReadWindow));

            var logout = new HalfStoredLogout(fixture.Session);
            fixture.Session.RecoveryWork.Release();
            await Task.WhenAny(start, Task.Delay(ReadWindow));
            logout.FinishStores();
            var startError = await Record.ExceptionAsync(async () => await start.WaitAsync(Bound));
            logout.Fail();

            if (!IsLogoutRefusal(startError))
            {
                wrong.Add("Start before the capabilities read: answered " + Describe(startError));
            }
        }

        await using (var fixture = await RunFixture.CreateAsync(persistent: true))
        {
            // The Start is admitted, then waits for the persistent change gate the test holds, and decides on the pair
            // once the gate lets it in.
            var held = await fixture.Daemon.PersistentChangeGate.EnterChangeAsync(CancellationToken.None);
            var start = Task.Run(() => fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent"));
            await Task.WhenAny(start, Task.Delay(ReadWindow));

            var logout = new HalfStoredLogout(fixture.Session);
            await held.DisposeAsync();
            await Task.WhenAny(start, Task.Delay(ReadWindow));
            logout.FinishStores();
            var startError = await Record.ExceptionAsync(async () => await start.WaitAsync(Bound));
            logout.Fail();

            if (!IsLogoutRefusal(startError))
            {
                wrong.Add("Start held at the change gate: answered " + Describe(startError));
            }
        }

        await using (var fixture = await RunFixture.CreateAsync(persistent: true))
        {
            // The logout signed the session out; that change goes to every window.
            fixture.Session.AuthState = DaemonAuthState.NotAuthenticated;
            var logout = new HalfStoredLogout(fixture.Session);
            var push = Task.Run(() => DaemonTestMethods.InvokePrivateHandlerAsync(
                fixture.Daemon, "NotifyAuthStateChangeAsync", fixture.Session));
            await Task.WhenAny(push, Task.Delay(ReadWindow));
            logout.FinishStores();
            await push.WaitAsync(Bound);
            logout.Fail();

            if (!fixture.Recorder.Invocations.ToArray().Any(call =>
                    call.Args.Length > 0 && call.Args[0] as string == SignalREvents.AuthStateChanged))
            {
                wrong.Add("sign-in state push: dropped, so no window hears the session signed out");
            }
        }

        Assert.True(wrong.Count == 0,
            "a reader saw the logout's admission closed without its logout mark: " + string.Join("; ", wrong));
    }

    private static bool IsLogoutRefusal(Exception? error)
        => error is ConflictException { StageKey: "errors.prefill.persistentContainerBusy" };

    private static string Describe(Exception? error)
        => error is null ? "admitted" : $"{error.GetType().Name} {(error as DaemonCommandException)?.ErrorCode}".TrimEnd();

    /// <summary>
    /// The logout's step under <c>PrefillLock</c>, held on its own thread after its first store
    /// (<c>AdmissionClosed</c>) until the test lets it store the second (<c>LoggingOut</c>) and leave the lock. A failed
    /// logout then reopens admission, as the logout does when the daemon's logout command fails.
    /// </summary>
    private sealed class HalfStoredLogout
    {
        private readonly DaemonSession _session;
        private readonly ManualResetEventSlim _finish = new();
        private readonly Thread _thread;

        public HalfStoredLogout(DaemonSession session)
        {
            _session = session;
            using var stored = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                lock (session.PrefillLock)
                {
                    session.LoginSettled = false;
                    session.AdmissionClosed = true;
                    stored.Set();
                    _finish.Wait();
                    session.LoggingOut = true;
                }
            });
            _thread.Start();
            stored.Wait(Bound);
        }

        public void FinishStores()
        {
            _finish.Set();
            _thread.Join(Bound);
            _finish.Dispose();
        }

        public void Fail()
        {
            lock (_session.PrefillLock)
            {
                _session.AdmissionClosed = false;
                _session.LoggingOut = false;
                _session.LoginSettled = true;
            }
        }
    }
}
