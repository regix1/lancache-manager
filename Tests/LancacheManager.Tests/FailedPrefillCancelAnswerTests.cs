using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A prefill cancel the daemon fails to carry out answers the same way from every cancel route: the
/// daemon request failure (503 with the daemon message) the persistent route already gives when its
/// session lists no run, never the generic 500.
/// </summary>
public sealed class FailedPrefillCancelAnswerTests
{
    [Fact]
    public async Task EveryCancelRouteAnswersAFailedDaemonCancelAsADaemonRequestFailureAsync()
    {
        var routes = new List<(string Route, bool Persistent, Func<RunFixture, DaemonRun, Task> Cancel)>
        {
            ("persistent cancel naming the run", true, (fixture, run) => PersistentController(fixture).CancelPrefillAsync(
                new PersistentServiceRequest { Service = PrefillPlatform.Steam, RunId = run.PrefillRunId },
                CancellationToken.None)),
            ("persistent cancel naming no run", true, (fixture, _) => PersistentController(fixture).CancelPrefillAsync(
                new PersistentServiceRequest { Service = PrefillPlatform.Steam },
                CancellationToken.None)),
            ("session run cancel", false, (fixture, run) => SessionController(fixture).CancelPrefillRunAsync(
                fixture.Session.Id, run.PrefillRunId, CancellationToken.None))
        };
        Assert.NotEmpty(routes);

        var wrong = new List<string>();
        foreach (var (route, persistent, cancel) in routes)
        {
            await using var fixture = await RunFixture.CreateAsync(persistent: persistent);
            var client = PrefillRunTests.Script(fixture);
            var run = await fixture.StartAsync("10");
            // The daemon's answer to the cancel cannot be read.
            var unreadable = new TaskCompletionSource();
            unreadable.SetException(new InvalidOperationException("The daemon's cancel answer could not be read"));
            client.CancelHold = unreadable;

            var thrown = await Record.ExceptionAsync(() => cancel(fixture, run));

            if (thrown is not DaemonCommandException)
                wrong.Add($"{route}: answered {thrown?.GetType().Name ?? "success"}");
        }

        Assert.True(wrong.Count == 0,
            "A failed prefill cancel reaches the person as a generic 500 instead of the daemon request failure: "
            + string.Join("; ", wrong));
    }

    private static PersistentPrefillController PersistentController(RunFixture fixture) => new(
        new ServiceCollection().AddSingleton(fixture.Daemon).BuildServiceProvider(),
        (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>(),
        new PrefillCacheService(new TestDbContextFactory(fixture.Options), NullLogger<PrefillCacheService>.Instance),
        NullLogger<PersistentPrefillController>.Instance);

    private static SteamDaemonController SessionController(RunFixture fixture)
    {
        var controller = new SteamDaemonController(fixture.Daemon,
            NullLogger<SteamDaemonController>.Instance, stateService: null!, userPreferencesService: null!);
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Items["Session"] = new UserSession { Id = fixture.Session.UserId, SessionType = SessionType.Admin };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }
}
