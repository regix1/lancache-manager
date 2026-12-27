using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A prefill sign-in is a server run: it registers one operation with a manual notice, the platform
/// as its metadata, and the auth session that started it as its owner, so only that browser draws it.
/// A persistent session runs under the system owner, so its sign-in must take the owner from the
/// request that started it instead.
/// </summary>
public class PrefillLoginRunTests
{
    [Fact]
    public async Task HubLogin_RegistersOneSignInOwnedByTheCallersAuthSession()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var callerSessionId = Guid.NewGuid();
        var (daemon, session) = CreateSessionWithClient(tracker, callerSessionId, isPersistent: false);

        var challenge = await daemon.StartLoginAsync(session.Id);

        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        Assert.Equal(operationId.ToString(), challenge!.OperationId);
        AssertSignIn(tracker, operationId, callerSessionId);
    }

    [Fact]
    public async Task PersistentLogin_ThroughTheController_IsOwnedByTheCallerNotTheSystemOwner()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(
            tracker, ScheduledPrefillConstants.DeriveSystemUserId(), isPersistent: true);
        var callerSessionId = Guid.NewGuid();
        var controller = CreateController(daemon, callerSessionId);

        var result = await controller.StartLoginAsync(
            new PersistentLoginRequest
            {
                Service = PrefillPlatform.Steam,
                SessionId = session.Id
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result.Result);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        AssertSignIn(tracker, operationId, callerSessionId);
        Assert.NotEqual(session.UserId, tracker.GetOperation(operationId)!.OwnerSessionId);
    }

    [Fact]
    public async Task HeadlessLogin_RegistersNothing()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(
            tracker, ScheduledPrefillConstants.DeriveSystemUserId(), isPersistent: true);
        session.SuppressLoginChallengePublication = true;

        await daemon.StartLoginAsync(session.Id);

        Assert.Null(session.LoginOperationId);
        Assert.Empty(tracker.GetRuns().Runs);
    }

    /// <summary>
    /// A guest has no notification bar and cannot close a kept card, so a guest's failed sign-in ends
    /// without one; an account holder's failed sign-in keeps its card until closed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGuestsSignInEndsWithoutAKeptCard(bool isTemporary)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false, isTemporary);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);

        session.LastLoginFailureMessage = "Sign-in was refused.";
        await daemon.CancelLoginAsync(session.Id);

        Assert.Equal(!isTemporary, tracker.GetRuns().Runs.Any(row => row.OperationId == operationId && row.Retained));
    }

    /// <summary>
    /// A status refresh reads the daemon's idle "awaiting-login" while a sign-in is still running, so it
    /// must not end the sign-in; a refresh that finds the daemon signed in ends it as a success.
    /// </summary>
    [Theory]
    [InlineData("awaiting-login", false)]
    [InlineData("logged-in", true)]
    public async Task ARefreshDuringASignInEndsItOnlyWhenSignedIn(string reply, bool signedIn)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        var status = RunClient.Capabilities(Guid.NewGuid().ToString());
        status.Status = reply;
        ((ScriptedLoginDaemonClient)session.Client).StatusOverride = status;

        await daemon.GetSessionStatusAsync(session.Id);

        Assert.Equal(signedIn ? OperationStatus.Completed : OperationStatus.Running, tracker.GetOperation(operationId)!.Status);
        if (signedIn)
        {
            var ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
            Assert.Equal(OperationStatus.Completed, ending.Status);
            Assert.Equal("prefill.persistent.status.loggedIn", ending.StageKey);
        }
        else
        {
            Assert.Null(session.LastLoginEnding);
        }
    }

    /// <summary>
    /// The daemon sends each prompt as an event before the login call returns it, and the event moves the
    /// session to the prompt's state; the sign-in is still running at that point and ends when the daemon
    /// reports the result.
    /// </summary>
    [Fact]
    public async Task APromptDoesNotEndTheSignIn()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        var client = (ScriptedLoginDaemonClient)session.Client;
        // The state the service's own challenge handler writes for a username challenge.
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };

        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(operationId)!.Status);

        client.StatusOverride = RunClient.Capabilities(Guid.NewGuid().ToString());
        await daemon.GetSessionStatusAsync(session.Id);
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
    }

    [Theory]
    [InlineData("logged-in", true)]
    [InlineData("awaiting-login", false)]
    public async Task ARefreshAfterADropAppliesLoggedInToATemporarySessionAsync(string reply, bool signedIn)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false, isTemporary: true);
        await daemon.StartLoginAsync(session.Id);
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        DaemonStatus status = RunClient.Capabilities(Guid.NewGuid().ToString());
        status.Status = reply;
        ((ScriptedLoginDaemonClient)session.Client).StatusOverride = status;

        await daemon.RefreshRunsAsync(session.Id);

        Assert.Equal(signedIn ? DaemonAuthState.Authenticated : DaemonAuthState.LoggingIn, session.AuthState);
        Assert.Equal(signedIn ? OperationStatus.Completed : OperationStatus.Running, tracker.GetOperation(operationId)!.Status);
        if (signedIn)
        {
            PrefillLoginEnding ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
            Assert.Equal(OperationStatus.Completed, ending.Status);
            Assert.Equal("prefill.persistent.status.loggedIn", ending.StageKey);
        }
        else
        {
            Assert.Null(session.LastLoginEnding);
        }
    }

    [Theory]
    [InlineData(PrefillPlatform.Epic, "logged-in", true)]
    [InlineData(PrefillPlatform.Epic, "awaiting-login", false)]
    [InlineData(PrefillPlatform.Xbox, "logged-in", true)]
    [InlineData(PrefillPlatform.Xbox, "awaiting-login", false)]
    public async Task ARefreshAfterADropAppliesLoggedInToAnAlwaysOnPlatformSessionAsync(
        PrefillPlatform platform, string reply, bool signedIn)
    {
        DaemonDeps deps = NewDeps();
        DaemonStatus status = RunClient.Capabilities(Guid.NewGuid().ToString());
        status.Status = reply;
        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            Platform = platform.ToString(),
            AuthState = DaemonAuthState.LoggingIn,
            LoginOperationId = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = new ScriptedLoginDaemonClient { StatusOverride = status }
        };
        if (platform == PrefillPlatform.Epic)
        {
            using var daemon = new TestEpicDaemon(deps, new RecordingContainerGateway());
            daemon.InjectSession(session);
            await daemon.RefreshRunsAsync(session.Id);
        }
        else
        {
            using var daemon = new TestXboxDaemon(deps, new RecordingContainerGateway());
            daemon.InjectSession(session);
            await daemon.RefreshRunsAsync(session.Id);
        }

        Assert.Equal(signedIn ? DaemonAuthState.Authenticated : DaemonAuthState.LoggingIn, session.AuthState);
    }

    // Epic refusing the account of a signed-in daemon signs the session out on every page, as a lost Steam sign-in does.
    [Theory]
    [InlineData("auth-required")]
    [InlineData("awaiting-login")]
    public async Task APushThatTheEpicSignInIsGoneSignsTheSessionOutAsync(string pushed)
    {
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_login_lost_{Guid.NewGuid():N}")
            .Options);
        var sessions = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var recorder = (RecordingNotificationProxy)(object)notifications;
        var deps = new DaemonDeps(
            notifications,
            new ConfigurationBuilder().Build(),
            (IPathResolver)DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
            (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>(),
            sessions,
            new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
            new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions()),
            (ILancacheServerLocator)DispatchProxy.Create<ILancacheServerLocator, NullReturningProxy>());
        var client = new ScriptedLoginDaemonClient();
        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            Platform = nameof(PrefillPlatform.Epic),
            AuthState = DaemonAuthState.Authenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = client
        };
        await sessions.CreateSessionAsync(session.Id, session.UserId, "container-epic", "epic", session.ExpiresAt,
            DateTime.UtcNow, session.Platform);
        using var daemon = new TestEpicDaemon(deps, new RecordingContainerGateway());
        daemon.InjectSession(session);
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        await client.RaiseStatusAsync(new DaemonStatus { Status = pushed, Message = "Epic authentication is required" });

        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.Equal(1, session.SignOutCount);
        Assert.True(session.SignedOut);
        Assert.Contains(recorder.Invocations, call => call.Args.Contains(SignalREvents.EpicAuthStateChanged));
        Assert.Contains(recorder.Invocations, call => call.Args.Contains(SignalREvents.EpicDaemonSessionUpdated));
    }

    [Theory]
    [InlineData(DaemonAuthState.LoggingIn, "Connection lost")]
    [InlineData(DaemonAuthState.PasswordRequired, "Connection lost")]
    [InlineData(DaemonAuthState.PasswordRequired, null)]
    public async Task AnAuthLostPushDuringATypedSignInEndsItFailedWithTheConnectionReasonAsync(
        DaemonAuthState stateAtPush, string? message)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = stateAtPush;

        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "ApplyStatusAsync", session,
            new DaemonStatus { Status = "awaiting-login", Message = message, ErrorCode = "auth-lost" }, null);

        OperationInfo operation = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal("errors.steam.connectionFailed", operation.FailureReason?.StageKey);
        Assert.Equal("errors.steam.connectionFailed", session.LastLoginFailureKey);
        Assert.Empty(Assert.IsType<RunWarning>(session.LastLoginFailure).Context);
        Assert.NotNull(session.LastLoginFailureMessage);
        Assert.Contains(tracker.GetRuns().Runs, row => row.OperationId == operationId && row.Retained);
        PrefillLoginEnding ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        Assert.Equal(session.LoginAttempt, ending.LoginAttempt);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("errors.steam.connectionFailed", ending.StageKey);
    }

    [Fact]
    public async Task AnAuthLostPushDuringACancelLeavesTheSignInCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.CancelErrorCode = "auth-lost";
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        await daemon.CancelLoginAsync(session.Id);

        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)!.Status);
        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginFailure);
        PrefillLoginEnding ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.Equal("errors.integration.signInCanceled", ending.StageKey);
    }

    [Fact]
    public async Task AnAuthLostPushWhilePromptsAreSuppressedDoesNotRecordTheConnectionReasonAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        session.AuthState = DaemonAuthState.LoggingIn;
        session.SuppressLoginChallengePublication = true;

        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "ApplyStatusAsync", session,
            new DaemonStatus { Status = "awaiting-login", ErrorCode = "auth-lost" }, null);

        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginFailure);
    }

    // A container that cannot read its saved login says so beside the error code. The sign-in ends on that reason, also
    // while "Use my saved login" suppresses the prompts.
    [Theory]
    [InlineData(PrefillPlatform.Steam, "login-failed", false)]
    [InlineData(PrefillPlatform.Steam, "auth-lost", false)]
    [InlineData(PrefillPlatform.Epic, "login-failed", false)]
    [InlineData(PrefillPlatform.Xbox, "login-failed", false)]
    [InlineData(PrefillPlatform.Steam, "login-failed", true)]
    [InlineData(PrefillPlatform.Steam, "auth-lost", true)]
    [InlineData(PrefillPlatform.Epic, "login-failed", true)]
    [InlineData(PrefillPlatform.Xbox, "login-failed", true)]
    public async Task APushedUnreadableLoginFileEndsTheSignInWithThatReasonAsync(
        PrefillPlatform platform, string errorCode, bool promptsSuppressed)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (DaemonSession session, SocketDaemonClient client, Guid operationId) = await StartSignInOnSocketClientAsync(platform, tracker);
        session.SuppressLoginChallengePublication = promptsSuppressed;

        client.ProcessMessage(FailedSignInPush(errorCode, """, "reasonCode": "login-file-unreadable" """));
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => session.LastLoginEnding is not null);

        PrefillLoginEnding ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("errors.prefill.loginFileUnreadable", ending.StageKey);
        Assert.Equal(session.LoginAttempt, ending.LoginAttempt);
        OperationInfo operation = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal("errors.prefill.loginFileUnreadable", operation.FailureReason?.StageKey);
        Assert.Contains(tracker.GetRuns().Runs, row => row.OperationId == operationId && row.Retained);
        Assert.NotNull(session.LastLoginFailureMessage);
        Assert.Null(session.PendingLoginChallenge);
    }

    // Both dialogs read the ending, the card reads the operation, and the Log in that still waits throws the failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APushOfTooManyAttemptsEndsTheSignInWithThatReasonAsync(bool promptsSuppressed)
    {
        const string stageKey = "errors.steam.tooManyAttempts";
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (DaemonSession session, SocketDaemonClient client, Guid operationId) =
            await StartSignInOnSocketClientAsync(PrefillPlatform.Steam, tracker);
        session.SuppressLoginChallengePublication = promptsSuppressed;

        client.ProcessMessage(FailedSignInPush("login-failed", """, "reasonCode": "too-many-attempts" """));
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => session.LastLoginEnding is not null);

        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal(stageKey, session.LastLoginEnding?.StageKey);
        Assert.Equal(stageKey, tracker.GetOperation(operationId)!.FailureReason?.StageKey);
        Assert.Equal(stageKey, session.LastLoginFailureKey);
        Assert.Null(session.PendingLoginChallenge);
        Assert.True(LocaleKeys.TranslatedInBothLocales(stageKey));
    }

    [Theory]
    [InlineData(PrefillPlatform.Steam, "login-failed", "", "prefill.auth.signInRefused")]
    [InlineData(PrefillPlatform.Steam, "auth-lost", "", "errors.steam.connectionFailed")]
    [InlineData(PrefillPlatform.Epic, "login-failed", "", "prefill.auth.signInRefused")]
    [InlineData(PrefillPlatform.Xbox, "login-failed", "", "prefill.auth.signInRefused")]
    [InlineData(PrefillPlatform.Steam, "login-failed", """, "reasonCode": "something-newer" """, "prefill.auth.signInRefused")]
    [InlineData(PrefillPlatform.Steam, "auth-lost", """, "reasonCode": "something-newer" """, "errors.steam.connectionFailed")]
    [InlineData(PrefillPlatform.Epic, "login-failed", """, "reasonCode": "something-newer" """, "prefill.auth.signInRefused")]
    [InlineData(PrefillPlatform.Xbox, "login-failed", """, "reasonCode": "something-newer" """, "prefill.auth.signInRefused")]
    [InlineData(PrefillPlatform.Steam, "login-failed", """, "reasonCode": 7 """, "prefill.auth.signInRefused")]
    public async Task APushWithoutAKnownReasonKeepsTheEndingOfItsErrorCodeAsync(
        PrefillPlatform platform, string errorCode, string reasonField, string stageKey)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (DaemonSession session, SocketDaemonClient client, Guid operationId) = await StartSignInOnSocketClientAsync(platform, tracker);

        client.ProcessMessage(FailedSignInPush(errorCode, reasonField));
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => session.LastLoginEnding is not null);

        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal(stageKey, session.LastLoginEnding?.StageKey);
        Assert.Equal(stageKey, tracker.GetOperation(operationId)!.FailureReason?.StageKey);
    }

    [Fact]
    public async Task AnUnreadableLoginFilePushedDuringACancelLeavesTheSignInCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (DaemonSession session, SocketDaemonClient client, Guid operationId) =
            await StartSignInOnSocketClientAsync(PrefillPlatform.Steam, tracker);
        session.LoginCanceling = true;

        client.ProcessMessage(FailedSignInPush("auth-lost", """, "reasonCode": "login-file-unreadable" """));
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => session.LastLoginEnding is not null);

        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(OperationStatus.Canceled, session.LastLoginEnding?.Status);
        Assert.Equal("errors.integration.signInCanceled", session.LastLoginEnding?.StageKey);
        Assert.Null(session.LastLoginFailureKey);
    }

    // A refused sign-in pushed while a Cancel is out ends as canceled, also when the container sends nothing after it: the
    // Cancel is answered as canceled then too, and the next Log in can start.
    [Theory]
    [InlineData("login-file-unreadable", true)]
    [InlineData("login-file-unreadable", false)]
    [InlineData("too-many-attempts", true)]
    [InlineData("too-many-attempts", false)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    public async Task ARefusalPushedDuringACancelLeavesTheSignInCanceledAsync(string? reasonCode, bool cancelAnswered)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;
        client.CancelAcknowledged = cancelAnswered;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId);
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;

        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await client.RaiseStatusAsync(new DaemonStatus
        {
            Status = "awaiting-login",
            Message = "Login failed: refused",
            ErrorCode = "login-failed",
            ReasonCode = reasonCode
        });
        PrefillLoginEnding? endingAtPush = session.LastLoginEnding;
        client.ReleaseCancelLogin.SetResult();

        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(OperationStatus.Canceled, endingAtPush?.Status);
        Assert.Equal("errors.integration.signInCanceled", endingAtPush?.StageKey);
        Assert.Same(endingAtPush, session.LastLoginEnding);
        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)?.Status);
        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginFailureMessage);
        Assert.False(session.LoginCanceling);
        Assert.True(session.LoginSettled);
        Assert.Null(session.LoginOperationId);
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);

        Assert.Equal(!cancelAnswered, session.LoginCancelUnconfirmed);
        client.HoldCancelLogin = false;
        client.CancelAcknowledged = true;
        Assert.NotNull(await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId));
        Assert.Equal(cancelAnswered ? 1 : 2, client.CancelLoginCallCount);
        Assert.Equal(2, client.StartLoginCallCount);
    }

    // The Log in reads the container's status last, and a refusal pushed during that read is not its answer once a
    // Cancel is out.
    [Fact]
    public async Task ARefusalPushedDuringTheLastStatusReadOfACanceledLogInIsNotItsAnswerAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ScriptedLoginDaemonClient { NeverAuthenticates = true, HoldCancelLogin = true };
        client.StatusHandler = async _ =>
        {
            if (client.StartLoginCallCount > 0)
            {
                readEntered.TrySetResult();
                await releaseRead.Task;
            }
            return new DaemonStatus { Type = "status", Status = "awaiting-login" };
        };
        session.Client = client;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        Task<CredentialChallenge?> logIn = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId);
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await client.RaiseStatusAsync(new DaemonStatus
        {
            Status = "awaiting-login",
            Message = "Login failed: refused",
            ErrorCode = "login-failed"
        });
        releaseRead.SetResult();

        await Assert.ThrowsAsync<OperationCanceledException>(() => logIn.WaitAsync(TimeSpan.FromSeconds(10)));
        client.ReleaseCancelLogin.SetResult();
        await cancel.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)?.Status);
        Assert.Equal(OperationStatus.Canceled, session.LastLoginEnding?.Status);
        Assert.Null(session.LastLoginFailureMessage);
        Assert.False(session.LoginCanceling);
        Assert.True(session.LoginSettled);
    }

    // A sign-in whose request went away has ended as canceled, but the container may still work on its login. A Cancel the
    // container leaves unanswered is canceled all the same, the log names what may still run, and nothing the container
    // sends later brings the sign-in back.
    [Fact]
    public async Task LatePushesAfterAnUnansweredCancelDoNotBringTheCanceledSignInBackAsync()
    {
        var logger = new CapturingLogger();
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) =
            CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true, logger: logger);
        var client = new ScriptedLoginDaemonClient { HoldStartLogin = true, CancelAcknowledged = false };
        session.Client = client;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        using var request = new CancellationTokenSource();
        Task<CredentialChallenge?> logIn = daemon.StartPersistentLoginAsync(
            session.Id, null, () => { }, session.UserId, cancellationToken: request.Token);
        await client.StartLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        await request.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => logIn.WaitAsync(TimeSpan.FromSeconds(10)));
        PrefillLoginEnding ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.True(session.LoginLeftRunning);

        Assert.True(await daemon.CancelLoginAsync(session.Id).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("may still work on that login", StringComparison.Ordinal));
        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "late-question",
            CredentialType = "username",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        await client.RaiseStatusAsync(new DaemonStatus { Status = "awaiting-login", Message = "Login failed: refused", ErrorCode = "login-failed" });
        await client.RaiseStatusAsync(new DaemonStatus { Status = "logged-in" });

        Assert.Same(ending, session.LastLoginEnding);
        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)?.Status);
        Assert.Null(session.LoginOperationId);
        Assert.Null(session.PendingLoginChallenge);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.False(session.LoginCanceling);
        Assert.True(session.LoginLeftRunning);
    }

    // The container answers the login command itself with an error code while a Cancel is out.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoginCommandRefusedDuringACancelLeavesTheSignInCanceledAsync(bool cancelAnswered)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = new ScriptedLoginDaemonClient
        {
            NeverAuthenticates = true,
            HoldStartLogin = true,
            HoldCancelLogin = true,
            CancelAcknowledged = cancelAnswered
        };
        session.Client = client;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        Task<CredentialChallenge?> logIn = daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId);
        await client.StartLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);

        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.LoginSendFailure = new DaemonCommandException("login-in-progress");
        client.ReleaseStartLogin.SetResult();
        await Record.ExceptionAsync(() => logIn.WaitAsync(TimeSpan.FromSeconds(10)));
        client.ReleaseCancelLogin.SetResult();

        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertCanceled(tracker, session, operationId);
    }

    // "Use my saved login" is refused by the container while a Cancel is out.
    [Fact]
    public async Task ASavedLoginRefusedDuringACancelLeavesTheSignInCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (_, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        using var daemon = new PrefillContainerOrchestrationTests.TestSteamDaemon(NewDeps(tracker), new RecordingContainerGateway())
        {
            HeldSavedLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var client = new ScriptedLoginDaemonClient { NeverAuthenticates = true };
        session.Client = client;
        daemon.InjectSession(session);
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        Task<CredentialChallenge?> logIn = DaemonTestMethods.StartSavedLoginAsync(daemon, session);
        await daemon.SavedLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);

        client.HoldCancelLogin = true;
        int cancelsBefore = client.CancelLoginCallCount;
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => client.CancelLoginCallCount > cancelsBefore);
        daemon.HeldSavedLogin.SetException(new DaemonCommandException("prefill-active"));
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => session.LastLoginEnding is not null);
        client.ReleaseCancelLogin.SetResult();
        await Record.ExceptionAsync(() => logIn.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertCanceled(tracker, session, operationId);
    }

    // "Use my saved login" first cancels what the container still runs. A second one the container leaves unanswered
    // fails the sign-in, but not one the person canceled meanwhile.
    [Fact]
    public async Task ASavedLoginCanceledBeforeItsCommandEndsCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (_, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        using var daemon = new PrefillContainerOrchestrationTests.TestSteamDaemon(NewDeps(tracker), new RecordingContainerGateway())
        {
            HeldSavedLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var client = new ScriptedLoginDaemonClient { NeverAuthenticates = true, HoldCancelLogin = true, CancelAcknowledged = false };
        session.Client = client;
        session.LoginCancelUnconfirmed = true;
        daemon.InjectSession(session);
        var ended = new List<OperationInfo>();
        tracker.OperationCompleting += ended.Add;
        Guid loginId = Guid.NewGuid();
        Task<CredentialChallenge?> logIn = daemon.ReusePersistentIntegrationLoginAsync(
            session.Id, null, () => { }, Guid.NewGuid(), new IntegrationLease(daemon, 0, null, () => { }, () => { }), loginId);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await daemon.CancelLoginAsync(session.Id, loginId: loginId);
        client.ReleaseCancelLogin.SetResult();

        await Assert.ThrowsAsync<OperationCanceledException>(() => logIn.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(OperationStatus.Canceled, Assert.Single(ended).Status);
        Assert.Null(session.LastLoginFailureMessage);
        Assert.Null(session.LastLoginFailureKey);
        Assert.False(daemon.SavedLoginEntered.Task.IsCompleted);
    }

    // The container goes away while a Cancel is out.
    [Fact]
    public async Task AContainerLostDuringACancelLeavesTheSignInCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;
        client.CancelAcknowledged = false;
        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId);
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;

        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "FailLostSessionAsync", session, client);
        client.ReleaseCancelLogin.SetResult();

        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertCanceled(tracker, session, operationId);
        Assert.Equal(DaemonSessionStatus.Failed, session.Status);
    }

    // The session runs out, or the app stops, while a Cancel is out. The end of the session ends the run, so it needs no
    // answer to the Cancel.
    [Theory]
    [InlineData("expiry", true)]
    [InlineData("expiry", false)]
    [InlineData("shutdown", true)]
    [InlineData("shutdown", false)]
    public async Task ASessionTheAppEndsDuringACancelLeavesTheSignInCanceledAsync(string endedBy, bool cancelAnswered)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;
        client.CancelAcknowledged = cancelAnswered;
        await daemon.StartLoginAsync(session.Id);
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (endedBy == "expiry")
        {
            session.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            await daemon.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }

        OperationInfo atSessionEnd = Assert.IsType<OperationInfo>(tracker.GetOperation(operationId));
        Assert.Equal(OperationStatus.Canceled, atSessionEnd.Status);
        Assert.Empty(atSessionEnd.Warnings);
        client.ReleaseCancelLogin.SetResult();
        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertCanceled(tracker, session, operationId);
    }

    // The database refuses the session's row while a Cancel is out, so the session leaves the list.
    [Fact]
    public async Task ASessionTakenOffTheListDuringACancelLeavesTheSignInCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;
        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId);
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "UnlistSessionAsync", session);

        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)?.Status);
        client.ReleaseCancelLogin.SetResult();
        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertCanceled(tracker, session, operationId);
    }

    // The answer with a banned name meets a Cancel that is already out. The name is still refused.
    [Fact]
    public async Task ABannedNameTypedDuringACancelLeavesTheSignInCanceledAsync()
    {
        const string bannedName = "banneduser";
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"banned_name_cancel_{Guid.NewGuid():N}")
            .Options);
        await new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance).BanUserAsync(bannedName, "blocked account");
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        CredentialChallenge prompt = PersistentLoginSessionPinningTests.NewChallenge("name-prompt", "username");
        var client = new ScriptedLoginDaemonClient(challengeOnLogin: prompt) { HoldCancelLogin = true };
        (TestableSteamDaemonService daemon, DaemonSession session) = TestableSteamDaemonService.CreateSessionWithClient(
            client, isPersistent: true, contexts: contexts, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        Guid operationId = Assert.IsType<Guid>(session.LoginOperationId);
        Task<bool> cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        ForbiddenException refusal = await Assert.ThrowsAsync<ForbiddenException>(
            () => daemon.ProvideCredentialAsync(session.Id, prompt, bannedName));
        client.ReleaseCancelLogin.SetResult();

        Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("errors.prefill.banned", refusal.StageKey);
        AssertCanceled(tracker, session, operationId);
    }

    private static void AssertCanceled(UnifiedOperationTracker tracker, DaemonSession session, Guid operationId)
    {
        Assert.Equal("errors.integration.signInCanceled", session.LastLoginEnding?.StageKey);
        Assert.Equal(OperationStatus.Canceled, session.LastLoginEnding?.Status);
        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)?.Status);
        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginFailureMessage);
        Assert.Null(session.LoginOperationId);
        Assert.False(session.LoginCanceling);
    }

    // The automatic sign-in suppresses the prompts too and has no operation, so it records and shows nothing.
    [Fact]
    public async Task AnUnreadableLoginFileDuringTheAutomaticSignInStaysSilentAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        session.AuthState = DaemonAuthState.LoggingIn;
        session.SuppressLoginChallengePublication = true;

        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "ApplyStatusAsync", session,
            new DaemonStatus { Status = "awaiting-login", ErrorCode = "auth-lost", ReasonCode = "login-file-unreadable" }, null);

        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginEnding);
        Assert.Empty(tracker.GetRuns().Runs);
    }

    // "Use my saved login" waits up to 2 minutes for the container's answer. An unreadable login file is that answer.
    [Theory]
    [InlineData("login-failed")]
    [InlineData("auth-lost")]
    public async Task ASavedLoginEndsAtOnceWhenTheContainerCannotReadItsLoginFileAsync(string errorCode)
    {
        TimeSpan endLimit = TimeSpan.FromSeconds(10);
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (_, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        using var daemon = new PrefillContainerOrchestrationTests.TestSteamDaemon(NewDeps(tracker), new RecordingContainerGateway())
        {
            HeldSavedLogin = new TaskCompletionSource(),
            SavedLoginAccepted = true
        };
        daemon.HeldSavedLogin.SetResult();
        var readAfterLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ScriptedLoginDaemonClient
        {
            StatusHandler = _ =>
            {
                if (daemon.SavedLoginEntered.Task.IsCompleted) readAfterLogin.TrySetResult();
                return Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "not-logged-in" });
            }
        };
        session.Client = client;
        daemon.InjectSession(session);
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        Task<CredentialChallenge?> login = DaemonTestMethods.StartSavedLoginAsync(daemon, session);
        await readAfterLogin.Task.WaitAsync(endLimit);
        Assert.NotNull(session.LoginOperationId);
        await client.RaiseStatusAsync(new DaemonStatus
        {
            Status = "awaiting-login",
            Message = "The container text.",
            ErrorCode = errorCode,
            ReasonCode = "login-file-unreadable"
        });

        Assert.True(await Task.WhenAny(login, Task.Delay(endLimit)) == login,
            "The saved login still waits 10 seconds after the container said it cannot read its login file.");
        Assert.Null(await login);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal("errors.prefill.loginFileUnreadable", session.LastLoginEnding?.StageKey);
        (_, ErrorResponse? refusal) = await daemon.ResolveStartWithoutChallengeAsync(session, loginCommandDispatched: true);
        Assert.Equal("errors.prefill.loginFileUnreadable", refusal?.StageKey);
    }

    /// <summary>
    /// The daemon reports a refused sign-in as "awaiting-login" with the "login-failed" error code through its
    /// status push, which can arrive while the login call still waits (a saved login) or after it returned
    /// a prompt. That sign-in ends as a failure that stays until closed; any other sign-out ends it as a
    /// cancel that leaves on its own.
    /// </summary>
    [Theory]
    [InlineData("Login failed: Credentials rejected.", "login-failed", DaemonAuthState.LoggingIn, OperationStatus.Failed)]
    [InlineData("Login failed: Credentials rejected.", "login-failed", DaemonAuthState.PasswordRequired, OperationStatus.Failed)]
    [InlineData("Login canceled", null, DaemonAuthState.PasswordRequired, OperationStatus.Canceled)]
    public async Task APushedSignInFailureEndsItAsAFailure(string message, string? errorCode, DaemonAuthState stateAtPush, OperationStatus expected)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = stateAtPush;

        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "ApplyStatusAsync", session,
            new DaemonStatus { Status = "awaiting-login", Message = message, ErrorCode = errorCode }, null);

        Assert.Equal(expected, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(expected == OperationStatus.Failed,
            tracker.GetRuns().Runs.Any(row => row.OperationId == operationId && row.Retained));
        var ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        Assert.Equal(session.LoginAttempt, ending.LoginAttempt);
        Assert.Equal(expected, ending.Status);
        Assert.Equal(
            expected == OperationStatus.Failed ? "prefill.auth.signInRefused" : "errors.integration.signInCanceled",
            ending.StageKey);
    }

    /// <summary>
    /// A sign-in the daemon ends at a prompt or while still at <see cref="DaemonAuthState.LoggingIn"/> sends no further
    /// challenge, so the next read of that attempt answers how it ended.
    /// </summary>
    [Theory]
    [InlineData(DaemonAuthState.PasswordRequired, "awaiting-login")]
    [InlineData(DaemonAuthState.TwoFactorRequired, "logged-in")]
    [InlineData(DaemonAuthState.LoggingIn, "awaiting-login")]
    public async Task ASignInEndedAtAPromptIsToldToTheNextReadOfItsAttempt(DaemonAuthState stateAtPush, string reply)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (TestableSteamDaemonService daemon, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        session.Client = new ScriptedLoginDaemonClient { StatusOverride = new DaemonStatus { Status = reply } };
        // Sending the answer drops the cached prompt.
        session.PendingLoginChallenge = null;
        session.AuthState = stateAtPush;
        long attempt = session.LoginAttempt;

        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "ApplyStatusAsync", session,
            new DaemonStatus { Status = reply }, null);

        (CredentialChallenge? prompt, PersistentLoginStatusResponse? status) =
            await daemon.ReadLoginChallengeAsync(session, attempt).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(prompt);
        Assert.Equal(reply == "logged-in" ? "logged-in" : "ended", status?.Status);
    }

    /// <summary>
    /// A browser that missed the auth-state event reads how the sign-in ended from the session snapshot every
    /// resubscribe sends.
    /// </summary>
    [Fact]
    public async Task ASessionSnapshotCarriesItsLastSignInsEnding()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        session.AuthState = DaemonAuthState.PasswordRequired;

        await DaemonTestMethods.PushRefusalAsync(daemon, session);

        var snapshot = DaemonSessionDto.FromSession(session);
        Assert.NotNull(snapshot.LoginEnding);
        Assert.Equal(session.LastLoginEnding, snapshot.LoginEnding);
    }

    /// <summary>
    /// A refused persistent sign-in sends no further challenge, so a read for the attempt that was refused must
    /// answer how it ended instead of leaving the dialog to its deadline; a read for another attempt must not.
    /// </summary>
    [Fact]
    public async Task APersistentChallengeReadAnswersHowItsAttemptEnded()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(
            tracker, ScheduledPrefillConstants.DeriveSystemUserId(), isPersistent: true);
        var controller = CreateController(daemon, Guid.NewGuid());
        await controller.StartLoginAsync(
            new PersistentLoginRequest
            {
                Service = PrefillPlatform.Steam,
                SessionId = session.Id
            },
            CancellationToken.None);
        session.AuthState = DaemonAuthState.PasswordRequired;
        await DaemonTestMethods.PushRefusalAsync(daemon, session);

        var ended = await controller.GetChallengeAsync(
            PrefillPlatform.Steam, sessionId: session.Id, loginAttempt: session.LoginAttempt);

        var response = Assert.IsType<PersistentLoginStatusResponse>(Assert.IsType<OkObjectResult>(ended.Result).Value);
        Assert.Equal("ended", response.Status);
        Assert.Equal(OperationStatus.Failed, Assert.IsType<PrefillLoginEnding>(response.LoginEnding).Status);
        Assert.Equal("prefill.auth.signInRefused", response.LoginEnding.StageKey);

        var other = await controller.GetChallengeAsync(
            PrefillPlatform.Steam, sessionId: session.Id, loginAttempt: session.LoginAttempt + 1);
        Assert.False((other.Result as OkObjectResult)?.Value is PersistentLoginStatusResponse { Status: "ended" });
    }

    /// <summary>
    /// A daemon without concurrent prefill and with no run that drops its connection while a sign-in waits
    /// at a prompt leaves nothing to answer that prompt, and the expiry sweeps skip the Failed session it
    /// becomes. The sign-in must end as a failure that stays until closed, not run forever, and the temporary
    /// session itself is ended.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisconnectAtAPromptEndsTheSignInAsAFailure(bool statusRead)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        // A read status with no protocol version is an outdated daemon; no read leaves the capabilities unknown.
        if (statusRead)
            session.Capabilities = new DaemonStatus { Status = "logged-in" };
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.PasswordRequired;

        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "OnDisconnectedAsync", session, session.Client);
        await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(40));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (session.Status != DaemonSessionStatus.Canceled && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.Equal(DaemonSessionStatus.Canceled, session.Status);
        Assert.Equal(OperationStatus.Failed, tracker.GetOperation(operationId)!.Status);
        Assert.Contains(tracker.GetRuns().Runs, row => row.OperationId == operationId && row.Retained);
        Assert.Equal("errors.prefill.requestFailed", Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding).StageKey);
        Assert.Equal("errors.prefill.requestFailed", session.LastLoginFailureKey);
        Assert.Null(session.LoginOperationId);
        Assert.False(session.Recovering);
    }

    /// <summary>
    /// A socket drop during a person's Cancel errors a persistent session whose daemon has no concurrent prefill. The
    /// cancel the daemon acknowledges afterwards must not set that session back to Active, or the next Log in would
    /// pass the errored-session refusal and the next Start would keep the dropped daemon instead of replacing it.
    /// </summary>
    [Fact]
    public async Task ADropDuringAPersonsCancelLeavesThePersistentSessionErrored()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = (ScriptedLoginDaemonClient)session.Client;
        await daemon.StartLoginAsync(session.Id);
        client.CancelAcknowledged = false;
        client.HoldCancelLogin = true;
        // The read after the unanswered cancel finds the daemon signed out, and the next cancel is acknowledged.
        client.StatusHandler = _ =>
        {
            client.CancelAcknowledged = true;
            return Task.FromResult<DaemonStatus?>(new DaemonStatus { Type = "status", Status = "not-logged-in", Timestamp = DateTime.UtcNow });
        };

        var cancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "OnDisconnectedAsync", session, session.Client);
        client.ReleaseCancelLogin.SetResult();
        await Record.ExceptionAsync(() => cancel.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(DaemonSessionStatus.Failed, session.Status);
        // The check the next Start runs before it creates anything (PrefillDaemonServiceBase.CreateSessionCoreAsync).
        Assert.True(PersistentSingletonGates.ShouldReplaceFailedSession(session));
        var refusal = await Assert.ThrowsAsync<ConflictException>(() => daemon.StartLoginAsync(session.Id));
        Assert.Equal("prefill.errors.sessionErrored", refusal.StageKey);
    }

    /// <summary>
    /// A run refused before it takes an attempt number of its own must not replace the ending the session already
    /// holds for the attempt it still carries.
    /// </summary>
    [Fact]
    public async Task ARunRefusedBeforeItsAttemptKeepsThePreviousEnding()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.LastLoginEnding = new PrefillLoginEnding(
            session.LoginAttempt, OperationStatus.Failed, "prefill.auth.signInRefused");
        session.LoginStopReason = "common.notifications.warnings.signInExpired";
        session.AuthState = DaemonAuthState.NotAuthenticated;

        typeof(PrefillDaemonServiceBase)
            .GetMethod("CompleteLoginOperation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(daemon, [session]);

        var ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("prefill.auth.signInRefused", ending.StageKey);
        Assert.Equal(OperationStatus.Failed, tracker.GetOperation(operationId)!.Status);
    }

    /// <summary>
    /// A persistent container's refused sign-in already shows as the red line on its container card, so
    /// the sign-in's own run ends without a kept card; a refused sign-in on the Prefill page keeps its card.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedContainerSignInKeepsNoRunCard(bool isPersistent)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent);
        await (isPersistent
            ? daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid())
            : daemon.StartLoginAsync(session.Id));
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);

        session.LastLoginFailureMessage = "Sign-in was refused.";
        await daemon.CancelLoginAsync(session.Id);

        Assert.Equal(!isPersistent, tracker.GetRuns().Runs.Any(row => row.OperationId == operationId && row.Retained));
    }

    /// <summary>
    /// A sign-in nobody came back to is ended by the app, so it draws red and names why instead of
    /// drawing the gray card of a cancel the person asked for.
    /// </summary>
    [Fact]
    public async Task AnAbandonedSignInTheAppEndedIsRedAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;

        var result = await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));

        Assert.Equal(1, result.AbandonedLoginsCanceled);
        var operation = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal("common.notifications.warnings.signInExpired", Assert.Single(operation.Warnings).StageKey);
        var ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("common.notifications.warnings.signInExpired", ending.StageKey);
    }

    /// <summary>
    /// The expired reason belongs to the cancel that ends the sign-in. When the daemon leaves the app's cancel
    /// unanswered while the sign-in still runs, the sign-in ends failed with that reason and the session is
    /// marked for replacement, so no later sweep tries it again.
    /// </summary>
    [Fact]
    public async Task ASignInWhoseExpiryCancelGoesUnansweredEndsFailedAndIsReplacedAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, Guid.NewGuid());
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.CancelAcknowledged = false;

        var result = await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));

        Assert.Equal(0, result.AbandonedLoginsCanceled);
        var operation = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Contains(operation.Warnings, warning => warning.StageKey == "common.notifications.warnings.signInExpired");
        Assert.Equal(DaemonSessionStatus.Failed, session.Status);

        await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));
        Assert.Equal(1, client.CancelLoginCallCount);
    }

    /// <summary>
    /// The sweep's cancel joins a cancel the person already started; the person's cancel owns the ending,
    /// so the sign-in ends gray with no expired warning.
    /// </summary>
    [Fact]
    public async Task AnExpiryCancelThatJoinsThePersonsCancelLeavesItGrayAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;

        var personsCancel = daemon.CancelLoginAsync(session.Id);
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sweep = daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));
        await Task.Delay(200);
        Assert.False(sweep.IsCompleted);
        client.ReleaseCancelLogin.SetResult();
        await personsCancel;
        await sweep;

        var operation = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Empty(operation.Warnings);
    }

    /// <summary>
    /// The daemon announces the ended sign-in before it answers the cancel, so that announcement must end
    /// the sign-in red with the expired reason, and the reason must not outlive it to turn the next
    /// sign-in's cancel red.
    /// </summary>
    [Fact]
    public async Task AnExpiredSignInEndsRedAndLeavesNoReasonForTheNextSignInAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var firstRunId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);

        await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));

        var firstRun = tracker.GetOperation(firstRunId)!;
        Assert.Equal(OperationStatus.Failed, firstRun.Status);
        Assert.Equal("common.notifications.warnings.signInExpired", Assert.Single(firstRun.Warnings).StageKey);
        Assert.Null(session.LoginStopReason);

        await daemon.StartLoginAsync(session.Id);
        var secondRunId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;
        await daemon.CancelLoginAsync(session.Id);

        var secondRun = tracker.GetOperation(secondRunId)!;
        Assert.Equal(OperationStatus.Canceled, secondRun.Status);
        Assert.Empty(secondRun.Warnings);
    }

    /// <summary>
    /// A new sign-in starts with no stop reason, so a reason left on the session by a cancel that judged an
    /// earlier sign-in ended never turns this sign-in's cancel red.
    /// </summary>
    [Fact]
    public async Task ANewSignInStartsWithNoStopReasonAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        // What the owner branch of CancelLoginAsync leaves when the sign-in it judged still waiting ended in the instant before that branch.
        session.LoginStopReason = "common.notifications.warnings.signInExpired";
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;

        await daemon.CancelLoginAsync(session.Id);

        var operation = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Empty(operation.Warnings);
    }

    /// <summary>
    /// The sweep reads the sign-in's state when it lists sessions, so its cancel can land after the sign-in
    /// succeeded. A cancel that names a stop reason ends only a sign-in that still waits: this one stays
    /// signed in and keeps no reason.
    /// </summary>
    [Fact]
    public async Task AnExpiryCancelThatLandsAfterTheSignInSucceededLeavesItSignedInAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        var status = RunClient.Capabilities(Guid.NewGuid().ToString());
        status.Status = "logged-in";
        ((ScriptedLoginDaemonClient)session.Client).StatusOverride = status;
        await daemon.GetSessionStatusAsync(session.Id);
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);

        var canceled = await daemon.CancelLoginAsync(session.Id, stopReason: "common.notifications.warnings.signInExpired");

        Assert.False(canceled);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        Assert.Null(session.LoginStopReason);
    }

    /// <summary>
    /// The daemon can finish the sign-in while the sweep's cancel is on its way to it. A daemon whose login
    /// finished announces the sign-in and leaves it alone when the cancel arrives, so the session stays signed
    /// in and the sweep does not count a cancel.
    /// </summary>
    [Fact]
    public async Task ASignInThatFinishesWhileTheExpiryCancelIsInFlightStaysSignedInAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;

        var sweep = daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var status = RunClient.Capabilities(Guid.NewGuid().ToString());
        status.Status = "logged-in";
        client.StatusOverride = status;
        client.LoginFinished = true;
        await daemon.GetSessionStatusAsync(session.Id);
        client.ReleaseCancelLogin.TrySetResult();
        var result = await sweep.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(0, result.AbandonedLoginsCanceled);
        Assert.True(session.LoginSettled);
    }

    /// <summary>
    /// A daemon whose sign-in finished in the same instant can answer the sweep's cancel before it announces the
    /// sign-in. Its status already reads signed in, so the session stays signed in and the sweep counts no cancel.
    /// </summary>
    [Fact]
    public async Task ASignInTheDaemonFinishedBeforeAnsweringTheExpiryCancelStaysSignedInAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        session.AuthState = DaemonAuthState.UsernameRequired;
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.HoldCancelLogin = true;

        var sweep = daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));
        await client.CancelLoginEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var status = RunClient.Capabilities(Guid.NewGuid().ToString());
        status.Status = "logged-in";
        client.StatusOverride = status;
        client.LoginFinished = true;
        client.ReleaseCancelLogin.TrySetResult();
        var result = await sweep.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(0, result.AbandonedLoginsCanceled);
        Assert.True(session.LoginSettled);
    }

    /// <summary>
    /// A sign-in that ends signed in is settled, the same way an untracked status push settles one, so a
    /// persistent container's image update does not wait for a restart.
    /// </summary>
    [Fact]
    public async Task ASignInThatEndsSignedInIsSettledAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);
        var status = RunClient.Capabilities(Guid.NewGuid().ToString());
        status.Status = "logged-in";
        ((ScriptedLoginDaemonClient)session.Client).StatusOverride = status;

        await daemon.GetSessionStatusAsync(session.Id);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.True(session.LoginSettled);
    }

    /// <summary>
    /// A session the app ends (expired or shutting down) ends its open sign-in red; any other
    /// termination reason is a person's choice and stays a gray cancel.
    /// </summary>
    [Theory]
    [InlineData("expiry", OperationStatus.Failed, "common.notifications.warnings.signInSessionEnded")]
    [InlineData("shutdown", OperationStatus.Failed, "common.notifications.warnings.signInSessionEnded")]
    [InlineData("person", OperationStatus.Canceled, null)]
    public async Task ATerminatedSessionEndsItsSignInByWhoEndedIt(string endedBy, OperationStatus expected, string? warningKey)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);

        if (endedBy == "expiry")
        {
            session.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);
        }
        else if (endedBy == "shutdown")
            await daemon.StopAsync(CancellationToken.None);
        else
            await daemon.TerminateSessionAsync(session.Id, "User requested");

        var operation = tracker.GetOperation(operationId)!;
        Assert.Equal(expected, operation.Status);
        Assert.Equal(warningKey, operation.Warnings.SingleOrDefault()?.StageKey);
    }

    /// <summary>
    /// The reason text is for logs: a stop whose text reads like an app-ended one but carries no key stays a
    /// person's cancel.
    /// </summary>
    [Theory]
    [InlineData("Session expired")]
    [InlineData("Service shutdown")]
    public async Task AStopIsNotAnAppEndBecauseItsTextSaysSo(string reason)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        await daemon.StartLoginAsync(session.Id);
        var operationId = Assert.IsType<Guid>(session.LoginOperationId);

        await daemon.TerminateSessionAsync(session.Id, reason);

        var operation = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Empty(operation.Warnings);
    }

    private static void AssertSignIn(UnifiedOperationTracker tracker, Guid operationId, Guid ownerSessionId)
    {
        var operation = Assert.IsType<OperationInfo>(tracker.GetOperation(operationId));
        Assert.Equal(OperationType.PrefillLogin, operation.Type);
        Assert.Equal(PrefillPlatform.Steam, operation.Metadata);
        var notice = Assert.IsType<RunNotice>(operation.Notice);
        Assert.Equal(NotificationMode.All, notice.Mode);
        Assert.Equal(RunTrigger.Manual, notice.Trigger);
        Assert.Equal(ownerSessionId, operation.OwnerSessionId);

        var row = Assert.Single(tracker.GetRuns().Runs);
        Assert.Equal(operationId, row.OperationId);
        Assert.Equal(ownerSessionId, row.OwnerSessionId);
        Assert.Equal(PrefillPlatform.Steam, row.ServiceId);
        Assert.Equal(RunVisibility.Card, row.Visibility);
    }

    /// <summary>
    /// A refusal the daemon pushes for a prompt nobody answered ends that sign-in, so the next start begins a new
    /// one instead of resuming the ended attempt's cached prompt.
    /// </summary>
    [Fact]
    public async Task ARefusedSignInIsNotResumedByTheNextStart()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };

        await daemon.StartLoginAsync(session.Id);
        var firstAttempt = session.LoginAttempt;
        Assert.NotNull(session.PendingLoginChallenge);

        await DaemonTestMethods.PushRefusalAsync(daemon, session);
        Assert.Null(session.PendingLoginChallenge);

        var second = await daemon.StartLoginAsync(session.Id);

        Assert.Equal(firstAttempt + 1, Assert.IsType<CredentialChallenge>(second).LoginAttempt);
        Assert.Equal(2, client.StartLoginCallCount);
    }

    /// <summary>
    /// A start while the previous sign-in still runs with its prompt answered ends that sign-in first, so the
    /// daemon's late refusal (it names no attempt) meets that sign-in's cancel, leaves it canceled and never ends the
    /// new one.
    /// </summary>
    [Fact]
    public async Task ANewStartEndsTheUnfinishedSignInBeforeItTakesItsAttempt()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };

        await daemon.StartLoginAsync(session.Id);
        var firstAttempt = session.LoginAttempt;
        var firstRunId = Assert.IsType<Guid>(session.LoginOperationId);
        // The state ProvideCredentialAsync and the daemon's acknowledgment leave: prompt consumed, sign-in still running.
        session.PendingLoginChallenge = null;
        session.AuthState = DaemonAuthState.LoggingIn;
        client.HoldCancelLogin = true;

        var start = daemon.StartLoginAsync(session.Id);
        var winner = await Task.WhenAny(client.CancelLoginEntered.Task, start).WaitAsync(TimeSpan.FromSeconds(10));
        var cancelEntered = ReferenceEquals(winner, client.CancelLoginEntered.Task);
        if (!cancelEntered)
        {
            await start.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await DaemonTestMethods.PushRefusalAsync(daemon, session);
        if (cancelEntered)
        {
            client.ReleaseCancelLogin.TrySetResult();
            await start.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var firstEnding = Assert.IsType<PrefillLoginEnding>(daemon.GetLoginEnding(session, firstAttempt));
        Assert.Equal(OperationStatus.Canceled, firstEnding.Status);
        Assert.Equal("errors.integration.signInCanceled", firstEnding.StageKey);
        Assert.Null(daemon.GetLoginEnding(session, firstAttempt + 1));
        Assert.Null(session.LastLoginFailureMessage);
        Assert.NotEqual(firstRunId, session.LoginOperationId);
        Assert.Equal(1, client.CancelLoginCallCount);
    }

    /// <summary>
    /// A start while the previous sign-in's prompt is still cached resumes it and cancels nothing.
    /// </summary>
    [Fact]
    public async Task AStartWhileAPromptIsCachedResumesItWithoutACancel()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };

        await daemon.StartLoginAsync(session.Id);
        var firstAttempt = session.LoginAttempt;

        var resumed = await daemon.StartLoginAsync(session.Id);

        Assert.Equal(firstAttempt, Assert.IsType<CredentialChallenge>(resumed).LoginAttempt);
        Assert.Equal(firstAttempt, session.LoginAttempt);
        Assert.Equal(1, client.StartLoginCallCount);
        Assert.Equal(0, client.CancelLoginCallCount);
    }

    /// <summary>
    /// One guest update whose send to a browser fails drops that browser's subscription, so it cannot hold the
    /// updates and endings that follow. The browser reads how its sign-in ended when it subscribes again, the way
    /// the hub's SubscribeToSessionAsync answers it.
    /// </summary>
    [Fact]
    public async Task ADroppedBrowserReadsTheSignInEndingWhenItSubscribesAgain()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, SlowFirstSendNotificationsProxy>();
        var proxy = (SlowFirstSendNotificationsProxy)(object)notifications;
        var (daemon, session) = CreateSessionWithClient(
            tracker, Guid.NewGuid(), isPersistent: false, notifications: notifications);
        daemon.AddSubscriber(session.Id, "conn-1");

        // The first guest event goes to conn-1 and its write fails at once, as a broken socket's write does.
        proxy.HeldSend.TrySetException(new IOException("Send failed"));
        await daemon.StartLoginAsync(session.Id).WaitAsync(TimeSpan.FromSeconds(20));
        lock (session.PrefillLock)
        {
            Assert.DoesNotContain("conn-1", session.SubscribedConnections);
        }

        proxy.ClearSends();
        session.AuthState = DaemonAuthState.PasswordRequired;
        await DaemonTestMethods.PushRefusalAsync(daemon, session);
        Assert.DoesNotContain(proxy.Sends(), send => send.ConnectionId == "conn-1");

        daemon.AddSubscriber(session.Id, "conn-1");
        var ending = Assert.IsType<PrefillLoginEnding>(DaemonSessionDto.FromSession(session).LoginEnding);
        Assert.Equal(session.LoginAttempt, ending.LoginAttempt);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("prefill.auth.signInRefused", ending.StageKey);
    }

    /// <summary>
    /// A new start ends the unfinished sign-in with the same auth-state push as any other cancel, and the push names
    /// the ended sign-in's own attempt, so the dialog that is starting reads it as the ending of what it replaced and
    /// not as its own refusal. The fake daemon copies the real one (steam-prefill-daemon
    /// SocketCommandInterface.HandleCancelLoginAsync and its EndSessionAsync): it announces "awaiting-login" before it answers an acknowledged
    /// cancel, and a service is wired to that announcement as PrefillDaemonServiceBase.ConnectAndRegisterSessionAsync does.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewStartAnnouncesTheEndedSignInUnderItsOwnAttempt(bool acknowledged)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, SlowFirstSendNotificationsProxy>();
        var proxy = (SlowFirstSendNotificationsProxy)(object)notifications;
        proxy.HeldSend.TrySetResult();
        var (daemon, session) = CreateSessionWithClient(
            tracker, Guid.NewGuid(), isPersistent: false, notifications: notifications);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.CancelAcknowledged = acknowledged;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };
        daemon.AddSubscriber(session.Id, "conn-1");

        await daemon.StartLoginAsync(session.Id);
        var firstAttempt = session.LoginAttempt;
        // The state ProvideCredentialAsync and the daemon's acknowledgment leave: prompt consumed, sign-in still running.
        session.PendingLoginChallenge = null;
        session.AuthState = DaemonAuthState.LoggingIn;
        proxy.ClearSends();

        if (!acknowledged)
        {
            // The earlier sign-in still holds the daemon, so this start sends no login and the session is ended.
            var refusal = await Assert.ThrowsAsync<ConflictException>(() => daemon.StartLoginAsync(session.Id));
            Assert.Equal("errors.prefill.loginCancelUnconfirmed", refusal.StageKey);
            Assert.Equal(1, client.StartLoginCallCount);
            return;
        }
        var second = await daemon.StartLoginAsync(session.Id);

        var endings = proxy.Sends().Where(send =>
                send.ConnectionId == "conn-1"
                && send.EventName == SignalREvents.AuthStateChanged
                && (string?)send.Payload!.GetType().GetProperty("authState")!.GetValue(send.Payload)
                    == nameof(DaemonAuthState.NotAuthenticated))
            .ToArray();
        Assert.NotEmpty(endings);
        Assert.All(endings, send =>
        {
            var attempt = Assert.IsType<long>(send.Payload!.GetType().GetProperty("loginAttempt")!.GetValue(send.Payload));
            Assert.Equal(firstAttempt, attempt);
        });
        Assert.Contains(proxy.Sends(), send =>
            send.ConnectionId == "conn-1" && send.EventName == SignalREvents.DaemonSessionUpdated);
        var firstEnding = Assert.IsType<PrefillLoginEnding>(daemon.GetLoginEnding(session, firstAttempt));
        Assert.Equal(OperationStatus.Canceled, firstEnding.Status);
        Assert.Equal("errors.integration.signInCanceled", firstEnding.StageKey);
        Assert.Equal(1, client.CancelLoginCallCount);
        Assert.Equal(firstAttempt + 1, Assert.IsType<CredentialChallenge>(second).LoginAttempt);
    }

    /// <summary>
    /// On a shared persistent container another holder's start is refused while the first holder's sign-in runs:
    /// that sign-in is theirs to finish or cancel.
    /// </summary>
    [Fact]
    public async Task AnotherHoldersStartIsRefusedWhileTheirSignInRuns()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };
        var holderA = Guid.NewGuid();
        var holderB = Guid.NewGuid();

        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, holderA);
        var firstAttempt = session.LoginAttempt;
        var firstRunId = Assert.IsType<Guid>(session.LoginOperationId);
        session.PendingLoginChallenge = null;
        session.AuthState = DaemonAuthState.LoggingIn;

        var refused = await Assert.ThrowsAsync<ConflictException>(
            () => daemon.StartPersistentLoginAsync(session.Id, null, () => { }, holderB));

        Assert.Equal("errors.prefill.loginInProgress", refused.StageKey);
        Assert.Equal(0, client.CancelLoginCallCount);
        Assert.Equal(firstRunId, session.LoginOperationId);
        Assert.Null(daemon.GetLoginEnding(session, firstAttempt));
    }

    /// <summary>
    /// The holder who started the unfinished sign-in ends it themselves with their next start.
    /// </summary>
    [Fact]
    public async Task TheSameHoldersStartEndsTheirOwnUnfinishedSignIn()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var client = (ScriptedLoginDaemonClient)session.Client;
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };
        var holder = Guid.NewGuid();

        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, holder);
        var firstRunId = Assert.IsType<Guid>(session.LoginOperationId);
        session.PendingLoginChallenge = null;
        session.AuthState = DaemonAuthState.LoggingIn;

        await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, holder);

        Assert.Equal(1, client.CancelLoginCallCount);
        Assert.NotEqual(firstRunId, session.LoginOperationId);
    }

    /// <summary>
    /// A force-stopped sign-in run is reaped from the tracker after a short wait (what OperationCancellationService.ForceKillAsync
    /// and the tracker's reap do), and the session still names it. Its owner's next start finds no run and ends the
    /// unfinished sign-in; only a run that is found with another owner is refused.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOwnersStartAfterAForceStopEndsTheirUnfinishedSignIn(bool isPersistent)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var holder = Guid.NewGuid();
        var (daemon, session) = CreateSessionWithClient(tracker, holder, isPersistent);
        var client = (ScriptedLoginDaemonClient)session.Client;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };

        async Task StartAsync() =>
            _ = isPersistent
                ? await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, holder)
                : await daemon.StartLoginAsync(session.Id);

        await StartAsync();
        var firstRunId = Assert.IsType<Guid>(session.LoginOperationId);
        session.PendingLoginChallenge = null;
        session.AuthState = DaemonAuthState.LoggingIn;
        tracker.CompleteOperation(firstRunId, success: false, canceled: true);
        OperationWaitingBlockerTests.Reap(tracker, firstRunId);
        Assert.Null(tracker.GetOperation(firstRunId));
        Assert.Equal(firstRunId, session.LoginOperationId);

        await StartAsync();

        Assert.Equal(1, client.CancelLoginCallCount);
        Assert.NotEqual(firstRunId, session.LoginOperationId);
    }

    /// <summary>
    /// A subscribe that arrives while a send to the same connection is waiting keeps the connection when that send
    /// fails: the tab subscribed again after the send's snapshot, so it is live.
    /// </summary>
    [Fact]
    public async Task AResubscribeDuringAStalledSendKeepsTheConnection()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, SlowFirstSendNotificationsProxy>();
        var proxy = (SlowFirstSendNotificationsProxy)(object)notifications;
        var (daemon, session) = CreateSessionWithClient(
            tracker, Guid.NewGuid(), isPersistent: false, notifications: notifications);
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        daemon.AddSubscriber(session.Id, "conn-1");

        var start = daemon.StartLoginAsync(session.Id);
        await proxy.FirstSendTaken.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // What the hub's SubscribeToSessionAsync does when the tab comes back.
        daemon.AddSubscriber(session.Id, "conn-1");
        proxy.HeldSend.TrySetException(new IOException("Send failed"));
        await start.WaitAsync(TimeSpan.FromSeconds(20));

        lock (session.PrefillLock)
        {
            Assert.Contains("conn-1", session.SubscribedConnections);
        }
    }

    /// <summary>
    /// A failed send drops its connection even when another tab subscribed while the send waited: only a subscribe
    /// by the stalled connection itself shows its tab is live, so the next broadcast does not wait on it again. The
    /// second subscribe is what the hub's SubscribeToSessionAsync does for another tab.
    /// </summary>
    [Fact]
    public async Task AFailedSendDropsItsConnectionWhenAnotherTabSubscribesMeanwhile()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, SlowFirstSendNotificationsProxy>();
        var proxy = (SlowFirstSendNotificationsProxy)(object)notifications;
        var (daemon, session) = CreateSessionWithClient(
            tracker, Guid.NewGuid(), isPersistent: false, notifications: notifications);
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        daemon.AddSubscriber(session.Id, "conn-1");

        var start = daemon.StartLoginAsync(session.Id);
        await proxy.FirstSendTaken.Task.WaitAsync(TimeSpan.FromSeconds(10));
        daemon.AddSubscriber(session.Id, "conn-2");
        proxy.HeldSend.TrySetException(new IOException("Send failed"));
        await start.WaitAsync(TimeSpan.FromSeconds(20));

        lock (session.PrefillLock)
        {
            Assert.DoesNotContain("conn-1", session.SubscribedConnections);
            Assert.Contains("conn-2", session.SubscribedConnections);
        }
    }

    /// <summary>
    /// A connection that subscribes again while the session already holds its limit keeps every live tab: only a new
    /// connection makes room by removing the oldest. A tab coming back into view subscribes again this way
    /// (usePrefillSignalR.ts resubscribes on visibility, and the hub's SubscribeToSessionAsync adds it).
    /// </summary>
    [Fact]
    public void AResubscribeAtTheConnectionLimitKeepsEveryLiveTab()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);

        daemon.AddSubscriber(session.Id, "conn-1");
        daemon.AddSubscriber(session.Id, "conn-2");
        daemon.AddSubscriber(session.Id, "conn-3");
        daemon.AddSubscriber(session.Id, "conn-3");

        lock (session.PrefillLock)
        {
            Assert.Contains("conn-1", session.SubscribedConnections);
            Assert.Contains("conn-2", session.SubscribedConnections);
            Assert.Contains("conn-3", session.SubscribedConnections);
        }
    }

    /// <summary>
    /// The abandoned sign-in sweep cancels the attempt it found overdue, so a restart that lands after the sweep's
    /// check and before its cancel takes the lock is left running. The logger callback stands in for the operating
    /// system pausing the sweep between its check and the cancel: it does what a start does (Login.cs moves the
    /// deadline, then the attempt, then the auth state) at the sweep's last log line before the cancel.
    /// </summary>
    [Fact]
    public async Task TheAbandonedSignInSweepLeavesASignInStartedAfterItsCheckAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var logger = new CapturingLogger<SteamDaemonService>();
        var (daemon, session) = CreateSessionWithClient(
            tracker, Guid.NewGuid(), isPersistent: false, logger: logger);
        var client = (ScriptedLoginDaemonClient)session.Client;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        await daemon.StartLoginAsync(session.Id);
        session.PendingLoginChallenge = null;
        session.AuthState = DaemonAuthState.UsernameRequired;
        var restarted = false;
        logger.OnLogged = entry =>
        {
            if (restarted || !entry.Message.Contains("went unanswered past its deadline")) return;
            restarted = true;
            lock (session.PrefillLock)
            {
                session.LoginExpiresAtUtc = DateTime.UtcNow.AddMinutes(15);
                session.LoginAttempt++;
                session.AuthState = DaemonAuthState.LoggingIn;
            }
        };

        var result = await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow.AddDays(1));

        Assert.True(restarted);
        Assert.Equal(0, result.AbandonedLoginsCanceled);
        Assert.Equal(0, client.CancelLoginCallCount);
        Assert.Equal(DaemonAuthState.LoggingIn, session.AuthState);
    }

    /// <summary>
    /// The subscriber set is changed by the broadcast's catch under the session lock, so a subscribe or an unsubscribe
    /// takes that lock too. The wait only gives an unlocked change time to finish; a locked one cannot, whatever the
    /// wait.
    /// </summary>
    [Fact]
    public async Task SubscribersChangeOnlyUnderTheSessionLockAsync()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);

        await AssertWaitsForTheSessionLockAsync(session, () => daemon.AddSubscriber(session.Id, "conn-2"));
        lock (session.PrefillLock) Assert.Contains("conn-2", session.SubscribedConnections);

        await AssertWaitsForTheSessionLockAsync(session, () => daemon.RemoveSubscriber("conn-2"));
        lock (session.PrefillLock) Assert.DoesNotContain("conn-2", session.SubscribedConnections);
    }

    /// <summary>
    /// Holds the session lock on a thread of its own, starts the change, and checks it has not finished within a second
    /// of starting while the lock is held.
    /// </summary>
    private static async Task AssertWaitsForTheSessionLockAsync(DaemonSession session, Action change)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (session.PrefillLock)
            {
                entered.Set();
                release.Wait();
            }
        });
        entered.Wait();
        using var started = new ManualResetEventSlim();
        var run = Task.Run(() =>
        {
            started.Set();
            change();
        });
        // Waits for the change to start, so a thread pool slow to run it cannot hide an unlocked change. Once started,
        // an unlocked change finishes in microseconds; a locked one cannot finish while the lock is held.
        started.Wait();
        var finishedWhileLocked = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(1))) == run;
        release.Set();
        await holder;
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(finishedWhileLocked);
    }

    /// <summary>
    /// A cancel that names an older attempt, which is what the hub passes through from a stale dialog's timer, leaves
    /// the newer sign-in running (Login.cs refuses an older attempt before it reaches the daemon).
    /// </summary>
    [Fact]
    public async Task AStaleAttemptsCancelLeavesTheNewerSignInRunning()
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var (daemon, session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        var client = (ScriptedLoginDaemonClient)session.Client;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        client.OnCredentialChallenge += _ =>
        {
            session.AuthState = DaemonAuthState.UsernameRequired;
            return Task.CompletedTask;
        };

        await daemon.StartLoginAsync(session.Id);
        var firstAttempt = session.LoginAttempt;
        session.PendingLoginChallenge = null;
        session.AuthState = DaemonAuthState.LoggingIn;
        await daemon.StartLoginAsync(session.Id);
        var secondRunId = Assert.IsType<Guid>(session.LoginOperationId);
        var cancelCallsBefore = client.CancelLoginCallCount;

        Assert.False(await daemon.CancelLoginAsync(session.Id, loginAttempt: firstAttempt, cancellationToken: CancellationToken.None));

        Assert.Equal(secondRunId, session.LoginOperationId);
        Assert.Equal(OperationStatus.Running, tracker.GetOperation(secondRunId)!.Status);
        Assert.Equal(cancelCallsBefore, client.CancelLoginCallCount);
    }

    private static PersistentPrefillController CreateController(TestableSteamDaemonService daemon, Guid callerSessionId)
    {
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_login_controller_{Guid.NewGuid():N}")
            .Options);
        var controller = new PersistentPrefillController(
            new ServiceCollection().AddSingleton<SteamDaemonService>(daemon).BuildServiceProvider(),
            (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
            NullLogger<PersistentPrefillController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = callerSessionId,
            SessionType = SessionType.Admin
        };
        return controller;
    }

    /// <summary>The socket text of a failed sign-in. <paramref name="reasonField"/> goes in as written, so it can be missing.</summary>
    private static string FailedSignInPush(string errorCode, string reasonField)
        => $$$"""{"type":"auth-state","data":{"state":"awaiting-login","message":"The container text.","errorCode":"{{{errorCode}}}"{{{reasonField}}}}}""";

    /// <summary>
    /// Starts a sign-in that waits at a question, then puts a client in place that reads raw socket text and hands each
    /// status push to the session.
    /// </summary>
    private static async Task<(DaemonSession Session, SocketDaemonClient Client, Guid OperationId)> StartSignInOnSocketClientAsync(
        PrefillPlatform platform, IUnifiedOperationTracker tracker)
    {
        (TestableSteamDaemonService steam, DaemonSession session) = CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: false);
        PrefillDaemonServiceBase daemon = steam;
        if (platform == PrefillPlatform.Epic)
        {
            var epic = new TestEpicDaemon(NewDeps(tracker), new RecordingContainerGateway());
            epic.InjectSession(session);
            daemon = epic;
        }
        else if (platform == PrefillPlatform.Xbox)
        {
            var xbox = new TestXboxDaemon(NewDeps(tracker), new RecordingContainerGateway());
            xbox.InjectSession(session);
            daemon = xbox;
        }
        session.Platform = platform.ToString();

        CredentialChallenge? question = await daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId);
        session.PendingLoginChallenge = question;
        session.AuthState = DaemonAuthState.LoggingIn;
        SocketDaemonClient client = DaemonTestMethods.NewSocketClient();
        session.Client = client;
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        return (session, client, Assert.IsType<Guid>(session.LoginOperationId));
    }

    internal static DaemonDeps NewDeps(IUnifiedOperationTracker? tracker = null, ISignalRNotificationService? notifications = null)
    {
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_login_deps_{Guid.NewGuid():N}")
            .Options);
        return new DaemonDeps(
            notifications ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new ConfigurationBuilder().Build(),
            DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance),
            new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
            new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions()),
            DispatchProxy.Create<ILancacheServerLocator, NullReturningProxy>(),
            OperationTracker: tracker);
    }

    internal static (TestableSteamDaemonService Daemon, DaemonSession Session) CreateSessionWithClient(
        IUnifiedOperationTracker tracker, Guid userId, bool isPersistent, bool isTemporary = false,
        ISignalRNotificationService? notifications = null, ILogger<SteamDaemonService>? logger = null)
    {
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_login_{Guid.NewGuid():N}")
            .Options);
        var daemon = new TestableSteamDaemonService(
            logger ?? NullLogger<SteamDaemonService>.Instance,
            notifications ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new ConfigurationBuilder().Build(),
            (IPathResolver)DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
            (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance),
            new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
            new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions()),
            operationTracker: tracker);

        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = userId,
            Status = DaemonSessionStatus.Active,
            IsPersistent = isPersistent,
            IsTemporary = isTemporary,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            // A username challenge keeps the sign-in open the way a real one does while it waits
            // for the user.
            Client = new ScriptedLoginDaemonClient(challengeOnLogin: new CredentialChallenge
            {
                ChallengeId = "username-challenge",
                CredentialType = "username",
                ExpiresAt = DateTime.UtcNow.AddMinutes(5)
            })
        };
        daemon.InjectSession(session);

        return (daemon, session);
    }

    /// <summary>
    /// Records every per-connection send, and answers the first one with a task the test completes or faults.
    /// </summary>
    private class SlowFirstSendNotificationsProxy : NullReturningProxy
    {
        private readonly object _gate = new();
        private readonly List<(string ConnectionId, string EventName, object? Payload)> _sends = new();
        private bool _firstSendTaken;

        public TaskCompletionSource HeldSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstSendTaken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ClearSends()
        {
            lock (_gate) _sends.Clear();
        }

        public (string ConnectionId, string EventName, object? Payload)[] Sends()
        {
            lock (_gate) return _sends.ToArray();
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISignalRNotificationService.SendToPrefillClientRawAsync) && args is { Length: >= 2 })
            {
                lock (_gate)
                {
                    _sends.Add(((string)args[0]!, (string)args[1]!, args.Length >= 3 ? args[2] : null));
                    if (!_firstSendTaken)
                    {
                        _firstSendTaken = true;
                        FirstSendTaken.TrySetResult();
                        return HeldSend.Task;
                    }
                }
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
