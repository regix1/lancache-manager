using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;

namespace LancacheManager.Tests;

public sealed class PersistentLoginStateTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private enum PromptDropTrigger
    {
        RestartedDaemon,
        ExpiredPrompt
    }

    private enum UnansweredLogInEnding
    {
        NoAnswer,
        CommandNeverSent,
        SendDropped,
        ChallengeWaitFailed,
        StatusReadFailed,
        SecondStatusReadFailed
    }

    [Fact]
    public async Task AfterABannedNameARestartOrExpiredPromptClearsThePromptOnStatusReadAsync()
    {
        const string bannedUsername = "banned-player";
        PromptDropTrigger[] triggers = Enum.GetValues<PromptDropTrigger>();
        Assert.NotEmpty(triggers);
        var broken = new List<string>();

        foreach (PromptDropTrigger trigger in triggers)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var clock = new CacheStatusClock(now);
            DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"banned_name_prompt_{Guid.NewGuid():N}")
                .Options;
            var contexts = new TestDbContextFactory(dbOptions);
            var sessionService = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
            var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
            CredentialChallenge prompt = PersistentLoginSessionPinningTests.NewChallenge("chal-banned", "username");
            prompt.CreatedAt = trigger == PromptDropTrigger.ExpiredPrompt
                ? now.UtcDateTime.AddMinutes(-6)
                : now.UtcDateTime;
            prompt.ExpiresAt = trigger == PromptDropTrigger.ExpiredPrompt
                ? now.UtcDateTime.AddMinutes(-1)
                : now.UtcDateTime.AddMinutes(5);
            var client = new ScriptedLoginDaemonClient(challengeOnLogin: prompt)
            {
                NeverAuthenticates = true,
                ChallengeOnlyOnFirstLogin = true
            };
            (TestableSteamDaemonService daemon, DaemonSession session) =
                TestableSteamDaemonService.CreateSessionWithClient(
                    client,
                    isPersistent: true,
                    contexts: contexts,
                    cacheStatusClock: clock,
                    operationTracker: tracker);
            using TestableSteamDaemonService ownedDaemon = daemon;
            session.Capabilities = RunClient.Capabilities("instance-1");
            session.Capabilities.Status = "awaiting-login";

            CredentialChallenge? firstChallenge = await daemon.StartPersistentLoginAsync(
                session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid());
            Assert.Same(prompt, firstChallenge);

            await sessionService.BanUserAsync(bannedUsername, "blocked account");
            ForbiddenException refusal = await Assert.ThrowsAsync<ForbiddenException>(
                () => daemon.ProvideCredentialAsync(session.Id, prompt, bannedUsername));
            Assert.Equal("errors.prefill.banned", refusal.StageKey);
            Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
            Assert.Same(prompt, session.PendingLoginChallenge);
            Assert.Null(session.LoginOperationId);

            if (trigger == PromptDropTrigger.ExpiredPrompt)
            {
                clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
            }

            DaemonStatus status = RunClient.Capabilities(
                trigger == PromptDropTrigger.RestartedDaemon ? "instance-2" : "instance-1");
            status.Status = "awaiting-login";
            status.ReadStamp = 2;
            client.StatusOverride = status;

            await daemon.RefreshRunsAsync(session.Id);

            if (session.PendingLoginChallenge is not null)
            {
                broken.Add($"{trigger}: PendingLoginChallenge still holds '{session.PendingLoginChallenge.ChallengeId}' after the status read");
            }
            if (!session.LoginSettled)
            {
                broken.Add($"{trigger}: LoginSettled stayed false, so a waiting image update stays held back");
            }

            CredentialChallenge? nextChallenge = await daemon.StartPersistentLoginAsync(
                session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid());
            if (client.StartLoginCallCount != 2 || ReferenceEquals(prompt, nextChallenge))
            {
                broken.Add($"{trigger}: next Log in reused the stale prompt (StartLoginCallCount={client.StartLoginCallCount})");
            }
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    [Fact]
    public async Task ALogInWhoseOwnerReadFailsLeavesTheSessionMarksUnchangedAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        var seedSessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        DbContextOptions<AppDbContext> faultedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(new ResetCommandFault("UserSessions"))
            .Options;
        var faultedContexts = new TestDbContextFactory(faultedOptions);
        var client = new ScriptedLoginDaemonClient
        {
            NeverAuthenticates = true,
            StatusOverride = new DaemonStatus { Status = "awaiting-login" }
        };
        var logger = new CapturingLogger<SteamDaemonService>();
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(
                client,
                isPersistent: true,
                logger: logger,
                contexts: faultedContexts);
        using TestableSteamDaemonService ownedDaemon = daemon;

        session.LastLoginAt = DateTime.UtcNow.AddDays(-1);
        session.ExpiresAt = DateTime.UtcNow.AddDays(30);
        session.LoginCanceledByPerson = true;
        session.LoggedInWhilePersonCanceled = true;
        session.SignedOut = true;

        await seedSessions.CreateSessionAsync(
            session.Id, Guid.NewGuid(), "container-1", "steam-prefill", session.ExpiresAt, session.LastLoginAt, "Steam");
        await seedSessions.SetLoginStateAsync(
            session.Id,
            canceled: true,
            loggedInWhileCanceled: true,
            signedOut: true,
            session.LastLoginAt,
            session.ExpiresAt);

        await Assert.ThrowsAsync<DaemonCommandException>(
            () => daemon.StartPersistentLoginAsync(session.Id, TimeSpan.FromSeconds(30), () => { }, Guid.NewGuid()));
        Assert.Contains(logger.Entries, entry => entry.Exception is IOException);

        PrefillSession? stored = await seedSessions.GetSessionAsync(session.Id);
        Assert.NotNull(stored);

        var broken = new List<string>();
        if (!session.LoginCanceledByPerson)
            broken.Add("in-memory LoginCanceledByPerson was cleared");
        if (!session.LoggedInWhilePersonCanceled)
            broken.Add("in-memory LoggedInWhilePersonCanceled was cleared");
        if (!session.SignedOut)
            broken.Add("in-memory SignedOut was cleared");
        if (!stored.LoginCanceledByPerson)
            broken.Add("stored LoginCanceledByPerson was cleared");
        if (!stored.LoggedInWhilePersonCanceled)
            broken.Add("stored LoggedInWhilePersonCanceled was cleared");
        if (!stored.SignedOut)
            broken.Add("stored SignedOut was cleared");
        if (client.StartLoginCallCount != 0)
            broken.Add($"daemon login command was sent ({client.StartLoginCallCount} times)");

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    [Fact]
    public async Task EveryUnansweredLogInEndsAsFailedWithAReasonInsteadOfCanceledAsync()
    {
        UnansweredLogInEnding[] endings = Enum.GetValues<UnansweredLogInEnding>();
        Assert.NotEmpty(endings);
        var broken = new List<string>();

        foreach (UnansweredLogInEnding ending in endings)
        {
            var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
            var terminalRecorded = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.OperationTerminal += operation => terminalRecorded.TrySetResult(operation);

            (TestableSteamDaemonService daemon, DaemonSession session) =
                PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
            using TestableSteamDaemonService ownedDaemon = daemon;

            ScriptedDaemon? socket = null;
            ScriptedLoginDaemonClient? scripted = null;
            bool commandDispatched = false;
            int readsWhileLoggingIn = 0;
            int failingRead = ending switch
            {
                UnansweredLogInEnding.StatusReadFailed => 1,
                UnansweredLogInEnding.SecondStatusReadFailed => 2,
                _ => 0
            };

            if (ending == UnansweredLogInEnding.SendDropped)
            {
                socket = new ScriptedDaemon(type =>
                {
                    if (type == "login")
                    {
                        socket!.Drop();
                    }
                    return new Reply(true);
                });
                session.Client = socket.Client;
            }
            else
            {
                scripted = new ScriptedLoginDaemonClient { NeverAuthenticates = true };
                if (ending == UnansweredLogInEnding.CommandNeverSent)
                {
                    scripted.LoginSendFailure = new IOException("The daemon socket is down.");
                }
                if (ending == UnansweredLogInEnding.ChallengeWaitFailed)
                {
                    scripted.ChallengeWaitFailure = new IOException("The daemon closed the connection.");
                }
                scripted.StatusHandler = _ =>
                    session.AuthState == DaemonAuthState.LoggingIn && ++readsWhileLoggingIn == failingRead
                        ? Task.FromException<DaemonStatus?>(new IOException("The daemon closed the connection."))
                        : Task.FromResult<DaemonStatus?>(new DaemonStatus
                        {
                            Type = "status",
                            Status = "awaiting-login",
                            Timestamp = DateTime.UtcNow
                        });
                session.Client = scripted;
            }

            Task<CredentialChallenge?> start = daemon.StartPersistentLoginAsync(
                session.Id, null, () => commandDispatched = true, Guid.NewGuid());
            Exception? outcome = await Record.ExceptionAsync(() => start.WaitAsync(Bound));
            socket?.Dispose();

            if (outcome is TimeoutException)
            {
                broken.Add($"{ending}: Log in did not finish within {Bound.TotalSeconds} s");
                continue;
            }

            bool loginReachedClient = scripted is null
                ? socket!.Commands.Contains("login")
                : scripted.StartLoginCallCount == 1;
            if (!loginReachedClient)
            {
                broken.Add($"{ending}: login command never reached the client");
                continue;
            }

            bool faultFired = ending switch
            {
                UnansweredLogInEnding.CommandNeverSent => !commandDispatched && outcome is DaemonCommandException,
                UnansweredLogInEnding.SendDropped => outcome is not null,
                UnansweredLogInEnding.ChallengeWaitFailed => scripted!.WaitForChallengeCallCount > 0 && outcome is DaemonCommandException,
                UnansweredLogInEnding.StatusReadFailed or UnansweredLogInEnding.SecondStatusReadFailed =>
                    readsWhileLoggingIn >= failingRead && outcome is DaemonCommandException,
                _ => outcome is null
            };
            if (!faultFired)
            {
                broken.Add($"{ending}: ended with {(outcome is null ? "no exception" : outcome.GetType().Name)}, expected its injected fault");
                continue;
            }

            OperationInfo? terminal = null;
            try
            {
                terminal = await terminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                broken.Add($"{ending}: tracker recorded no terminal operation within 5 s");
            }
            if (terminal is not null && terminal.Status != OperationStatus.Failed)
            {
                broken.Add($"{ending}: tracked operation ended as {terminal.Status} instead of Failed");
            }

            if (session.LastLoginEnding is null)
            {
                broken.Add($"{ending}: LastLoginEnding was null");
            }
            else
            {
                if (session.LastLoginEnding.Status != OperationStatus.Failed)
                {
                    broken.Add($"{ending}: LastLoginEnding ended as {session.LastLoginEnding.Status} instead of Failed");
                }

                if (ending == UnansweredLogInEnding.NoAnswer)
                {
                    if (!string.Equals(session.LastLoginEnding.StageKey, "prefill.persistent.loginTimedOut", StringComparison.Ordinal))
                    {
                        broken.Add($"{ending}: LastLoginEnding.StageKey was '{session.LastLoginEnding.StageKey}' instead of 'prefill.persistent.loginTimedOut'");
                    }
                }
                else if (string.IsNullOrEmpty(session.LastLoginEnding.StageKey)
                    || string.Equals(session.LastLoginEnding.StageKey, "errors.integration.attemptExpired", StringComparison.Ordinal))
                {
                    broken.Add($"{ending}: LastLoginEnding.StageKey was '{session.LastLoginEnding.StageKey}' instead of a failure reason key");
                }
            }

            if (string.IsNullOrEmpty(session.LastLoginFailureMessage))
            {
                broken.Add($"{ending}: LastLoginFailureMessage was null or empty");
            }
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    // The app can hold a session as signed in while its container is not. A Log in then sends one login command, and the
    // question the container answers it with is the question of this sign-in, also when the container's status could not be read.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALogInOnASessionWronglyHeldAsSignedInAsksOneQuestionAsync(bool statusReadable)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        CredentialChallenge question = PersistentLoginSessionPinningTests.NewChallenge("chal-name", "username");
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: question)
        {
            StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                statusReadable ? new DaemonStatus { Status = "awaiting-login" } : null)
        };
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(client, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        int questions = 0;
        client.OnCredentialChallenge += asked =>
        {
            questions++;
            return daemon.InvokeOnCredentialChallengeAsync(session, asked);
        };
        session.AuthState = DaemonAuthState.Authenticated;

        CredentialChallenge? answer = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid())
            .WaitAsync(Bound);

        Assert.Same(question, answer);
        Assert.Equal(1, client.StartLoginCallCount);
        Assert.Equal(1, questions);
        Assert.Same(question, session.PendingLoginChallenge);
        Assert.Equal(DaemonAuthState.UsernameRequired, session.AuthState);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(session.LoginOperationId!.Value)!.Status);
    }

    // Only a status read that says logged in means signed in. A container that asks no question and reads signed out leaves
    // the Log in unanswered.
    [Fact]
    public async Task ALogInOnASessionWronglyHeldAsSignedInWithNoQuestionTimesOutAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient { NeverAuthenticates = true };
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(client, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        CredentialChallenge? answer = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid())
            .WaitAsync(Bound);

        Assert.Null(answer);
        Assert.Equal(1, client.StartLoginCallCount);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal("prefill.persistent.loginTimedOut", session.LastLoginEnding?.StageKey);
    }

    // A login command that never reached the container signed nobody in, so the stored sign-in date and the date of the next
    // one stay. A container that refused its account meanwhile leaves the session signed out.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALogInWhoseCommandCannotBeSentLeavesTheSignInDatesAsync(bool accountRefusedMeanwhile)
    {
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"unsent_login_{Guid.NewGuid():N}")
            .Options;
        var contexts = new TestDbContextFactory(dbOptions);
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient
        {
            HoldStartLogin = true,
            LoginSendFailure = new IOException("The daemon socket is down.")
        };
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(client, contexts: contexts, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        DateTime signedInAt = DateTime.UtcNow.AddDays(-25);
        DateTime nextSignIn = signedInAt.AddDays(30);
        await sessions.CreateSessionAsync(
            session.Id, session.UserId, "container-1", "steam-prefill", nextSignIn, signedInAt, "Steam");
        session.LastLoginAt = signedInAt;
        session.ExpiresAt = nextSignIn;
        session.NeedsRelogin = true;
        session.AuthState = DaemonAuthState.Authenticated;

        Task<CredentialChallenge?> start = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        await client.StartLoginEntered.Task.WaitAsync(Bound);
        Guid run = Assert.IsType<Guid>(session.LoginOperationId);
        if (accountRefusedMeanwhile)
        {
            await client.RaiseStatusAsync(DaemonTestMethods.AccountRefusedPush());
        }
        client.ReleaseStartLogin.SetResult();
        await Assert.ThrowsAsync<DaemonCommandException>(() => start.WaitAsync(Bound));

        PrefillSession? stored = await sessions.GetSessionAsync(session.Id);
        Assert.Equal(signedInAt, session.LastLoginAt);
        Assert.Equal(nextSignIn, session.ExpiresAt);
        Assert.Equal(signedInAt, stored!.LastLoginAtUtc);
        Assert.Equal(nextSignIn, stored.ExpiresAtUtc);
        Assert.True(session.NeedsRelogin);
        Assert.Null(session.LoginOperationId);
        Assert.NotEqual(OperationStatus.Running, tracker.GetOperation(run)?.Status);
        Assert.Equal(
            accountRefusedMeanwhile ? DaemonAuthState.NotAuthenticated : DaemonAuthState.Authenticated,
            session.AuthState);
    }

    // A person who cancels while the login command cannot be sent keeps the container signed out, also when the session was
    // held as signed in before.
    [Fact]
    public async Task ACancelBeforeTheCommandCouldBeSentLeavesTheSessionSignedOutAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient
        {
            HoldStartLogin = true,
            LoginSendFailure = new IOException("The daemon socket is down.")
        };
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(client, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        Task<CredentialChallenge?> start = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        await client.StartLoginEntered.Task.WaitAsync(Bound);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id, session.LoginAttempt);
        client.ReleaseStartLogin.SetResult();
        await Record.ExceptionAsync(() => start.WaitAsync(Bound));

        Assert.True(await cancel.WaitAsync(Bound));
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.Equal(OperationStatus.Canceled, session.LastLoginEnding?.Status);
    }
}
