using System.Net;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A run only the installation's owner may see is withheld from every other account holder on every operations
/// route, not only on the run list: another account holder that learns its id can neither read it nor stop it.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class OperationRoutesMainAdminVisibilityTests
{
    [Fact]
    public async Task AnotherAccountHolderCanNeitherReadNorStopTheOwnersRunAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var ownerClient = await host.CreateAdminClientAsync();
        using var userClient = await AccountHolderRouteAccessTests.CreateUserClientAsync(host);
        var ownerSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(ownerClient);
        // Only an administrator may stop a run, so the other account holder becomes an administrator that does not
        // own the installation.
        var otherSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(userClient);
        await using (var context = await host.Application.Services
                         .GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var otherAccountId = await context.UserSessions
                .Where(session => session.Id == otherSessionId)
                .Select(session => session.AccountId)
                .SingleAsync();
            await context.UserAccounts
                .Where(account => account.Id == otherAccountId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(account => account.Role, SessionType.Admin));
            await context.UserSessions
                .Where(session => session.Id == otherSessionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.SessionType, SessionType.Admin));
        }

        var tracker = host.Application.Services.GetRequiredService<IUnifiedOperationTracker>();
        using var running = new CancellationTokenSource();
        var runId = tracker.RegisterOperation(
            OperationType.PrefillLogin,
            "Steam Prefill Sign-In",
            running,
            metadata: PrefillPlatform.Steam,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual)
            {
                Audience = new SessionAudience(ownerSessionId, MainAdminOnly: true, OwnGroup: false)
            },
            ownerSessionId: ownerSessionId);

        using (var ownerRead = await ownerClient.GetAsync($"/api/operations/{runId}"))
            Assert.True(ownerRead.StatusCode == HttpStatusCode.OK,
                $"the owner's own read of its run answered {ownerRead.StatusCode}, so this test proves nothing");

        var wrong = new List<string>();
        using (var read = await userClient.GetAsync($"/api/operations/{runId}"))
        {
            if (read.StatusCode != HttpStatusCode.NotFound)
                wrong.Add($"GET /api/operations/{{id}} answered {read.StatusCode}");
        }
        foreach (var route in new[] { "cancel", "force-kill" })
        {
            using var stop = await userClient.PostAsync($"/api/operations/{runId}/{route}", content: null);
            if (stop.StatusCode != HttpStatusCode.NotFound)
                wrong.Add($"POST /api/operations/{{id}}/{route} answered {stop.StatusCode}");
        }

        Assert.False(running.IsCancellationRequested,
            "another account holder stopped the owner's main-admin-only sign-in run");
        Assert.True(wrong.Count == 0,
            "another account holder reached the owner's main-admin-only run: " + string.Join("; ", wrong));
    }
}
