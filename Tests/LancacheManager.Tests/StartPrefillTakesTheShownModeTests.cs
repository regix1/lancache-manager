using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An admin switches Steam's download mode and clicks Prefill before the mode's save lands, so the stored mode is
/// still the old one. The Start the page sends names the mode the control shows, and the run has to start in it.
/// </summary>
public sealed class StartPrefillTakesTheShownModeTests
{
    [Theory]
    [InlineData("full", "incremental")]
    [InlineData("incremental", "full")]
    public async Task AStartNamingAModeRunsInThatModeWhileTheStoredModeIsStillTheOldOneAsync(string stored, string shown)
    {
        await using var fixture = await RunFixture.CreateAsync();
        using var settings = new PrefillModeHandOverTests();
        await settings.UseSteamSettingsAsync(fixture, stored, listsMode: true);
        var controller = new SteamDaemonController(fixture.Daemon,
            NullLogger<SteamDaemonController>.Instance, stateService: null!, userPreferencesService: null!);
        var httpContext = new DefaultHttpContext();
        httpContext.Items["Session"] = new UserSession { Id = fixture.Session.UserId, SessionType = SessionType.Admin };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        // The body as the page sends it, read the way the route's model binding reads it.
        var body = JsonSerializer.Deserialize<StartPrefillRequest>(
            $$"""{"appIds":["10"],"mode":"{{shown}}"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var answer = await controller.StartPrefillAsync(fixture.Session.Id, body);

        var started = answer.Value ?? Assert.IsType<PrefillResult>(Assert.IsAssignableFrom<ObjectResult>(answer.Result).Value);
        var sent = fixture.Client.Pages[started.RunId!.Value].Options;
        Assert.True(sent.Mode == shown,
            $"the Start named {shown}, the mode the control shows, while the stored mode was still {stored}, and the "
            + $"run was sent to the daemon as {sent.Mode}");
    }
}
