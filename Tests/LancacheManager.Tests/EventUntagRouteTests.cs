using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// An event lists every download inside its dates, so no route adds one download to an event or takes one off it
/// by hand. A request to either old path gets the app's ordinary answer for a path it does not serve.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class EventUntagRouteTests
{
    [Fact]
    public async Task TheRouteThatTookOneDownloadOffAnEventIsGoneAsync()
    {
        using var host = new EndpointAuthorizationHost(authenticationEnabled: true);
        using var isolationClient = host.Application.CreateClient();
        using var client = await host.CreateAdminClientAsync();

        await host.AssertIsolationAsync(isolationClient);

        using var response = await client.DeleteAsync("/api/events/1/downloads/2");

        Assert.True(
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"a signed-in admin's DELETE /api/events/1/downloads/2 was answered {(int)response.StatusCode} "
                + $"{response.StatusCode}: the route that takes one download off an event is still served");
    }

    [Fact]
    public async Task TheRouteThatAddedOneDownloadToAnEventIsGoneAsync()
    {
        using var host = new EndpointAuthorizationHost(authenticationEnabled: true);
        using var isolationClient = host.Application.CreateClient();
        using var client = await host.CreateAdminClientAsync();

        await host.AssertIsolationAsync(isolationClient);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var eventResponse = await client.PostAsJsonAsync(
            "/api/events",
            new CreateEventRequest { Name = $"tag-route-{Guid.NewGuid():N}", StartTime = now, EndTime = now + 3600 });
        Assert.Equal(HttpStatusCode.Created, eventResponse.StatusCode);
        var eventId = (await eventResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetInt64();

        using var response = await client.PostAsync($"/api/events/{eventId}/downloads/2", null);

        Assert.True(
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"a signed-in admin's POST /api/events/{eventId}/downloads/2 was answered {(int)response.StatusCode} "
                + $"{response.StatusCode}: the route that adds one download to an event is still served");
    }
}
