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
    /// A person's Stop of a persistent session is recorded even when the container removal fails, so a restart does
    /// not bring the container back and the next Start does not keep the stored login. It is recorded too when the
    /// database also refuses the end of the session's running prefill.
    /// </summary>
    [Fact]
    public async Task AStopWhoseRemovalAndRunEndBothFailIsStillRecorded()
    {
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
        gateway.FailNextRemoveContainer(new IOException("simulated remove failure"));
        refusal.Armed = true;

        Assert.NotNull(await Record.ExceptionAsync(() => daemon.StopPersistentSessionAsync(session.Id, "admin")));

        Assert.Equal(runId, refusal.RefusedRunId);
        Assert.True(gateway.ContainsContainer(session.ContainerId), "the removal did not fail, so the test proves nothing");
        var stored = (await sessionService.GetSessionAsync(session.Id))!.Status;
        Assert.True(stored == PrefillSessionStatus.Terminated,
            $"the person's Stop was not recorded: the stored session reads {stored}, so a restart brings the container back");
    }
}
