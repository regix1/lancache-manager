using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The Steam download mode is the admin's setting: the defaults route that stores it refuses a guest or a user-role
/// account. So a Start from such a session that names another mode in its body runs in the stored mode, or is
/// refused; the daemon never gets a run in a mode the admin did not pick.
/// </summary>
public sealed class NonAdminStartKeepsTheStoredModeTests
{
    [Theory]
    [InlineData(SessionType.Guest, "full", "incremental")]
    [InlineData(SessionType.Guest, "incremental", "full")]
    [InlineData(SessionType.User, "full", "incremental")]
    [InlineData(SessionType.User, "incremental", "full")]
    public async Task ANonAdminStartNamingAnotherModeNeverRunsInItAsync(SessionType role, string stored, string named)
    {
        await using var fixture = await RunFixture.CreateAsync();
        using var settings = new PrefillModeHandOverTests();
        var state = await settings.UseSteamSettingsAsync(fixture, stored, listsMode: true);
        var controller = new SteamDaemonController(fixture.Daemon, NullLogger<SteamDaemonController>.Instance, state,
            new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, new TestDbContextFactory(fixture.Options)));
        var httpContext = new DefaultHttpContext();
        httpContext.Items["Session"] = new UserSession { Id = fixture.Session.UserId, SessionType = role };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        // The body as a page or a hand-made request sends it, read the way the route's model binding reads it.
        var body = JsonSerializer.Deserialize<StartPrefillRequest>(
            $$"""{"appIds":["10"],"mode":"{{named}}"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web));

        ActionResult<PrefillResult>? answer = null;
        var refusal = await Record.ExceptionAsync(async () => answer = await controller.StartPrefillAsync(fixture.Session.Id, body));

        var refused = refusal is ApiException
            || answer?.Result is ForbidResult
            || answer?.Result is ObjectResult { StatusCode: >= 400 };
        Assert.True(refused || refusal is null, $"the Start failed with an error that is not a refusal: {refusal}");
        var sentModes = fixture.Client.Pages.Values.Select(page => page.Options.Mode).ToList();
        Assert.True(refused || sentModes.Count > 0, "the Start was neither refused nor sent, so this case proves nothing");
        Assert.True(sentModes.All(mode => mode == stored),
            $"a {role} session's Start named {named} while the admin's stored mode is {stored}, and the run was sent "
            + $"to the daemon as {string.Join(", ", sentModes)}, a mode only the admin may pick");
    }
}
