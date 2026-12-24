using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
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
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;
using static LancacheManager.Tests.PersistentLoginChallengeResumeTests;
using static LancacheManager.Tests.PersistentLoginSessionPinningTests;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DaemonSessionSignInRoutesTests
{
    private const string ExpiredStopReason = "common.notifications.warnings.signInExpired";
    private const string BannedStageKey = "errors.prefill.banned";
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);
    private static readonly string[] Services = ["steam", "epic", "xbox"];

    [Fact]
    public async Task StartCredentialReadAndCancelRunEndToEndAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        UnifiedOperationTracker tracker = (UnifiedOperationTracker)host.Application.Services.GetRequiredService<IUnifiedOperationTracker>();
        foreach (string service in Services)
        {
            CredentialChallenge challenge = NewChallenge($"chal-{service}", "password");
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(challenge);
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";
            Guid loginId = Guid.NewGuid();
            string secret = $"pw-route-{service}-918273";

            using HttpResponseMessage startResponse = await admin.PostAsJsonAsync(
                $"{basePath}/login",
                new { loginId });
            Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
            CredentialChallenge? started = await startResponse.Content.ReadFromJsonAsync<CredentialChallenge>();
            Assert.NotNull(started);
            Assert.Equal(challenge.ChallengeId, started!.ChallengeId);
            Assert.Equal(session.Id, started.SessionId);
            Guid operationId = session.LoginOperationId!.Value;

            using HttpResponseMessage readResponse = await admin.GetAsync($"{basePath}/challenge");
            Assert.Equal(HttpStatusCode.OK, readResponse.StatusCode);
            CredentialChallenge? reread = await readResponse.Content.ReadFromJsonAsync<CredentialChallenge>();
            Assert.NotNull(reread);
            Assert.Equal(challenge.ChallengeId, reread!.ChallengeId);
            Assert.Equal(session.Id, reread.SessionId);

            using HttpResponseMessage credentialResponse = await admin.PostAsJsonAsync(
                $"{basePath}/credential",
                new { challenge = started, credential = secret });
            Assert.Equal(HttpStatusCode.OK, credentialResponse.StatusCode);
            string credentialBody = await credentialResponse.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secret, credentialBody, StringComparison.Ordinal);
            Assert.Contains(nameof(IDaemonClient.ProvideCredentialAsync), recorder.InvokedMethods);

            recorder.RejectCredential = true;
            using HttpResponseMessage rejectedResponse = await admin.PostAsJsonAsync(
                $"{basePath}/credential",
                new { challenge = started, credential = secret });
            Assert.Equal(HttpStatusCode.OK, rejectedResponse.StatusCode);
            Assert.DoesNotContain(secret, await rejectedResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            recorder.RejectCredential = false;

            using HttpResponseMessage cancelResponse = await admin.PostAsJsonAsync(
                $"{basePath}/cancel-login",
                new { loginAttempt = started.LoginAttempt });
            Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
            MessageOnlyResponse? canceled = await cancelResponse.Content.ReadFromJsonAsync<MessageOnlyResponse>();
            Assert.Equal("Login canceled", canceled?.Message);

            OperationInfo ended = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, operationId);
            Assert.Equal(OperationStatus.Canceled, ended.Status);
        }
    }

    [Fact]
    public async Task ReadAfterRefusalReturnsEndingAndWithoutAttemptReturnsNoContentOrLoggedInAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(challenge: null);
            recorder.LiveStatus = "awaiting-login";
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            PrefillDaemonServiceBase daemon = PrefillDaemonServiceBase.ResolveDaemon(host.Application.Services, service.ToPrefillPlatform()!.Value)!;
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";

            using HttpResponseMessage startResponse = await admin.PostAsJsonAsync(
                $"{basePath}/login",
                new { loginId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.BadRequest, startResponse.StatusCode);

            long attempt = session.LoginAttempt;
            session.AuthState = DaemonAuthState.PasswordRequired;
            session.LoginOperationId = null;
            session.LastLoginFailureMessage = "Refused";
            session.LastLoginFailure = null;
            session.LastLoginEnding = new PrefillLoginEnding(
                attempt,
                OperationStatus.Failed,
                "prefill.auth.signInRefused",
                Context: null);
            session.AuthState = DaemonAuthState.NotAuthenticated;

            using HttpResponseMessage withAttempt = await admin.GetAsync($"{basePath}/challenge?loginAttempt={attempt}");
            Assert.Equal(HttpStatusCode.OK, withAttempt.StatusCode);
            PersistentLoginStatusResponse? ended = await withAttempt.Content.ReadFromJsonAsync<PersistentLoginStatusResponse>();
            Assert.Equal("ended", ended?.Status);
            Assert.Equal(session.Id, ended?.SessionId);
            Assert.Equal(OperationStatus.Failed, ended?.LoginEnding?.Status);
            Assert.Equal("prefill.auth.signInRefused", ended?.LoginEnding?.StageKey);

            using HttpResponseMessage withoutAttempt = await admin.GetAsync($"{basePath}/challenge");
            Assert.Equal(HttpStatusCode.NoContent, withoutAttempt.StatusCode);

            recorder.LiveStatus = "logged-in";
            session.AuthState = DaemonAuthState.Authenticated;
            session.LoginCanceledByPerson = false;

            using HttpResponseMessage signedInResponse = await admin.GetAsync($"{basePath}/challenge");
            Assert.Equal(HttpStatusCode.OK, signedInResponse.StatusCode);
            PersistentLoginStatusResponse? signedIn = await signedInResponse.Content.ReadFromJsonAsync<PersistentLoginStatusResponse>();
            Assert.Equal("logged-in", signedIn?.Status);
            Assert.Equal(session.Id, signedIn?.SessionId);
            Assert.NotNull(daemon.GetLoginEnding(session, attempt));
        }
    }

    [Fact]
    public async Task ForeignPersistentAndUnknownSessionsAreRefusedWithoutCallingDaemonAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            (IDaemonClient foreignClient, RecordingDaemonClientProxy foreignRecorder) = CreateRecordingClient(NewChallenge("c1", "password"));
            (IDaemonClient persistentClient, RecordingDaemonClientProxy persistentRecorder) = CreateRecordingClient(NewChallenge("c2", "password"));
            DaemonSession foreignSession = InjectSession(host, service, Guid.NewGuid(), isPersistent: false, foreignClient);
            DaemonSession persistentSession = InjectSession(host, service, ownerId, isPersistent: true, persistentClient);
            string unknownId = $"missing-{Guid.NewGuid():N}";

            (string SessionId, HttpStatusCode Expected)[] cases =
            [
                (foreignSession.Id, HttpStatusCode.Forbidden),
                (persistentSession.Id, HttpStatusCode.Forbidden),
                (unknownId, HttpStatusCode.NotFound)
            ];

            foreach ((string sessionId, HttpStatusCode expected) in cases)
            {
                string basePath = $"{BasePath(service)}/sessions/{sessionId}";

                using HttpResponseMessage login = await admin.PostAsJsonAsync(
                    $"{basePath}/login",
                    new { loginId = Guid.NewGuid() });
                Assert.Equal(expected, login.StatusCode);

                using HttpResponseMessage credential = await admin.PostAsJsonAsync(
                    $"{basePath}/credential",
                    new { challenge = NewChallenge("c", "password"), credential = "value" });
                Assert.Equal(expected, credential.StatusCode);

                using HttpResponseMessage challenge = await admin.GetAsync($"{basePath}/challenge");
                Assert.Equal(expected, challenge.StatusCode);

                using HttpResponseMessage cancel = await admin.PostAsJsonAsync(
                    $"{basePath}/cancel-login",
                    new { loginId = Guid.NewGuid() });
                Assert.Equal(expected, cancel.StatusCode);
            }

            Assert.Empty(foreignRecorder.InvokedMethods);
            Assert.Empty(persistentRecorder.InvokedMethods);
        }
    }

    [Fact]
    public async Task CancelAfterDaemonReceivedLoginEndsSignInAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(NewChallenge($"chal-{service}", "password"));
            recorder.HoldLoginResult = true;
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";
            Guid loginId = Guid.NewGuid();

            Task<HttpResponseMessage> startTask = admin.PostAsJsonAsync($"{basePath}/login", new { loginId });
            await recorder.LoginResultEntered.Task.WaitAsync(AnswerLimit);

            using HttpResponseMessage cancelResponse = await admin.PostAsJsonAsync($"{basePath}/cancel-login", new { loginId });
            Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
            Assert.Contains(nameof(IDaemonClient.CancelLoginWithOutcomeAsync), recorder.InvokedMethods);

            recorder.ReleaseLoginResult.TrySetResult();
            using HttpResponseMessage startResponse = await startTask.WaitAsync(AnswerLimit);
            Assert.NotEqual(HttpStatusCode.InternalServerError, startResponse.StatusCode);
            Assert.Null(session.PendingLoginChallenge);
            Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        }
    }

    [Fact]
    public async Task CancelBeforeDaemonReceivedLoginEndsSignInAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(NewChallenge($"chal-{service}", "password"));
            recorder.HoldLoginDispatch = true;
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";
            Guid loginId = Guid.NewGuid();

            Task<HttpResponseMessage> startTask = admin.PostAsJsonAsync($"{basePath}/login", new { loginId });
            await recorder.LoginDispatchEntered.Task.WaitAsync(AnswerLimit);

            Task<HttpResponseMessage> cancelTask = admin.PostAsJsonAsync($"{basePath}/cancel-login", new { loginId });
            await Task.Delay(50);
            Assert.DoesNotContain(nameof(IDaemonClient.CancelLoginWithOutcomeAsync), recorder.InvokedMethods);

            recorder.ReleaseLoginDispatch.TrySetResult();
            using HttpResponseMessage cancelResponse = await cancelTask.WaitAsync(AnswerLimit);
            Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
            using HttpResponseMessage startResponse = await startTask.WaitAsync(AnswerLimit);
            Assert.NotEqual(HttpStatusCode.InternalServerError, startResponse.StatusCode);
            Assert.Contains(nameof(IDaemonClient.CancelLoginWithOutcomeAsync), recorder.InvokedMethods);
            Assert.Null(session.PendingLoginChallenge);
            Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        }
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("xbox")]
    public async Task SecondStartWaitsForHeldCancelThenIssuesPromptAsync(string service)
    {
        ScriptedLoginDaemonClient client = new(challengeOnLogin: NewChallenge("chal-wait", "password"))
        {
            HoldCancelLogin = true
        };
        using DaemonFixture fixture = CreateDaemonFixture(service, client);

        CredentialChallenge? first = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.NotNull(first);

        Task<bool> cancelTask = fixture.Daemon.CancelLoginAsync(
            fixture.Session.Id,
            first!.LoginAttempt,
            stopReason: null);
        await client.CancelLoginEntered.Task.WaitAsync(AnswerLimit);

        Task<CredentialChallenge?> secondTask = fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        await Task.Delay(50);
        Assert.False(secondTask.IsCompleted);
        Assert.Equal(1, client.StartLoginCallCount);

        client.ReleaseCancelLogin.TrySetResult();
        Assert.True(await cancelTask.WaitAsync(AnswerLimit));
        CredentialChallenge? second = await secondTask.WaitAsync(AnswerLimit);
        Assert.NotNull(second);
        Assert.Equal(2, client.StartLoginCallCount);
        Assert.Equal(2, second!.LoginAttempt);
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("xbox")]
    public async Task SecondStartResumesPromptWhenHeldCancelFailsAsync(string service)
    {
        ThrowingCancelDaemonClient client = new() { HoldCancelLogin = true };
        using DaemonFixture fixture = CreateDaemonFixture(service, client);

        CredentialChallenge? first = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.Equal("chal-1", first?.ChallengeId);

        Task<bool> cancelTask = fixture.Daemon.CancelLoginAsync(
            fixture.Session.Id,
            first!.LoginAttempt,
            stopReason: null);
        await client.CancelEntered.Task.WaitAsync(AnswerLimit);

        Task<CredentialChallenge?> secondTask = fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        await Task.Delay(50);
        Assert.False(secondTask.IsCompleted);
        Assert.Equal(1, client.StartLoginCallCount);

        client.ReleaseCancel.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => cancelTask.WaitAsync(AnswerLimit));
        CredentialChallenge? resumed = await secondTask.WaitAsync(AnswerLimit);
        Assert.Equal("chal-1", resumed?.ChallengeId);
        Assert.Equal(1, client.StartLoginCallCount);
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("xbox")]
    public async Task CancelOfWaitingStartEndsThatStartWithoutCallingDaemonAsync(string service)
    {
        ScriptedLoginDaemonClient client = new(challengeOnLogin: NewChallenge("chal-wait-cancel", "password"))
        {
            HoldCancelLogin = true
        };
        using DaemonFixture fixture = CreateDaemonFixture(service, client);

        CredentialChallenge? first = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.NotNull(first);

        Task<bool> firstCancel = fixture.Daemon.CancelLoginAsync(fixture.Session.Id, first!.LoginAttempt);
        await client.CancelLoginEntered.Task.WaitAsync(AnswerLimit);

        Guid secondLoginId = Guid.NewGuid();
        Task<CredentialChallenge?> secondStart = fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            secondLoginId);
        await Task.Delay(50);
        Assert.False(secondStart.IsCompleted);

        bool canceledWaiting = await fixture.Daemon.CancelLoginAsync(fixture.Session.Id, loginId: secondLoginId);
        Assert.False(canceledWaiting);

        client.ReleaseCancelLogin.TrySetResult();
        Assert.True(await firstCancel.WaitAsync(AnswerLimit));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondStart.WaitAsync(AnswerLimit));
        Assert.Equal(1, client.StartLoginCallCount);
    }

    [Fact]
    public async Task CancelForOlderAttemptLeavesNewerAttemptRunningAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            CredentialChallenge firstChallenge = NewChallenge($"chal-1-{service}", "password");
            CredentialChallenge secondChallenge = NewChallenge($"chal-2-{service}", "password");
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(firstChallenge);
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";

            using HttpResponseMessage start1 = await admin.PostAsJsonAsync($"{basePath}/login", new { loginId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.OK, start1.StatusCode);
            CredentialChallenge? first = await start1.Content.ReadFromJsonAsync<CredentialChallenge>();

            using HttpResponseMessage cancel1 = await admin.PostAsJsonAsync($"{basePath}/cancel-login", new { loginAttempt = first!.LoginAttempt });
            Assert.Equal(HttpStatusCode.OK, cancel1.StatusCode);

            recorder.LoginChallenge = secondChallenge;
            recorder.InvokedMethods.Clear();
            using HttpResponseMessage start2 = await admin.PostAsJsonAsync($"{basePath}/login", new { loginId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.OK, start2.StatusCode);
            CredentialChallenge? second = await start2.Content.ReadFromJsonAsync<CredentialChallenge>();
            Assert.Equal(2, second!.LoginAttempt);
            DaemonAuthState stateBefore = session.AuthState;

            recorder.InvokedMethods.Clear();
            using HttpResponseMessage staleCancel = await admin.PostAsJsonAsync($"{basePath}/cancel-login", new { loginAttempt = first.LoginAttempt });
            Assert.Equal(HttpStatusCode.OK, staleCancel.StatusCode);
            MessageOnlyResponse? body = await staleCancel.Content.ReadFromJsonAsync<MessageOnlyResponse>();
            Assert.Equal("Login already canceled", body?.Message);
            Assert.DoesNotContain(nameof(IDaemonClient.CancelLoginWithOutcomeAsync), recorder.InvokedMethods);
            Assert.Equal(secondChallenge.ChallengeId, session.PendingLoginChallenge?.ChallengeId);
            Assert.Equal(stateBefore, session.AuthState);
        }
    }

    [Fact]
    public async Task CancelStopReasonControlsEndingAndRejectsUnknownReasonAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        UnifiedOperationTracker tracker = (UnifiedOperationTracker)host.Application.Services.GetRequiredService<IUnifiedOperationTracker>();
        foreach (string service in Services)
        {
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(NewChallenge($"chal-stop-{service}", "password"));
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";

            using HttpResponseMessage start1 = await admin.PostAsJsonAsync($"{basePath}/login", new { loginId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.OK, start1.StatusCode);
            CredentialChallenge? first = await start1.Content.ReadFromJsonAsync<CredentialChallenge>();
            Guid firstOp = session.LoginOperationId!.Value;

            recorder.InvokedMethods.Clear();
            using HttpResponseMessage badReason = await admin.PostAsJsonAsync(
                $"{basePath}/cancel-login",
                new { loginAttempt = first!.LoginAttempt, stopReason = "not.a.valid.reason" });
            Assert.Equal(HttpStatusCode.BadRequest, badReason.StatusCode);
            Assert.DoesNotContain(nameof(IDaemonClient.CancelLoginWithOutcomeAsync), recorder.InvokedMethods);
            Assert.NotNull(session.PendingLoginChallenge);

            using HttpResponseMessage expiredCancel = await admin.PostAsJsonAsync(
                $"{basePath}/cancel-login",
                new { loginAttempt = first.LoginAttempt, stopReason = ExpiredStopReason });
            Assert.Equal(HttpStatusCode.OK, expiredCancel.StatusCode);
            OperationInfo expiredRun = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, firstOp);
            Assert.Equal(OperationStatus.Failed, expiredRun.Status);
            Assert.Contains(expiredRun.Warnings, warning => warning.StageKey == ExpiredStopReason);

            using HttpResponseMessage start2 = await admin.PostAsJsonAsync($"{basePath}/login", new { loginId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.OK, start2.StatusCode);
            CredentialChallenge? second = await start2.Content.ReadFromJsonAsync<CredentialChallenge>();
            Guid secondOp = session.LoginOperationId!.Value;

            using HttpResponseMessage personCancel = await admin.PostAsJsonAsync(
                $"{basePath}/cancel-login",
                new { loginAttempt = second!.LoginAttempt });
            Assert.Equal(HttpStatusCode.OK, personCancel.StatusCode);
            OperationInfo personRun = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, secondOp);
            Assert.Equal(OperationStatus.Canceled, personRun.Status);
        }
    }

    [Fact]
    public async Task MissingOrEmptyLoginIdReturns400Async()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(NewChallenge($"chal-id-{service}", "password"));
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";

            using HttpResponseMessage startMissing = await admin.PostAsJsonAsync($"{basePath}/login", new { });
            await AssertStageKeyAsync(startMissing, HttpStatusCode.BadRequest, "errors.prefill.loginIdInvalid");

            using HttpResponseMessage startEmpty = await admin.PostAsJsonAsync($"{basePath}/login", new { loginId = Guid.Empty });
            await AssertStageKeyAsync(startEmpty, HttpStatusCode.BadRequest, "errors.prefill.loginIdInvalid");

            using HttpResponseMessage cancelMissing = await admin.PostAsJsonAsync($"{basePath}/cancel-login", new { });
            await AssertStageKeyAsync(cancelMissing, HttpStatusCode.BadRequest, "errors.prefill.loginIdentityRequired");

            using HttpResponseMessage cancelEmpty = await admin.PostAsJsonAsync($"{basePath}/cancel-login", new { loginId = Guid.Empty });
            await AssertStageKeyAsync(cancelEmpty, HttpStatusCode.BadRequest, "errors.prefill.loginIdentityRequired");

            using HttpResponseMessage cancelEmptyWithAttempt = await admin.PostAsJsonAsync(
                $"{basePath}/cancel-login",
                new { loginId = Guid.Empty, loginAttempt = 1 });
            await AssertStageKeyAsync(cancelEmptyWithAttempt, HttpStatusCode.BadRequest, "errors.prefill.loginIdentityRequired");

            Assert.Empty(recorder.InvokedMethods);
        }
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("xbox")]
    public async Task PasswordAndCodeNeverAppearInLogsPushesRunsOrAnswersAsync(string service)
    {
        const string passwordMarker = "pw-marker-849201";
        const string codeMarker = "code-marker-573829";
        string serverPublicKey = DaemonCodedSignInRefusalTests.SavedLoginChallenge().GetProperty("serverPublicKey").GetString()!;
        CredentialChallenge passwordChallenge = NewChallenge("chal-pw", "password", serverPublicKey);
        CredentialChallenge codeChallenge = NewChallenge("chal-code", "2fa", serverPublicKey);
        (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(passwordChallenge);
        using DaemonFixture fixture = CreateDaemonFixture(service, client);

        CredentialChallenge? started = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.NotNull(started);
        Guid operationId = fixture.Session.LoginOperationId!.Value;

        await fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, passwordChallenge, passwordMarker);
        await fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, codeChallenge, codeMarker);

        recorder.RejectCredential = true;
        await Assert.ThrowsAsync<DaemonCredentialRejectedException>(
            () => fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, codeChallenge, codeMarker));
        recorder.RejectCredential = false;

        await fixture.Daemon.CancelLoginAsync(fixture.Session.Id, started!.LoginAttempt);

        LogAssertions.AssertNoTokenLeak(fixture.Logs, passwordMarker, codeMarker);
        AssertNoMarkerInPushes(fixture.Notifications, passwordMarker);
        AssertNoMarkerInPushes(fixture.Notifications, codeMarker);
        OperationInfo run = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(fixture.Tracker, operationId);
        string savedRun = JsonSerializer.Serialize(run);
        Assert.DoesNotContain(passwordMarker, savedRun, StringComparison.Ordinal);
        Assert.DoesNotContain(codeMarker, savedRun, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("xbox")]
    public async Task AccountNameNeverAppearsInSignInLogsRunsOrErrorAnswersAsync(string service)
    {
        const string bannedMarker = "acct-banned-marker-614092";
        const string allowedMarker = "acct-allowed-marker-998811";
        string serverPublicKey = DaemonCodedSignInRefusalTests.SavedLoginChallenge().GetProperty("serverPublicKey").GetString()!;
        CredentialChallenge usernameChallenge = NewChallenge("chal-user", "username", serverPublicKey);
        (IDaemonClient client, RecordingDaemonClientProxy _) = CreateRecordingClient(usernameChallenge);
        using DaemonFixture fixture = CreateDaemonFixture(service, client);

        // Ban via a separate service instance with a NullLogger so the admin ban log line is excluded.
        PrefillSessionService adminBans = new(fixture.Contexts, NullLogger<PrefillSessionService>.Instance);
        await adminBans.BanUserAsync(bannedMarker);

        if (service == "steam")
        {
            CredentialChallenge? started = await fixture.Daemon.StartPersistentLoginAsync(
                fixture.Session.Id,
                TimeSpan.FromSeconds(30),
                () => { },
                fixture.Session.UserId,
                Guid.NewGuid());
            Assert.NotNull(started);
            Guid operationId = fixture.Session.LoginOperationId!.Value;

            ForbiddenException bannedError = await Assert.ThrowsAsync<ForbiddenException>(
                () => fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, started!, bannedMarker));
            Assert.Equal(BannedStageKey, bannedError.StageKey);
            Assert.DoesNotContain(bannedMarker, bannedError.Message, StringComparison.Ordinal);

            CredentialChallenge? resumed = await fixture.Daemon.StartPersistentLoginAsync(
                fixture.Session.Id,
                TimeSpan.FromSeconds(30),
                () => { },
                fixture.Session.UserId,
                Guid.NewGuid());
            Assert.NotNull(resumed);
            await fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, resumed!, allowedMarker);
            await fixture.Daemon.CancelLoginAsync(fixture.Session.Id, resumed!.LoginAttempt);

            LogAssertions.AssertNoTokenLeak(fixture.Logs, bannedMarker, allowedMarker);
            OperationInfo run = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(fixture.Tracker, operationId);
            string savedRun = JsonSerializer.Serialize(run);
            Assert.DoesNotContain(bannedMarker, savedRun, StringComparison.Ordinal);
            Assert.DoesNotContain(allowedMarker, savedRun, StringComparison.Ordinal);
        }
        else
        {
            fixture.Session.AuthState = DaemonAuthState.Authenticated;
            fixture.Session.Username = bannedMarker;
            await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "KickBannedSessionsAsync");

            LogAssertions.AssertNoTokenLeak(fixture.Logs, bannedMarker);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BannedSteamAccountEndsWithBannedKeyAndResumedSignInKeepsItsOwnEndingAsync(bool refusedLater)
    {
        const string bannedName = "banned-steam-name";
        string serverPublicKey = DaemonCodedSignInRefusalTests.SavedLoginChallenge().GetProperty("serverPublicKey").GetString()!;
        CredentialChallenge usernameChallenge = NewChallenge("user-ban-1", "username", serverPublicKey);
        (IDaemonClient client, RecordingDaemonClientProxy _) = CreateRecordingClient(usernameChallenge);
        using DaemonFixture fixture = CreateDaemonFixture("steam", client);

        PrefillSessionService adminBans = new(fixture.Contexts, NullLogger<PrefillSessionService>.Instance);
        await adminBans.BanUserAsync(bannedName);

        CredentialChallenge? started = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.Equal("user-ban-1", started?.ChallengeId);
        long attempt = fixture.Session.LoginAttempt;

        ForbiddenException error = await Assert.ThrowsAsync<ForbiddenException>(
            () => fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, started!, bannedName));
        Assert.Equal(BannedStageKey, error.StageKey);

        DaemonSessionDto pushed = fixture.Notifications.Invocations
            .Where(call => call.Args.Length >= 2 && (string?)call.Args[0] == SignalREvents.DaemonSessionUpdated)
            .Select(call => Assert.IsType<DaemonSessionDto>(call.Args[1]))
            .Last();
        Assert.Equal(OperationStatus.Failed, pushed.LoginEnding?.Status);
        Assert.Equal(BannedStageKey, pushed.LoginEnding?.StageKey);

        PrefillLoginEnding? readEnding = fixture.Daemon.GetLoginEnding(fixture.Session, attempt);
        Assert.Equal(OperationStatus.Failed, readEnding?.Status);
        Assert.Equal(BannedStageKey, readEnding?.StageKey);

        CredentialChallenge? resumed = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.Equal("user-ban-1", resumed?.ChallengeId);
        Assert.Null(fixture.Daemon.GetLoginEnding(fixture.Session, attempt));

        Assert.Equal(DaemonAuthState.UsernameRequired, fixture.Session.AuthState);

        await fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, resumed!, "allowed-steam-name");
        DaemonSessionDto resumedPush = fixture.Notifications.Invocations
            .Where(call => call.Args.Length >= 2 && (string?)call.Args[0] == SignalREvents.DaemonSessionUpdated)
            .Select(call => Assert.IsType<DaemonSessionDto>(call.Args[1]))
            .Last();
        Assert.Null(resumedPush.LoginEnding);

        if (refusedLater)
        {
            await DaemonTestMethods.PushRefusalAsync(fixture.Daemon, fixture.Session);
        }
        else
        {
            Assert.True(await fixture.Daemon.CancelLoginAsync(fixture.Session.Id, attempt));
        }

        PrefillLoginEnding? ending = fixture.Daemon.GetLoginEnding(fixture.Session, attempt);
        Assert.Equal(refusedLater ? OperationStatus.Failed : OperationStatus.Canceled, ending?.Status);
        Assert.Equal(refusedLater ? "prefill.auth.signInRefused" : "errors.integration.attemptExpired", ending?.StageKey);
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("xbox")]
    public async Task EachRefusalFreesTheNextLogInUntilOneSucceedsAsync(string service)
    {
        (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(challenge: null);
        using DaemonFixture fixture = CreateDaemonFixture(service, client);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            recorder.LoginChallenge = NewChallenge($"chal-{attempt}", "password");
            CredentialChallenge? started = await fixture.Daemon.StartPersistentLoginAsync(
                fixture.Session.Id,
                TimeSpan.FromSeconds(30),
                () => { },
                fixture.Session.UserId,
                Guid.NewGuid()).WaitAsync(AnswerLimit);
            Assert.Equal($"chal-{attempt}", started?.ChallengeId);
            Assert.Equal(attempt, started?.LoginAttempt);
            Assert.Equal(attempt, recorder.InvokedMethods.Count(method => method == nameof(IDaemonClient.StartLoginWithDispatchAsync)));
            await fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, started!, "typed-password");

            if (attempt < 4)
            {
                await DaemonTestMethods.PushRefusalAsync(fixture.Daemon, fixture.Session);
            }
            else
            {
                recorder.LiveStatus = "logged-in";
                await DaemonTestMethods.InvokePrivateHandlerAsync(
                    fixture.Daemon, "ApplyStatusAsync", fixture.Session, new DaemonStatus { Status = "logged-in" }, null);
            }

            (CredentialChallenge? prompt, PersistentLoginStatusResponse? status) =
                await fixture.Daemon.ReadLoginChallengeAsync(fixture.Session, attempt).WaitAsync(AnswerLimit);
            Assert.Null(prompt);
            Assert.Equal(attempt < 4 ? "ended" : "logged-in", status?.Status);
            Assert.Equal(attempt < 4 ? "prefill.auth.signInRefused" : null, status?.LoginEnding?.StageKey);
        }
    }

    [Fact]
    public async Task SecondLogInWhileOneHoldsTheSessionIsRefusedWithItsKeyAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(NewChallenge("chal-held", "username"));
        DaemonSession session = InjectSession(host, "steam", ownerId, isPersistent: false, client);
        await session.LoginLock.WaitAsync(AnswerLimit);
        try
        {
            using HttpResponseMessage refused = await admin.PostAsJsonAsync(
                $"{BasePath("steam")}/sessions/{session.Id}/login",
                new { loginId = Guid.NewGuid() });

            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            ErrorResponse? body = await refused.Content.ReadFromJsonAsync<ErrorResponse>();
            Assert.Equal("errors.prefill.loginInProgress", body?.StageKey);
            Assert.Equal(session.Id, body?.Context?["sessionId"]?.ToString());
            Assert.DoesNotContain(nameof(IDaemonClient.StartLoginWithDispatchAsync), recorder.InvokedMethods);
        }
        finally
        {
            session.LoginLock.Release();
        }
    }

    [Theory]
    [InlineData("steam", "awaiting-login", "login-failed", true)]
    [InlineData("epic", "awaiting-login", "login-failed", true)]
    [InlineData("xbox", "awaiting-login", "login-failed", true)]
    [InlineData("steam", "awaiting-login", "auth-lost", false)]
    [InlineData("steam", "awaiting-login", "auth-lost", true)]
    [InlineData("steam", "awaiting-login", null, false)]
    [InlineData("steam", "awaiting-login", null, true)]
    [InlineData("steam", "logged-in", null, false)]
    [InlineData("steam", "logged-in", null, true)]
    [InlineData("xbox", "logged-in", null, false)]
    [InlineData("xbox", "logged-in", null, true)]
    public async Task AnEndingDuringTheLoginCommandsWaitFreesTheNextLogInAsync(
        string service, string state, string? errorCode, bool inSecondWait)
    {
        DaemonClientBase? client = null;
        bool signedIn = false;
        TaskCompletionSource loginReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ScriptedDaemon socket = new(type =>
        {
            // The daemon asks for a user name only at the second login command.
            if (type == "login" && !loginReceived.TrySetResult())
            {
                client!.ProcessMessage(
                    """{"type":"credential-challenge","data":{"challengeId":"next-prompt","credentialType":"username"}}""");
            }
            return type == "status"
                ? new Reply(true, Result: JsonSerializer.SerializeToElement(new { isLoggedIn = signedIn, isInitialized = signedIn }))
                : new Reply(true);
        });
        client = (DaemonClientBase)socket.Client;
        using DaemonFixture fixture = CreateDaemonFixture(service, client);
        // A session's start subscribes this handler, so it runs before the one a login command adds.
        DaemonTestMethods.ApplyStatusPushes(fixture.Daemon, fixture.Session);

        Task<CredentialChallenge?> start = fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            inSecondWait ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        await loginReceived.Task.WaitAsync(AnswerLimit);
        if (inSecondWait) await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(start.IsCompleted, "The login command no longer waits for a prompt.");

        signedIn = state == "logged-in";
        client.ProcessMessage(JsonSerializer.Serialize(new
        {
            type = "auth-state",
            data = new { state, message = "The sign-in is over.", errorCode }
        }));
        Assert.Null(await start.WaitAsync(AnswerLimit));

        if (signedIn)
        {
            Assert.Equal(DaemonAuthState.Authenticated, fixture.Session.AuthState);
            Assert.Equal(1, fixture.Session.LoginLock.CurrentCount);
            Assert.DoesNotContain("cancel-login", socket.Commands);
            return;
        }

        PrefillLoginEnding? ending = fixture.Session.LastLoginEnding;
        Assert.Equal(errorCode is null ? OperationStatus.Canceled : OperationStatus.Failed, ending?.Status);
        if (errorCode == "auth-lost")
        {
            Assert.Equal("errors.steam.connectionFailed", ending?.StageKey);
            (_, ErrorResponse? refusal) = await fixture.Daemon.ResolveStartWithoutChallengeAsync(
                fixture.Session, loginCommandDispatched: true);
            Assert.Equal("errors.steam.connectionFailed", refusal?.StageKey);
        }

        CredentialChallenge? next = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid()).WaitAsync(AnswerLimit);
        Assert.Equal("next-prompt", next?.ChallengeId);
    }

    [Theory]
    [InlineData("steam", "before the cancel")]
    [InlineData("epic", "before the cancel")]
    [InlineData("xbox", "before the cancel")]
    [InlineData("steam", "during the cancel")]
    [InlineData("epic", "during the cancel")]
    [InlineData("xbox", "during the cancel")]
    [InlineData("steam", "cancel refused")]
    [InlineData("epic", "cancel refused")]
    [InlineData("xbox", "cancel refused")]
    public async Task ASuccessBesideACancelSignsThePageInAsync(string service, string when)
    {
        DaemonClientBase? client = null;
        bool signedIn = false;
        void Succeed()
        {
            signedIn = true;
            client!.ProcessMessage("""{"type":"auth-state","data":{"state":"logged-in","message":"The sign-in is over."}}""");
        }
        using ScriptedDaemon socket = new(type =>
        {
            // A daemon that is signed in answers a login command and sends no prompt.
            if (type == "login" && !signedIn)
            {
                client!.ProcessMessage(
                    """{"type":"credential-challenge","data":{"challengeId":"first-prompt","credentialType":"username"}}""");
            }
            if (type == "cancel-login" && when == "during the cancel") Succeed();
            if (type == "cancel-login" && when == "cancel refused")
            {
                signedIn = true;
                return new Reply(false);
            }
            return type == "status"
                ? new Reply(true, Result: JsonSerializer.SerializeToElement(new { isLoggedIn = signedIn, isInitialized = signedIn }))
                : new Reply(true);
        });
        client = (DaemonClientBase)socket.Client;
        using DaemonFixture fixture = CreateDaemonFixture(service, client);
        // A session's start subscribes this handler, so it runs before the one a login command adds.
        DaemonTestMethods.ApplyStatusPushes(fixture.Daemon, fixture.Session);

        Guid canceledLoginId = Guid.NewGuid();
        CredentialChallenge? prompt = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            canceledLoginId).WaitAsync(AnswerLimit);
        Assert.Equal("first-prompt", prompt?.ChallengeId);
        if (when == "before the cancel")
        {
            Succeed();
            await CacheScanDetectionPhaseTests.WaitUntilAsync(() => fixture.Session.LastLoginEnding is not null);
        }

        Task<bool> cancel = fixture.Daemon.CancelLoginAsync(fixture.Session.Id, loginId: canceledLoginId);
        Task<CredentialChallenge?> next = fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(30),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.False(await cancel.WaitAsync(AnswerLimit));
        Assert.Null(await next.WaitAsync(AnswerLimit));
        (PersistentLoginStatusResponse? loggedIn, _) = await fixture.Daemon.ResolveStartWithoutChallengeAsync(
            fixture.Session, loginCommandDispatched: false);
        Assert.Equal("logged-in", loggedIn?.Status);

        Assert.Equal(DaemonAuthState.Authenticated, fixture.Session.AuthState);
        Assert.Equal(1, fixture.Session.SignInCount);
        Assert.Equal(OperationStatus.Completed, fixture.Session.LastLoginEnding?.Status);
        Assert.Single(socket.Commands, command => command == "login");
        Assert.DoesNotContain("logout", socket.Commands);
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("xbox")]
    public async Task ThreeSignInsOfOneServiceDoNotTouchEachOtherAsync(string service)
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        PrefillDaemonServiceBase daemon = PrefillDaemonServiceBase.ResolveDaemon(
            host.Application.Services, service.ToPrefillPlatform()!.Value)!;
        DaemonSession refused = InjectSession(
            host, service, ownerId, isPersistent: false, CreateRecordingClient(NewChallenge("refused-prompt", "password")).Client);
        DaemonSession expired = InjectSession(
            host, service, ownerId, isPersistent: false, CreateRecordingClient(NewChallenge("expired-prompt", "password")).Client);
        DaemonSession container = InjectSession(
            host, service, ownerId, isPersistent: true, CreateRecordingClient(NewChallenge("container-prompt", "password")).Client);

        Guid expiredLoginId = Guid.NewGuid();
        Task<HttpResponseMessage> refusedStart = admin.PostAsJsonAsync(
            $"{BasePath(service)}/sessions/{refused.Id}/login", new { loginId = Guid.NewGuid() });
        Task<HttpResponseMessage> expiredStart = admin.PostAsJsonAsync(
            $"{BasePath(service)}/sessions/{expired.Id}/login", new { loginId = expiredLoginId });
        Task<CredentialChallenge?> containerStart = daemon.StartPersistentLoginAsync(
            container.Id, TimeSpan.FromSeconds(30), () => { }, ownerId, Guid.NewGuid());
        using HttpResponseMessage refusedAnswer = await refusedStart.WaitAsync(AnswerLimit);
        using HttpResponseMessage expiredAnswer = await expiredStart.WaitAsync(AnswerLimit);
        CredentialChallenge? containerPrompt = await containerStart.WaitAsync(AnswerLimit);
        Assert.Equal(HttpStatusCode.OK, refusedAnswer.StatusCode);
        Assert.Equal(HttpStatusCode.OK, expiredAnswer.StatusCode);
        Assert.Equal("container-prompt", containerPrompt?.ChallengeId);
        Assert.Equal("refused-prompt", refused.PendingLoginChallenge?.ChallengeId);
        Assert.Equal("expired-prompt", expired.PendingLoginChallenge?.ChallengeId);
        Guid?[] runs = [refused.LoginOperationId, expired.LoginOperationId, container.LoginOperationId];
        Assert.DoesNotContain(null, runs);
        Assert.Equal(3, runs.Distinct().Count());

        static string SignInOf(DaemonSession session)
            => $"{session.AuthState}|{session.PendingLoginChallenge?.ChallengeId}|{session.LoginOperationId}|{session.LoginAttempt}|"
                + $"{session.LoginExpiresAtUtc:O}|{session.LastLoginEnding?.Status}|{session.LastLoginEnding?.StageKey}";

        string expiredBefore = SignInOf(expired);
        string containerBefore = SignInOf(container);
        await DaemonTestMethods.PushRefusalAsync(daemon, refused);
        Assert.Equal(OperationStatus.Failed, refused.LastLoginEnding?.Status);
        Assert.Equal(expiredBefore, SignInOf(expired));
        Assert.Equal(containerBefore, SignInOf(container));

        string refusedBefore = SignInOf(refused);
        using HttpResponseMessage cancel = await admin.PostAsJsonAsync(
            $"{BasePath(service)}/sessions/{expired.Id}/cancel-login",
            new { loginId = expiredLoginId, stopReason = ExpiredStopReason });
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Equal(ExpiredStopReason, expired.LastLoginEnding?.StageKey);
        Assert.Equal(refusedBefore, SignInOf(refused));
        Assert.Equal(containerBefore, SignInOf(container));

        expiredBefore = SignInOf(expired);
        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon, "ApplyStatusAsync", container, new DaemonStatus { Status = "logged-in" }, null);
        Assert.Equal(DaemonAuthState.Authenticated, container.AuthState);
        Assert.Equal(refusedBefore, SignInOf(refused));
        Assert.Equal(expiredBefore, SignInOf(expired));
    }

    [Fact]
    public async Task RefusedPhoneApprovalClearsCachedCodePromptAndNextLoginStartsFreshAsync()
    {
        (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(NewChallenge("fresh-1", "username"));
        using DaemonFixture fixture = CreateDaemonFixture("steam", client);
        CredentialChallenge codeAsk = await AskForCodeDuringPhoneApprovalAsync(fixture);
        Assert.Same(codeAsk, fixture.Session.PendingLoginChallenge);

        await DaemonTestMethods.InvokePrivateHandlerAsync(
            fixture.Daemon, "ApplyStatusAsync", fixture.Session, new DaemonStatus { Status = "awaiting-login" }, null);

        Assert.Null(fixture.Session.PendingLoginChallenge);
        CredentialChallenge? next = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(5),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.Equal("fresh-1", next?.ChallengeId);
        Assert.Contains(nameof(IDaemonClient.StartLoginWithDispatchAsync), recorder.InvokedMethods);
    }

    [Fact]
    public async Task ReopenedDialogDuringPhoneApprovalKeepsPhoneWaitAndMarksNextCodeAskAsync()
    {
        (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(challenge: null);
        using DaemonFixture fixture = CreateDaemonFixture("steam", client);
        CredentialChallenge firstCode = await AskForCodeDuringPhoneApprovalAsync(fixture);

        CredentialChallenge? reopened = await fixture.Daemon.StartPersistentLoginAsync(
            fixture.Session.Id,
            TimeSpan.FromSeconds(5),
            () => { },
            fixture.Session.UserId,
            Guid.NewGuid());
        Assert.Same(firstCode, reopened);
        Assert.Equal(DaemonAuthState.DeviceConfirmationRequired, fixture.Session.AuthState);
        Assert.DoesNotContain(nameof(IDaemonClient.StartLoginWithDispatchAsync), recorder.InvokedMethods);

        await fixture.Daemon.ProvideCredentialAsync(fixture.Session.Id, firstCode, "000000");
        (CredentialChallenge? reread, _) = await fixture.Daemon.ReadLoginChallengeAsync(fixture.Session, loginAttempt: null);
        Assert.Equal("device-confirmation", reread?.CredentialType);
        Assert.Equal(firstCode.ChallengeId, reread?.ChallengeId);

        CredentialChallenge nextCode = NewChallenge("code-2", "2fa");
        await ((TestableSteamDaemonService)fixture.Daemon).InvokeOnCredentialChallengeAsync(fixture.Session, nextCode);
        Assert.True(nextCode.DuringPhoneApproval);
    }

    [Fact]
    public async Task CanceledStartHttpRequestDoesNotEndSignInAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            CredentialChallenge challenge = NewChallenge($"chal-reload-{service}", "password");
            (IDaemonClient client, RecordingDaemonClientProxy recorder) = CreateRecordingClient(challenge);
            recorder.HoldLoginDispatch = true;
            DaemonSession session = InjectSession(host, service, ownerId, isPersistent: false, client);
            string basePath = $"{BasePath(service)}/sessions/{session.Id}";

            using CancellationTokenSource requestCts = new();
            Task<HttpResponseMessage> startTask = admin.PostAsJsonAsync(
                $"{basePath}/login",
                new { loginId = Guid.NewGuid() },
                requestCts.Token);
            await recorder.LoginDispatchEntered.Task.WaitAsync(AnswerLimit);
            requestCts.Cancel();
            await Task.Delay(50);

            recorder.ReleaseLoginDispatch.TrySetResult();
            await CacheScanDetectionPhaseTests.WaitUntilAsync(
                () => session.PendingLoginChallenge?.ChallengeId == challenge.ChallengeId);
            Assert.NotEqual(DaemonAuthState.NotAuthenticated, session.AuthState);

            try
            {
                using HttpResponseMessage ignored = await startTask.WaitAsync(AnswerLimit);
            }
            catch (OperationCanceledException) when (requestCts.IsCancellationRequested)
            {
            }
        }
    }

    [Fact]
    public async Task PrefillAccessPoliciesAllowGrantedCallersAndRefuseUngrantedGuestAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);
        using HttpClient user = await AccountHolderRouteAccessTests.CreateUserClientAsync(host);
        using HttpClient grantedGuest = await host.CreateGuestClientAsync();
        using HttpClient ungrantedGuest = await host.CreateGuestClientAsync();

        Guid adminSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        Guid userSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(user);
        Guid grantedGuestId = await AccountHolderRouteAccessTests.SessionIdAsync(grantedGuest);
        Guid ungrantedGuestId = await AccountHolderRouteAccessTests.SessionIdAsync(ungrantedGuest);

        foreach (string service in Services)
        {
            await GrantPrefillAsync(host, grantedGuestId, service);

            (HttpClient Client, Guid SessionId, HttpStatusCode Expected)[] callers =
            [
                (grantedGuest, grantedGuestId, HttpStatusCode.OK),
                (user, userSessionId, HttpStatusCode.OK),
                (admin, adminSessionId, HttpStatusCode.OK),
                (ungrantedGuest, ungrantedGuestId, HttpStatusCode.Forbidden)
            ];

            foreach ((HttpClient caller, Guid sessionId, HttpStatusCode expected) in callers)
            {
                (IDaemonClient daemonClient, RecordingDaemonClientProxy recorder) = CreateRecordingClient(NewChallenge($"chal-auth-{service}", "password"));
                DaemonSession session = InjectSession(host, service, sessionId, isPersistent: false, daemonClient);
                using HttpResponseMessage response = await caller.PostAsJsonAsync(
                    $"{BasePath(service)}/sessions/{session.Id}/login",
                    new { loginId = Guid.NewGuid() });
                Assert.Equal(expected, response.StatusCode);
                if (expected == HttpStatusCode.Forbidden)
                {
                    Assert.Empty(recorder.InvokedMethods);
                }
            }
        }
    }

    internal static string BasePath(string service) => $"/api/{service}-daemon";

    internal static DaemonSession InjectSession(
        EndpointAuthorizationHost host,
        string service,
        Guid userId,
        bool isPersistent,
        IDaemonClient client)
    {
        PrefillDaemonServiceBase daemon = PrefillDaemonServiceBase.ResolveDaemon(host.Application.Services, service.ToPrefillPlatform()!.Value)!;
        DaemonSession session = new()
        {
            Id = $"sess-{service}-{Guid.NewGuid():N}"[..24],
            UserId = userId,
            Status = DaemonSessionStatus.Active,
            IsPersistent = isPersistent,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = client
        };
        PrefillContainerOrchestrationTests.SessionsOf(daemon)[session.Id] = session;
        return session;
    }

    internal static async Task GrantPrefillAsync(EndpointAuthorizationHost host, Guid sessionId, string service)
    {
        using IServiceScope scope = host.Application.Services.CreateScope();
        SessionService sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        switch (service)
        {
            case "steam": await sessions.GrantSteamPrefillAccessAsync(sessionId, 1); break;
            case "epic": await sessions.GrantEpicPrefillAccessAsync(sessionId, 1); break;
            case "xbox": await sessions.GrantXboxPrefillAccessAsync(sessionId, 1); break;
            default: throw new ArgumentOutOfRangeException(nameof(service), service, "Unknown service.");
        }
    }

    private static async Task AssertStageKeyAsync(HttpResponseMessage response, HttpStatusCode status, string expectedKey)
    {
        Assert.Equal(status, response.StatusCode);
        ErrorResponse? body = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Equal(expectedKey, body?.StageKey);
    }

    // A Steam sign-in whose phone approval was confirmed, with the code ask that Steam sends beside it.
    private static async Task<CredentialChallenge> AskForCodeDuringPhoneApprovalAsync(DaemonFixture fixture)
    {
        TestableSteamDaemonService daemon = (TestableSteamDaemonService)fixture.Daemon;
        fixture.Session.Capabilities = new DaemonStatus { Features = ["phoneApprovalCode"] };
        fixture.Session.AuthState = DaemonAuthState.LoggingIn;
        fixture.Session.LoginAttempt = 1;
        fixture.Session.LoginExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);

        CredentialChallenge phoneWait = NewChallenge("phone-1", "device-confirmation");
        await daemon.InvokeOnCredentialChallengeAsync(fixture.Session, phoneWait);
        await daemon.ProvideCredentialAsync(fixture.Session.Id, phoneWait, "confirm");
        CredentialChallenge codeAsk = NewChallenge("code-1", "2fa");
        await daemon.InvokeOnCredentialChallengeAsync(fixture.Session, codeAsk);
        Assert.True(codeAsk.DuringPhoneApproval);
        Assert.Equal(DaemonAuthState.DeviceConfirmationRequired, fixture.Session.AuthState);
        return codeAsk;
    }

    private static void AssertNoMarkerInPushes(RecordingNotificationProxy notifications, string marker)
    {
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(notifications.Invocations.Select(call => call.Args)), StringComparison.Ordinal);
    }

    private static DaemonFixture CreateDaemonFixture(string service, IDaemonClient client)
    {
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"route_fixture_{service}_{Guid.NewGuid():N}")
            .Options;
        TestDbContextFactory contexts = new(dbOptions);
        ConcurrentQueue<LogEntry> logs = new();
        CapturingLogger<PrefillSessionService> sessionLogger = new()
        {
            OnLogged = logs.Enqueue
        };
        PrefillSessionService sessionService = new(contexts, sessionLogger);
        PrefillCacheService cacheService = new(contexts, NullLogger<PrefillCacheService>.Instance);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;
        IConfiguration configuration = new ConfigurationBuilder().Build();
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, NullReturningProxy>();
        IStateService stateService = DispatchProxy.Create<IStateService, NullReturningProxy>();
        StaticOptionsMonitor<PrefillNetworkOptions> networkOptions = new(new PrefillNetworkOptions());
        UnifiedOperationTracker tracker = new(null!, NullLogger<UnifiedOperationTracker>.Instance);
        DaemonDeps deps = new(
            notifications,
            configuration,
            pathResolver,
            stateService,
            sessionService,
            cacheService,
            networkOptions,
            new TestLancacheServerLocator(),
            OperationTracker: tracker);

        DaemonSession session = new()
        {
            Id = $"svc-{service}-{Guid.NewGuid():N}"[..24],
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = false,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = client
        };

        PrefillDaemonServiceBase daemon;
        switch (service)
        {
            case "steam":
                CapturingLogger<SteamDaemonService> steamLogger = new()
                {
                    OnLogged = logs.Enqueue
                };
                TestableSteamDaemonService steam = new(
                    steamLogger,
                    notifications,
                    configuration,
                    pathResolver,
                    stateService,
                    sessionService,
                    cacheService,
                    networkOptions,
                    operationTracker: tracker);
                steam.InjectSession(session);
                daemon = steam;
                break;
            case "epic":
                CapturingLogger<EpicPrefillDaemonService> epicLogger = new()
                {
                    OnLogged = logs.Enqueue
                };
                TestEpicDaemon epic = new(deps, new RecordingContainerGateway(), client, epicLogger);
                epic.InjectSession(session);
                daemon = epic;
                break;
            case "xbox":
                CapturingLogger<XboxPrefillDaemonService> xboxLogger = new()
                {
                    OnLogged = logs.Enqueue
                };
                TestXboxDaemon xbox = new(deps, new RecordingContainerGateway(), client, xboxLogger);
                xbox.InjectSession(session);
                daemon = xbox;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(service), service, "Unknown service.");
        }

        return new DaemonFixture(daemon, session, contexts, recorder, logs, tracker);
    }

    private sealed record DaemonFixture(
        PrefillDaemonServiceBase Daemon,
        DaemonSession Session,
        TestDbContextFactory Contexts,
        RecordingNotificationProxy Notifications,
        ConcurrentQueue<LogEntry> Logs,
        UnifiedOperationTracker Tracker) : IDisposable
    {
        public void Dispose() => Daemon.Dispose();
    }
}

public sealed partial class PrefillContainerOrchestrationTests
{
    [Theory]
    [InlineData(PersistenceMode.KillOnRestart)]
    [InlineData(PersistenceMode.KeepAcrossRestart)]
    [InlineData(PersistenceMode.FullPersistence)]
    public async Task ScheduledSignInRoutesAnswerAsBeforeInEveryPersistenceModeAsync(PersistenceMode mode)
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        PrefillSessionService history = new(contexts, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(contexts, history, Config(mode, steamEnabled: true));
        RecordingContainerGateway gateway = new();
        using TestSteamDaemon daemon = new(deps, gateway);
        CredentialChallenge challenge = NewChallenge($"scheduled-{mode}", "password");
        (IDaemonClient client, RecordingDaemonClientProxy _) = CreateRecordingClient(challenge);

        DaemonSession session = new()
        {
            Id = $"persistent-{mode}-{Guid.NewGuid():N}"[..28],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = client
        };
        daemon.InjectSession(session);

        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(daemon)
            .AddSingleton<IConfiguration>(deps.Configuration)
            .AddSingleton<IDbContextFactory<AppDbContext>>(contexts)
            .BuildServiceProvider();
        PersistentPrefillController controller = new(
            services,
            deps.StateService,
            deps.CacheService,
            NullLogger<PersistentPrefillController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = services
                }
            }
        };
        controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = Guid.NewGuid(),
            AccountId = Guid.NewGuid(),
            SessionType = SessionType.Admin
        };

        ActionResult<CredentialChallenge> start = await controller.StartLoginAsync(
            new PersistentLoginRequest
            {
                Service = PrefillPlatform.Steam,
                SessionId = session.Id,
                LoginId = Guid.NewGuid()
            },
            CancellationToken.None);
        CredentialChallenge started = Assert.IsType<CredentialChallenge>(Assert.IsType<OkObjectResult>(start.Result).Value);
        Assert.Equal(challenge.ChallengeId, started.ChallengeId);
        Assert.Equal(session.Id, started.SessionId);

        ActionResult<CredentialChallenge> read = await controller.GetChallengeAsync(
            PrefillPlatform.Steam,
            sessionId: session.Id);
        CredentialChallenge reread = Assert.IsType<CredentialChallenge>(Assert.IsType<OkObjectResult>(read.Result).Value);
        Assert.Equal(challenge.ChallengeId, reread.ChallengeId);

        ActionResult<MessageOnlyResponse> credential = await controller.ProvideCredentialAsync(
            new PersistentProvideCredentialRequest
            {
                Service = PrefillPlatform.Steam,
                SessionId = session.Id,
                Challenge = started,
                Credential = "encrypted-value"
            });
        MessageOnlyResponse credentialBody = Assert.IsType<MessageOnlyResponse>(Assert.IsType<OkObjectResult>(credential.Result).Value);
        Assert.Equal("Credential sent", credentialBody.Message);

        ActionResult<MessageOnlyResponse> cancel = await controller.CancelLoginAsync(
            new PersistentCancelLoginRequest
            {
                Service = PrefillPlatform.Steam,
                SessionId = session.Id,
                LoginAttempt = started.LoginAttempt
            });
        MessageOnlyResponse cancelBody = Assert.IsType<MessageOnlyResponse>(Assert.IsType<OkObjectResult>(cancel.Result).Value);
        Assert.Equal("Login canceled", cancelBody.Message);
    }
}
