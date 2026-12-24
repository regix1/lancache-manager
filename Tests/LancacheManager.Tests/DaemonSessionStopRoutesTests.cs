using System.Net;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.PersistentLoginSessionPinningTests;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DaemonSessionStopRoutesTests
{
    private static readonly string[] Services = ["steam", "epic", "xbox"];

    [Fact]
    public async Task EndSessionDeletesOwnSessionThenReturns404Async()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        foreach (string service in Services)
        {
            (IDaemonClient client, RecordingDaemonClientProxy _) = CreateRecordingClient(challenge: null);
            DaemonSession session = DaemonSessionSignInRoutesTests.InjectSession(host, service, ownerId, isPersistent: false, client);
            PrefillDaemonServiceBase daemon = PrefillDaemonServiceBase.ResolveDaemon(
                host.Application.Services, service.ToPrefillPlatform()!.Value)!;
            string url = $"{DaemonSessionSignInRoutesTests.BasePath(service)}/sessions/{session.Id}";

            using HttpResponseMessage first = await admin.DeleteAsync(url);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.DoesNotContain(
                daemon.GetAllSessions(includeTerminating: true),
                (DaemonSession candidate) => candidate.Id == session.Id);

            using HttpResponseMessage second = await admin.DeleteAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        }
    }

    [Fact]
    public async Task ForeignPersistentAndUnknownSessionsAreRefusedWithoutCallingDaemonAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        Guid runId = Guid.NewGuid();
        foreach (string service in Services)
        {
            (IDaemonClient foreignClient, RecordingDaemonClientProxy foreignRecorder) = CreateRecordingClient(challenge: null);
            (IDaemonClient persistentClient, RecordingDaemonClientProxy persistentRecorder) = CreateRecordingClient(challenge: null);
            DaemonSession foreignSession = DaemonSessionSignInRoutesTests.InjectSession(host, service, Guid.NewGuid(), isPersistent: false, foreignClient);
            DaemonSession persistentSession = DaemonSessionSignInRoutesTests.InjectSession(host, service, ownerId, isPersistent: true, persistentClient);
            PrefillDaemonServiceBase daemon = PrefillDaemonServiceBase.ResolveDaemon(
                host.Application.Services, service.ToPrefillPlatform()!.Value)!;
            string unknownId = $"missing-{Guid.NewGuid():N}";

            (string SessionId, HttpStatusCode Expected)[] cases =
            [
                (foreignSession.Id, HttpStatusCode.Forbidden),
                (persistentSession.Id, HttpStatusCode.Forbidden),
                (unknownId, HttpStatusCode.NotFound)
            ];

            foreach ((string sessionId, HttpStatusCode expected) in cases)
            {
                string basePath = $"{DaemonSessionSignInRoutesTests.BasePath(service)}/sessions/{sessionId}";

                using HttpResponseMessage runs = await admin.GetAsync($"{basePath}/runs");
                Assert.Equal(expected, runs.StatusCode);

                using HttpResponseMessage cancel = await admin.PostAsync($"{basePath}/runs/{runId}/cancel", content: null);
                Assert.Equal(expected, cancel.StatusCode);

                using HttpResponseMessage endRun = await admin.PostAsync($"{basePath}/runs/{runId}/end-reconnecting", content: null);
                Assert.Equal(expected, endRun.StatusCode);

                using HttpResponseMessage endSession = await admin.DeleteAsync(basePath);
                Assert.Equal(expected, endSession.StatusCode);
            }

            Assert.Empty(foreignRecorder.InvokedMethods);
            Assert.Empty(persistentRecorder.InvokedMethods);
            Assert.NotNull(daemon.GetSession(foreignSession.Id));
            Assert.NotNull(daemon.GetSession(persistentSession.Id));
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
        Guid runId = Guid.NewGuid();

        foreach (string service in Services)
        {
            await DaemonSessionSignInRoutesTests.GrantPrefillAsync(host, grantedGuestId, service);

            (HttpClient Client, Guid SessionId, HttpStatusCode Expected)[] callers =
            [
                (grantedGuest, grantedGuestId, HttpStatusCode.OK),
                (ungrantedGuest, ungrantedGuestId, HttpStatusCode.Forbidden),
                (user, userSessionId, HttpStatusCode.OK),
                (admin, adminSessionId, HttpStatusCode.OK)
            ];

            foreach ((HttpClient caller, Guid sessionId, HttpStatusCode expected) in callers)
            {
                (IDaemonClient daemonClient, RecordingDaemonClientProxy recorder) = CreateRecordingClient(challenge: null);
                DaemonSession session = DaemonSessionSignInRoutesTests.InjectSession(host, service, sessionId, isPersistent: false, daemonClient);
                string basePath = $"{DaemonSessionSignInRoutesTests.BasePath(service)}/sessions/{session.Id}";

                using HttpResponseMessage endRun = await caller.PostAsync($"{basePath}/runs/{runId}/end-reconnecting", content: null);
                Assert.Equal(expected, endRun.StatusCode);

                using HttpResponseMessage endSession = await caller.DeleteAsync(basePath);
                Assert.Equal(expected, endSession.StatusCode);

                if (expected == HttpStatusCode.Forbidden)
                {
                    Assert.Empty(recorder.InvokedMethods);
                }
            }
        }
    }

    [Fact]
    public async Task CancelUnknownRunOnOwnSessionReturnsOperationNotFoundAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await host.AssertIsolationAsync(admin);

        Guid ownerId = await AccountHolderRouteAccessTests.SessionIdAsync(admin);
        Guid runId = Guid.NewGuid();
        foreach (string service in Services)
        {
            (IDaemonClient client, RecordingDaemonClientProxy _) = CreateRecordingClient(challenge: null);
            DaemonSession session = DaemonSessionSignInRoutesTests.InjectSession(host, service, ownerId, isPersistent: false, client);
            using HttpResponseMessage response = await admin.PostAsync(
                $"{DaemonSessionSignInRoutesTests.BasePath(service)}/sessions/{session.Id}/runs/{runId}/cancel",
                content: null);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("errors.prefill.operationNotFound", body.RootElement.GetProperty("stageKey").GetString());
        }
    }

    [Fact]
    public async Task EndReconnectingRunThrowsRequestFailedWhileStartHoldsRunThenSucceedsAsync()
    {
        CacheStatusClock clock = new(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using RunFixture fixture = await RunFixture.CreateAsync(persistent: false, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        DaemonRun run = await fixture.StartAsync("10");
        fixture.Session.Recovering = true;
        run.Recovering = true;
        await run.PrefillWork.WaitAsync();
        int timers = clock.ActiveTimerCount;

        SteamDaemonController controller = new(
            fixture.Daemon,
            NullLogger<SteamDaemonController>.Instance,
            stateService: null!,
            userPreferencesService: null!);
        DefaultHttpContext httpContext = new();
        httpContext.Items["Session"] = new UserSession { Id = fixture.Session.UserId, SessionType = SessionType.Admin };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        Task<ActionResult> end = controller.EndReconnectingRunAsync(fixture.Session.Id, run.PrefillRunId);
        await clock.WaitForActiveTimersAsync(timers + 1);
        clock.Advance(TimeSpan.FromSeconds(10));
        DaemonCommandException failed = await Assert.ThrowsAsync<DaemonCommandException>(() => end);
        Assert.Equal("errors.prefill.requestFailed", failed.StageKey);

        run.PrefillWork.Release();

        ActionResult ok = await controller.EndReconnectingRunAsync(fixture.Session.Id, run.PrefillRunId);
        Assert.IsType<OkResult>(ok);
    }
}
