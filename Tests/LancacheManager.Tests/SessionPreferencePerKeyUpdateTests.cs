using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace LancacheManager.Tests;

/// <summary>
/// Per-key session preference updates (<c>PATCH /api/user-preferences/session/{sessionId}/{key}</c>)
/// write only the named column so a concurrent change the target session saved on another key stays,
/// accept JSON <c>null</c> for nullable resettable fields, and reject unknown keys or missing sessions.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SessionPreferencePerKeyUpdateTests
{
    [Fact]
    public async Task AdminPerKeySessionPatch_PreservesGuestConcurrentChangeAndSupportsNullResetAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var adminClient = await host.CreateAdminClientAsync();
        using var guestClient = await host.CreateGuestClientAsync();

        var guestStatus = await guestClient.GetFromJsonAsync<JsonElement>("/api/auth/status");
        var guestSessionId = guestStatus.GetProperty("sessionId").GetGuid();

        using var guestPatch = await guestClient.PatchAsJsonAsync("/api/user-preferences/disableTooltips", true);
        Assert.Equal(HttpStatusCode.OK, guestPatch.StatusCode);

        using var adminPatch = await adminClient.PatchAsJsonAsync(
            $"/api/user-preferences/session/{guestSessionId}/sharpCorners",
            true);
        Assert.Equal(HttpStatusCode.OK, adminPatch.StatusCode);

        var afterPatch = await adminClient.GetFromJsonAsync<JsonElement>(
            $"/api/user-preferences/session/{guestSessionId}");
        Assert.True(afterPatch.GetProperty("sharpCorners").GetBoolean());
        Assert.True(afterPatch.GetProperty("disableTooltips").GetBoolean());

        using var setTheme = await adminClient.PatchAsJsonAsync(
            $"/api/user-preferences/session/{guestSessionId}/selectedTheme",
            "midnight");
        Assert.Equal(HttpStatusCode.OK, setTheme.StatusCode);

        using var clearThemeContent = new StringContent("null", Encoding.UTF8, "application/json");
        using var clearTheme = await adminClient.PatchAsync(
            $"/api/user-preferences/session/{guestSessionId}/selectedTheme",
            clearThemeContent);
        Assert.Equal(HttpStatusCode.OK, clearTheme.StatusCode);

        var afterClear = await adminClient.GetFromJsonAsync<JsonElement>(
            $"/api/user-preferences/session/{guestSessionId}");
        var hasTheme = afterClear.TryGetProperty("selectedTheme", out var themeValue)
            && themeValue.ValueKind != JsonValueKind.Null;
        Assert.False(hasTheme, "clearing selectedTheme with JSON null must store null");

        using var badKey = await adminClient.PatchAsJsonAsync(
            $"/api/user-preferences/session/{guestSessionId}/notARealKey",
            true);
        Assert.Equal(HttpStatusCode.BadRequest, badKey.StatusCode);

        using var missingSession = await adminClient.PatchAsJsonAsync(
            $"/api/user-preferences/session/{Guid.NewGuid()}/sharpCorners",
            true);
        Assert.Equal(HttpStatusCode.NotFound, missingSession.StatusCode);
    }
}
