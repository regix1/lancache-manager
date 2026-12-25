using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.PersistentLoginChallengeResumeTests;
using static LancacheManager.Tests.PersistentLoginSessionPinningTests;

namespace LancacheManager.Tests;

public sealed class PrefillLoginStateTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task BannedSteamNamePrompt_ResumePushesChallengeAndAwaitingLoginClearsPromptAsync()
    {
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"banned_steam_prompt_{Guid.NewGuid():N}")
            .Options;
        var contexts = new TestDbContextFactory(dbOptions);
        await using (AppDbContext db = await contexts.CreateDbContextAsync())
        {
            db.BannedPrefillUsers.Add(new BannedPrefillUser
            {
                Username = "banneduser",
                BannedBy = "admin",
                BannedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var recorder = (RecordingNotificationProxy)(object)notifications;
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new MultiCallChallengeDaemonClient();
        (TestableSteamDaemonService daemon, DaemonSession session) = TestableSteamDaemonService.CreateSessionWithClient(
            client,
            isPersistent: true,
            notifications: notifications,
            contexts: contexts,
            operationTracker: tracker);
        using TestableSteamDaemonService disposedDaemon = daemon;
        session.SubscribedConnections.Add("tab-b");

        CredentialChallenge? first = await daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            Guid.NewGuid(),
            Guid.NewGuid());
        Assert.Equal("chal-1", first?.ChallengeId);
        Assert.Equal(1, client.StartLoginCallCount);

        ForbiddenException firstBan = await Assert.ThrowsAsync<ForbiddenException>(
            () => daemon.ProvideCredentialAsync(session.Id, first!, "banneduser"));
        Assert.Equal("errors.prefill.banned", firstBan.StageKey);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        recorder.Invocations.Clear();

        var failures = new List<string>();

        CredentialChallenge? resumed = await daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            Guid.NewGuid(),
            Guid.NewGuid());
        string? resumedOperationId = session.LoginOperationId?.ToString();
        bool subscriberPushed = recorder.Invocations.Any(call =>
            call.Method == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync)
            && call.Args.Length >= 2
            && Equals(call.Args[1], SignalREvents.CredentialChallenge));
        bool adminPushed = recorder.Invocations.Any(call =>
            call.Method == nameof(ISignalRNotificationService.NotifyGroupAsync)
            && call.Args.Length >= 2
            && Equals(call.Args[1], SignalREvents.CredentialChallenge));
        if (resumed?.ChallengeId != "chal-1" || client.StartLoginCallCount != 1)
        {
            failures.Add($"resume inside 5 minutes returned challenge={resumed?.ChallengeId ?? "null"} with daemon start count={client.StartLoginCallCount} instead of resuming chal-1");
        }
        if (!subscriberPushed || !adminPushed || resumed?.OperationId != resumedOperationId)
        {
            failures.Add($"resuming kept username prompt did not broadcast CredentialChallenge with current operation id (subscriberPushed={subscriberPushed}, adminPushed={adminPushed}, challengeOperationId={resumed?.OperationId ?? "null"}, sessionOperationId={resumedOperationId ?? "null"})");
        }

        if (session.AuthState != DaemonAuthState.NotAuthenticated && session.PendingLoginChallenge is { } activeChallenge)
        {
            ForbiddenException secondBan = await Assert.ThrowsAsync<ForbiddenException>(
                () => daemon.ProvideCredentialAsync(session.Id, activeChallenge, "banneduser"));
            Assert.Equal("errors.prefill.banned", secondBan.StageKey);
        }

        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon,
            "ApplyStatusAsync",
            session,
            new DaemonStatus { Status = "awaiting-login" },
            null);

        if (session.PendingLoginChallenge is not null)
        {
            failures.Add($"pushed awaiting-login left PendingLoginChallenge={session.PendingLoginChallenge.ChallengeId} cached");
        }
        if (!session.LoginSettled)
        {
            failures.Add("pushed awaiting-login left LoginSettled=false");
        }

        CredentialChallenge? afterTimeout = await daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            Guid.NewGuid(),
            Guid.NewGuid());
        if (afterTimeout?.ChallengeId != "chal-2" || client.StartLoginCallCount != 2)
        {
            failures.Add($"Log in after pushed awaiting-login returned challenge={afterTimeout?.ChallengeId ?? "null"} with daemon start count={client.StartLoginCallCount} instead of starting chal-2");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task ScheduledSelfAuth_PersonLogInCancelsTryAndStartsLoginAsync()
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: NewChallenge("chal-person", "username"))
        {
            HoldStartLogin = true,
            HoldFirstStartLoginOnly = true,
            NeverAuthenticates = true,
            StatusOverride = new DaemonStatus { Type = "status", Status = "awaiting-login", Timestamp = DateTime.UtcNow }
        };
        (TestableSteamDaemonService daemon, DaemonSession session) = TestableSteamDaemonService.CreateSessionWithClient(
            client,
            isPersistent: true,
            cacheStatusClock: clock);
        using TestableSteamDaemonService disposedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon,
            "ApplyStatusAsync",
            session,
            new DaemonStatus { Status = "awaiting-login", ErrorCode = "auth-lost" },
            null);
        Task? retry = session.SignInAgainAfterDrop;
        Assert.NotNull(retry);
        await clock.WaitForActiveTimersAsync(1);

        ScheduledPrefillConfigDto defaults = ScheduledPrefillConfigFactory.CreateDefault();
        var serviceConfig = new ScheduledPrefillServiceConfigDto
        {
            ServiceId = PrefillPlatform.Steam,
            ScheduleId = ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Steam),
            ScheduleName = "Default",
            Enabled = true,
            NotificationMode = NotificationMode.Silent,
            IntervalHours = 24,
            Preset = ScheduledPrefillPreset.All,
            SelectedAppIds = [],
            OperatingSystems = [ScheduledPrefillOperatingSystem.Windows],
            MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto { Mode = ScheduledPrefillMaxConcurrencyMode.Auto }
        };
        var config = new ScheduledPrefillConfigDto
        {
            Version = defaults.Version,
            MaxServiceRuntime = defaults.MaxServiceRuntime,
            StallTimeout = defaults.StallTimeout,
            Steam = serviceConfig,
            Epic = defaults.Epic,
            Xbox = defaults.Xbox,
            BattleNet = defaults.BattleNet,
            Riot = defaults.Riot,
            PersistenceMode = PersistenceMode.FullPersistence
        };
        var serviceRun = new ScheduledPrefillServiceRun(
            serviceConfig,
            Guid.Empty,
            "op-1",
            "run-1",
            new ScheduledPrefillServiceRunState(
                serviceConfig.ServiceId,
                serviceConfig.ScheduleId,
                serviceConfig.ScheduleName,
                new RunNotice(NotificationMode.Silent, RunTrigger.Scheduled)))
        {
            Token = CancellationToken.None
        };

        await using ServiceProvider schedulerServices = new ServiceCollection().BuildServiceProvider();
        using var scheduler = new ScheduledPrefillService(
            NullLogger<ScheduledPrefillService>.Instance,
            schedulerServices.GetRequiredService<IServiceScopeFactory>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>());
        MethodInfo runService = typeof(ScheduledPrefillService).GetMethod("RunServiceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var scheduledRun = (Task<ScheduledPrefillServiceRunResult>)runService.Invoke(
            scheduler,
            [serviceRun, new SingleDaemonServiceProvider(daemon), DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(), config, null])!;

        try
        {
            await client.StartLoginEntered.Task.WaitAsync(TestTimeout);

            CredentialChallenge? challenge = await daemon.StartPersistentLoginAsync(
                session.Id,
                TimeSpan.FromSeconds(30),
                () => { },
                Guid.NewGuid(),
                Guid.NewGuid());
            Assert.Equal("chal-person", challenge?.ChallengeId);
        }
        finally
        {
            client.ReleaseStartLogin.TrySetResult();
            await scheduledRun.WaitAsync(TestTimeout);
            await retry!.WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task StartPersistentLoginAsync_OwnerLookupFailureKeepsLoginSettledAsync()
    {
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: NewChallenge("chal-1", "username"));
        (TestableSteamDaemonService daemon, DaemonSession session) = TestableSteamDaemonService.CreateSessionWithClient(
            client,
            isPersistent: true,
            contexts: new ThrowingDbContextFactory());
        using TestableSteamDaemonService disposedDaemon = daemon;
        session.LoginSettled = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(5),
            () => { },
            Guid.NewGuid(),
            Guid.NewGuid()));

        Assert.True(
            session.LoginSettled,
            "StartPersistentLoginAsync cleared LoginSettled before the owner database read and left it false when that read failed.");
    }

    // The Epic and Xbox daemons report the account they were signed in with as refused right after they take the login
    // command of the next sign-in. That report speaks of the old account, so the sign-in runs on and shows its question.
    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task ARefusedOldAccountLeavesTheRunningLogInOpenAsync(PrefillPlatform platform)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: NewChallenge("chal-new", "authorization-url"))
        {
            HoldChallengeDispatch = true,
            StatusOverride = SignedOutStatus(platform, isLoggingIn: null)
        };
        (PrefillDaemonServiceBase daemon, DaemonSession session, _) = NewSession(platform, client, tracker);
        using PrefillDaemonServiceBase ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        Task<CredentialChallenge?> login = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        await client.ChallengeDispatchReached.Task.WaitAsync(TestTimeout);
        Guid run = Assert.IsType<Guid>(session.LoginOperationId);
        await client.RaiseStatusAsync(DaemonTestMethods.AccountRefusedPush());

        Assert.Equal(DaemonAuthState.LoggingIn, session.AuthState);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(run)!.Status);
        Assert.Equal(1, session.SignOutCount);

        client.ReleaseChallengeDispatch.SetResult();
        CredentialChallenge? question = await login.WaitAsync(TestTimeout);

        Assert.Equal("chal-new", question?.ChallengeId);
        Assert.Same(question, session.PendingLoginChallenge);
        Assert.Equal(DaemonAuthState.AuthorizationUrlRequired, session.AuthState);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(run)!.Status);
        Assert.Equal(1, client.StartLoginCallCount);
        Assert.False(session.SignedOut);
    }

    // "Use my saved login" on a session the app still holds as signed in, whose container reads signed out: the saved login
    // is sent, the report about the old account does not end it, and it signs the container in.
    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task ASavedLogInAfterTheAccountWasRefusedSignsInAsync(PrefillPlatform platform)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        DaemonStatus current = SignedOutStatus(platform, isLoggingIn: null);
        var client = new ScriptedLoginDaemonClient
        {
            HoldStartLogin = true,
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(current)
        };
        (PrefillDaemonServiceBase daemon, DaemonSession session, _) = NewSession(platform, client, tracker);
        using PrefillDaemonServiceBase ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;
        DateTime signedInBefore = session.LastLoginAt;

        Task<CredentialChallenge?> login = DaemonTestMethods.StartSavedLoginAsync(daemon, session);
        Assert.Same(client.StartLoginEntered.Task,
            await Task.WhenAny(client.StartLoginEntered.Task, login).WaitAsync(TestTimeout));
        Guid run = Assert.IsType<Guid>(session.LoginOperationId);
        await client.RaiseStatusAsync(DaemonTestMethods.AccountRefusedPush());
        Assert.Equal(DaemonAuthState.LoggingIn, session.AuthState);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(run)!.Status);

        current = RunClient.Capabilities(Guid.NewGuid().ToString());
        await client.RaiseStatusAsync(new DaemonStatus { Status = "logged-in" });
        client.ReleaseStartLogin.SetResult();
        Assert.Null(await login.WaitAsync(TestTimeout));

        Assert.Equal(1, client.StartLoginCallCount);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        Assert.Equal(OperationStatus.Completed, session.LastLoginEnding?.Status);
        Assert.True(session.LastLoginAt > signedInBefore);
    }

    // A saved Log in that ends before its login command, on a session the app held as signed in while the container said
    // otherwise, leaves the session signed out. Its card names the refusal, or ends as canceled when its request went away.
    [Theory]
    [InlineData(PrefillPlatform.Epic, "the cancel before it goes unanswered")]
    [InlineData(PrefillPlatform.Xbox, "the cancel before it goes unanswered")]
    [InlineData(PrefillPlatform.Epic, "the account is refused while the status cannot be read")]
    [InlineData(PrefillPlatform.Xbox, "the account is refused while the status cannot be read")]
    [InlineData(PrefillPlatform.Epic, "its request goes away")]
    [InlineData(PrefillPlatform.Xbox, "its request goes away")]
    public async Task ASavedLogInThatEndsBeforeItIsSentLeavesTheSessionSignedOutAsync(PrefillPlatform platform, string ending)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient { StatusOverride = SignedOutStatus(platform, isLoggingIn: null) };
        (PrefillDaemonServiceBase daemon, DaemonSession session, RecordingNotificationProxy sent) =
            NewSession(platform, client, tracker);
        using PrefillDaemonServiceBase ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;
        var ended = new List<OperationInfo>();
        tracker.OperationCompleting += ended.Add;
        using var request = new CancellationTokenSource();
        bool requestGoesAway = ending == "its request goes away";
        int reads = 0;
        if (requestGoesAway)
        {
            client.HoldCancelLogin = true;
        }
        else if (ending == "the cancel before it goes unanswered")
        {
            client.CancelAcknowledged = false;
        }
        else
        {
            // The first read is the one every Log in begins with; the second decides whether the saved login may start.
            client.StatusHandler = async _ =>
            {
                if (++reads == 1)
                {
                    return SignedOutStatus(platform, isLoggingIn: null);
                }
                await client.RaiseStatusAsync(DaemonTestMethods.AccountRefusedPush());
                return null;
            };
        }

        Task<CredentialChallenge?> login = DaemonTestMethods.StartSavedLoginAsync(daemon, session, request.Token);
        if (requestGoesAway)
        {
            await client.CancelLoginEntered.Task.WaitAsync(TestTimeout);
            await request.CancelAsync();
        }
        Exception? refusal = await Record.ExceptionAsync(() => login.WaitAsync(TestTimeout));

        OperationInfo run = Assert.Single(ended);
        if (requestGoesAway)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(refusal);
            Assert.Equal(OperationStatus.Canceled, run.Status);
        }
        else
        {
            Assert.Equal("errors.prefill.loginInProgress", Assert.IsType<ConflictException>(refusal).StageKey);
            Assert.Equal(OperationStatus.Failed, run.Status);
            Assert.Equal("errors.prefill.loginInProgress", run.FailureReason?.StageKey);
        }
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.Equal(0, client.StartLoginCallCount);
        Assert.True(session.LoginSettled);
        string authStateChanged = platform == PrefillPlatform.Epic
            ? SignalREvents.EpicAuthStateChanged
            : SignalREvents.XboxAuthStateChanged;
        Assert.Contains(sent.Invocations, call => call.Args.Contains(authStateChanged));
    }

    public static TheoryData<PrefillPlatform, bool?, bool> StatusReadsDuringASignIn()
    {
        var reads = new TheoryData<PrefillPlatform, bool?, bool>();
        foreach (PrefillPlatform platform in new[] { PrefillPlatform.Steam, PrefillPlatform.Epic, PrefillPlatform.Xbox })
        {
            foreach (bool? isLoggingIn in new bool?[] { null, true, false })
            {
                reads.Add(platform, isLoggingIn, true);
                reads.Add(platform, isLoggingIn, false);
            }
        }
        return reads;
    }

    // A container that refused a sign-in while the connection was down says so only in its next status: no sign-in runs and
    // nobody is signed in. That read ends the sign-in in the app; a container that does not say leaves it open.
    [Theory]
    [MemberData(nameof(StatusReadsDuringASignIn))]
    public async Task AStatusReadEndsASignInTheContainerNoLongerRunsAsync(
        PrefillPlatform platform, bool? isLoggingIn, bool pageReload)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: NewChallenge("chal-open", "username"))
        {
            StatusOverride = SignedOutStatus(platform, isLoggingIn: null)
        };
        (PrefillDaemonServiceBase daemon, DaemonSession session, _) = NewSession(platform, client, tracker);
        using PrefillDaemonServiceBase ownedDaemon = daemon;
        CredentialChallenge? question = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        Guid run = Assert.IsType<Guid>(session.LoginOperationId);
        client.StatusOverride = SignedOutStatus(platform, isLoggingIn);

        if (pageReload)
        {
            await daemon.GetSessionStatusAsync(session.Id);
        }
        else
        {
            await daemon.RefreshRunsAsync(session.Id);
        }

        if (isLoggingIn == false)
        {
            Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
            Assert.Null(session.PendingLoginChallenge);
            Assert.Null(session.LoginOperationId);
            Assert.True(session.LoginSettled);
            Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
            Assert.Equal("prefill.auth.signInRefused", session.LastLoginEnding?.StageKey);
        }
        else
        {
            Assert.Equal(DaemonAuthState.UsernameRequired, session.AuthState);
            Assert.Same(question, session.PendingLoginChallenge);
            Assert.Equal(OperationStatus.Running, tracker.GetOperation(run)!.Status);
        }
    }

    // A status read that began before the login command was sent speaks of the time before this sign-in.
    [Theory]
    [InlineData(PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task AStatusReadBeforeTheLoginWasSentLeavesTheSignInOpenAsync(PrefillPlatform platform)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: NewChallenge("chal-open", "username"));
        client.StatusHandler = async cancellationToken =>
        {
            if (Interlocked.Increment(ref reads) > 1)
            {
                return SignedOutStatus(platform, isLoggingIn: null);
            }
            // TaskCompletionSource.Task takes no token
            await releaseRead.Task.WaitAsync(cancellationToken);
            return SignedOutStatus(platform, isLoggingIn: false);
        };
        (PrefillDaemonServiceBase daemon, DaemonSession session, _) = NewSession(platform, client, tracker);
        using PrefillDaemonServiceBase ownedDaemon = daemon;

        Task refresh = daemon.RefreshRunsAsync(session.Id);
        CredentialChallenge? question = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        releaseRead.SetResult();
        await refresh.WaitAsync(TestTimeout);

        Assert.Equal(DaemonAuthState.UsernameRequired, session.AuthState);
        Assert.Same(question, session.PendingLoginChallenge);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(session.LoginOperationId!.Value)!.Status);
    }

    // The same for a saved Log in that is registered but not sent yet, after an earlier sign-in whose command was sent.
    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task AStatusReadBeforeTheSavedLoginIsSentLeavesItOpenAsync(PrefillPlatform platform)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        DaemonStatus current = SignedOutStatus(platform, isLoggingIn: false);
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: NewChallenge("chal-refused", "username"))
        {
            ChallengeOnlyOnFirstLogin = true,
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(current)
        };
        (PrefillDaemonServiceBase daemon, DaemonSession session, _) = NewSession(platform, client, tracker);
        using PrefillDaemonServiceBase ownedDaemon = daemon;
        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        await DaemonTestMethods.PushRefusalAsync(daemon, session);
        Assert.Null(session.LoginOperationId);

        client.HoldCancelLogin = true;
        Task<CredentialChallenge?> login = DaemonTestMethods.StartSavedLoginAsync(daemon, session);
        await client.CancelLoginEntered.Task.WaitAsync(TestTimeout);
        Guid run = Assert.IsType<Guid>(session.LoginOperationId);
        await daemon.RefreshRunsAsync(session.Id);

        Assert.Equal(OperationStatus.Running, tracker.GetOperation(run)!.Status);

        current = RunClient.Capabilities(Guid.NewGuid().ToString());
        client.ReleaseCancelLogin.SetResult();
        await login.WaitAsync(TestTimeout);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
    }

    // The Log in request that still waits for its first question ends with the sign-in, without its second wait.
    [Fact]
    public async Task ASignInTheContainerNoLongerRunsEndsTheWaitingRequestAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new SilentDaemonClient { Status = SignedOutStatus(PrefillPlatform.Steam, isLoggingIn: null) };
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(client, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        Task<CredentialChallenge?> login = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        await client.LoginSent.Task.WaitAsync(TestTimeout);
        client.Status = SignedOutStatus(PrefillPlatform.Steam, isLoggingIn: false);

        await daemon.RefreshRunsAsync(session.Id);
        CredentialChallenge? question = await login.WaitAsync(TestTimeout);
        (_, ErrorResponse? refusal) = await daemon.ResolveStartWithoutChallengeAsync(session, loginCommandDispatched: true);

        Assert.Null(question);
        Assert.Equal(0, client.SecondWaits);
        Assert.Equal("prefill.auth.signInRefused", refusal?.StageKey);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.False(session.LoginLeftRunning);
    }

    // Steam reads awaiting-login when nobody is signed in; Epic and Xbox read not-logged-in.
    private static DaemonStatus SignedOutStatus(PrefillPlatform platform, bool? isLoggingIn)
    {
        DaemonStatus status = RunClient.Capabilities("instance-1");
        status.Status = platform == PrefillPlatform.Steam ? "awaiting-login" : "not-logged-in";
        status.IsLoggingIn = isLoggingIn;
        return status;
    }

    // An always-on session of the platform whose client's status pushes and questions reach it as a live one's do.
    private static (PrefillDaemonServiceBase Daemon, DaemonSession Session, RecordingNotificationProxy Sent) NewSession(
        PrefillPlatform platform, ScriptedLoginDaemonClient client, IUnifiedOperationTracker tracker)
    {
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        PrefillDaemonServiceBase daemon;
        DaemonSession session;
        if (platform == PrefillPlatform.Steam)
        {
            (daemon, session) = TestableSteamDaemonService.CreateSessionWithClient(
                client, notifications: notifications, operationTracker: tracker);
        }
        else
        {
            var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"prefill_login_state_{Guid.NewGuid():N}")
                .Options);
            var deps = new DaemonDeps(
                notifications,
                new ConfigurationBuilder().Build(),
                DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
                DispatchProxy.Create<IStateService, NullReturningProxy>(),
                new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance),
                new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
                new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions()),
                new TestLancacheServerLocator(),
                OperationTracker: tracker);
            session = new DaemonSession
            {
                Id = Guid.NewGuid().ToString("N")[..16],
                UserId = Guid.NewGuid(),
                Status = DaemonSessionStatus.Active,
                IsPersistent = true,
                Platform = platform.ToString(),
                AuthState = DaemonAuthState.NotAuthenticated,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30),
                Client = client
            };
            daemon = platform == PrefillPlatform.Epic
                ? new SavedLoginEpicDaemon(deps, session)
                : new SavedLoginXboxDaemon(deps, session);
        }
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        client.OnCredentialChallenge += question =>
            DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "OnCredentialChallengeAsync", session, question);
        return (daemon, session, (RecordingNotificationProxy)(object)notifications);
    }

    // The saved login is ready and goes to the session's client as its login command.
    private static async Task<bool> SendSavedLoginAsync(
        DaemonSession session, Action onCommandDispatched, CancellationToken cancellationToken)
    {
        await session.Client.StartLoginWithDispatchAsync(null, onCommandDispatched, cancellationToken);
        return true;
    }

    private sealed class SavedLoginEpicDaemon : TestEpicDaemon
    {
        public SavedLoginEpicDaemon(DaemonDeps deps, DaemonSession session)
            : base(deps, new UnavailableContainerGatewayFactory().Create()) => InjectSession(session);

        public override IntegrationLoginAvailability GetIntegrationLoginAvailability(Guid? accountId, IntegrationCaller? caller = null)
            => new(true, "saved-account", null);

        protected override Task<bool> ReuseIntegrationLoginAsync(DaemonSession session, Guid? accountId,
            Action onCommandDispatched, CancellationToken cancellationToken, IntegrationLease? lease = null)
            => SendSavedLoginAsync(session, onCommandDispatched, cancellationToken);
    }

    private sealed class SavedLoginXboxDaemon : TestXboxDaemon
    {
        public SavedLoginXboxDaemon(DaemonDeps deps, DaemonSession session)
            : base(deps, new UnavailableContainerGatewayFactory().Create()) => InjectSession(session);

        public override IntegrationLoginAvailability GetIntegrationLoginAvailability(Guid? accountId, IntegrationCaller? caller = null)
            => new(true, "saved-account", null);

        protected override Task<bool> ReuseIntegrationLoginAsync(DaemonSession session, Guid? accountId,
            Action onCommandDispatched, CancellationToken cancellationToken, IntegrationLease? lease = null)
            => SendSavedLoginAsync(session, onCommandDispatched, cancellationToken);
    }

    /// <summary>
    /// Takes the login command and asks nothing, so its Log in waits until the pending wait is cleared, as the socket
    /// client's wait does.
    /// </summary>
    private sealed class SilentDaemonClient : LoginDaemonClientBase, IDaemonClient
    {
        private readonly TaskCompletionSource<CredentialChallenge?> _wait = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public required DaemonStatus Status { get; set; }
        public TaskCompletionSource LoginSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SecondWaits { get; private set; }

        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => ((IDaemonClient)this).StartLoginWithDispatchAsync(timeout, () => { }, cancellationToken);

        async Task<CredentialChallenge?> IDaemonClient.StartLoginWithDispatchAsync(
            TimeSpan? timeout, Action onCommandDispatched, CancellationToken cancellationToken)
        {
            onCommandDispatched();
            LoginSent.TrySetResult();
            // TaskCompletionSource.Task takes no token
            return await _wait.Task.WaitAsync(cancellationToken);
        }

        public override Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            SecondWaits++;
            return Task.FromResult<CredentialChallenge?>(null);
        }

        public override Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DaemonStatus?>(Status);

        public override void ClearPendingChallenges() => _wait.TrySetResult(null);
    }
}
