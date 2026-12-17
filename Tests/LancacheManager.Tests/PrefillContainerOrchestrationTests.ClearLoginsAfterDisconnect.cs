using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // Clearing stored logins walks every service in turn. A browser that went away before the clear ran must not stop
    // it part-way, or some services keep their login while the others lose theirs.
    [Fact]
    public async Task ClearLogins_ABrowserThatWentAwayStillGetsEveryServiceClearedAsync()
    {
        var (_, database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        var steamDeps = MakeDeps(database, sessionService, config);
        using var steam = new TestSteamDaemon(steamDeps, new RecordingContainerGateway());
        using var epic = new TestEpicDaemon(MakeDeps(database, sessionService, config), new RecordingContainerGateway());
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<SteamDaemonService>(steam)
            .AddSingleton<EpicPrefillDaemonService>(epic)
            .BuildServiceProvider();
        var controller = new PersistentPrefillController(
            services, steamDeps.StateService, steamDeps.CacheService, NullLogger<PersistentPrefillController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        using var request = new CancellationTokenSource();
        request.Cancel();

        var asked = (Task<ActionResult<ClearPersistentLoginsResponseDto>>)ClientGroupWriteAfterDisconnectTests.AskAsync(
            controller, nameof(PersistentPrefillController.ClearLoginsAsync), new Dictionary<string, object?>(), request.Token);
        Exception? stopped = await Record.ExceptionAsync(() => asked.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(stopped is null,
            $"clearing stored logins for a browser that had gone away stopped with {stopped?.GetType().Name} before every service was cleared");
        ActionResult<ClearPersistentLoginsResponseDto> result = await asked;
        var answer = Assert.IsType<OkObjectResult>(result.Result);
        var cleared = Assert.IsType<ClearPersistentLoginsResponseDto>(answer.Value);
        Assert.Equal(new[] { PrefillPlatform.Steam, PrefillPlatform.Epic }, cleared.Services.Select(row => row.Service));
    }
}
