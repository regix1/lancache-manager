using System.Reflection;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// An app-made sign-in cancel whose HTTP request is aborted while the post-cancel daemon status read runs keeps
/// reading the daemon on its own 50 s bound on <c>CacheStatusClock</c>: a daemon that finished signing in stays
/// signed in and active instead of being marked for replacement or set back to signed out, while a status read that
/// stalls past 50 s ends on that clock bound.
/// </summary>
public sealed class AbortedAppCancelStatusReadTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AnAppCancelAbortedDuringThePostCancelStatusRead_KeepsASignedInContainerAndBoundsStalledReadsAsync()
    {
        var failures = new List<string>();
        await CheckAbortedSignedInReadAsync(cancelAcknowledged: false, failures);
        await CheckAbortedSignedInReadAsync(cancelAcknowledged: true, failures);
        await CheckStalledStatusBoundAsync(cancelAcknowledged: false, failures);
        await CheckStalledStatusBoundAsync(cancelAcknowledged: true, failures);

        Assert.True(failures.Count == 0,
            "an app-made sign-in cancel aborted during its post-cancel daemon status read mishandled the status read: "
            + string.Join("; ", failures));
    }

    private static async Task CheckAbortedSignedInReadAsync(bool cancelAcknowledged, List<string> failures)
    {
        var label = cancelAcknowledged ? "acknowledged cancel" : "unanswered cancel";
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        var (_, daemon, _) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(
            $"session-{Guid.NewGuid():N}", cacheStatusClock: clock);
        var session = daemon.GetSession(daemon.GetAllSessions().Single().Id)!;
        var client = DispatchProxy.Create<IDaemonClient, TokenStatusClient>();
        var proxy = (TokenStatusClient)(object)client;
        proxy.AcknowledgeCancel = cancelAcknowledged;
        session.Client = client;

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(challenge);

        using var callerCts = new CancellationTokenSource();
        var statusEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStatus = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.StatusRead = async cancellationToken =>
        {
            statusEntered.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await releaseStatus.Task.WaitAsync(cancellationToken);
            return new DaemonStatus { Status = "logged-in" };
        };

        var cancelTask = daemon.CancelLoginAsync(
            session.Id, challenge!.LoginAttempt, stopReason: "errors.prefill.loginTimedOut", cancellationToken: callerCts.Token);
        await statusEntered.Task.WaitAsync(Bound);

        await callerCts.CancelAsync();
        releaseStatus.TrySetResult();

        var thrown = await Record.ExceptionAsync(async () => await cancelTask.WaitAsync(Bound));
        if (thrown is not null)
        {
            failures.Add($"{label}: CancelLoginAsync threw {thrown.GetType().Name} ({thrown.Message})");
            return;
        }

        if (session.Status != DaemonSessionStatus.Active
            || session.LoginCancelUnconfirmed
            || session.AuthState != DaemonAuthState.Authenticated)
        {
            failures.Add(
                $"{label}: left Status={session.Status}, LoginCancelUnconfirmed={session.LoginCancelUnconfirmed}, AuthState={session.AuthState}");
        }
    }

    private static async Task CheckStalledStatusBoundAsync(bool cancelAcknowledged, List<string> failures)
    {
        var label = cancelAcknowledged ? "stalled status after acknowledged cancel" : "stalled status after unanswered cancel";
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        var (_, daemon, _) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(
            $"session-{Guid.NewGuid():N}", cacheStatusClock: clock);
        var session = daemon.GetSession(daemon.GetAllSessions().Single().Id)!;
        var client = DispatchProxy.Create<IDaemonClient, TokenStatusClient>();
        var proxy = (TokenStatusClient)(object)client;
        proxy.AcknowledgeCancel = cancelAcknowledged;
        session.Client = client;

        var challenge = await daemon.StartLoginAsync(session.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.NotNull(challenge);

        var statusEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource<DaemonStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.StatusRead = cancellationToken =>
        {
            statusEntered.TrySetResult(cancellationToken);
            // TaskCompletionSource.Task takes no token
            return stalled.Task.WaitAsync(cancellationToken);
        };

        var cancelTask = daemon.CancelLoginAsync(
            session.Id, challenge!.LoginAttempt, stopReason: "errors.prefill.loginTimedOut", cancellationToken: CancellationToken.None);
        var readToken = await statusEntered.Task.WaitAsync(Bound);

        clock.Advance(TimeSpan.FromSeconds(49));
        if (readToken.IsCancellationRequested)
        {
            failures.Add($"{label}: status token canceled before 50 s on CacheStatusClock");
            stalled.TrySetResult(null);
            await Record.ExceptionAsync(() => cancelTask.WaitAsync(Bound));
            return;
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        if (!readToken.IsCancellationRequested)
        {
            failures.Add($"{label}: status token did not cancel at 50 s on CacheStatusClock");
            stalled.TrySetResult(null);
            await Record.ExceptionAsync(() => cancelTask.WaitAsync(Bound));
            return;
        }

        var outcome = await Record.ExceptionAsync(async () => await cancelTask.WaitAsync(Bound));
        if (!cancelAcknowledged && outcome is not ConflictException { StageKey: "errors.prefill.loginCancelUnconfirmed" })
        {
            failures.Add($"{label}: expected loginCancelUnconfirmed ConflictException, got {outcome?.GetType().Name ?? "no exception"}");
        }
        else if (cancelAcknowledged && (outcome is not null || session.AuthState != DaemonAuthState.NotAuthenticated))
        {
            failures.Add($"{label}: expected clean NotAuthenticated settle, got {outcome?.GetType().Name ?? session.AuthState.ToString()}");
        }
    }

    internal class TokenStatusClient : NullReturningProxy
    {
        public bool AcknowledgeCancel { get; set; }
        public Func<CancellationToken, Task<DaemonStatus?>>? StatusRead { get; set; }
        private int _loginCount;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDaemonClient.StartLoginAsync))
            {
                var id = Interlocked.Increment(ref _loginCount);
                return Task.FromResult<CredentialChallenge?>(new CredentialChallenge
                {
                    ChallengeId = $"chal-{id}",
                    CredentialType = "password"
                });
            }

            if (targetMethod?.Name == nameof(IDaemonClient.StartLoginWithDispatchAsync))
            {
                ((Action)args![1]!)();
                var id = Interlocked.Increment(ref _loginCount);
                return Task.FromResult<CredentialChallenge?>(new CredentialChallenge
                {
                    ChallengeId = $"chal-{id}",
                    CredentialType = "password"
                });
            }

            if (targetMethod?.Name == nameof(IDaemonClient.GetStatusAsync))
            {
                return StatusRead is not null
                    ? StatusRead((CancellationToken)args![0]!)
                    : Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "awaiting-login" });
            }

            if (targetMethod?.Name == nameof(IDaemonClient.CancelLoginWithOutcomeAsync))
            {
                return Task.FromResult(AcknowledgeCancel);
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
