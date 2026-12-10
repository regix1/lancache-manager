using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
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
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual) { MainAdminOnly = true },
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

    private static async Task<HashSet<Guid>> RunIdsAsync(HttpClient client)
    {
        var answer = await client.GetFromJsonAsync<JsonElement>("/api/operations/runs");
        return answer.GetProperty("runs")
            .EnumerateArray()
            .Select(run => run.GetProperty("operationId").GetGuid())
            .ToHashSet();
    }
}
