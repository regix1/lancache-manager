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
    /// A Stop of a persistent session whose run end the database refused keeps the session for a second Stop. Once
    /// the database is back, that second Stop ends the run as canceled and the session leaves every list. The
    /// interceptor is the one of PrefillContainerOrchestrationTests.StopWithAFailedRunSave.cs.
    /// </summary>
    [Fact]
    public async Task ARetriedStopEndsTheRunWhoseEndFailedToSave()
    {
        var refusal = new FirstRunEndRefused();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_orchestration_{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(refusal)
            .Options;
        var database = new TestDbContextFactory(options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.FullPersistence, steamEnabled: true),
                notifications: DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>()),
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
        await sessionService.SaveRunAsync(run, run.Snapshot with { Sequence = 1, UpdatedAt = now },
            [new DaemonRunItem { AppId = "10", Sequence = 1, State = "downloading" }], false, CancellationToken.None);
        refusal.Armed = true;

        await Record.ExceptionAsync(() => daemon.StopPersistentSessionAsync(session.Id, "admin").WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(runId, refusal.RefusedRunId);
        refusal.Armed = false;

        await daemon.StopPersistentSessionAsync(session.Id, "admin").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(run.Completion.Task.IsCompleted,
            "the retried Stop did not end the run whose end failed to save, so its waiters never finish");
        Assert.Equal("canceled", run.Snapshot.State);
        var row = await GetRunRowAsync(options, runId);
        Assert.Equal("canceled", row.State);
        Assert.NotNull(row.CompletedAtUtc);
        Assert.Null(daemon.GetSession(session.Id));
        Assert.Null(daemon.GetFailedTeardownSession(session.Id));
        Assert.DoesNotContain(daemon.GetAllSessions(includeTerminating: true), listed => listed.Id == session.Id);
        Assert.Equal(PrefillSessionStatus.Terminated, (await sessionService.GetSessionAsync(session.Id))!.Status);
    }
}
