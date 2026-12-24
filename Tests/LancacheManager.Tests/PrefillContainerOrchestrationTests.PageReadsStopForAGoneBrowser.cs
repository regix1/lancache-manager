using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A page read that takes the request token hands it to the work it waits on, so a browser that has gone away stops
/// the read instead of leaving it to run to its end. Each read is asked by a request whose browser had already gone,
/// with the token bound the way ASP.NET binds it, and must end in OperationCanceledException.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task EveryPageReadThatTakesTheRequestTokenStopsWhenTheBrowserHasGoneAwayAsync()
    {
        using CancellationTokenSource gone = new();
        await gone.CancelAsync();
        // An account on the caller is what makes the session reads ask the database who owns the installation.
        UserSession caller = new() { Id = Guid.NewGuid(), SessionType = SessionType.Admin, AccountId = Guid.NewGuid() };
        List<string> wrong = new();
        int asked = 0;

        async Task AskAsync(ControllerBase controller, string action, Dictionary<string, object?> values)
        {
            asked++;
            Exception? ended = await Record.ExceptionAsync(
                () => ClientGroupWriteAfterDisconnectTests.AskAsync(controller, action, values, gone.Token));
            if (ended is not OperationCanceledException)
            {
                string outcome = ended is null ? "answered" : $"failed with {ended.GetType().Name}";
                wrong.Add($"{controller.GetType().Name}.{action} {outcome}");
            }
        }

        // Steam never answers the key test, so the request is held until its own token ends it: the request token when
        // it reaches the request, or else the client's 10 s limit, after which the key test fails with errors.http.hostUnreachable.
        using HeldHandler steamWebApi = new();
        SteamApiKeysController keys = new(
            new SteamWebApiService(NullLogger<SteamWebApiService>.Instance, new SingleHandlerHttpClients(steamWebApi), null!),
            null!,
            NullLogger<SteamApiKeysController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        await AskAsync(keys, nameof(SteamApiKeysController.TestKeyAsync), new Dictionary<string, object?>
        {
            ["request"] = new TestApiKeyRequest { ApiKey = "key" }
        });

        await using (ForceStoppedCrawlHost host = await ForceStoppedCrawlHost.CreateAsync())
        {
            ServiceProvider container = (ServiceProvider)CacheScanGateHarness.GetField(host, "_container")!;
            DepotsController depots = new(
                host.Service,
                (PicsDataService)CacheScanGateHarness.GetField(host.Service, "_picsDataService")!,
                (StateService)CacheScanGateHarness.GetField(host.Service, "_stateService")!,
                NullLogger<DepotsController>.Instance,
                container.GetRequiredService<IOperationConflictChecker>(),
                container.GetRequiredService<IOperationWaitlist>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            await AskAsync(depots, nameof(DepotsController.GetDepotStatusAsync), new Dictionary<string, object?>());
        }

        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserPreferencesController preferences = MainAdminSessionProtectionTests.NewPreferencesController(database, caller);
        await AskAsync(preferences, nameof(UserPreferencesController.GetForSessionAsync), new Dictionary<string, object?>
        {
            ["sessionId"] = Guid.NewGuid()
        });

        (_, IDbContextFactory<AppDbContext> daemonDatabase) = NewDatabase();
        DaemonDeps deps = MakeDeps(
            daemonDatabase,
            new PrefillSessionService(daemonDatabase, NullLogger<PrefillSessionService>.Instance),
            Config(PersistenceMode.FullPersistence, true));
        RecordingContainerGateway steamGateway = new();
        using TestSteamDaemon steam = new(deps, steamGateway);
        using TestEpicDaemon epic = new(deps, new RecordingContainerGateway());
        using TestXboxDaemon xbox = new(deps, new RecordingContainerGateway());
        using TestBattleNetDaemon battleNet = new(deps, new RecordingContainerGateway());
        using TestRiotDaemon riot = new(deps, new RecordingContainerGateway());
        // The active list asks the database about each live session, so one must be running.
        DaemonSession live = AddGuest(steam, steamGateway, Guid.NewGuid());
        PrefillAdminController prefill = new(
            new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance),
            steam, epic, battleNet, riot, xbox, deps.CacheService, deps.Notifications,
            NullLogger<PrefillAdminController>.Instance);
        DefaultHttpContext http = new() { RequestServices = new DaemonLookup { Daemons = { steam, epic, xbox, battleNet, riot } } };
        http.Items["Session"] = caller;
        prefill.ControllerContext = new ControllerContext { HttpContext = http };
        await AskAsync(prefill, nameof(PrefillAdminController.GetSessionsAsync), new Dictionary<string, object?>());
        await AskAsync(prefill, nameof(PrefillAdminController.GetActiveSessionsAsync), new Dictionary<string, object?>());
        await AskAsync(prefill, nameof(PrefillAdminController.GetSessionHistoryAsync), new Dictionary<string, object?>
        {
            ["sessionId"] = live.Id
        });
        await AskAsync(prefill, nameof(PrefillAdminController.GetBansAsync), new Dictionary<string, object?>());

        Assert.True(asked > 0, "no page read was asked");
        Assert.True(wrong.Count == 0,
            "page reads asked by a browser that had already gone away ran on instead of stopping: " + string.Join("; ", wrong));
    }
}
