using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

public sealed class UnansweredLoginOnSignedInSessionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnansweredLoginOnASessionHeldAsSignedInEndsFailedAsync(bool statusExplicitlySignedOut)
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        Guid operationId = Guid.Empty;
        tracker.OperationCompleting += operation =>
        {
            if (operation.Id == operationId)
            {
                terminal = operation;
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        bool dispatched = false;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(
            dispatched && statusExplicitlySignedOut ? new DaemonStatus { Status = "awaiting-login" } : null);
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;
        session.LoginSettled = true;

        CredentialChallenge? challenge = await daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () =>
            {
                dispatched = true;
                operationId = session.LoginOperationId!.Value;
            },
            Guid.NewGuid()).WaitAsync(Bound);
        (PersistentLoginStatusResponse? loggedIn, ErrorResponse? refusal) =
            await daemon.ResolveStartWithoutChallengeAsync(session, dispatched).WaitAsync(Bound);

        Assert.Null(challenge);
        Assert.Null(loggedIn);
        Assert.Equal("prefill.persistent.loginTimedOut", refusal?.StageKey);
        Assert.NotEqual(Guid.Empty, operationId);
        Assert.Equal(OperationStatus.Failed, terminal?.Status);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal("prefill.persistent.loginTimedOut", session.LastLoginEnding?.StageKey);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.True(session.LoginLeftRunning);
        Assert.Null(session.LoginOperationId);
        Assert.True(session.LoginSettled);
    }

    [Fact]
    public async Task ALoginTimeoutAfterDispatchOnASessionHeldAsSignedInEndsFailedAsync()
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        Guid operationId = Guid.Empty;
        tracker.OperationCompleting += operation =>
        {
            if (operation.Id == operationId)
            {
                terminal = operation;
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        bool dispatched = false;
        bool threwTimeout = false;
        client.StatusRead = () =>
        {
            if (dispatched && !threwTimeout)
            {
                threwTimeout = true;
                return Task.FromException<DaemonStatus?>(
                    new OperationCanceledException("The daemon did not answer status in time.", new TimeoutException()));
            }
            return Task.FromResult<DaemonStatus?>(null);
        };
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        await Assert.ThrowsAsync<OperationCanceledException>(() => daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () =>
            {
                dispatched = true;
                operationId = session.LoginOperationId!.Value;
            },
            Guid.NewGuid()).WaitAsync(Bound));

        Assert.True(threwTimeout);
        Assert.NotEqual(Guid.Empty, operationId);
        Assert.Equal(OperationStatus.Failed, terminal?.Status);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal("prefill.persistent.loginTimedOut", session.LastLoginEnding?.StageKey);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.True(session.LoginLeftRunning);
    }

    [Fact]
    public async Task ACallerCancelAfterDispatchOnASessionHeldAsSignedInEndsCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        Guid operationId = Guid.Empty;
        tracker.OperationCompleting += operation =>
        {
            if (operation.Id == operationId)
            {
                terminal = operation;
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        using var callerCts = new CancellationTokenSource();
        client.StatusRead = () =>
        {
            callerCts.Token.ThrowIfCancellationRequested();
            return Task.FromResult<DaemonStatus?>(null);
        };
        client.HoldLoginResult = true;
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        Task<CredentialChallenge?> login = daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () => operationId = session.LoginOperationId!.Value,
            Guid.NewGuid(),
            cancellationToken: callerCts.Token);
        await client.LoginResultEntered.Task.WaitAsync(Bound);
        await callerCts.CancelAsync();
        client.ReleaseLoginResult.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(Bound));

        Assert.NotEqual(Guid.Empty, operationId);
        Assert.Equal(OperationStatus.Canceled, terminal?.Status);
        Assert.Equal(OperationStatus.Canceled, session.LastLoginEnding?.Status);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        Assert.True(session.LoginLeftRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASucceedingLoginOnASessionHeldAsSignedInKeepsItsLoggedInCardAsync(bool preflightReadable)
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        Guid? operationId = null;
        tracker.OperationCompleting += operation =>
        {
            if (operationId is { } startedId && operation.Id == startedId)
            {
                terminal = operation;
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        bool dispatched = false;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(
            preflightReadable || dispatched ? new DaemonStatus { Status = "logged-in" } : null);
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        CredentialChallenge? challenge = await daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () =>
            {
                dispatched = true;
                operationId = session.LoginOperationId;
            },
            Guid.NewGuid()).WaitAsync(Bound);
        (PersistentLoginStatusResponse? loggedIn, ErrorResponse? refusal) =
            await daemon.ResolveStartWithoutChallengeAsync(session, dispatched).WaitAsync(Bound);

        Assert.Null(challenge);
        Assert.Null(refusal);
        Assert.Equal("logged-in", loggedIn?.Status);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        if (preflightReadable)
        {
            Assert.False(dispatched);
            Assert.DoesNotContain(nameof(IDaemonClient.StartLoginWithDispatchAsync), client.InvokedMethods);
            Assert.Null(operationId);
            Assert.Equal("Already logged in", loggedIn?.Message);
        }
        else
        {
            Assert.True(dispatched);
            Assert.NotNull(operationId);
            Assert.Equal(OperationStatus.Completed, terminal?.Status);
            Assert.Equal(OperationStatus.Completed, session.LastLoginEnding?.Status);
            Assert.Equal("prefill.persistent.status.loggedIn", session.LastLoginEnding?.StageKey);
            Assert.Equal("Logged in", loggedIn?.Message);
        }
    }

    [Fact]
    public async Task ALoginCommandThrowingBeforeDispatchOnASessionHeldAsSignedInEndsFailedAsync()
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        tracker.OperationCompleting += operation =>
        {
            if (operation.Type == OperationType.PrefillLogin)
            {
                terminal = operation;
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(null);
        client.FailLoginDispatch = true;
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        await Assert.ThrowsAsync<DaemonCommandException>(() => daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            Guid.NewGuid()).WaitAsync(Bound));

        Assert.Equal(OperationStatus.Failed, terminal?.Status);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
    }

    [Fact]
    public async Task ACallerCancelBeforeDispatchOnASessionHeldAsSignedInEndsCanceledAsync()
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        tracker.OperationCompleting += operation =>
        {
            if (operation.Type == OperationType.PrefillLogin)
            {
                terminal = operation;
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        using var callerCts = new CancellationTokenSource();
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(null);
        client.HoldLoginDispatch = true;
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        session.AuthState = DaemonAuthState.Authenticated;

        Task<CredentialChallenge?> login = daemon.StartPersistentLoginAsync(
            session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            Guid.NewGuid(),
            cancellationToken: callerCts.Token);
        await client.LoginDispatchEntered.Task.WaitAsync(Bound);
        await callerCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(Bound));

        Assert.Equal(OperationStatus.Canceled, terminal?.Status);
        Assert.Equal(OperationStatus.Canceled, session.LastLoginEnding?.Status);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
    }

    [Theory]
    [InlineData("logged-in", "errors.prefill.logoutBeforeSavedLogin")]
    [InlineData(null, "prefill.persistent.loginDisconnected")]
    public async Task ARefusedSavedLoginOnASessionHeldAsSignedInEndsFailedAsync(string? statusText, string expectedStageKey)
    {
        var tracker = new UnifiedOperationTracker(
            null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        tracker.OperationCompleting += operation =>
        {
            if (operation.Type == OperationType.PrefillLogin)
            {
                terminal = operation;
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        client.StatusRead = () => Task.FromResult<DaemonStatus?>(
            statusText is null ? null : new DaemonStatus { Status = statusText });
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"saved_login_signed_in_{Guid.NewGuid():N}")
            .Options;
        var contexts = new TestDbContextFactory(dbOptions);
        var accountId = Guid.NewGuid();
        using var daemon = new SavedLoginDaemonService(
            new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance),
            new PrefillCacheService(contexts, NullLogger<PrefillCacheService>.Instance),
            tracker,
            accountId);
        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.Authenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = clientProxy
        };
        daemon.InjectSession(session);
        using IntegrationLease lease = await daemon.AcquireIntegrationLoginAsync(
            new IntegrationCaller(accountId, Guid.NewGuid(), AuthenticationEnabled: true));

        ConflictException failure = await Assert.ThrowsAsync<ConflictException>(() => daemon.ReusePersistentIntegrationLoginAsync(
            session.Id,
            accountId,
            () => { },
            Guid.NewGuid(),
            lease: lease).WaitAsync(Bound));

        Assert.Equal(expectedStageKey, failure.StageKey);
        Assert.Equal(OperationStatus.Failed, terminal?.Status);
        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        Assert.Equal(expectedStageKey, session.LastLoginEnding?.StageKey);
        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignedInPushStillSavingItsAccountNameCompletesWhenTheCallerFailsAsync(bool callerCancels)
    {
        var tracker = new UnifiedOperationTracker(
            null!, NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? terminal = null;
        Guid operationId = Guid.Empty;
        tracker.OperationCompleting += operation =>
        {
            if (operation.Id == operationId)
            {
                terminal = operation;
            }
        };
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"signed_in_during_login_{Guid.NewGuid():N}")
            .Options;
        var contexts = new PersistentLoginSessionPinningTests.InMemoryDbContextFactory(dbOptions);
        var usernameWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUsernameWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool holdNextDbCreate = false;
        contexts.BeforeCreateAsync = async cancellationToken =>
        {
            if (holdNextDbCreate)
            {
                holdNextDbCreate = false;
                usernameWriteEntered.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseUsernameWrite.Task.WaitAsync(Bound, cancellationToken);
            }
        };
        IDaemonClient clientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var client = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)clientProxy;
        using var callerCts = new CancellationTokenSource();
        (TestableSteamDaemonService daemon, DaemonSession session) =
            TestableSteamDaemonService.CreateSessionWithClient(clientProxy, contexts: contexts, operationTracker: tracker);
        using TestableSteamDaemonService ownedDaemon = daemon;
        Task? pushTask = null;
        client.StatusRead = async () =>
        {
            if (operationId == Guid.Empty)
            {
                return null;
            }
            holdNextDbCreate = true;
            pushTask = DaemonTestMethods.InvokePrivateHandlerAsync(
                daemon,
                "ApplyStatusAsync",
                session,
                new DaemonStatus { Status = "logged-in", AccountDisplayName = "signed-in-account" },
                null);
            // TaskCompletionSource.Task takes no cancellation token.
            await usernameWriteEntered.Task.WaitAsync(Bound);
            if (callerCancels)
            {
                await callerCts.CancelAsync();
                callerCts.Token.ThrowIfCancellationRequested();
            }
            throw new InvalidOperationException("Status read failed after sign-in.");
        };

        try
        {
            Task<CredentialChallenge?> login = daemon.StartPersistentLoginAsync(
                session.Id,
                TimeSpan.FromSeconds(30),
                () => operationId = session.LoginOperationId!.Value,
                Guid.NewGuid(),
                cancellationToken: callerCts.Token);
            if (callerCancels)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(Bound));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => login.WaitAsync(Bound));
            }

            Assert.NotEqual(Guid.Empty, operationId);
            Assert.Equal(OperationStatus.Completed, terminal?.Status);
            Assert.Equal(OperationStatus.Completed, session.LastLoginEnding?.Status);
            Assert.Equal("prefill.persistent.status.loggedIn", session.LastLoginEnding?.StageKey);
            Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
            Assert.Null(session.LoginOperationId);
            Assert.Null(session.LastLoginFailure);
            Assert.Null(session.LastLoginFailureMessage);
        }
        finally
        {
            releaseUsernameWrite.TrySetResult();
            if (pushTask is not null)
            {
                await pushTask.WaitAsync(Bound);
            }
        }
    }

    private sealed class SavedLoginDaemonService(
        PrefillSessionService sessionService,
        PrefillCacheService cacheService,
        IUnifiedOperationTracker operationTracker,
        Guid savedAccountId)
        : TestableSteamDaemonService(
            NullLogger<SteamDaemonService>.Instance,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new ConfigurationBuilder().Build(),
            DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            sessionService,
            cacheService,
            new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions()),
            operationTracker: operationTracker)
    {
        public override IntegrationLoginAvailability GetIntegrationLoginAvailability(Guid? accountId, IntegrationCaller? caller = null)
            => accountId == savedAccountId
                ? new IntegrationLoginAvailability(true, "saved-account", null)
                : new IntegrationLoginAvailability(false, null, "no-saved-login");

        public override Task<IntegrationLease> AcquireIntegrationLoginAsync(IntegrationCaller caller, CancellationToken cancellationToken = default)
            => Task.FromResult(new IntegrationLease(this, 0, caller, () => { }, () => { }));
    }
}
