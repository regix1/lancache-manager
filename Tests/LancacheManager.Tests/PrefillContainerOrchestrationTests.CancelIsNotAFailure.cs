using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // The host stops while the startup sweep removes orphaned containers. That stop is not a failed cleanup: no
    // warning or error carries the cancel, and the sweep stops instead of working through the rest.
    [Fact]
    public async Task AHostStopDuringTheOrphanSweepIsNotLoggedAsAFailedCleanupAsync()
    {
        (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        foreach (string id in new[] { "0rphan0000000001", "0rphan0000000002" })
        {
            gateway.AddContainer(new FakeContainer
            {
                Id = id,
                Name = $"steam-daemon-{id}",
                Running = false,
                Labels = { ["lancache.prefill.install"] = TestInstallId }
            });
        }

        using var hostStop = new CancellationTokenSource();
        // Docker answers a call whose caller has stopped with the caller's cancel.
        gateway.FailNextRemoveContainer(new OperationCanceledException(hostStop.Token));
        // The shared logger, not this class's own: the cancel is read from each entry's exception.
        var logger = new global::LancacheManager.Tests.CapturingLogger<SteamDaemonService>();
        // The sweep's first warning names the orphaned containers it found; the host stops at that moment.
        logger.OnLogged = entry =>
        {
            if (entry.Level == LogLevel.Warning)
            {
                hostStop.Cancel();
            }
        };
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway, logger: logger);

        await daemon.StartAsync(hostStop.Token).WaitAsync(TestTimeout);

        Assert.True(gateway.CountOf("Remove:") > 0, "the startup never reached the orphan sweep's removals");
        LogEntry[] cancelsLoggedAsFailures = logger.Entries
            .Where(entry => entry.Level >= LogLevel.Warning && entry.Exception is OperationCanceledException)
            .ToArray();
        Assert.True(
            cancelsLoggedAsFailures.Length == 0,
            "a host stop during the startup orphan sweep was logged as a failure: "
            + string.Join(" | ", cancelsLoggedAsFailures.Select(entry => $"{entry.Level}: {entry.Message}")));
    }

    // Canceling the Xbox catalog run, before the session step or while it works through the signed-in sessions,
    // ends the step with the run's cancel instead of counting each remaining session as a failed one.
    [Fact]
    public async Task CancelingTheXboxCatalogRunIsNotCountedAsFailedSessionsAsync()
    {
        var problems = new List<string>();
        foreach (bool canceledBeforeTheStep in new[] { true, false })
        {
            (DbContextOptions<AppDbContext> _, IDbContextFactory<AppDbContext> database) = NewDatabase();
            var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
            DaemonDeps deps = MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: false));
            using var run = new CancellationTokenSource();
            var logger = new global::LancacheManager.Tests.CapturingLogger<XboxPrefillDaemonService>();
            // A session that could not give its catalog is logged as a warning; the run is canceled at that moment.
            logger.OnLogged = entry =>
            {
                if (entry.Level == LogLevel.Warning)
                {
                    run.Cancel();
                }
            };
            using var daemon = new XboxPrefillDaemonService(
                logger, deps.Notifications, deps.Configuration, deps.PathResolver, deps.StateService, deps.SessionService,
                deps.CacheService, null!, deps.NetworkOptions, deps.Locator,
                new SingleContainerGatewayFactory(new RecordingContainerGateway()), cacheStatusClock: deps.CacheStatusClock);
            for (int index = 0; index < 2; index++)
            {
                var session = new DaemonSession
                {
                    Id = Guid.NewGuid().ToString("N")[..16],
                    UserId = Guid.NewGuid(),
                    Status = DaemonSessionStatus.Active,
                    AuthState = DaemonAuthState.Authenticated,
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(1),
                    // The socket's folder is gone, so a command fails at once unless the run's cancel ends it first.
                    Client = new SocketDaemonClient(Path.Combine(NewTempRoot(), "gone", "daemon.sock"))
                    {
                        SignInLostStageKey = "errors.prefill.loginRequired"
                    }
                };
                SessionsOf(daemon)[session.Id] = session;
            }

            if (canceledBeforeTheStep)
            {
                run.Cancel();
            }

            WorkCount? counted = null;
            Exception? ended = await Record.ExceptionAsync(
                async () => counted = await daemon.RefreshCatalogFromActiveSessionsAsync(run.Token).WaitAsync(TestTimeout));
            if (ended is not OperationCanceledException)
            {
                problems.Add(
                    $"canceling the catalog run {(canceledBeforeTheStep ? "before the session step" : "after the first session")}"
                    + $" ended the step with {ended?.GetType().Name ?? $"{counted?.Failed} failed session(s)"} instead of"
                    + " the run's cancel, so each remaining signed-in session is logged and counted as a failed catalog");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
