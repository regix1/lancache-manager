using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>
    /// A Steam game removal waits on a card while a Steam prefill run runs. A Stop of that run's session whose run end
    /// the database refuses raises no run-end wake-up, so the stop itself must let the removal start once the session
    /// has left the list. The removal runs on RemovalRepairHarness (GamesControllerGameRemovalWaitlistTests.cs) with
    /// the app's conflict check and wait-queue; the interceptor is the one of
    /// PrefillContainerOrchestrationTests.StopWithAFailedRunSave.cs.
    /// </summary>
    [Fact]
    public async Task AGameRemovalParkedBehindARunStartsWhenAStopFailsToSaveTheRunEnd()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-removal-after-failed-run-end-" + Guid.NewGuid().ToString("N"));
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.GameRemoval);
        harness.Rust.BetaSucceeds = true;
        harness.ReleaseRust();

        var refusal = new FirstRunEndRefused();
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_orchestration_{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(refusal)
            .Options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true),
                notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>(),
                operationTracker: harness.Tracker),
            gateway);
        var session = InjectedPersistentSession(daemon, new FakeReconnectDaemonClient());
        session.ContainerId = "container-a";
        gateway.AddContainer(new FakeContainer { Id = session.ContainerId, Name = SteamPersistentContainerName, Running = true });
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, session.ContainerId, SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var run = new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = session.Id,
            DaemonInstanceId = "instance",
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot
            {
                OperationId = runId.ToString(),
                DaemonInstanceId = "instance",
                StartedAt = now,
                UpdatedAt = now,
                State = "running"
            }
        };
        await sessionService.CreateRunAsync(run, "manual", CancellationToken.None);
        session.Runs[runId] = run;

        var checker = new OperationConflictChecker(harness.Tracker, harness.Owner, NullLogger<OperationConflictChecker>.Instance);
        var queue = new OperationWaitlistService(harness.Tracker, checker, NullLogger<OperationWaitlistService>.Instance);
        var controller = harness.CreateGamesController(queue, checker, daemon);
        var answer = await controller.RemoveGameFromCacheAsync(570, CancellationToken.None, CacheRemovalScope.CacheFiles);
        var removalId = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(answer).Value) switch
        {
            { Status: OperationStartStatus.Waiting, OperationId: var waiting } => waiting,
            var other => throw new Xunit.Sdk.XunitException(
                $"the game removal answered {other.Status} while the prefill run ran, so this case proves nothing")
        };

        refusal.Armed = true;
        await Record.ExceptionAsync(() => daemon.StopPersistentSessionAsync(session.Id, "admin").WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(runId, refusal.RefusedRunId);

        OperationInfo? removal = null;
        for (var attempt = 0; attempt < 400; attempt++)
        {
            removal = harness.Tracker.GetOperation(removalId, followHandoff: true);
            if (removal?.Status.IsTerminal() == true) break;
            await Task.Delay(25);
        }
        Assert.NotNull(removal);
        Assert.True(removal.Status == OperationStatus.Completed && harness.Rust.Runs > 0,
            $"the game removal parked behind the run ended {removal.Status} (remover runs {harness.Rust.Runs}) "
            + "after a Stop whose run end failed to save, instead of running");
    }
}
