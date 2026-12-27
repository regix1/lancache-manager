using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static List<DaemonSessionDto> UpdatedSessions(RecordingNotificationProxy recorder, string? sessionId = null)
        => recorder.Invocations.ToArray()
            .Where(call => call.Method == nameof(ISignalRNotificationService.NotifySessionAsync)
                && call.Args.Length >= 2
                && Equals(call.Args[0], SignalREvents.DaemonSessionUpdated)
                && call.Args[1] is DaemonSessionDto update
                && (sessionId is null || update.Id == sessionId))
            .Select(call => (DaemonSessionDto)call.Args[1]!)
            .ToList();

    private static DaemonStatus Protocol1Status(string instanceId) => new()
    {
        Status = "logged-in",
        ProtocolVersion = 1,
        DaemonInstanceId = instanceId,
        Features = []
    };

    private static TcpDaemonClient DisconnectedDaemonClient() => new("127.0.0.1", 1, null, NullLogger.Instance)
    {
        SignInLostStageKey = "errors.prefill.steamSessionLost"
    };

    private class ThrowingSessionUpdateProxy : DispatchProxy
    {
        public string? FailSessionId { get; set; }
        public List<DaemonSessionDto> SentUpdates { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == nameof(ISignalRNotificationService.NotifySessionAsync)
                && args is { Length: >= 2 }
                && Equals(args[0], SignalREvents.DaemonSessionUpdated)
                && args[1] is DaemonSessionDto update)
            {
                if (update.Id == FailSessionId)
                    return Task.FromException(new InvalidOperationException("Simulated broadcast failure"));
                SentUpdates.Add(update);
            }
            if (targetMethod.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (targetMethod.ReturnType.IsValueType) return Activator.CreateInstance(targetMethod.ReturnType);
            return null;
        }
    }

    [Fact]
    public void Health_SilentFor_ReturnsNullWhenZeroAndElapsedOtherwise()
    {
        var now = DateTime.UtcNow;
        var run = new DaemonRun
        {
            PrefillRunId = Guid.NewGuid(),
            SessionId = "s-silent",
            DaemonInstanceId = "d-1",
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot { OperationId = Guid.NewGuid().ToString(), DaemonInstanceId = "d-1" },
            LastProgressTicksUtc = 0
        };

        Assert.Null(run.SilentFor(now));

        run.LastProgressTicksUtc = now.AddSeconds(-45).Ticks;
        Assert.Equal(TimeSpan.FromSeconds(45), run.SilentFor(now));
    }

    [Fact]
    public void Health_FromSession_ErrorNotStoppingIsFailed_AndSerializesHealthAsJsonString()
    {
        var session = new DaemonSession
        {
            Id = "s-err",
            Status = DaemonSessionStatus.Failed,
            IsStopping = false,
            Platform = "Steam"
        };

        var snapshot = DaemonSessionDto.FromSession(session);
        Assert.Equal(DaemonSessionHealth.Failed, snapshot.Health);

        var json = JsonSerializer.SerializeToElement(snapshot, WebJson);
        Assert.Equal("Failed", json.GetProperty("health").GetString());
    }

    [Fact]
    public void Health_FromSession_ErrorWhileStoppingIsNotFailed()
    {
        var session = new DaemonSession
        {
            Id = "s-stopping",
            Status = DaemonSessionStatus.Failed,
            IsStopping = true,
            Platform = "Steam"
        };

        var snapshot = DaemonSessionDto.FromSession(session);
        Assert.Equal("Canceled", snapshot.Status);
        Assert.Equal(DaemonSessionHealth.Running, snapshot.Health);
    }

    [Fact]
    public async Task Health_NonConcurrentSocketDropWithNoRuns_PushesFailedWithoutSweep()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        fixture.Recorder.Invocations.Clear();

        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "OnDisconnectedAsync", fixture.Session, fixture.Session.Client);

        var updates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        var last = Assert.Single(updates);
        Assert.Equal(DaemonSessionHealth.Failed, last.Health);
        var json = JsonSerializer.SerializeToElement(last, WebJson);
        Assert.Equal("Failed", json.GetProperty("health").GetString());
    }

    [Fact]
    public async Task Health_IdlePersistentSteamSignOut_PushesNeedsSignInWithoutSweep()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        fixture.Session.Platform = "Steam";
        fixture.Session.AuthState = DaemonAuthState.Authenticated;
        fixture.Recorder.Invocations.Clear();

        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ApplyStatusAsync",
            fixture.Session,
            new DaemonStatus { Status = "not-logged-in" },
            fixture.Session.SignOutCount);

        var updates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.NotEmpty(updates);
        Assert.Equal(DaemonSessionHealth.NeedsSignIn, updates[^1].Health);
    }

    [Fact]
    public async Task Health_FromSession_FinishedFailedRunAlone_GivesRunning()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        fixture.Client.Set(run, "failed", 0, "failed");
        await fixture.RefreshAsync();

        Assert.Equal(PrefillState.Failed, run.PrefillState);
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Theory]
    [InlineData("Steam", DaemonSessionHealth.NeedsSignIn)]
    [InlineData("Epic", DaemonSessionHealth.NeedsSignIn)]
    [InlineData("Xbox", DaemonSessionHealth.NeedsSignIn)]
    [InlineData("battlenet", DaemonSessionHealth.Running)]
    [InlineData("riot", DaemonSessionHealth.Running)]
    public void Health_FromSession_PersistentNotAuthenticated_NeedsSignInOnlyForLoginPlatforms(
        string platform, DaemonSessionHealth expected)
    {
        var session = new DaemonSession
        {
            Id = $"s-{platform}",
            IsPersistent = true,
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.NotAuthenticated,
            Platform = platform
        };

        Assert.Equal(expected, DaemonSessionDto.FromSession(session).Health);
    }

    [Fact]
    public void Health_FromSession_NeedsRelogin_GivesNeedsSignIn()
    {
        var session = new DaemonSession
        {
            Id = "s-relogin",
            IsPersistent = true,
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.Authenticated,
            NeedsRelogin = true,
            Platform = "Steam"
        };

        Assert.Equal(DaemonSessionHealth.NeedsSignIn, DaemonSessionDto.FromSession(session).Health);
    }

    [Fact]
    public async Task Health_Protocol2_Recovering30sReadsStalled_AndClearingRecoveringClearsOnNextSend()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var start = DateTime.UtcNow;
        fixture.Session.Recovering = true;
        fixture.Session.NextRecoveryAtUtc = start.AddHours(1);
        fixture.Recorder.Invocations.Clear();

        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, start));
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);

        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, start.AddSeconds(29)));
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);

        await fixture.Daemon.ProcessSessionExpiryAsync(start.AddSeconds(30)).WaitAsync(TimeSpan.FromSeconds(10));
        var stalledUpdates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.Single(stalledUpdates);
        Assert.Equal(DaemonSessionHealth.Stalled, stalledUpdates[0].Health);

        fixture.Session.Recovering = false;
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "SendRecoveryUpdateAsync", fixture.Session, start.AddSeconds(31));
        var allUpdates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.Equal(2, allUpdates.Count);
        Assert.Equal(DaemonSessionHealth.Running, allUpdates[^1].Health);
    }

    [Fact]
    public async Task Health_Protocol1_ConnectedWithActiveProgress_NeverReadsStalledThoughRecovering()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        fixture.Session.Recovering = true;
        var now = DateTime.UtcNow;
        run.LastProgressTicksUtc = now.AddSeconds(-10).Ticks;

        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, now));
        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, now.AddSeconds(45)));
        Assert.Null(fixture.Session.RecoveringSinceUtc);
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Fact]
    public async Task Health_Protocol1_Disconnected_ReadsStalled30sAfterFirstDisconnectedRefresh_NotSooner()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        fixture.Session.Recovering = true;
        var startedAt = DateTime.UtcNow.AddMinutes(-5);
        run.Snapshot = run.Snapshot with { StartedAt = startedAt };
        run.Recovering = true;
        run.LastProgressTicksUtc = DateTime.UtcNow.AddSeconds(-5).Ticks;

        var disconnected = DisconnectedDaemonClient();
        fixture.Session.Client = disconnected;
        var firstSeenDrop = DateTime.UtcNow;

        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, firstSeenDrop));
        Assert.Equal(firstSeenDrop, fixture.Session.RecoveringSinceUtc);
        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, firstSeenDrop.AddSeconds(29)));
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);

        Assert.True(fixture.Daemon.RefreshStalled(fixture.Session, firstSeenDrop.AddSeconds(30)));
        Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Fact]
    public async Task Health_Protocol1_ReconnectClearsStampAtCallPointB_SecondDropStartsNew30s()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        var connectedClient = fixture.Session.Client;
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        fixture.Session.Recovering = true;
        run.LastProgressTicksUtc = DateTime.UtcNow.Ticks;

        var firstDrop = DateTime.UtcNow;
        fixture.Session.Client = DisconnectedDaemonClient();
        fixture.Daemon.RefreshStalled(fixture.Session, firstDrop);
        Assert.Equal(firstDrop, fixture.Session.RecoveringSinceUtc);

        // Client reconnects; protocol-1 recovery pass hits call point (b) and clears the stamp.
        fixture.Session.Client = connectedClient;
        fixture.Client.Status = Protocol1Status(fixture.Client.InstanceId);
        await fixture.RefreshAsync();
        Assert.Null(fixture.Session.RecoveringSinceUtc);
        Assert.False(fixture.Session.Stalled);

        // A second drop starts a fresh 30 s countdown from the second drop.
        var secondDrop = firstDrop.AddSeconds(25);
        fixture.Session.Client = DisconnectedDaemonClient();
        fixture.Daemon.RefreshStalled(fixture.Session, secondDrop);
        Assert.Equal(secondDrop, fixture.Session.RecoveringSinceUtc);
        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, firstDrop.AddSeconds(35)));
        Assert.True(fixture.Daemon.RefreshStalled(fixture.Session, secondDrop.AddSeconds(30)));
    }

    [Fact]
    public async Task Health_Protocol1_ConnectedRecoveringSilentRun_ClearsOnProgressSnapshot_AndOnFinishRun()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        fixture.Session.Recovering = true;
        fixture.Session.NextRecoveryAtUtc = DateTime.UtcNow.AddHours(1);
        run.LastProgressTicksUtc = DateTime.UtcNow.AddSeconds(-100).Ticks;

        // Sweep call point (e) marks it Stalled.
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Session.Stalled);

        // Next progress snapshot (call point c) clears Stalled and pushes Running.
        fixture.Recorder.Invocations.Clear();
        fixture.Client.Set(run, "downloading", 1024, "downloading");
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ReconcileRunAsync",
            fixture.Session, run, CancellationToken.None, null, null);
        Assert.False(fixture.Session.Stalled);
        var snapshotUpdates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.Single(snapshotUpdates);
        Assert.All(snapshotUpdates, update => Assert.Equal(DaemonSessionHealth.Running, update.Health));

        // Make silent again and verify FinishRunAsync (call point d) clears Stalled before its session update.
        run.LastProgressTicksUtc = DateTime.UtcNow.AddSeconds(-100).Ticks;
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Session.Stalled);

        fixture.Recorder.Invocations.Clear();
        fixture.Client.Set(run, "completed", 2048, "completed");
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ReconcileRunAsync",
            fixture.Session, run, CancellationToken.None, null, null);
        Assert.False(fixture.Session.Stalled);
        var finishUpdates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.NotEmpty(finishUpdates);
        Assert.Equal(DaemonSessionHealth.Running, finishUpdates[^1].Health);
    }

    [Fact]
    public async Task Health_Protocol1_SilentActiveRun_ReadsStalledAfterOneSweep_NoProgressOrRecoverySend()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        // Default manual stall timeout is 180 s -> half is 90 s.
        run.LastProgressTicksUtc = now.AddSeconds(-95).Ticks;
        fixture.Recorder.Invocations.Clear();

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));

        var updates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        var pushed = Assert.Single(updates);
        Assert.Equal(DaemonSessionHealth.Stalled, pushed.Health);
    }

    [Fact]
    public async Task Health_SweepWithNoReadingChange_SendsNoSessionUpdate()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        run.LastProgressTicksUtc = now.AddSeconds(-10).Ticks;
        fixture.Recorder.Invocations.Clear();

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(UpdatedSessions(fixture.Recorder, fixture.Session.Id));
    }

    [Fact]
    public async Task Health_SweepSendFailure_DoesNotStopSweepForNextSession()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var failingRun = await fixture.StartAsync("10");

        var secondSession = new DaemonSession
        {
            Id = "s-second-healthy-send",
            UserId = fixture.Session.UserId,
            IsPersistent = false,
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.Authenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = fixture.Session.Client,
            Capabilities = RunClient.Capabilities(fixture.Client.InstanceId)
        };
        SessionsOf(fixture.Daemon)[secondSession.Id] = secondSession;
        var secondRun = new DaemonRun
        {
            PrefillRunId = Guid.NewGuid(),
            SessionId = secondSession.Id,
            DaemonInstanceId = fixture.Client.InstanceId,
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot { OperationId = Guid.NewGuid().ToString(), DaemonInstanceId = fixture.Client.InstanceId }
        };
        secondSession.Runs.TryAdd(secondRun.PrefillRunId, secondRun);

        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        secondSession.NextRecoveryAtUtc = now.AddHours(1);
        failingRun.LastProgressTicksUtc = now.AddSeconds(-100).Ticks;
        secondRun.LastProgressTicksUtc = now.AddSeconds(-100).Ticks;

        var throwingProxy = DispatchProxy.Create<ISignalRNotificationService, ThrowingSessionUpdateProxy>();
        var controller = (ThrowingSessionUpdateProxy)(object)throwingProxy;
        controller.FailSessionId = fixture.Session.Id;
        PrefillRunTests.SetField(fixture.Daemon, "_notifications", throwingProxy);

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(fixture.Session.Stalled);
        Assert.True(secondSession.Stalled);
        var delivered = Assert.Single(controller.SentUpdates, update => update.Id == secondSession.Id);
        Assert.Equal(DaemonSessionHealth.Stalled, delivered.Health);
    }

    [Fact]
    public async Task Health_RunFinish_ClearsStalledReadingBeforeSessionUpdate()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        run.LastProgressTicksUtc = now.AddSeconds(-100).Ticks;

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Session.Stalled);

        fixture.Recorder.Invocations.Clear();
        fixture.Client.Set(run, "completed", 4096, "completed");
        await fixture.RefreshAsync();

        Assert.False(fixture.Session.Stalled);
        var updates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.NotEmpty(updates);
        Assert.All(updates, update => Assert.Equal(DaemonSessionHealth.Running, update.Health));
    }

    [Fact]
    public async Task Health_Recovering35sThenSuccessfulPass_SendsRunningWithNoStalledBeforeIt()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        var now = DateTime.UtcNow;
        fixture.Session.Recovering = true;
        fixture.Session.RecoveringSinceUtc = now.AddSeconds(-35);
        run.Recovering = true;
        fixture.Client.Set(run, "downloading", 2048, "downloading");
        fixture.Recorder.Invocations.Clear();

        await fixture.RefreshAsync();

        var updates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.NotEmpty(updates);
        Assert.DoesNotContain(updates, update => update.Health == DaemonSessionHealth.Stalled);
        Assert.Equal(DaemonSessionHealth.Running, updates[^1].Health);
    }

    [Fact]
    public async Task Health_ProgressSnapshotWithoutStallChange_SendsOneSessionUpdate()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        run.LastProgressTicksUtc = DateTime.UtcNow.Ticks;
        fixture.Recorder.Invocations.Clear();

        fixture.Client.Set(run, "downloading", 512, "downloading");
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ReconcileRunAsync",
            fixture.Session, run, CancellationToken.None, null, null);

        var update = Assert.Single(UpdatedSessions(fixture.Recorder, fixture.Session.Id));
        Assert.Equal(DaemonSessionHealth.Running, update.Health);
    }

    [Fact]
    public async Task Health_UnansweredStallCancel_KeepsStalledUntilCancelDeadlineEndsIt()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        fixture.Client.CompleteCancellation = false;
        var baseTime = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = baseTime.AddHours(10);
        // Silent 200 s (> 180 s default manual stall timeout): watchdog cancels with CancelReason = "stalled".
        run.LastProgressTicksUtc = baseTime.AddSeconds(-200).Ticks;

        var firstSweep = await fixture.Daemon.ProcessSessionExpiryAsync(baseTime).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, firstSweep.StalledFailed);
        Assert.True(run.CancelRequested);
        Assert.Equal("stalled", run.CancelReason);
        Assert.True(fixture.Session.Stalled);

        // Next sweep before CancelDeadlineUtc keeps Stalled.
        await fixture.Daemon.ProcessSessionExpiryAsync(baseTime.AddSeconds(60)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Session.Stalled);
        Assert.Null(run.CompletedAtUtc);

        // Sweep past CancelDeadlineUtc finishes the run and clears Stalled.
        fixture.Recorder.Invocations.Clear();
        await fixture.Daemon.ProcessSessionExpiryAsync(run.CancelDeadlineUtc!.Value.AddSeconds(1))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(run.CompletedAtUtc);
        Assert.False(fixture.Session.Stalled);
        var endUpdates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.NotEmpty(endUpdates);
        Assert.Equal(DaemonSessionHealth.Running, endUpdates[^1].Health);
    }

    [Theory]
    [InlineData("stalled")]
    [InlineData("runtime-exceeded")]
    public async Task Health_ScheduledRunCanceledAsStalledOrRuntimeExceeded_KeepsStalledWhileSilentUntilEnded(string cancelReason)
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var config = Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true);
        typeof(PrefillDaemonServiceBase).GetField("_stateService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Daemon, OrchestrationStateService.New(config, 90));
        var run = await fixture.StartAsync("10", Guid.NewGuid());
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(10);
        // Silent past half of scheduled StallTimeout (default 30 min -> half is 15 min).
        var pastHalf = (config.StallTimeout / 2) + TimeSpan.FromMinutes(1);
        run.LastProgressTicksUtc = (now - pastHalf).Ticks;
        run.CancelRequested = true;
        run.CancelReason = cancelReason;
        run.CancelDeadlineUtc = now.AddMinutes(5);

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Session.Stalled);

        // Once the cancel deadline passes, the sweep finishes the run and clears Stalled.
        await fixture.Daemon.ProcessSessionExpiryAsync(run.CancelDeadlineUtc.Value.AddSeconds(1))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(run.CompletedAtUtc);
        Assert.False(fixture.Session.Stalled);
    }

    [Fact]
    public async Task Health_UserCanceledRun_DoesNotReadStalledWhileWindingDown()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        run.LastProgressTicksUtc = now.AddSeconds(-100).Ticks;
        run.CancelRequested = true;
        run.CancelReason = null;

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(fixture.Session.Stalled);
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Fact]
    public async Task Health_Protocol1_ConnectedRecoveringRunSilentPastHalfTimeout_ReadsStalledAndClearsOnNextProgress()
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        var run = await fixture.StartAsync("10");
        fixture.Session.Capabilities = Protocol1Status(fixture.Client.InstanceId);
        fixture.Session.Recovering = true;
        run.Recovering = true;
        var now = DateTime.UtcNow;
        fixture.Session.NextRecoveryAtUtc = now.AddHours(1);
        run.LastProgressTicksUtc = now.AddSeconds(-100).Ticks;

        await fixture.Daemon.ProcessSessionExpiryAsync(now).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Session.Stalled);

        fixture.Recorder.Invocations.Clear();
        fixture.Client.Set(run, "downloading", 4096, "downloading");
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ReconcileRunAsync",
            fixture.Session, run, CancellationToken.None, null, null);

        Assert.False(fixture.Session.Stalled);
        var updates = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.NotEmpty(updates);
        Assert.All(updates, update => Assert.Equal(DaemonSessionHealth.Running, update.Health));
    }

    [Fact]
    public async Task Health_Protocol1_SocketDropWithActiveRun_StampsAtDropAndShowsStalledAfter30s()
    {
        await using var fixture = await ReconnectingRunFixtureAsync();
        var clock = (CacheStatusClock)fixture.Daemon.CacheStatusClock;
        Assert.False(fixture.Daemon.RefreshStalled(fixture.Session, clock.GetUtcNow().UtcDateTime));
        Assert.Null(fixture.Session.RecoveringSinceUtc);

        // Socket drops while Recovering was already true; the drop stamps the reconnect clock immediately.
        using var disconnected = DisconnectedDaemonClient();
        fixture.Session.Client = disconnected;
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "OnDisconnectedAsync", fixture.Session, disconnected)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var droppedAt = clock.GetUtcNow().UtcDateTime;
        Assert.NotNull(fixture.Session.RecoveringSinceUtc);
        Assert.True(fixture.Session.RecoveringSinceUtc <= droppedAt);
        Assert.False(fixture.Session.Stalled);

        fixture.Session.NextRecoveryAtUtc = droppedAt.AddHours(1);
        await fixture.Daemon.ProcessSessionExpiryAsync(droppedAt.AddSeconds(29)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);

        await fixture.Daemon.ProcessSessionExpiryAsync(droppedAt.AddSeconds(30)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Fact]
    public async Task Health_ConcurrentInstanceChangeDuringHeldOperationRead_ShowsStalled30sAfterRecoveryStarted()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);

        var client = (ScriptedRunClient)(object)DispatchProxy.Create<IDaemonClient, ScriptedRunClient>();
        var newInstanceId = Guid.NewGuid().ToString();
        client.InstanceId = newInstanceId;
        var unknownRunId = Guid.NewGuid();
        var activeSnapshot = new DaemonRunSnapshot
        {
            OperationId = unknownRunId.ToString(),
            DaemonInstanceId = newInstanceId,
            Sequence = 1,
            StartedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            State = "downloading",
            SelectionResolved = true,
            TotalApps = 1
        };
        client.Pages[unknownRunId] = new DaemonOperationPage(
            activeSnapshot,
            new DaemonRunOptions { AppIds = ["10"] },
            true,
            1,
            [new DaemonRunItem { AppId = "10", Sequence = 1 }],
            null);
        var pageHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PageHold = pageHold;
        fixture.Session.Client = (IDaemonClient)(object)client;

        Task? recoverTask = null;
        try
        {
            recoverTask = fixture.Daemon.RefreshRunsAsync(fixture.Session.Id);

            // Wait until RecoverRunsAsync has passed the instance-change mark and entered GetOperationAsync.
            var waitUntil = DateTime.UtcNow.AddSeconds(5);
            while (fixture.Session.Capabilities?.DaemonInstanceId != newInstanceId && DateTime.UtcNow < waitUntil)
                await Task.Delay(10);
            Assert.Equal(newInstanceId, fixture.Session.Capabilities?.DaemonInstanceId);
            Assert.True(fixture.Session.Recovering);

            var reconnectingSince = clock.GetUtcNow().UtcDateTime;
            fixture.Session.NextRecoveryAtUtc = reconnectingSince.AddHours(1);

            await fixture.Daemon.ProcessSessionExpiryAsync(reconnectingSince.AddSeconds(30))
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);
        }
        finally
        {
            pageHold.TrySetCanceled();
            if (recoverTask is not null)
            {
                try { await recoverTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
            }
        }
    }

    [Fact]
    public async Task Health_StartupReconnectWithRetainedRunAndMissingSocket_ShowsStalled30sAfterReadopt()
    {
        var (_, db) = NewDatabase();
        var sessionService = new PrefillSessionService(db, NullLogger<PrefillSessionService>.Instance);
        var sessionId = await SeedActivePersistentRowAsync(sessionService, expiresAt: DateTime.UtcNow.AddDays(30));
        await SeedOpenRunAsync(sessionService, sessionId);

        var gateway = new RecordingContainerGateway();
        gateway.AddContainer(RunningPersistentContainer(sessionId));
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var missingSocketPath = Path.Combine(NewTempRoot(), "gone-dir", "daemon.sock");
        var deps = MakeDeps(db, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), cacheStatusClock: clock);
        using var daemon = new TestSteamDaemon(deps, gateway,
            clientFactory: () => new SocketDaemonClient(missingSocketPath, null, NullLogger.Instance)
            {
                SignInLostStageKey = "errors.prefill.steamSessionLost"
            });
        PrefillRunTests.UseStallTimeout(daemon, 3600);

        await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var reconnectingSince = clock.GetUtcNow().UtcDateTime;
        var session = SessionsOf(daemon).Values.Single(s => s.Id == sessionId);
        Assert.True(session.Recovering);
        session.NextRecoveryAtUtc = reconnectingSince.AddHours(1);

        await daemon.ProcessSessionExpiryAsync(reconnectingSince.AddSeconds(30)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(session).Health);
    }

    [Fact]
    public async Task Health_Protocol1_RegisteredSessionAuthenticatedReconnect_ClearsStalledAndStartsNewThirtySecondsAsync()
    {
        var bound = TimeSpan.FromSeconds(10);
        var (_, db) = NewDatabase();
        var sessionService = new PrefillSessionService(db, NullLogger<PrefillSessionService>.Instance);
        var sessionId = await SeedActivePersistentRowAsync(sessionService, expiresAt: DateTime.UtcNow.AddDays(30));
        await SeedOpenRunAsync(sessionService, sessionId);

        var gateway = new RecordingContainerGateway();
        gateway.AddContainer(RunningPersistentContainer(sessionId));
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        using var endpoint = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(true);
        var deps = MakeDeps(db, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), cacheStatusClock: clock);
        using var daemon = new TestSteamDaemon(deps, gateway,
            clientFactory: () => endpoint.CreateClient(sharedSecret: "proto1-secret"));
        PrefillRunTests.UseStallTimeout(daemon, 3600);

        var protocol1Reply = Protocol1StatusReply("d-proto1");

        using var stop = new CancellationTokenSource();
        var startTask = daemon.StartAsync(CancellationToken.None);

        // Connection 1: authenticate and answer initial status with protocol 1.
        using var conn1 = await endpoint.AcceptAsync(stop.Token).AsTask().WaitAsync(bound);
        await using var stream1 = new NetworkStream(conn1, ownsSocket: false);
        var auth1 = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream1, stop.Token).WaitAsync(bound);
        await DaemonClientConnectionLifecycleTests.WriteResponseAsync(
            stream1, auth1.GetProperty("id").GetString()!, true, null, null, stop.Token).WaitAsync(bound);
        var status1 = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream1, stop.Token).WaitAsync(bound);
        await DaemonClientConnectionLifecycleTests.WriteResponseAsync(
            stream1, status1.GetProperty("id").GetString()!, true, null, null, stop.Token, result: protocol1Reply).WaitAsync(bound);

        await startTask.WaitAsync(bound);
        var session = SessionsOf(daemon).Values.Single(s => s.Id == sessionId);
        var run = Assert.Single(session.Runs.Values);
        Assert.False(session.Capabilities?.SupportsConcurrentPrefill);
        Assert.Null(session.RecoveringSinceUtc);

        // Drop connection 1; accept connection 2 and hold its auth request so Drop 1 stays disconnected.
        conn1.Dispose();
        using var conn2 = await endpoint.AcceptAsync(stop.Token).AsTask().WaitAsync(bound);
        await using var stream2 = new NetworkStream(conn2, ownsSocket: false);
        var auth2 = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream2, stop.Token).WaitAsync(bound);

        Assert.True(SpinWait.SpinUntil(() => session.RecoveringSinceUtc.HasValue && run.Recovering, bound),
            "First drop did not stamp RecoveringSinceUtc and mark the run recovering.");
        var drop1 = clock.GetUtcNow().UtcDateTime;
        session.NextRecoveryAtUtc = drop1.AddHours(1);

        await daemon.ProcessSessionExpiryAsync(drop1.AddSeconds(30)).WaitAsync(bound);
        Assert.True(session.Stalled);
        Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(session).Health);

        // Hold RecoveryWork so the drop pass skips RecoverRunsAsync, then authenticate connection 2.
        await session.RecoveryWork.WaitAsync(bound);
        try
        {
            await DaemonClientConnectionLifecycleTests.WriteResponseAsync(
                stream2, auth2.GetProperty("id").GetString()!, true, null, null, stop.Token).WaitAsync(bound);

            Assert.True(SpinWait.SpinUntil(() => session.RecoveringSinceUtc is null && !session.Stalled && !run.Recovering, bound),
                "OnConnectedAsync did not clear RecoveringSinceUtc, Stalled, and run.Recovering on authentication.");
            Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(session).Health);

            // Answer the first drop's status read on connection 2 so its pass reaches the held recovery lease.
            var status2 = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream2, stop.Token).WaitAsync(bound);
            Assert.Equal("status", status2.GetProperty("type").GetString());
            await DaemonClientConnectionLifecycleTests.WriteResponseAsync(
                stream2, status2.GetProperty("id").GetString()!, true, null, null, stop.Token, result: protocol1Reply).WaitAsync(bound);
            Assert.True(SpinWait.SpinUntil(() => session.RecoveryRequested, bound),
                "The first drop's pass did not reach the held recovery lease.");

            // Stop listening so Drop 2 cannot reconnect, then advance the daemon clock and drop connection 2.
            endpoint.Dispose();
            clock.Advance(TimeSpan.FromSeconds(1));
            conn2.Dispose();
            Assert.True(SpinWait.SpinUntil(() => session.RecoveringSinceUtc is { } stamp && stamp > drop1, bound),
                "Second drop did not start a fresh reconnect stamp.");
            var drop2 = clock.GetUtcNow().UtcDateTime;
            session.NextRecoveryAtUtc = drop2.AddHours(1);

            await daemon.ProcessSessionExpiryAsync(drop1.AddSeconds(30)).WaitAsync(bound);
            Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(session).Health);

            await daemon.ProcessSessionExpiryAsync(drop2.AddSeconds(30)).WaitAsync(bound);
            Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(session).Health);
        }
        finally
        {
            session.RecoveryWork.Release();
        }
    }

    [Fact]
    public async Task Health_Protocol1_SecondAuthenticatedDrop_ClearsPriorStalledAndResetsRunRecoveryStateAsync()
    {
        var bound = TimeSpan.FromSeconds(10);
        await using var fixture = await ReconnectingRunFixtureAsync();
        var clock = (CacheStatusClock)fixture.Daemon.CacheStatusClock;
        var instanceId = fixture.Client.InstanceId;
        var run = Assert.Single(fixture.Session.Runs.Values);

        using var first = Protocol1Daemon(instanceId);
        var firstDrops = await ConnectWithDropHandlerAsync(fixture, first.Client, bound);
        first.Drop();
        Assert.True(await firstDrops.WaitAsync(bound), "First drop was not handled.");
        var drop1 = clock.GetUtcNow().UtcDateTime;

        // First drop reaches Stalled and accumulates failed recovery checks and an expiring run deadline.
        fixture.Session.NextRecoveryAtUtc = drop1.AddHours(1);
        await fixture.Daemon.ProcessSessionExpiryAsync(drop1.AddSeconds(30)).WaitAsync(bound);
        Assert.True(fixture.Session.Stalled);
        run.FailedRecoveryChecks = 5;
        run.ReconnectDeadlineUtc = drop1.AddSeconds(1);

        // Second connection authenticates with no recovery pass, then drops.
        using var second = Protocol1Daemon(instanceId);
        var secondDrops = await ConnectWithDropHandlerAsync(fixture, second.Client, bound);
        fixture.Recorder.Invocations.Clear();

        clock.Advance(TimeSpan.FromSeconds(1));
        second.Drop();
        Assert.True(await secondDrops.WaitAsync(bound), "Second drop was not handled.");
        var drop2 = clock.GetUtcNow().UtcDateTime;

        Assert.False(fixture.Session.Stalled);
        var pushed = UpdatedSessions(fixture.Recorder, fixture.Session.Id);
        Assert.NotEmpty(pushed);
        Assert.Equal(DaemonSessionHealth.Running, pushed[0].Health);
        Assert.Equal(0, Volatile.Read(ref run.FailedRecoveryChecks));
        Assert.True(run.ReconnectDeadlineUtc > drop2, "Run reconnect deadline did not reset on the second authenticated drop.");

        fixture.Session.NextRecoveryAtUtc = drop2.AddHours(1);
        await fixture.Daemon.ProcessSessionExpiryAsync(drop1.AddSeconds(30)).WaitAsync(bound);
        Assert.Equal(DaemonSessionHealth.Running, DaemonSessionDto.FromSession(fixture.Session).Health);
        Assert.Equal(0, run.TerminalCompletedFlag);

        await fixture.Daemon.ProcessSessionExpiryAsync(drop2.AddSeconds(30)).WaitAsync(bound);
        Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Fact]
    public async Task Health_Protocol1_SameClientFailingAuthAfterAuthenticatedDrop_KeepsOriginalThirtySecondsAsync()
    {
        var bound = TimeSpan.FromSeconds(10);
        await using var fixture = await ReconnectingRunFixtureAsync();
        var clock = (CacheStatusClock)fixture.Daemon.CacheStatusClock;

        using var endpoint = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(true);
        using var stop = new CancellationTokenSource();
        var drop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serveTask = Task.Run(async () =>
        {
            // Connection 1 authenticates and then drops when the test closes it.
            using (var conn1 = await endpoint.AcceptAsync(stop.Token))
            await using (var stream1 = new NetworkStream(conn1, ownsSocket: false))
            {
                var auth1 = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream1, stop.Token);
                await DaemonClientConnectionLifecycleTests.WriteResponseAsync(
                    stream1, auth1.GetProperty("id").GetString()!, true, null, null, stop.Token);
                // TaskCompletionSource.Task takes no token
                await drop.Task.WaitAsync(stop.Token);
            }

            // Subsequent connections on the same client read auth and close without answering.
            await CloseEachDuringAuthenticationAsync(endpoint, stop.Token);
        });

        using var client = endpoint.CreateClient(sharedSecret: "same-client-secret");
        var drops = DropHandler(fixture, client);
        fixture.Session.Client = client;
        await client.ConnectAsync(stop.Token).WaitAsync(bound);
        Assert.True(client is DaemonClientBase { IsAuthenticated: true });

        // Wait for Drop 1 (the authenticated connection).
        drop.SetResult();
        Assert.True(await drops.WaitAsync(bound), "Authenticated drop was not handled.");
        var drop1 = clock.GetUtcNow().UtcDateTime;

        // Trigger reconnect attempts on the SAME client object; the daemon closes each during auth.
        var retryTask = client.ConnectAsync(stop.Token);
        Assert.True(await drops.WaitAsync(bound) && await drops.WaitAsync(bound),
            "Two unauthenticated retry drops on the same client were not handled.");
        endpoint.Dispose();
        await stop.CancelAsync();
        await Task.WhenAll(retryTask, serveTask).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(bound);

        fixture.Session.NextRecoveryAtUtc = drop1.AddHours(1);
        await fixture.Daemon.ProcessSessionExpiryAsync(drop1.AddSeconds(30)).WaitAsync(bound);
        Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Health_ConcurrentOrNullCapabilities_SecondAuthenticatedDrop_KeepsFirstStampAsync(bool concurrent)
    {
        var bound = TimeSpan.FromSeconds(10);
        await using var fixture = await ReconnectingRunFixtureAsync();
        var clock = (CacheStatusClock)fixture.Daemon.CacheStatusClock;
        var instanceId = fixture.Client.InstanceId;
        fixture.Session.Capabilities = concurrent ? RunClient.Capabilities(instanceId) : null;

        using var first = Protocol1Daemon(instanceId);
        var firstDrops = await ConnectWithDropHandlerAsync(fixture, first.Client, bound);
        first.Drop();
        Assert.True(await firstDrops.WaitAsync(bound), "First drop was not handled.");
        var firstStamp = fixture.Session.RecoveringSinceUtc;
        Assert.NotNull(firstStamp);
        var drop1 = clock.GetUtcNow().UtcDateTime;

        using var second = Protocol1Daemon(instanceId);
        var secondDrops = await ConnectWithDropHandlerAsync(fixture, second.Client, bound);

        clock.Advance(TimeSpan.FromSeconds(1));
        second.Drop();
        Assert.True(await secondDrops.WaitAsync(bound), "Second drop was not handled.");

        Assert.Equal(firstStamp, fixture.Session.RecoveringSinceUtc);
        fixture.Session.NextRecoveryAtUtc = drop1.AddHours(1);
        await fixture.Daemon.ProcessSessionExpiryAsync(drop1.AddSeconds(30)).WaitAsync(bound);
        Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);
    }

    [Fact]
    public async Task Health_BackgroundRefreshAfterStalled_UsesInjectedClockAndKeepsStalledAsync()
    {
        var bound = TimeSpan.FromSeconds(10);
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow.AddHours(1));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 3600);
        var run = await fixture.StartAsync("10");

        var daemonDown = new TaskCompletionSource<DaemonStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Client.StatusRead = () => daemonDown.Task;
        try
        {
            await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "OnDisconnectedAsync",
                fixture.Session, fixture.Session.Client).WaitAsync(bound);
            Assert.True(fixture.Session.Recovering);
            Assert.True(run.Recovering);

            clock.Advance(TimeSpan.FromSeconds(30));
            var stalledAt = clock.GetUtcNow().UtcDateTime;
            fixture.Session.NextRecoveryAtUtc = stalledAt.AddHours(1);
            await fixture.Daemon.ProcessSessionExpiryAsync(stalledAt).WaitAsync(bound);
            Assert.True(fixture.Session.Stalled);
            Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);

            fixture.Client.StatusRead = () => Task.FromException<DaemonStatus?>(new IOException("Daemon connection failed"));
            await fixture.Daemon.RefreshRunsAsync(fixture.Session.Id).WaitAsync(bound);

            Assert.True(fixture.Session.Stalled);
            Assert.Equal(DaemonSessionHealth.Stalled, DaemonSessionDto.FromSession(fixture.Session).Health);
        }
        finally
        {
            daemonDown.TrySetResult(null);
        }
    }

    [Fact]
    public async Task Health_PersistentLogoutUnderShiftedClock_WaitsOnInjectedClockBeforeFailingAsync()
    {
        var bound = TimeSpan.FromSeconds(10);
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow.AddHours(-1));
        await using var fixture = await RunFixture.CreateAsync(persistent: true, cacheStatusClock: clock);
        var client = PrefillRunTests.Script(fixture);
        PrefillRunTests.UseStallTimeout(fixture.Daemon, 180);
        var run = await fixture.StartAsync("10");

        client.Set(run, "downloading", 1024, "downloading");
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ReconcileRunAsync",
            fixture.Session, run, CancellationToken.None, null, null).WaitAsync(bound);

        client.CompleteCancellation = false;
        var cancelSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.AfterCancel = _ =>
        {
            cancelSent.TrySetResult();
            return Task.CompletedTask;
        };
        var logoutTask = fixture.Daemon.LogoutPersistentSessionAsync(fixture.Session.Id);
        await cancelSent.Task.WaitAsync(bound);
        await Task.Delay(50);
        Assert.False(logoutTask.IsCompleted, "Logout returned before stall timeout under a clock behind host time.");

        client.Set(run, "canceled", 1024, "canceled");
        await DaemonTestMethods.InvokePrivateHandlerAsync(fixture.Daemon, "ReconcileRunAsync",
            fixture.Session, run, CancellationToken.None, null, null).WaitAsync(bound);

        var result = await logoutTask.WaitAsync(bound);
        Assert.True(result.LoggedOut);
        Assert.Equal(1, client.Logouts);
    }
}
