using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A validity save whose date write fails tells the person the days were saved and the dates were not.
    [Fact]
    public async Task ValiditySaveWhoseDateWriteFailsSaysTheDaysWereSavedAsync()
    {
        var failingWrite = new FailingRowSave(entry => entry.Property(row => row.ExpiresAtUtc).IsModified) { Armed = true };
        var (_, database) = NewDatabase(failingWrite);
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        await SeedActivePersistentRowAsync(sessions, DateTime.UtcNow.AddDays(20));
        var config = Config(PersistenceMode.FullPersistence, steamEnabled: true);
        var state = OrchestrationStateService.New(config, 30);
        var deps = MakeDeps(database, sessions, config) with { StateService = state };
        using var steam = new TestSteamDaemon(deps, new RecordingContainerGateway());
        await using var daemons = new ServiceCollection().AddSingleton<SteamDaemonService>(steam).BuildServiceProvider();
        var controller = new PersistentPrefillController(daemons, state, deps.CacheService,
            NullLogger<PersistentPrefillController>.Instance);
        var middleware = new GlobalExceptionMiddleware(
            async _ => await controller.SetValidityAsync(new PersistentLoginValidityDto { Days = 7 }),
            NullLogger<GlobalExceptionMiddleware>.Instance,
            DispatchProxy.Create<IHostEnvironment, NullReturningProxy>());
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        using var answer = JsonDocument.Parse(body.ToArray());
        Assert.Equal("errors.prefill.validityDatesNotSaved", answer.RootElement.GetProperty("stageKey").GetString());
        Assert.Equal(7, state.GetAdminPersistentLoginValidityDays());
    }

    // Asked one after another, each silent container would add its whole reply limit to the list.
    [Fact]
    public async Task ListRouteAsksEveryContainerBeforeOneAnswersAndKeepsTheirOrderAsync()
    {
        (_, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessions = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database, sessions, Config(PersistenceMode.FullPersistence, steamEnabled: true));
        using var daemon = new TestSteamDaemon(deps, new RecordingContainerGateway());
        var asked = new List<TaskCompletionSource<DaemonStatus?>>();
        for (int number = 0; number < 5; number++)
        {
            InjectedPersistentSession(daemon, new FakeReconnectDaemonClient
            {
                StatusHandler = _ =>
                {
                    var answer = new TaskCompletionSource<DaemonStatus?>();
                    asked.Add(answer);
                    return answer.Task;
                }
            });
        }
        string[] expected = [.. daemon.GetAllSessions().Select(session => session.Id)];
        var controller = new PersistentPrefillController(new SingleDaemonServiceProvider(daemon), deps.StateService,
            deps.CacheService, NullLogger<PersistentPrefillController>.Instance);

        Task<ActionResult<List<PersistentPrefillSessionDto>>> list = controller.ListAsync(CancellationToken.None);

        Assert.Equal(5, asked.Count);
        // The last one asked answers first; two of the silent ones end with no status and two with a failed read.
        asked[4].SetResult(null);
        asked[3].SetException(new TimeoutException("no reply"));
        asked[2].SetResult(new DaemonStatus { Status = "logged-in" });
        asked[1].SetResult(null);
        asked[0].SetException(new TimeoutException("no reply"));
        List<PersistentPrefillSessionDto> rows =
            Assert.IsType<List<PersistentPrefillSessionDto>>(Assert.IsType<OkObjectResult>((await list).Result).Value);
        Assert.Equal(expected, rows.Select(row => row.SessionId));
        Assert.Equal([true, true, false, true, true], rows.Select(row => row.AuthUnknown));
        Assert.Equal([false, false, true, false, false], rows.Select(row => row.IsAuthenticated));
    }
}
