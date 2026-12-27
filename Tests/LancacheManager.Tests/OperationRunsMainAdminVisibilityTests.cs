using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A prefill sign-in the installation's owner starts is a main-admin-only run: its live updates go to the owner
/// alone, since they carry the owner's session. The run list a page reads on load, reconnect and tab return must
/// keep the same rule, or every other account holder receives the owner's run and session id in its payload.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class OperationRunsMainAdminVisibilityTests
{
    [Fact]
    public async Task TheRunListKeepsTheOwnersSignInRunFromAnotherAccountHolderAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var ownerClient = await host.CreateAdminClientAsync();
        using var userClient = await AccountHolderRouteAccessTests.CreateUserClientAsync(host);
        var ownerSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(ownerClient);

        // Registered the way the owner's sign-in registers it (PrefillDaemonServiceBase.Login.cs).
        var tracker = host.Application.Services.GetRequiredService<IUnifiedOperationTracker>();
        var runId = tracker.RegisterOperation(
            OperationType.PrefillLogin,
            "Steam Prefill Sign-In",
            new CancellationTokenSource(),
            metadata: PrefillPlatform.Steam,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual)
            {
                Audience = new SessionAudience(ownerSessionId, MainAdminOnly: true, OwnGroup: false)
            },
            ownerSessionId: ownerSessionId);

        var ownerRuns = await RunIdsAsync(ownerClient);
        var userRuns = await RunIdsAsync(userClient);

        Assert.True(
            ownerRuns.Contains(runId),
            "the owner's own run list does not hold the owner's sign-in run, so this test proves nothing");
        Assert.False(
            userRuns.Contains(runId),
            "GET /api/operations/runs answered another account holder with the owner's main-admin-only sign-in run "
            + "and the owner's session id, which the live run updates withhold from every account holder but the owner");
    }

    [Fact]
    public async Task AUserRoleCallerSeesOnlyItsOwnSignInRunAndGetsNotFoundForOthersAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using HttpClient ownerClient = await host.CreateAdminClientAsync();
        (string aUsername, string aPassword) = await host.NewAccountAsync();
        (string bUsername, string bPassword) = await host.NewAccountAsync();
        using HttpClient aClient = await AccountPasswordTests.SignedInClientAsync(host, aUsername, aPassword);
        using HttpClient bClient = await AccountPasswordTests.SignedInClientAsync(host, bUsername, bPassword);
        using HttpClient guestClient = await host.CreateGuestClientAsync();

        Guid ownerSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(ownerClient);
        Guid aSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(aClient);
        Guid bSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(bClient);
        Guid guestSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(guestClient);

        Guid aAccountId;
        Guid bAccountId;
        await using (AppDbContext read = await host.Application.Services
            .GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            aAccountId = await read.UserAccounts.Where(a => a.Username == aUsername).Select(a => a.Id).SingleAsync();
            bAccountId = await read.UserAccounts.Where(a => a.Username == bUsername).Select(a => a.Id).SingleAsync();
        }

        IUnifiedOperationTracker tracker = host.Application.Services.GetRequiredService<IUnifiedOperationTracker>();
        using var aRunCts = new CancellationTokenSource();
        using var bRunCts = new CancellationTokenSource();
        using var guestRunCts = new CancellationTokenSource();
        using var ownerRunCts = new CancellationTokenSource();
        using var aWaitingCts = new CancellationTokenSource();
        using var bWaitingCts = new CancellationTokenSource();
        using var guestWaitingCts = new CancellationTokenSource();
        using var ownerWaitingCts = new CancellationTokenSource();
        Guid Register(Guid sessionId, SessionAudience audience, OperationStatus status, CancellationTokenSource cts) => tracker.RegisterOperation(
            OperationType.PrefillLogin,
            "Steam Prefill Sign-In",
            cts,
            metadata: PrefillPlatform.Steam,
            initialStatus: status,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual)
            {
                Audience = audience
            },
            ownerSessionId: sessionId);

        var aAudience = new SessionAudience(aSessionId, MainAdminOnly: false, OwnGroup: false, UserAccountId: aAccountId);
        var bAudience = new SessionAudience(bSessionId, MainAdminOnly: false, OwnGroup: false, UserAccountId: bAccountId);
        var guestAudience = new SessionAudience(guestSessionId, MainAdminOnly: false, OwnGroup: true);
        var ownerAudience = new SessionAudience(ownerSessionId, MainAdminOnly: true, OwnGroup: false);

        Guid aRunId = Register(aSessionId, aAudience, OperationStatus.Running, aRunCts);
        Guid bRunId = Register(bSessionId, bAudience, OperationStatus.Running, bRunCts);
        Guid guestRunId = Register(guestSessionId, guestAudience, OperationStatus.Running, guestRunCts);
        Guid ownerRunId = Register(ownerSessionId, ownerAudience, OperationStatus.Running, ownerRunCts);

        Guid aWaitingId = Register(aSessionId, aAudience, OperationStatus.Queued, aWaitingCts);
        Guid bWaitingId = Register(bSessionId, bAudience, OperationStatus.Queued, bWaitingCts);
        Guid guestWaitingId = Register(guestSessionId, guestAudience, OperationStatus.Queued, guestWaitingCts);
        Guid ownerWaitingId = Register(ownerSessionId, ownerAudience, OperationStatus.Queued, ownerWaitingCts);

        HashSet<Guid> aRuns = await RunIdsAsync(aClient);
        HashSet<Guid> aWaiting = await WaitingIdsAsync(aClient);
        var wrong = new List<string>();
        if (!aRuns.Contains(aRunId)) wrong.Add("A's run list missed A's own run");
        foreach ((string label, Guid otherId) in new[] { ("B", bRunId), ("guest", guestRunId), ("owner", ownerRunId) })
        {
            if (aRuns.Contains(otherId)) wrong.Add($"A's run list included {label}'s run");
            using HttpResponseMessage read = await aClient.GetAsync($"/api/operations/{otherId}");
            if (read.StatusCode != HttpStatusCode.NotFound) wrong.Add($"GET /api/operations/{{{label}}} answered {read.StatusCode}");
        }
        using (HttpResponseMessage ownRead = await aClient.GetAsync($"/api/operations/{aRunId}"))
        {
            if (ownRead.StatusCode != HttpStatusCode.OK) wrong.Add($"GET /api/operations/{{A}} answered {ownRead.StatusCode}");
        }

        if (!aWaiting.Contains(aWaitingId)) wrong.Add("A's waiting list missed A's own waiting run");
        foreach ((string label, Guid otherId) in new[] { ("B", bWaitingId), ("guest", guestWaitingId), ("owner", ownerWaitingId) })
        {
            if (aWaiting.Contains(otherId)) wrong.Add($"A's waiting list included {label}'s waiting run");
        }

        tracker.CompleteOperation(bRunId, success: true);
        OperationWaitingBlockerTests.Reap((UnifiedOperationTracker)tracker, bRunId);
        using (HttpResponseMessage aEnded = await aClient.GetAsync($"/api/operations/{bRunId}"))
        {
            if (aEnded.StatusCode != HttpStatusCode.NotFound) wrong.Add($"GET /api/operations/{{ended B}} answered {aEnded.StatusCode} to A");
        }
        using (HttpResponseMessage ownerEnded = await ownerClient.GetAsync($"/api/operations/{bRunId}"))
        {
            if (ownerEnded.StatusCode != HttpStatusCode.OK)
            {
                wrong.Add($"GET /api/operations/{{ended B}} answered {ownerEnded.StatusCode} to owner");
            }
            else
            {
                JsonElement body = await ownerEnded.Content.ReadFromJsonAsync<JsonElement>();
                string? status = body.GetProperty("status").GetString();
                if (!string.Equals(status, OperationStatus.Completed.ToWireString(), StringComparison.OrdinalIgnoreCase))
                    wrong.Add($"ended B reported status '{status}' to owner");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static async Task<HashSet<Guid>> RunIdsAsync(HttpClient client)
    {
        var answer = await client.GetFromJsonAsync<JsonElement>("/api/operations/runs");
        return answer.GetProperty("runs")
            .EnumerateArray()
            .Select(run => run.GetProperty("operationId").GetGuid())
            .ToHashSet();
    }

    private static async Task<HashSet<Guid>> WaitingIdsAsync(HttpClient client)
    {
        JsonElement answer = await client.GetFromJsonAsync<JsonElement>("/api/operations/waiting");
        return answer.EnumerateArray()
            .Select(run => run.GetProperty("operationId").GetGuid())
            .ToHashSet();
    }
}
