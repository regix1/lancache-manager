using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A guest sees client nicknames only while an admin's guest switch allows it: the nickname list read
/// answers a guest then and refuses one otherwise, the Dashboard batch a guest gets carries a nickname
/// then and the host name otherwise, and a guest never writes a nickname either way. Driven through the
/// running application with real guest and admin sessions, and the switch turned by the admin route
/// the Users page saves through.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class GuestClientNicknamesTests
{
    [Fact]
    public async Task AGuestReadsTheNicknameListOnlyWhileTheSwitchIsOnAndNeverWritesIt()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var adminClient = await host.CreateAdminClientAsync();
        using var guestClient = await host.CreateGuestClientAsync();
        var nickname = $"guest-read-{Guid.NewGuid():N}";
        var groupId = await CreateGroupAsync(adminClient, nickname);

        try
        {
            await SetSwitchAsync(adminClient, false);
            using (var refused = await guestClient.GetAsync("/api/client-groups"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            }

            await SetSwitchAsync(adminClient, true);
            using (var answered = await guestClient.GetAsync("/api/client-groups"))
            {
                Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
                var groups = await answered.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Contains(
                    groups.EnumerateArray(),
                    group => group.GetProperty("nickname").GetString() == nickname);
            }

            // The browser reads only the list, so the other two reads stay closed with the switch on.
            foreach (var route in new[] { $"/api/client-groups/{groupId}", "/api/client-groups/mapping" })
            {
                using var closed = await guestClient.GetAsync(route);
                Assert.True(
                    closed.StatusCode == HttpStatusCode.Forbidden,
                    $"GET {route} answered a guest {(int)closed.StatusCode} with the switch on, not 403.");
            }

            foreach (var switchOn in new[] { true, false })
            {
                await SetSwitchAsync(adminClient, switchOn);
                using var create = await guestClient.PostAsJsonAsync(
                    "/api/client-groups",
                    new CreateClientGroupRequest { Nickname = $"guest-write-{Guid.NewGuid():N}" });
                using var update = await guestClient.PutAsJsonAsync(
                    $"/api/client-groups/{groupId}",
                    new UpdateClientGroupRequest { Nickname = "renamed-by-guest", SeparateMemberRows = false });
                using var members = await guestClient.PutAsJsonAsync(
                    $"/api/client-groups/{groupId}/members",
                    new SetMembersRequest { ClientIps = ["10.9.9.9"] });
                using var delete = await guestClient.DeleteAsync($"/api/client-groups/{groupId}");

                foreach (var (verb, response) in new[]
                         {
                             ("POST", create), ("PUT", update), ("PUT members", members), ("DELETE", delete)
                         })
                {
                    Assert.True(
                        response.StatusCode == HttpStatusCode.Forbidden,
                        $"{verb} answered a guest {(int)response.StatusCode} with the switch {(switchOn ? "on" : "off")}, not 403.");
                }
            }

            using var kept = await adminClient.GetAsync($"/api/client-groups/{groupId}");
            Assert.Equal(nickname, (await kept.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nickname").GetString());
        }
        finally
        {
            await SetSwitchAsync(adminClient, false);
            using var cleanup = await adminClient.DeleteAsync($"/api/client-groups/{groupId}");
        }
    }

    [Fact]
    public async Task AGuestsDashboardBatchCarriesTheNicknameOnlyWhileTheSwitchIsOnAndIsCachedApartFromAnAdmins()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var adminClient = await host.CreateAdminClientAsync();
        using var guestClient = await host.CreateGuestClientAsync();
        var nickname = $"guest-batch-{Guid.NewGuid():N}";
        var clientIp = $"10.{Random.Shared.Next(200, 250)}.{Random.Shared.Next(0, 255)}.{Random.Shared.Next(1, 254)}";
        var groupId = await CreateGroupAsync(adminClient, nickname);
        var downloadId = await AddDownloadAsync(host, clientIp);
        // Guests may see host names here, so both readers ask with the same host-name setting and only
        // the nickname switch can keep their cached batches apart.
        var state = host.Application.Services.GetRequiredService<IStateService>();
        var settingsBefore = new ClientHostnameSettings
        {
            Resolver = state.GetClientHostnameResolver(),
            GuestAccess = state.GetClientHostnameGuestAccess(),
            RouterLookup = state.GetClientHostnameRouterLookup(),
            DockerLookup = state.GetClientHostnameDockerLookup()
        };
        state.SetClientHostnameSettings(new ClientHostnameSettings
        {
            Resolver = settingsBefore.Resolver,
            GuestAccess = true,
            RouterLookup = settingsBefore.RouterLookup,
            DockerLookup = settingsBefore.DockerLookup
        });

        try
        {
            using (var members = await adminClient.PutAsJsonAsync(
                       $"/api/client-groups/{groupId}/members",
                       new SetMembersRequest { ClientIps = [clientIp] }))
            {
                Assert.Equal(HttpStatusCode.OK, members.StatusCode);
            }

            await SetSwitchAsync(adminClient, false);
            // The admin warms the range first, so a guest served the admin's cached batch would see the nickname.
            var adminOff = await ClientLabelsAsync(adminClient);
            var guestOff = await ClientLabelsAsync(guestClient);
            Assert.Contains(nickname, adminOff.Values);
            Assert.DoesNotContain(nickname, guestOff.Values);
            Assert.True(guestOff.ContainsKey(clientIp), $"the guest's batch has no row for {clientIp}");

            await SetSwitchAsync(adminClient, true);
            var guestOn = await ClientLabelsAsync(guestClient);
            Assert.Contains(nickname, guestOn.Values);
        }
        finally
        {
            state.SetClientHostnameSettings(settingsBefore);
            await SetSwitchAsync(adminClient, false);
            using var cleanup = await adminClient.DeleteAsync($"/api/client-groups/{groupId}");
            await RemoveDownloadAsync(host, downloadId);
        }
    }

    /// <summary>The client rows of the live Dashboard batch, as address to the label each row shows.</summary>
    private static async Task<Dictionary<string, string?>> ClientLabelsAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/dashboard/batch");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var batch = await response.Content.ReadFromJsonAsync<JsonElement>();
        var labels = new Dictionary<string, string?>();
        foreach (var row in batch.GetProperty("clients").EnumerateArray())
        {
            var label = row.TryGetProperty("displayName", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null;
            labels[row.GetProperty("clientIp").GetString() ?? ""] = label;
        }

        return labels;
    }

    private static async Task SetSwitchAsync(HttpClient adminClient, bool value)
    {
        using var response = await adminClient.PatchAsJsonAsync(
            "/api/system/default-guest-preferences/showClientNicknames",
            new { value });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<long> CreateGroupAsync(HttpClient adminClient, string nickname)
    {
        using var response = await adminClient.PostAsJsonAsync(
            "/api/client-groups",
            new CreateClientGroupRequest { Nickname = nickname });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    // Far more bytes than any other row the shared host database holds, so the row is in the top clients.
    private static async Task<long> AddDownloadAsync(EndpointAuthorizationHost host, string clientIp)
    {
        var contexts = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var context = await contexts.CreateDbContextAsync();
        var download = new Download
        {
            Service = "steam",
            ClientIp = clientIp,
            StartTimeUtc = DateTime.UtcNow.AddMinutes(-10),
            EndTimeUtc = DateTime.UtcNow.AddMinutes(-5),
            CacheHitBytes = 1_000_000_000_000_000,
            CacheMissBytes = 1_000_000,
            IsActive = false
        };
        context.Downloads.Add(download);
        await context.SaveChangesAsync();
        return download.Id;
    }

    private static async Task RemoveDownloadAsync(EndpointAuthorizationHost host, long downloadId)
    {
        var contexts = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var context = await contexts.CreateDbContextAsync();
        await context.Downloads.Where(download => download.Id == downloadId).ExecuteDeleteAsync();
    }
}
