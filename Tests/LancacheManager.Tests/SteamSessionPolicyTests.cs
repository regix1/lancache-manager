using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ProtoBuf;
using SteamKit2;
using SteamKit2.Internal;

namespace LancacheManager.Tests;

public sealed class SteamSessionPolicyTests
{
    [Fact]
    public async Task RejectedCredentialCannotInvalidateAnAdmittedDispatch()
    {
        using var fixture = new Fixture();
        using var lease = await fixture.Storage.AcquireIntegrationLoginAsync(new(fixture.Owner, Guid.NewGuid(), true));
        Assert.Equal(false, DepotImportTests.Invoke(fixture.Service, "ClearSteamCredentials", true));
        Assert.Equal("token", fixture.Storage.GetAuthData().RefreshToken);
        Assert.Equal("token", fixture.Storage.GetIntegrationLogin(lease).RefreshToken);
    }

    [Theory]
    [InlineData(EResult.LogonSessionReplaced)]
    [InlineData(EResult.LoggedInElsewhere)]
    public void ConflictPreservesCredentialsAndFaultsPendingWait(EResult result)
    {
        using var fixture = new Fixture();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(fixture.Service, "_loggedOnTcs", wait);
        fixture.LoggedOff(result);
        Assert.True(Get<bool>(fixture.Service, "_sessionReplaced"));
        Assert.False(Get<bool>(fixture.Service, "_isLoggedOn"));
        Assert.True(fixture.Service.IsSteamAuthenticated);
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
        Assert.Equal("api-key", fixture.Storage.GetAuthData().SteamApiKey);
        var error = Assert.IsType<SteamLogonException>(wait.Task.Exception!.InnerException);
        Assert.Equal("signalr.steamSession.savedSignInPreserved", error.StageKey);
        Assert.DoesNotContain("expired", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LogoutWaitsForSessionGateAndPreservesSavedLoginAsync()
    {
        using var fixture = new Fixture();
        var gate = Get<SemaphoreSlim>(fixture.Service, "_sessionGate");
        await gate.WaitAsync();
        var logout = fixture.Service.LogoutAsync();
        Assert.False(logout.IsCompleted);
        Assert.True(fixture.Service.IsSteamAuthenticated);
        gate.Release();
        await logout;
        Assert.False(fixture.Service.IsSteamAuthenticated);
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
        Assert.Equal("other-token", fixture.Storage.GetSavedLogin(fixture.OtherOwner)?.RefreshToken);
        Assert.Null(fixture.Storage.GetAuthData().OwnerAccountId);
        Assert.Equal("api-key", fixture.Storage.GetAuthData().SteamApiKey);
    }

    [Theory]
    [InlineData(EResult.InvalidPassword)]
    [InlineData(EResult.AccountLogonDenied)]
    [InlineData(EResult.Expired)]
    public void RejectedCredentialClearsOnlyItsOwnerAndPreservesApiKey(EResult result)
    {
        using var fixture = new Fixture();
        fixture.LoggedOff(result);
        Assert.False(fixture.Service.IsSteamAuthenticated);
        Assert.Null(fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
        Assert.Equal("other-token", fixture.Storage.GetSavedLogin(fixture.OtherOwner)?.RefreshToken);
        Assert.Equal("api-key", fixture.Storage.GetAuthData().SteamApiKey);
        Assert.Null(fixture.Storage.GetAuthData().Username);
        Assert.Equal("anonymous", fixture.Storage.GetAuthData().Mode);
    }

    [Fact]
    public void OldRejectionCannotEraseNewOwnerCredential()
    {
        using var fixture = new Fixture();
        fixture.Storage.SaveAuthData(new SteamAuthData
        {
            OwnerAccountId = fixture.OtherOwner,
            Mode = "authenticated",
            Username = "other",
            RefreshToken = "new-token"
        });
        fixture.LoggedOff(EResult.InvalidPassword);
        Assert.True(fixture.Service.IsSteamAuthenticated);
        Assert.Equal("new-token", fixture.Storage.GetSavedLogin(fixture.OtherOwner)?.RefreshToken);
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
    }

    [Fact]
    public void OldRejectionCannotEraseNewTokenForSameOwner()
    {
        using var fixture = new Fixture();
        fixture.Storage.UpdateAuthData(auth => auth.RefreshToken = "new-token");
        fixture.LoggedOff(EResult.Expired);
        Assert.Equal("new-token", fixture.Storage.GetAuthData().RefreshToken);
        Assert.Equal("new-token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
    }

    [Fact]
    public void ExplicitCredentialClearPreservesSavedLogin()
    {
        using var fixture = new Fixture();
        DepotImportTests.Invoke(fixture.Service, "ClearSteamCredentials", false);
        Assert.False(fixture.Service.IsSteamAuthenticated);
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
        Assert.Equal("api-key", fixture.Storage.GetAuthData().SteamApiKey);
    }

    // A signed-in prefill daemon does not make the mapping session anonymous: an anonymous session gets
    // no depot list for apps that need an access token, so those depots could never be mapped.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void SessionPolicyUsesAnonymousOnlyWhenReplaced(bool replaced, bool anonymous)
    {
        using var fixture = new Fixture();
        Set(fixture.Service, "_sessionReplaced", replaced);
        Assert.Equal(anonymous, DepotImportTests.Invoke(fixture.Service, "UseAnonymousSession"));
    }

    [Theory]
    [InlineData(EAccountType.Individual, false)]
    [InlineData(EAccountType.AnonUser, true)]
    public void SessionModeUsesLiveSteamAccountType(EAccountType type, bool anonymous)
    {
        using var fixture = new Fixture();
        fixture.Connect(type);
        Assert.True(fixture.Service.IsSteamAuthenticated);
        Assert.Equal(true, DepotImportTests.Invoke(fixture.Service, "HasSessionMode", anonymous));
        Assert.Equal(false, DepotImportTests.Invoke(fixture.Service, "HasSessionMode", !anonymous));
    }

    [Fact]
    public async Task EnsureSessionWaitsForExistingTransitionGateAsync()
    {
        using var fixture = new Fixture();
        var gate = Get<SemaphoreSlim>(fixture.Service, "_sessionGate");
        await gate.WaitAsync();
        using var cancel = new CancellationTokenSource();
        var pending = (Task)DepotImportTests.Invoke(fixture.Service, "EnsureSessionAsync", cancel.Token, false, null)!;
        Assert.False(pending.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(fixture.Service.IsSteamAuthenticated);
        gate.Release();
    }

    [Fact]
    public async Task ReplacedSessionIsReusedByPicsRetryAsync()
    {
        using var fixture = new Fixture();
        fixture.Connect(EAccountType.Individual);
        var attempts = 0;
        var result = await RunPicsAsync(fixture.Service, () =>
        {
            if (++attempts == 1)
            {
                Set(fixture.Service, "_sessionVersion", 1L);
                throw new SteamConnectionLostException("Session changed");
            }
            return Task.FromResult(42);
        }, CancellationToken.None);
        Assert.Equal(42, result);
        Assert.Equal(2, attempts);
        Assert.Equal(1, Get<long>(fixture.Service, "_sessionVersion"));
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
    }

    [Fact]
    public async Task SessionReplacementIsRecheckedAfterWaitingForGateAsync()
    {
        using var fixture = new Fixture();
        fixture.Connect(EAccountType.Individual);
        var gate = Get<SemaphoreSlim>(fixture.Service, "_sessionGate");
        await gate.WaitAsync();
        var recovery = (Task)DepotImportTests.Invoke(fixture.Service, "EnsureSessionAsync", CancellationToken.None, true, 0L)!;
        Assert.False(recovery.IsCompleted);
        Set(fixture.Service, "_sessionVersion", 1L);
        gate.Release();
        await recovery.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Get<long>(fixture.Service, "_sessionVersion"));
    }

    [Fact]
    public async Task PicsRequestWaitsForSessionHandoffAsync()
    {
        using var fixture = new Fixture();
        fixture.Connect(EAccountType.Individual);
        var gate = Get<SemaphoreSlim>(fixture.Service, "_sessionGate");
        await gate.WaitAsync();
        var attempts = 0;
        var request = RunPicsAsync(fixture.Service, () => Task.FromResult(++attempts), CancellationToken.None);
        Assert.False(request.IsCompleted);
        Assert.Equal(0, attempts);
        Set(fixture.Service, "_sessionVersion", 1L);
        gate.Release();
        Assert.Equal(1, await request.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Get<long>(fixture.Service, "_sessionVersion"));
    }

    [Fact]
    public async Task UnchangedSessionStillRotatesAsync()
    {
        using var fixture = new Fixture();
        fixture.Connect(EAccountType.AnonUser);
        using var cancel = new CancellationTokenSource();
        var recovery = (Task)DepotImportTests.Invoke(fixture.Service, "EnsureSessionAsync", cancel.Token, true, 0L)!;
        Assert.Equal(1, Get<long>(fixture.Service, "_sessionVersion"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery);
    }

    [Fact]
    public async Task AKeptSignInWhoseWindowEndedStopsHoldingTheSessionAsync()
    {
        using var fixture = new Fixture();
        var login = await fixture.Storage.BeginIntegrationLoginAsync(new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true));
        login = fixture.Storage.SetIntegrationLoginExpiry(login, DateTime.UtcNow.AddSeconds(-1));
        Set(fixture.Service, "_loginAttempt", login);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        using var cancel = new CancellationTokenSource();

        var ensure = (Task)DepotImportTests.Invoke(fixture.Service, "EnsureSessionAsync", cancel.Token, false, null)!;

        Assert.Null(Get<IntegrationLogin?>(fixture.Service, "_loginAttempt"));
        Assert.False(Get<bool>(fixture.Service, "_hasPendingLoginOwner"));
        Assert.Equal(true, DepotImportTests.Invoke(fixture.Service, "HasCurrentSteamSession"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensure);
    }

    /// <summary>A saved Steam mode leaves the open session out of date, and the mode is saved again while a scan replaces it.</summary>
    [Fact]
    public async Task AScanStillConnectsWhenTheModeIsSavedBesideItsReadOfTheLoginAsync()
    {
        using var fixture = new Fixture();
        var caller = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);
        await fixture.Service.SetModeAsync(caller, SteamAuthMode.Authenticated);
        fixture.Storage.SaveBesideNextRead(() => fixture.Service.SetModeAsync(caller, SteamAuthMode.Authenticated));
        using var cancel = new CancellationTokenSource();

        var ensure = (Task)DepotImportTests.Invoke(fixture.Service, "EnsureSessionAsync", cancel.Token, false, null)!;

        Assert.False(ensure.IsCanceled, "the scan ended as canceled and nobody canceled it");
        Assert.Equal(true, DepotImportTests.Invoke(fixture.Service, "HasCurrentSteamSession"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensure);
        await fixture.Storage.SavedBesideRead.WaitAsync(TimeSpan.FromSeconds(20));
    }

    /// <summary>An always-on container holds the saved login for its own sign-in while a scan replaces an outdated session.</summary>
    [Fact]
    public async Task AScanStillConnectsWhileAContainerSignsInWithTheSavedLoginAsync()
    {
        using var fixture = new Fixture();
        var caller = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);
        await fixture.Service.SetModeAsync(caller, SteamAuthMode.Authenticated);
        await using IntegrationLease container = await fixture.Storage.AcquireIntegrationLoginAsync(caller);
        using var cancel = new CancellationTokenSource();

        var ensure = (Task)DepotImportTests.Invoke(fixture.Service, "EnsureSessionAsync", cancel.Token, false, null)!;

        Assert.False(ensure.IsCanceled, "the scan ended as canceled and nobody canceled it");
        Assert.Equal(true, DepotImportTests.Invoke(fixture.Service, "HasCurrentSteamSession"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensure);
    }

    /// <summary>A scan does not replace an outdated session while a person signs in or out.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScanOnAnOutdatedSessionStopsBesideASignInAndASignOutAsync(bool signOut)
    {
        using var fixture = new Fixture();
        var caller = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);
        await fixture.Service.SetModeAsync(caller, SteamAuthMode.Authenticated);
        await using IntegrationLease? release = signOut ? await fixture.Storage.BeginIntegrationReleaseAsync(caller) : null;
        if (!signOut) await fixture.Storage.BeginIntegrationLoginAsync(caller);
        using var cancel = new CancellationTokenSource();

        var ensure = (Task)DepotImportTests.Invoke(fixture.Service, "EnsureSessionAsync", cancel.Token, false, null)!;

        bool stopped = ensure.IsCanceled;
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensure);
        Assert.True(stopped, "the scan went on");
    }

    [Fact]
    public async Task AKeptSignInWhoseWindowEndsDuringAConnectStillLogsOnAsync()
    {
        using var fixture = new Fixture();
        var login = await fixture.Storage.BeginIntegrationLoginAsync(new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true));
        // A kept sign-in: the attempt is set and no sign-in is running, as after the sign-in's finally block.
        Set(fixture.Service, "_loginAttempt", login);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        Assert.Equal(true, DepotImportTests.Invoke(fixture.Service, "HasCurrentSteamSession"));
        // The wait a connect holds under the session gate.
        var loggedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(fixture.Service, "_isLoggedOn", false);
        Set(fixture.Service, "_loggedOnTcs", loggedOn);
        fixture.Storage.SetIntegrationLoginExpiry(login, DateTime.UtcNow.AddSeconds(-1));

        fixture.LoggedOn(EResult.OK);

        Assert.True(loggedOn.Task.IsCompletedSuccessfully);
        Assert.True(Get<bool>(fixture.Service, "_isLoggedOn"));
    }

    /// <summary>
    /// A connect is waiting for its logon (the wait <c>LogonLockedAsync</c> holds) when a running sign-in ends: a refusal,
    /// a cancel or the window running out all clear the attempt, as <c>CancelLogin</c> does here. The connect's logon
    /// callback still belongs to that connect and completes its wait.
    /// </summary>
    [Fact]
    public async Task ASignInThatEndsDuringAConnectLeavesThatConnectLoggedOnAsync()
    {
        using var fixture = new Fixture();
        Set(fixture.Service, "_sessionAuthVersion", fixture.Storage.GetIntegrationSnapshot().Version);
        var login = await fixture.Storage.BeginIntegrationLoginAsync(new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true));
        // A running sign-in: the attempt is set and its owner is pending.
        Set(fixture.Service, "_loginAttempt", login);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        // The wait a connect holds under the session gate.
        var loggedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(fixture.Service, "_isLoggedOn", false);
        Set(fixture.Service, "_loggedOnTcs", loggedOn);

        fixture.Service.CancelLogin();
        Assert.Null(Get<IntegrationLogin?>(fixture.Service, "_loginAttempt"));
        fixture.LoggedOn(EResult.OK);

        Assert.True(loggedOn.Task.IsCompletedSuccessfully);
        Assert.True(Get<bool>(fixture.Service, "_isLoggedOn"));
    }

    /// <summary>
    /// The wait <c>LogonLockedAsync</c> holds for a logon gives up when its caller cancels or its time runs out. A logon
    /// callback that arrives after that no longer belongs to the connect, so a sign-in canceled in between is not
    /// reported as logged on.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitThatGaveUpNoLongerOwnsTheLogonCallbackAsync(bool callerCanceled)
    {
        using var fixture = new Fixture();
        Set(fixture.Service, "_sessionAuthVersion", fixture.Storage.GetIntegrationSnapshot().Version);
        var login = await fixture.Storage.BeginIntegrationLoginAsync(new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true));
        Set(fixture.Service, "_loginAttempt", login);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        var loggedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(fixture.Service, "_isLoggedOn", false);
        Set(fixture.Service, "_loggedOnTcs", loggedOn);

        var token = callerCanceled ? new CancellationToken(true) : CancellationToken.None;
        var timeout = callerCanceled ? TimeSpan.FromSeconds(60) : TimeSpan.FromMilliseconds(1);
        var wait = (Task)DepotImportTests.Invoke(fixture.Service, "WaitWithTimeoutAsync", loggedOn, timeout, token, "Logging into Steam")!;
        await Assert.ThrowsAnyAsync<Exception>(() => wait);

        fixture.Service.CancelLogin();
        fixture.LoggedOn(EResult.OK);

        Assert.True(loggedOn.Task.IsCanceled);
        Assert.False(Get<bool>(fixture.Service, "_isLoggedOn"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledPicsRequestsDoNotReconnectAsync(bool canceledBeforeRequest)
    {
        using var fixture = new Fixture();
        fixture.Connect(EAccountType.Individual);
        using var cancel = new CancellationTokenSource();
        if (canceledBeforeRequest) await cancel.CancelAsync();
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunPicsAsync(fixture.Service, () =>
        {
            attempts++;
            cancel.Cancel();
            throw new SteamConnectionLostException("Request interrupted");
        }, cancel.Token));
        Assert.Equal(canceledBeforeRequest ? 0 : 1, attempts);
        Assert.Equal(0, Get<long>(fixture.Service, "_sessionVersion"));
    }

    [Fact]
    public async Task RepeatedSessionChangesStopAfterRetryLimitAsync()
    {
        using var fixture = new Fixture();
        fixture.Connect(EAccountType.Individual);
        var attempts = 0;
        await Assert.ThrowsAsync<SteamConnectionLostException>(() => RunPicsAsync(fixture.Service, () =>
        {
            Set(fixture.Service, "_sessionVersion", (long)++attempts);
            throw new SteamConnectionLostException("Session changed");
        }, CancellationToken.None));
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task SessionChangesDuringASteamSignInDoNotEndACrawlBatchAsync()
    {
        using var fixture = new Fixture();
        fixture.Connect(EAccountType.Individual);
        Set(fixture.Service, "_loginActive", 1);
        var attempts = 0;
        var result = await RunPicsAsync(fixture.Service, () =>
        {
            if (++attempts <= 3)
            {
                Set(fixture.Service, "_sessionVersion", (long)attempts);
                throw new SteamConnectionLostException("Session changed");
            }
            return Task.FromResult(42);
        }, CancellationToken.None);
        Assert.Equal(42, result);
        Assert.Equal(4, attempts);
    }

    [Fact]
    public void UnclassifiedLogoffPreservesCredentialAndWakesWait()
    {
        using var fixture = new Fixture();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(fixture.Service, "_connectedTcs", wait);
        fixture.LoggedOff(EResult.Fail);
        Assert.True(wait.Task.IsFaulted);
        Assert.True(fixture.Service.IsSteamAuthenticated);
        Assert.False(Get<bool>(fixture.Service, "_sessionReplaced"));
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
    }

    [Theory]
    [InlineData(EResult.InvalidPassword, "InvalidCredentials")]
    [InlineData(EResult.AccountLogonDenied, "AuthenticationRequired")]
    [InlineData(EResult.Expired, "SessionExpired")]
    [InlineData(EResult.AccessDenied, "SessionExpired")]
    [InlineData(EResult.Revoked, "SessionExpired")]
    [InlineData(EResult.InvalidSignature, "SessionExpired")]
    public void LogonRejectionInvalidatesCapturedCredential(EResult result, string errorType)
    {
        using var fixture = new Fixture();
        var loggedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(fixture.Service, "_loggedOnTcs", loggedOn);
        fixture.LoggedOn(result);
        Assert.False(fixture.Service.IsSteamAuthenticated);
        Assert.Null(fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
        Assert.Equal("other-token", fixture.Storage.GetSavedLogin(fixture.OtherOwner)?.RefreshToken);
        Assert.Equal(errorType, Assert.IsType<SteamLogonException>(loggedOn.Task.Exception!.InnerException).ErrorType);
    }

    // A new sign-in keeps the damaged file until it is saved, so Steam's answer comes while the file is still damaged.
    [Theory]
    [InlineData(EResult.InvalidPassword)]
    [InlineData(EResult.OK)]
    public async Task ANewSignInOverADamagedLoginGetsSteamsAnswerAsync(EResult result)
    {
        using var fixture = new Fixture();
        IntegrationLogin login = await fixture.Storage.BeginIntegrationLoginAsync(
            new IntegrationCaller(fixture.OtherOwner, Guid.NewGuid(), true, true), recover: true);
        await File.WriteAllTextAsync(fixture.Storage.GetCredentialsFilePath(), "{");
        CacheScanGateHarness.SetField(fixture.Storage, "_cachedData", null);
        Set(fixture.Service, "_loginAttempt", login);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        CacheScanGateHarness.SetField(fixture.Service, "_sessionCredential", null);
        var loggedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(fixture.Service, "_loggedOnTcs", loggedOn);

        Exception? thrown = Record.Exception(() => fixture.LoggedOn(result));

        Assert.True(thrown is null, $"Steam's answer was lost on the damaged login file: {thrown?.InnerException?.Message}");
        Assert.True(loggedOn.Task.IsCompleted, "the sign-in goes on waiting for Steam's answer");
        if (result == EResult.InvalidPassword)
            Assert.Equal("InvalidCredentials", Assert.IsType<SteamLogonException>(loggedOn.Task.Exception!.InnerException).ErrorType);
        // The status of the Steam card asks for the progress while Steam has accepted the logon and nothing is saved yet.
        Exception? refused = Record.Exception(() => Assert.False(fixture.Service.GetProgress().IsLoggedOn));
        Assert.True(refused is null, $"the progress is refused because of the damaged login file: {refused?.Message}");
    }

    [Fact]
    public void ALogonRefusedForTooManyTriesKeepsTheSavedLogin()
    {
        using var fixture = new Fixture();
        fixture.LoggedOn(EResult.RateLimitExceeded);
        Assert.True(fixture.Service.IsSteamAuthenticated);
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
    }

    [Theory]
    [InlineData(EResult.LogonSessionReplaced)]
    [InlineData(EResult.LoggedInElsewhere)]
    public void LogonConflictPreservesCredentialAndBlocksAccountRetry(EResult result)
    {
        using var fixture = new Fixture();
        fixture.LoggedOn(result);
        Assert.True(fixture.Service.IsSteamAuthenticated);
        Assert.Equal(true, DepotImportTests.Invoke(fixture.Service, "UseAnonymousSession"));
        Assert.Equal("token", fixture.Storage.GetSavedLogin(fixture.Owner)?.RefreshToken);
    }

    [Fact]
    public void RebuildConflictRecordsFailureAndRequestsCleanup()
    {
        using var fixture = new Fixture();
        var run = Guid.NewGuid();
        using var cancel = new CancellationTokenSource();
        Set(fixture.Service, "_rebuildActive", 1);
        Set(fixture.Service, "_picsCrawlRunning", true);
        Set(fixture.Service, "_currentPicsOperationId", run);
        Set(fixture.Service, "_currentRebuildCts", cancel);
        fixture.LoggedOff(EResult.LogonSessionReplaced);
        var failures = Get<System.Collections.Concurrent.ConcurrentDictionary<Guid, string>>(fixture.Service, "_depotRunFailures");
        Assert.True(cancel.IsCancellationRequested);
        Assert.Single(failures);
        Assert.Contains("saved sign-in", failures[run]);
        fixture.LoggedOff(EResult.LogonSessionReplaced);
        Assert.Single(failures);
        Assert.True(fixture.Service.IsSteamAuthenticated);
    }

    /// <summary>
    /// The card of a depot import says nothing about the Steam session, so a session lost while one runs shows its own
    /// notice. A crawl's card tells the reason itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALostSessionShowsItsOwnNoticeUnlessACrawlTellsIt(bool crawl)
    {
        using var fixture = new Fixture();
        ISignalRNotificationService sent = DispatchProxy.Create<ISignalRNotificationService, DepotImportTests.RecordingNotifications>();
        Set(fixture.Service, "_notifications", sent);
        Set(fixture.Service, "_rebuildActive", 1);
        Set(fixture.Service, "_picsCrawlRunning", crawl);

        fixture.LoggedOff(EResult.LogonSessionReplaced);

        int notices = ((DepotImportTests.RecordingNotifications)(object)sent).Snapshots
            .Count(snapshot => snapshot.Event == SignalREvents.SteamSessionError);
        Assert.Equal(crawl ? 0 : 1, notices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogonLockedAsync_ConnectFailure_UsesExpectedRetryCountAndPoliciesAsync(bool timedOut)
    {
        using var fixture = new Fixture();
        SteamConfiguration configuration = SteamConfiguration.Create(config => config.WithDirectoryFetch(false));
        var client = new SteamClient(configuration);
        Set(fixture.Service, "_steamClient", client);
        Set(fixture.Service, "_isLoggedOn", false);

        Task logon = (Task)DepotImportTests.Invoke(fixture.Service, "LogonLockedAsync", null, CancellationToken.None, null)!;
        try
        {
            int attempts = await SteamLoginOperationLifetimeTests.FailConnectAttemptsAsync(fixture.Service, logon, timedOut);

            ServiceUnavailableException thrown = await Assert.ThrowsAsync<ServiceUnavailableException>(
                () => logon.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("errors.http.hostUnreachable", thrown.StageKey);
            Assert.NotNull(thrown.Context);
            Assert.Equal("Steam", thrown.Context!["host"]);
            Assert.Equal(timedOut ? 2 : 3, attempts);

            MethodInfo transientMethod = typeof(SteamKit2Service)
                .GetMethod("IsTransientSessionFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo fatalMethod = typeof(SteamKit2Service)
                .GetMethod("IsSessionFatal", BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.Equal(!timedOut, (bool)transientMethod.Invoke(null, [thrown])!);
            Assert.True((bool)fatalMethod.Invoke(null, [thrown])!);
        }
        finally
        {
            client.Disconnect();
        }
    }

    [Theory]
    [InlineData("drop")]
    [InlineData("noAnswer")]
    [InlineData("cancel")]
    public async Task BeginAuthSession_DropNoAnswerOrCancel_ReturnsExpectedEndingAsync(string scenario)
    {
        using var fixture = new Fixture();
        SteamConfiguration configuration = SteamConfiguration.Create(config => config.WithDirectoryFetch(false));
        var client = new SteamClient(configuration);
        typeof(SteamKit2.Internal.CMClient)
            .GetField("<IsConnected>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(client, true);
        Set(fixture.Service, "_steamClient", client);
        Set(fixture.Service, "_isLoggedOn", false);

        if (scenario == "noAnswer")
        {
            FieldInfo jobsField = client.GetType()
                .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .First(field => field.FieldType.Name == "AsyncJobManager");
            object jobManager = jobsField.GetValue(client)!;
            jobManager.GetType().GetMethod("SetTimeoutsEnabled")!.Invoke(jobManager, [true]);
        }

        var caller = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);
        IntegrationLogin login = await fixture.Storage.BeginIntegrationLoginAsync(caller);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        Set(fixture.Service, "_pendingLoginUsername", "user");

        // Submit a typed code so PollCredentialsWithRetryAsync invokes PollCredentialsAuthAsync once
        // without reconnecting after OnClientDisconnected flips IsConnected back to false.
        Task<SteamKit2Service.AuthenticationResult> signIn = fixture.Service.AuthenticateAsync(
            "user",
            "password",
            twoFactorCode: "12345",
            caller: caller,
            attemptId: login.AttemptId);

        if (scenario == "drop")
        {
            await Task.Delay(150);
            client.GetType()
                .GetMethod("OnClientDisconnected", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(client, [false]);
        }
        else if (scenario == "cancel")
        {
            await Task.Delay(150);
            fixture.Service.CancelLogin();
            // BeginAuthSessionViaCredentialsAsync takes no CancellationToken, so drop the stub
            // client to end the pending job and prove caller cancellation stays signInCanceled.
            client.GetType()
                .GetMethod("OnClientDisconnected", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(client, [false]);
        }

        SteamKit2Service.AuthenticationResult result = await signIn.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(result.Success);
        string expectedKey = scenario == "cancel" ? "errors.steam.signInCanceled" : "errors.steam.serversBusy";
        Assert.Equal(expectedKey, result.StageKey);
    }

    [Fact]
    public async Task ARefusedPasswordSaysTheSignInWasRefusedAsync()
    {
        using Fixture fixture = new();
        SteamClient client = ConnectedClient(fixture);
        IntegrationCaller caller = new(fixture.Owner, Guid.NewGuid(), true);

        Task<SteamKit2Service.AuthenticationResult> signIn = fixture.Service.AuthenticateAsync("user", "wrong", caller: caller);
        await AnswerPasswordAsync(client, EResult.InvalidPassword, EAuthSessionGuardType.k_EAuthSessionGuardType_EmailCode);
        SteamKit2Service.AuthenticationResult result = await signIn.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Success);
        Assert.Equal("prefill.auth.signInRefused", result.StageKey);
        IntegrationLoginEnding? ending = fixture.Service.GetIntegrationLoginEnding(caller, Assert.IsType<Guid>(result.AttemptId));
        Assert.Equal("prefill.auth.signInRefused", ending?.StageKey);
    }

    [Fact]
    public async Task ASignInWhoseAccountCopyCannotBeWrittenEndsSignedInAsync()
    {
        using Fixture fixture = new();
        SteamClient client = ConnectedClient(fixture);
        Set(fixture.Service, "_steamUser", client.GetHandler<SteamUser>()!);
        IntegrationCaller caller = new(fixture.Owner, Guid.NewGuid(), true);
        fixture.Storage.FailSavedWrite = true;

        Task<SteamKit2Service.AuthenticationResult> signIn = fixture.Service.AuthenticateAsync(
            "user", "password", allowMobileConfirmation: true, caller: caller);
        await AnswerPasswordAsync(client, EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceConfirmation);
        await AnswerAsync(client, EResult.OK, new CAuthentication_PollAuthSessionStatus_Response
        {
            account_name = "user", refresh_token = "new-token", access_token = "access"
        });
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => fixture.LogonWaits);
        fixture.LoggedOn(EResult.OK);
        SteamKit2Service.AuthenticationResult result = await signIn.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Success, result.Message);
        Assert.Equal(OperationStatus.Completed,
            fixture.Service.GetIntegrationLoginEnding(caller, Assert.IsType<Guid>(result.AttemptId))?.Status);
        Assert.Equal("new-token", fixture.Storage.GetAuthData().RefreshToken);
        Assert.Null(fixture.Storage.GetSavedLogin(fixture.Owner).RefreshToken);
    }

    [Theory]
    [InlineData(EResult.FileNotFound)]
    [InlineData(EResult.Fail)]
    public async Task ARefusalDuringThePhoneWaitSaysTheSignInWasRefusedAsync(EResult refusal)
    {
        using Fixture fixture = new();
        SteamClient client = ConnectedClient(fixture);
        IntegrationCaller caller = new(fixture.Owner, Guid.NewGuid(), true);

        Task<SteamKit2Service.AuthenticationResult> signIn = fixture.Service.AuthenticateAsync(
            "user", "password", allowMobileConfirmation: true, caller: caller);
        await AnswerPasswordAsync(client, EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceConfirmation);
        await AnswerAsync(client, refusal, new CAuthentication_PollAuthSessionStatus_Response());
        SteamKit2Service.AuthenticationResult result = await signIn.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Success);
        Assert.Equal("prefill.auth.signInRefused", result.StageKey);
        IntegrationLoginEnding? ending = fixture.Service.GetIntegrationLoginEnding(caller, Assert.IsType<Guid>(result.AttemptId));
        Assert.Equal("prefill.auth.signInRefused", ending?.StageKey);
    }

    [Theory]
    [InlineData(EResult.InvalidLoginAuthCode)]
    [InlineData(EResult.Expired)]
    public async Task ARefusedEmailCodeSaysSoAndAsksForTheEmailCodeAgainAsync(EResult refusal)
    {
        using Fixture fixture = new();
        SteamClient client = ConnectedClient(fixture);
        IntegrationCaller caller = new(fixture.Owner, Guid.NewGuid(), true);
        IntegrationLogin login = await fixture.Storage.BeginIntegrationLoginAsync(caller);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        Set(fixture.Service, "_pendingLoginUsername", "user");

        Task<SteamKit2Service.AuthenticationResult> signIn = fixture.Service.AuthenticateAsync(
            "user", "password", emailCode: "WRONG", caller: caller, attemptId: login.AttemptId);
        await AnswerPasswordAsync(client, EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_EmailCode);
        await AnswerAsync(client, refusal, new CAuthentication_UpdateAuthSessionWithSteamGuardCode_Response());
        SteamKit2Service.AuthenticationResult result = await signIn.WaitAsync(TimeSpan.FromSeconds(30));

        ObjectResult answer = Assert.IsAssignableFrom<ObjectResult>(SteamLoginResponseMapper.MapChallengeOrFailure(result));
        JsonNode body = JsonSerializer.SerializeToNode(answer.Value, answer.Value!.GetType(), JsonSerializerOptions.Web)!;
        Assert.Equal("modals.steamAuth.errors.emailCodeRejected", (string?)body["stageKey"]);
        Assert.Equal(400, answer.StatusCode);
        Assert.True((bool?)body["requiresEmailCode"]);
        Assert.Equal(login.AttemptId, (Guid?)body["attemptId"]);
        Assert.Equal("email", fixture.Service.GetPendingLoginPrompt(login.AttemptId));
        Assert.True(LocaleKeys.TranslatedInBothLocales("modals.steamAuth.errors.emailCodeRejected"));
    }

    [Fact]
    public async Task AnExpiredAuthenticatorCodeIsToldAsARefusedCodeAsync()
    {
        using Fixture fixture = new();
        SteamClient client = ConnectedClient(fixture);
        IntegrationCaller caller = new(fixture.Owner, Guid.NewGuid(), true);
        IntegrationLogin login = await fixture.Storage.BeginIntegrationLoginAsync(caller);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        Set(fixture.Service, "_pendingLoginUsername", "user");

        Task<SteamKit2Service.AuthenticationResult> signIn = fixture.Service.AuthenticateAsync(
            "user", "password", twoFactorCode: "12345", caller: caller, attemptId: login.AttemptId);
        await AnswerPasswordAsync(client, EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceCode);
        await AnswerAsync(client, EResult.Expired, new CAuthentication_UpdateAuthSessionWithSteamGuardCode_Response());
        SteamKit2Service.AuthenticationResult result = await signIn.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.SessionExpired);
        Assert.True(result.RequiresTwoFactor);
        Assert.Equal("modals.steamAuth.errors.codeRejected", result.StageKey);
        Assert.Equal("twoFactor", fixture.Service.GetPendingLoginPrompt(login.AttemptId));
    }

    [Fact]
    public async Task APhoneApprovalThatRanOutStillAsksForACodeAsync()
    {
        using Fixture fixture = new();
        SteamClient client = ConnectedClient(fixture);
        IntegrationCaller caller = new(fixture.Owner, Guid.NewGuid(), true);

        Task<SteamKit2Service.AuthenticationResult> signIn = fixture.Service.AuthenticateAsync(
            "user", "password", allowMobileConfirmation: true, caller: caller);
        await AnswerPasswordAsync(client, EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceConfirmation);
        await AnswerAsync(client, EResult.Expired, new CAuthentication_PollAuthSessionStatus_Response());

        Assert.True((await signIn.WaitAsync(TimeSpan.FromSeconds(30))).SessionExpired);
    }

    private static SteamClient ConnectedClient(Fixture fixture)
    {
        SteamClient client = new(SteamConfiguration.Create(config => config.WithDirectoryFetch(false)));
        typeof(SteamKit2.Internal.CMClient)
            .GetField("<IsConnected>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(client, true);
        Set(fixture.Service, "_steamClient", client);
        Set(fixture.Service, "_isLoggedOn", false);
        return client;
    }

    /// <summary>Answers the key request and then the password, for an account that confirms with <paramref name="guard"/>.</summary>
    private static async Task AnswerPasswordAsync(SteamClient client, EResult result, EAuthSessionGuardType guard)
    {
        using RSA rsa = RSA.Create(2048);
        RSAParameters key = rsa.ExportParameters(false);
        await AnswerAsync(client, EResult.OK, new CAuthentication_GetPasswordRSAPublicKey_Response
        {
            publickey_mod = Convert.ToHexString(key.Modulus!),
            publickey_exp = Convert.ToHexString(key.Exponent!)
        });
        CAuthentication_BeginAuthSessionViaCredentials_Response begun = new()
        {
            client_id = 1, request_id = [1], steamid = 1, interval = 1
        };
        begun.allowed_confirmations.Add(new CAuthentication_AllowedConfirmation
        {
            confirmation_type = guard
        });
        await AnswerAsync(client, result, begun);
    }

    /// <summary>Waits until the client asks for a <typeparamref name="T"/> and gives it Steam's answer.</summary>
    private static async Task AnswerAsync<T>(SteamClient client, EResult result, T body) where T : class, IExtensible, new()
    {
        object jobManager = client.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .First(field => field.FieldType.Name == "AsyncJobManager")
            .GetValue(client)!;
        IDictionary jobs = (IDictionary)jobManager.GetType()
            .GetField("asyncJobs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(jobManager)!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        AsyncJob? asked;
        while ((asked = jobs.Values.OfType<AsyncJob<SteamUnifiedMessages.ServiceMethodResponse<T>>>().FirstOrDefault()) is null)
        {
            Assert.True(DateTime.UtcNow < deadline, $"the sign-in never asked Steam for a {typeof(T).Name}");
            await Task.Delay(10);
        }
        SteamUnifiedMessages.ServiceMethodResponse<T> answer =
            (SteamUnifiedMessages.ServiceMethodResponse<T>)RuntimeHelpers.GetUninitializedObject(
                typeof(SteamUnifiedMessages.ServiceMethodResponse<T>));
        Set(answer, "<Result>k__BackingField", result);
        Set(answer, "<Body>k__BackingField", body);
        answer.JobID = asked.JobID;
        client.PostCallback(answer);
    }

    internal static Task<int> RunPicsAsync(SteamKit2Service service, Func<Task<int>> operation, CancellationToken cancellationToken) =>
        (Task<int>)typeof(SteamKit2Service).GetMethod("RunPicsWithRecoveryAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(int)).Invoke(service, [operation, "PICS test", cancellationToken])!;

    private static void Set(object instance, string field, object value) =>
        instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static T Get<T>(object instance, string field) =>
        (T)instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    internal sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "steam-session-tests", Guid.NewGuid().ToString("N"));
        private readonly SteamService _steam;
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        public Guid Owner { get; } = Guid.NewGuid();
        public Guid OtherOwner { get; } = Guid.NewGuid();
        public IntegrationFixture.FailingStorage Storage { get; }
        public SteamKit2Service Service { get; }

        public Fixture()
        {
            Directory.CreateDirectory(_root);
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
            (_, SecureStateEncryptionService encryption, _) = OperationRepairTests.StateParts(_root);
            Storage = new IntegrationFixture.FailingStorage(paths, encryption);
            Storage.SaveAuthData(new SteamAuthData
            {
                OwnerAccountId = Owner,
                Mode = "authenticated",
                Username = "user",
                RefreshToken = "token",
                SteamApiKey = "api-key"
            });
            Storage.SaveSavedLogin(OtherOwner, new SteamAuthData
            {
                Mode = "authenticated",
                Username = "other",
                RefreshToken = "other-token"
            });
            var state = new StateService(NullLogger<StateService>.Instance, paths, encryption, Storage);
            var scopes = _services.GetRequiredService<IServiceScopeFactory>();
            var clients = DispatchProxy.Create<IHttpClientFactory, NullReturningProxy>();
            _steam = new SteamService(new HttpClient(), NullLogger<SteamService>.Instance);
            Service = new SteamKit2Service(NullLogger<SteamKit2Service>.Instance, scopes, _steam,
                new PicsDataService(NullLogger<PicsDataService>.Instance, scopes, paths, state), state, clients,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                new SteamWebApiService(NullLogger<SteamWebApiService>.Instance, clients, Storage), Storage,
                DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(), null!);
            Set(Service, "_sessionCredential", ((Guid?)Owner, "token"));
            Set(Service, "_sessionAuthVersion", Storage.GetIntegrationSnapshot().Version);
            Set(Service, "_isLoggedOn", true);
        }

        /// <summary>True while a logon waits for Steam's answer.</summary>
        public bool LogonWaits => Get<TaskCompletionSource?>(Service, "_loggedOnTcs") is { Task.IsCompleted: false };

        public void LoggedOff(EResult result)
        {
            var callback = (SteamUser.LoggedOffCallback)RuntimeHelpers.GetUninitializedObject(typeof(SteamUser.LoggedOffCallback));
            typeof(SteamUser.LoggedOffCallback).GetProperty("Result")!.SetValue(callback, result);
            DepotImportTests.Invoke(Service, "OnLoggedOff", callback);
        }

        public void Connect(EAccountType type)
        {
            var client = new SteamClient();
            var clientType = typeof(SteamClient);
            FieldInfo? steamId = null;
            while (clientType != null && steamId == null)
            {
                steamId = clientType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .SingleOrDefault(field => field.FieldType == typeof(SteamID));
                clientType = clientType.BaseType;
            }
            Assert.NotNull(steamId);
            steamId.SetValue(client, new SteamID(1, EUniverse.Public, type));
            var connected = typeof(SteamClient).GetProperty(nameof(SteamClient.IsConnected))!;
            connected.DeclaringType!.GetProperty(connected.Name)!.SetValue(client, true);
            Set(Service, "_steamClient", client);
        }

        public void LoggedOn(EResult result)
        {
            var callback = (SteamUser.LoggedOnCallback)RuntimeHelpers.GetUninitializedObject(typeof(SteamUser.LoggedOnCallback));
            typeof(SteamUser.LoggedOnCallback).GetProperty("Result")!.SetValue(callback, result);
            DepotImportTests.Invoke(Service, "OnLoggedOn", callback);
        }

        public void Dispose()
        {
            Service.Dispose();
            _steam.Dispose();
            _services.Dispose();
            Directory.Delete(_root, true);
        }
    }
}
