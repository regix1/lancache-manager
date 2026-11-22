using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Proves <c>PrefillDaemonServiceBase.StartLoginAsync</c>
/// races the daemon's failure status broadcast (<c>OnStatusUpdate</c>, status "awaiting-login" with the
/// <c>login-failed</c> error code and the failure text as its message)
/// against the blind challenge waits (diagnostic.md census sites 42-45: the 30s controller wait plus the
/// 10s <c>WaitForChallengeAsync</c> fallback), instead of sitting through them.
///
/// PRE-FIX BEHAVIOR (verified by temporarily reverting the fix and re-running
/// <see cref="StartLoginAsync_DaemonBroadcastsLoginFailure_ReturnsFastWithRealErrorText"/>): the fake
/// daemon's <c>StartLoginAsync</c> blocks for <see cref="FailFastLoginDaemonClient.BlindWaitDelay"/>
/// (5s) before the manager's old code ever looks at the failure broadcast, so the test failed on the
/// elapsed-time assertion (observed ~5s, generic null result, no captured failure text) - the same
/// shape as the pre-fix login timeout answer (<c>prefill.persistent.loginTimedOut</c>). With the fix, the race
/// short-circuits within ~50-100ms.
/// </summary>
public class PersistentLoginFailFastTests
{
    [Fact]
    public async Task StartLoginAsync_DaemonBroadcastsLoginFailure_ReturnsFastWithRealErrorText()
    {
        const string failureMessage = "Login failed: The computed authentication tag did not match the input tag.";
        var (daemon, session) = CreateSessionWithClient(new FailFastLoginDaemonClient(failureMessage));

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        stopwatch.Stop();

        Assert.Null(challenge);
        Assert.Equal(failureMessage, session.LastLoginFailureMessage);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);

        // Proves early-completion via the race, not timeout-fallthrough: the fake's own blind-wait
        // task is 5 seconds; observing well under that (and under the 10s WaitForChallengeAsync this
        // scenario must never reach - the fake throws if it's called) proves the failure broadcast won.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Expected the fail-fast race to win in well under 2s, took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task StartLoginAsync_ChallengeArrivesNormally_NoRegressionFromRaceWiring()
    {
        var (daemon, session) = CreateSessionWithClient(new ChallengeArrivesDaemonClient());

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.NotNull(challenge);
        Assert.Equal(ChallengeArrivesDaemonClient.Challenge.ChallengeId, challenge!.ChallengeId);
        Assert.Null(session.LastLoginFailureMessage);
    }

    [Fact]
    public async Task StartLoginAsync_DaemonGenuinelySilent_PreservesNullResultAndNoFailureText()
    {
        var (daemon, session) = CreateSessionWithClient(new SilentLoginDaemonClient());

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Null(challenge);
        // No failure was ever observed, so the route answers with its login timeout key.
        Assert.Null(session.LastLoginFailureMessage);
    }

    /// <summary>
    /// A second <c>StartLoginAsync</c> call on the same session while the first is still mid-flight
    /// must be rejected rather than silently left waiting behind it - overlapping calls would otherwise race
    /// the daemon's single challenge/status stream. The rejection waits out the bounded
    /// <see cref="DaemonSession.LoginLock"/> wait first (the first call here never releases until the
    /// test says so), and it must arrive as a <see cref="ConflictException"/> carrying the real
    /// sentence: that type is what <c>GlobalExceptionMiddleware</c> renders as 409 with the message
    /// passed through, whereas a plain <see cref="InvalidOperationException"/> becomes a 500 whose body
    /// says only "An unexpected error occurred", telling the user nothing about why the login was
    /// refused.
    /// </summary>
    [Fact]
    public async Task StartLoginAsync_ConcurrentCallOnSameSession_RejectedWhileFirstInFlight()
    {
        var blockingClient = new BlockingLoginDaemonClient();
        var (daemon, session) = CreateSessionWithClient(blockingClient);

        var firstCall = daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        await blockingClient.EnteredStartLogin.Task;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var conflict = await Assert.ThrowsAsync<ConflictException>(
            () => daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None));
        stopwatch.Stop();

        Assert.Contains("A login attempt is already in progress", conflict.Message, StringComparison.Ordinal);
        Assert.Contains(session.Id, conflict.Message, StringComparison.Ordinal);

        // The wait is bounded, not instant: a lock that is never released still has to be waited on
        // before the caller is turned away, so an attempt that overlaps a short hold is not refused
        // out of hand. Anything under a second here would mean the wait had been dropped.
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(1),
            $"Expected the rejection to wait out the login lock, took only {stopwatch.Elapsed}.");

        blockingClient.ReleaseGate.TrySetResult(null);
        await firstCall;
    }

    /// <summary>
    /// The other half of the bounded wait: a second <c>StartLoginAsync</c> that arrives while the lock
    /// is held only briefly must ACQUIRE it once the first call releases and run its own daemon login,
    /// instead of being turned away. Without the wait this call is refused the instant it finds the
    /// lock taken, which is what made a user who clicked during the automatic startup login see a
    /// failure they could do nothing about.
    /// </summary>
    [Fact]
    public async Task StartLoginAsync_LockReleasedDuringWait_SecondCallAcquiresAndRunsItsOwnLogin()
    {
        var blockingClient = new BlockingLoginDaemonClient();
        var (daemon, session) = CreateSessionWithClient(blockingClient);

        var firstCall = daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        await blockingClient.EnteredStartLogin.Task;

        var secondCall = daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);

        // Give the second call time to reach the lock and park on it, then confirm it is still parked
        // rather than already finished. A call that had been refused on sight would be faulted here.
        await Task.Delay(TimeSpan.FromMilliseconds(250));
        Assert.False(secondCall.IsCompleted,
            "The second login should still be waiting on the login lock, not already finished.");

        blockingClient.ReleaseGate.TrySetResult(null);
        await firstCall;

        var challenge = await secondCall;

        Assert.Null(challenge);
        // Two daemon login commands: the second call got the lock and ran a real attempt of its own.
        Assert.Equal(2, blockingClient.StartLoginCallCount);
    }

    /// <summary>
    /// The route's answer when the daemon stayed silent names its reason by key, so the sign-in card shows it in
    /// the reader's language; the English sentence stays as <c>error</c> for older readers.
    /// </summary>
    [Fact]
    public async Task LoginRoute_DaemonGenuinelySilent_AnswersWithTheLoginTimedOutKey()
    {
        var (daemon, session) = CreateSessionWithClient(new SilentLoginDaemonClient());
        var controller = CreateController(daemon);

        var result = await controller.StartLoginAsync(new PersistentLoginRequest
        {
            Service = PrefillPlatform.Steam,
            SessionId = session.Id
        }, CancellationToken.None);

        var refusal = Assert.IsType<BadRequestObjectResult>(result.Result);
        var body = Assert.IsType<ErrorResponse>(refusal.Value);
        Assert.Equal("prefill.persistent.loginTimedOut", body.StageKey);
    }

    /// <summary>A login request without its id is refused by key before any daemon is asked.</summary>
    [Fact]
    public async Task LoginRoute_EmptyLoginId_AnswersWithTheLoginIdKey()
    {
        var (daemon, session) = CreateSessionWithClient(new SilentLoginDaemonClient());
        var controller = CreateController(daemon);

        var result = await controller.StartLoginAsync(new PersistentLoginRequest
        {
            Service = PrefillPlatform.Steam,
            SessionId = session.Id,
            LoginId = Guid.Empty
        }, CancellationToken.None);

        var refusal = Assert.IsType<BadRequestObjectResult>(result.Result);
        var body = Assert.IsType<ErrorResponse>(refusal.Value);
        Assert.Equal("errors.prefill.loginIdInvalid", body.StageKey);
    }

    private static PersistentPrefillController CreateController(PrefillDaemonServiceBase daemon)
    {
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"login_fail_fast_controller_{Guid.NewGuid():N}")
            .Options);
        var controller = new PersistentPrefillController(
            new OneDaemonLookup(daemon),
            (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillCacheService(database, NullLogger<PrefillCacheService>.Instance),
            NullLogger<PersistentPrefillController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionType = SessionType.Admin
        };
        return controller;
    }

    /// <summary>Hands the controller the one daemon under test for every daemon lookup.</summary>
    private sealed class OneDaemonLookup(PrefillDaemonServiceBase daemon) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(daemon) ? daemon : null;
    }

    private static (PrefillDaemonServiceBase Daemon, DaemonSession Session) CreateSessionWithClient(IDaemonClient client)
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"login_fail_fast_{Guid.NewGuid():N}")
            .Options;
        var dbFactory = new TestDbContextFactory(dbOptions);
        var sessionService = new PrefillSessionService(dbFactory, NullLogger<PrefillSessionService>.Instance);
        var cacheService = new PrefillCacheService(dbFactory, NullLogger<PrefillCacheService>.Instance);
        var notifications = (ISignalRNotificationService)DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var configuration = new ConfigurationBuilder().Build();
        var pathResolver = (IPathResolver)DispatchProxy.Create<IPathResolver, NullReturningProxy>();
        var stateService = (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>();
        var networkOptions = new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions());

        var daemon = new TestableSteamDaemonService(
            NullLogger<SteamDaemonService>.Instance, notifications, configuration, pathResolver,
            stateService, sessionService, cacheService, networkOptions);

        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = client
        };
        daemon.InjectSession(session);

        return (daemon, session);
    }

    // Test-only seam: _sessions is `protected` on PrefillDaemonServiceBase so production code never
    // exposes a way to inject a session without going through real Docker container creation. Mirrors
    // TestableBattleNetDaemonService/TestableRiotDaemonService in ScheduledPrefillAnonymousRunPathTests.cs.
    /// <summary>
    /// Base fake <see cref="IDaemonClient"/> exposing the same event surface as the real transports;
    /// every member outside a scenario's login-flow scope throws <see cref="NotSupportedException"/> so
    /// an unexpected call fails loudly (mirrors FakeAnonymousDaemonClient in
    /// ScheduledPrefillAnonymousRunPathTests.cs). Scenario subclasses override only the members their
    /// happy path touches.
    /// </summary>
    private abstract class TestDaemonClientBase : IDaemonClient
    {
        public event Func<CredentialChallenge, Task>? OnCredentialChallenge { add { } remove { } }
        public event Func<DaemonStatus, Task>? OnStatusUpdate;
        public event Func<SocketPrefillProgress, Task>? OnProgressUpdate { add { } remove { } }
        public event Func<string, Task>? OnError { add { } remove { } }
        public event Func<Task>? OnDisconnected { add { } remove { } }

        /// <summary>The invoker the test scenarios use to raise the daemon's status broadcast.</summary>
        protected Task RaiseStatusUpdateAsync(DaemonStatus status)
            => OnStatusUpdate?.Invoke(status) ?? Task.CompletedTask;

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        // A status the daemon did not answer, as the real client returns it: a Log in reads it before it signs in.
        public virtual Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DaemonStatus?>(null);

        public Task<CommandResponse> SendCommandAsync(
            string type, Dictionary<string, string>? parameters = null, TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException($"Unexpected SendCommandAsync({type}) in this test.");

        public abstract Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default);

        public Task ProvideCredentialAsync(CredentialChallenge challenge, string credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<CredentialChallenge?> GetAutoLoginChallengeAsync(string sessionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ProvideAutoLoginAsync(string sessionId, string username, string refreshToken, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ProvideEpicAutoLoginAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ProvideXboxAutoLoginAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public virtual Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Unexpected WaitForChallengeAsync in this scenario.");

        public Task CancelLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Unexpected LogoutAsync in this scenario.");

        public Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<List<CdnInfo>> GetCdnInfoAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SetSelectedAppsAsync(List<string> appIds, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ClearCacheResult> ClearCacheAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ClearCacheResult> GetCacheInfoAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(List<string>? operatingSystems, List<CachedAppInput> cachedApps, List<CachedDepotInput> cachedDepots, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<CacheStatusResult> CheckCacheStatusAsync(List<uint> appIds, List<CachedDepotInput> cachedDepots, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void ClearPendingChallenges() { }

        public void Dispose() { }
    }

    /// <summary>
    /// Scenario: the daemon broadcasts a <c>login-failed</c> failure ~50ms after <c>StartLoginAsync</c> is called,
    /// while the ack task itself deliberately blocks for <see cref="BlindWaitDelay"/> (simulating the
    /// daemon giving no ack at all) - the exact pre-fix shape from diagnostic.md census sites 42-45.
    /// <c>WaitForChallengeAsync</c>/<c>GetStatusAsync</c> are left throwing (inherited) so this also
    /// proves the fail-fast path never reaches the second 10s wait or the status-fallback calls.
    /// </summary>
    private sealed class FailFastLoginDaemonClient : TestDaemonClientBase
    {
        public static readonly TimeSpan BlindWaitDelay = TimeSpan.FromSeconds(5);
        private readonly string _failureMessage;

        public FailFastLoginDaemonClient(string failureMessage)
        {
            _failureMessage = failureMessage;
        }

        public override async Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            _ = BroadcastLoginFailureShortlyAsync();
            await Task.Delay(BlindWaitDelay, CancellationToken.None);
            return null;
        }

        private async Task BroadcastLoginFailureShortlyAsync()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            await RaiseStatusUpdateAsync(new DaemonStatus { Status = "awaiting-login", Message = _failureMessage, ErrorCode = "login-failed" });
        }
    }

    /// <summary>
    /// Scenario: the daemon returns a real challenge promptly and never broadcasts a failure - proves
    /// the fail-fast race wiring adds no regression to the ordinary success path.
    /// </summary>
    private sealed class ChallengeArrivesDaemonClient : TestDaemonClientBase
    {
        public static readonly CredentialChallenge Challenge = new()
        {
            ChallengeId = "chal-1",
            CredentialType = "username"
        };

        public override Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult<CredentialChallenge?>(Challenge);
    }

    /// <summary>
    /// Scenario: the daemon never broadcasts anything and never produces a challenge (genuinely
    /// silent) - proves the route's login timeout answer (<c>prefill.persistent.loginTimedOut</c>, with
    /// session.LastLoginFailureMessage staying null) is kept for the case nothing was ever heard from the daemon.
    /// </summary>
    private sealed class SilentLoginDaemonClient : TestDaemonClientBase
    {
        public override async Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), CancellationToken.None);
            return null;
        }

        public override async Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), CancellationToken.None);
            return null;
        }

        public override Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "awaiting-login" });
    }

    /// <summary>
    /// Scenario: <c>StartLoginAsync</c> blocks until the test releases it, letting a test hold one
    /// login call "in flight" while asserting a second concurrent call is rejected.
    /// </summary>
    private sealed class BlockingLoginDaemonClient : TestDaemonClientBase
    {
        public readonly TaskCompletionSource<object?> EnteredStartLogin = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<CredentialChallenge?> ReleaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _startLoginCallCount;

        /// <summary>How many daemon login commands this fake was asked to run.</summary>
        public int StartLoginCallCount => Volatile.Read(ref _startLoginCallCount);

        public override async Task<CredentialChallenge?> StartLoginAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _startLoginCallCount);
            EnteredStartLogin.TrySetResult(null);
            return await ReleaseGate.Task;
        }

        // Once released, StartLoginAsync returns null (no challenge) and StartLoginCoreAsync falls
        // through to these - mirror SilentLoginDaemonClient's shape so the first call completes
        // normally instead of hitting the base class's NotSupportedException.
        public override Task<CredentialChallenge?> WaitForChallengeAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult<CredentialChallenge?>(null);

        public override Task<DaemonStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "awaiting-login" });
    }
}
