using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.PersistentLoginSessionPinningTests;
using static LancacheManager.Tests.ScheduledPrefillRecoveryTests;

namespace LancacheManager.Tests;

public sealed class ScheduledPrefillSavedLoginTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ScheduledSteamRunWaitsForPersonsSavedLoginAcrossOrdersAsync()
    {
        var failures = new List<string>();
        string[] orders = ["person-cancels-try", "person-queued-before-run", "person-holds-lock-first"];

        foreach (string order in orders)
        {
            bool holdFirstOnly = order != "person-holds-lock-first";
            bool holdStartLogin = order != "person-queued-before-run";
            int prefillCount = 0;
            DaemonAuthState? authAtPrefill = null;
            bool signedIn = false;
            var runStatusRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holdPersonBeforeLock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using SteamRunHarness harness = CreateHarness(holdStartLogin, holdFirstOnly);
            harness.Client.StatusHandler = _ =>
            {
                DaemonStatus status = RunClient.Capabilities(harness.InstanceId);
                bool personLoginCompleted = order == "person-holds-lock-first"
                    ? signedIn
                    : harness.Client.StartLoginCallCount >= (order == "person-cancels-try" ? 2 : 1);
                status.Status = personLoginCompleted ? "logged-in" : "awaiting-login";
                status.ErrorCode = personLoginCompleted ? null : "auth-lost";
                if (order == "person-holds-lock-first" && harness.Client.StartLoginCallCount == 1)
                {
                    runStatusRead.TrySetResult();
                }

                return Task.FromResult<DaemonStatus?>(status);
            };
            harness.Client.PrefillHandler = _ =>
            {
                prefillCount++;
                authAtPrefill = harness.Session.AuthState;
                return Task.FromResult(new PrefillResult { Success = false, ErrorCode = "outcome-unknown" });
            };

            Task<ActionResult<CredentialChallenge>>? personLogin = null;
            Task<ScheduledPrefillServiceRunResult>? scheduledRun = null;

            try
            {
                if (order == "person-cancels-try")
                {
                    scheduledRun = harness.StartRun(CancellationToken.None);
                    await harness.Client.StartLoginEntered.Task.WaitAsync(TestTimeout);

                    // Hold the person's request between canceling the saved-login try and acquiring LoginLock,
                    // while the controller still holds PersistentChangeGate.
                    harness.Session.LoginCancelTask = holdPersonBeforeLock.Task;
                    personLogin = harness.StartPersonsSavedLogin();
                    await harness.Client.CancelLoginEntered.Task.WaitAsync(TestTimeout);

                    // Bounded wait lets the broken path finish as NeedsLogin before the gate releases;
                    // the fixed path waits on PersistentChangeGate and finishes after the person signs in.
                    await Task.WhenAny(scheduledRun, Task.Delay(TimeSpan.FromSeconds(1)));
                    holdPersonBeforeLock.TrySetResult(true);
                }
                else if (order == "person-queued-before-run")
                {
                    harness.Session.LoginCancelTask = holdPersonBeforeLock.Task;
                    personLogin = harness.StartPersonsSavedLogin();
                    await WaitUntilLoginRequestRecordedAsync(harness.Session);

                    scheduledRun = harness.StartRun(CancellationToken.None);
                    await Task.WhenAny(scheduledRun, Task.Delay(TimeSpan.FromSeconds(1)));
                    holdPersonBeforeLock.TrySetResult(true);
                }
                else
                {
                    personLogin = harness.StartPersonsSavedLogin();
                    await harness.Client.StartLoginEntered.Task.WaitAsync(TestTimeout);

                    scheduledRun = harness.StartRun(CancellationToken.None);
                    await runStatusRead.Task.WaitAsync(TestTimeout);
                    signedIn = true;
                    harness.Client.ReleaseStartLogin.TrySetResult();
                }

                ActionResult<CredentialChallenge> loginReply = await personLogin.WaitAsync(TestTimeout);
                ScheduledPrefillServiceRunResult runResult = await scheduledRun.WaitAsync(TestTimeout);

                if (loginReply.Result is not OkObjectResult)
                {
                    failures.Add($"{order}: person login returned {loginReply.Result?.GetType().Name} instead of OkObjectResult.");
                }
                if (runResult == ScheduledPrefillServiceRunResult.NeedsLogin)
                {
                    failures.Add($"{order}: scheduled Steam run ended as NeedsLogin while the person's saved login succeeded (stage={harness.ServiceRun.State.Snapshot.Stage}, stageKey={harness.ServiceRun.State.Snapshot.StageKey}).");
                }
                if (prefillCount != 1 || authAtPrefill != DaemonAuthState.Authenticated)
                {
                    failures.Add($"{order}: expected 1 prefill sent while Authenticated, got prefillCount={prefillCount}, authAtPrefill={authAtPrefill}, runResult={runResult}, stage={harness.ServiceRun.State.Snapshot.Stage}, stageKey={harness.ServiceRun.State.Snapshot.StageKey}.");
                }
            }
            finally
            {
                holdPersonBeforeLock.TrySetResult(true);
                harness.Client.ReleaseStartLogin.TrySetResult();
                harness.CancelRetry();
                if (personLogin is not null)
                {
                    await Task.WhenAny(personLogin);
                }
                if (scheduledRun is not null)
                {
                    await Task.WhenAny(scheduledRun);
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task CancelingScheduledSteamRunStopsWaitingOnSavedLoginTryAsync()
    {
        await using SteamRunHarness harness = CreateHarness(holdStartLogin: true, holdFirstOnly: true);
        harness.Client.StatusHandler = _ =>
        {
            DaemonStatus status = RunClient.Capabilities(harness.InstanceId);
            status.Status = "awaiting-login";
            status.ErrorCode = "auth-lost";
            return Task.FromResult<DaemonStatus?>(status);
        };

        using var runStop = new CancellationTokenSource();
        Task<ScheduledPrefillServiceRunResult> scheduledRun = harness.StartRun(runStop.Token);
        try
        {
            await harness.Client.StartLoginEntered.Task.WaitAsync(TestTimeout);
            await runStop.CancelAsync();

            Task finished = await Task.WhenAny(scheduledRun, Task.Delay(TimeSpan.FromSeconds(2)));
            if (!ReferenceEquals(finished, scheduledRun))
            {
                Assert.Fail("Canceling the scheduled Steam run left it waiting until the saved-login try finished.");
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduledRun);
        }
        finally
        {
            harness.Client.ReleaseStartLogin.TrySetResult();
            harness.CancelRetry();
            if (harness.Session.StartupSignIn is { } tryTask)
            {
                await tryTask.WaitAsync(TestTimeout);
            }
            await Task.WhenAny(scheduledRun);
        }
    }

    private static SteamRunHarness CreateHarness(bool holdStartLogin, bool holdFirstOnly)
    {
        string instanceId = Guid.NewGuid().ToString();
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"scheduled_saved_login_{Guid.NewGuid():N}")
            .Options;
        var contexts = new TestDbContextFactory(dbOptions);
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        var client = new ScriptedLoginDaemonClient
        {
            HoldStartLogin = holdStartLogin,
            HoldFirstStartLoginOnly = holdFirstOnly
        };
        (TestableSteamDaemonService daemon, DaemonSession session) = TestableSteamDaemonService.CreateSessionWithClient(
            client,
            isPersistent: true,
            contexts: contexts,
            cacheStatusClock: clock);
        session.Capabilities = RunClient.Capabilities(instanceId);

        var daemonServices = new SingleDaemonServiceProvider(daemon);
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:EnableAuthentication"] = "true"
            })
            .Build();
        ServiceProvider requestServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IDbContextFactory<AppDbContext>>(contexts)
            .BuildServiceProvider();
        var controller = new PersistentPrefillController(
            daemonServices,
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
            NullLogger<PersistentPrefillController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = requestServices
                }
            }
        };
        controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = Guid.NewGuid(),
            AccountId = Guid.NewGuid(),
            SessionType = SessionType.Admin
        };

        ServiceProvider schedulerServices = new ServiceCollection().BuildServiceProvider();
        ScheduledPrefillService scheduler = CreateScheduler(schedulerServices);
        ScheduledPrefillServiceRun serviceRun = MakeRun("20", platform: PrefillPlatform.Steam);

        return new SteamRunHarness(
            instanceId,
            client,
            daemon,
            session,
            controller,
            scheduler,
            serviceRun,
            daemonServices,
            requestServices,
            schedulerServices);
    }

    private static async Task WaitUntilLoginRequestRecordedAsync(DaemonSession session)
    {
        DateTime deadline = DateTime.UtcNow.Add(TestTimeout);
        while (DateTime.UtcNow < deadline)
        {
            lock (session.PrefillLock)
            {
                if (session.LoginRequests.Count == 1)
                {
                    return;
                }
            }

            await Task.Yield();
        }

        Assert.Fail("The person's login request was not recorded before the timeout.");
    }

    private sealed class SteamRunHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _requestServices;
        private readonly ServiceProvider _schedulerServices;
        private readonly SingleDaemonServiceProvider _daemonServices;
        private readonly MethodInfo _runService;

        public SteamRunHarness(
            string instanceId,
            ScriptedLoginDaemonClient client,
            TestableSteamDaemonService daemon,
            DaemonSession session,
            PersistentPrefillController controller,
            ScheduledPrefillService scheduler,
            ScheduledPrefillServiceRun serviceRun,
            SingleDaemonServiceProvider daemonServices,
            ServiceProvider requestServices,
            ServiceProvider schedulerServices)
        {
            InstanceId = instanceId;
            Client = client;
            Daemon = daemon;
            Session = session;
            Controller = controller;
            Scheduler = scheduler;
            ServiceRun = serviceRun;
            _daemonServices = daemonServices;
            _requestServices = requestServices;
            _schedulerServices = schedulerServices;
            _runService = typeof(ScheduledPrefillService).GetMethod("RunServiceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        }

        public string InstanceId { get; }
        public ScriptedLoginDaemonClient Client { get; }
        public TestableSteamDaemonService Daemon { get; }
        public DaemonSession Session { get; }
        public PersistentPrefillController Controller { get; }
        public ScheduledPrefillService Scheduler { get; }
        public ScheduledPrefillServiceRun ServiceRun { get; }

        public Task<ActionResult<CredentialChallenge>> StartPersonsSavedLogin()
            => Controller.StartLoginAsync(
                new PersistentLoginRequest
                {
                    Service = PrefillPlatform.Steam,
                    SessionId = Session.Id,
                    LoginId = Guid.NewGuid()
                },
                CancellationToken.None);

        public Task<ScheduledPrefillServiceRunResult> StartRun(CancellationToken cancellationToken)
        {
            ScheduledPrefillServiceRun run = ServiceRun with { Token = cancellationToken };
            return (Task<ScheduledPrefillServiceRunResult>)_runService.Invoke(
                Scheduler,
                [
                    run,
                    _daemonServices,
                    DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                    ScheduledPrefillConfigFactory.CreateDefault(),
                    null
                ])!;
        }

        public void CancelRetry()
        {
            CancellationTokenSource? retryStop;
            lock (Session.PrefillLock)
            {
                retryStop = Session.SignInAgainCancel;
            }
            retryStop?.Cancel();
        }

        public async ValueTask DisposeAsync()
        {
            Task? retry;
            lock (Session.PrefillLock)
            {
                retry = Session.SignInAgainAfterDrop;
            }
            if (retry is not null)
            {
                await Task.WhenAny(retry);
            }

            Scheduler.Dispose();
            await _schedulerServices.DisposeAsync();
            await _requestServices.DisposeAsync();
            Daemon.Dispose();
        }
    }
}
