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
            call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync)
            && call.Args.Length >= 1
            && Equals(call.Args[0], SignalREvents.CredentialChallenge));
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
}
