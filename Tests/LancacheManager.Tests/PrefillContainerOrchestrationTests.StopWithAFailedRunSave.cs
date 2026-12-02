using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>
    /// A Stop of a session with two running runs, where the database refuses the end of whichever run the stop
    /// ends first, still ends the other run, so whatever waits on that run (a scheduled run's watch) finishes.
    /// </summary>
    [Fact]
    public async Task AStopWhoseFirstRunEndFailsToSaveStillEndsTheOtherRun()
    {
        var refusal = new FirstRunEndRefused();
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_orchestration_{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(refusal)
            .Options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true),
                notifications: notifications),
            gateway);
        var session = InjectedPersistentSession(daemon, new FakeReconnectDaemonClient());
        session.ContainerId = "container-a";
        gateway.AddContainer(new FakeContainer { Id = session.ContainerId, Name = SteamPersistentContainerName, Running = true });
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, session.ContainerId, SteamPersistentContainerName, session.ExpiresAt, DateTime.UtcNow);
        var runs = new List<DaemonRun>();
        foreach (var appId in new[] { "10", "20" })
        {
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
            await sessionService.SaveRunAsync(run, run.Snapshot with { Sequence = 1, UpdatedAt = now },
                [new DaemonRunItem { AppId = appId, Sequence = 1, State = "downloading" }], false, CancellationToken.None);
            runs.Add(run);
        }
        refusal.Armed = true;

        await Assert.ThrowsAnyAsync<Exception>(() => daemon.StopPersistentSessionAsync(session.Id, "admin"));

        var refused = Assert.IsType<Guid>(refusal.RefusedRunId);
        var other = Assert.Single(runs, run => run.PrefillRunId != refused);
        Assert.True(other.Completion.Task.IsCompleted,
            "the run whose end the database would have saved was never ended, so its waiters never finish");
        Assert.Equal("canceled", other.Snapshot.State);
    }

    /// <summary>
    /// Refuses the first save that ends a prefill run once armed, as a dropped database connection does, and
    /// remembers which run it refused.
    /// </summary>
    private sealed class FirstRunEndRefused : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public Guid? RefusedRunId { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData saving,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && RefusedRunId is null && saving.Context is { } context)
            {
                var ending = context.ChangeTracker.Entries<PrefillRun>()
                    .FirstOrDefault(entry => entry.State == EntityState.Modified && entry.Entity.CompletedAtUtc.HasValue);
                if (ending is not null)
                {
                    RefusedRunId = ending.Entity.Id;
                    throw new TimeoutException("simulated database timeout");
                }
            }
            return base.SavingChangesAsync(saving, result, cancellationToken);
        }
    }
}
