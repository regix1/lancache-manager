using System.Collections.Concurrent;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A prefill run and a cache clear or removal never run at the same time. A removal checks for prefill runs and
/// registers under the wait queue's gate, so a prefill Start takes the same gate around its own check and its run's
/// add: whichever goes second sees the first, and a removal that comes second waits on its card while a Start that
/// comes second is refused. A Retry and a recovered clear repair go through the same check. Each removal here is played
/// by a wait-queue callback that pauses between its prefill check and its registration, the window the gate closes.
/// </summary>
[Collection(nameof(AutoShareCollection))]
public sealed class PrefillRemovalGateTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task APickedCountStartDuringAClearsCheckNeverRunsBesideTheClearAsync()
    {
        await using var prefill = await RunFixture.CreateAsync();
        var (tracker, queue) = NewQueue();
        await using var services = new ServiceCollection()
            .AddSingleton(prefill.Daemon)
            .AddSingleton<IOperationWaitlist>(queue)
            .BuildServiceProvider();
        UseGate(prefill.Daemon, tracker, services);

        var outcome = await StartDuringClearAsync(queue, tracker, [prefill.Daemon],
            () => prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: ["10"], maxConcurrency: 2, notificationMode: "silent"));

        Assert.False(outcome.BothRunning, outcome.Describe("a picked-count Start"));
    }

    [Fact]
    public async Task AStartOnAnotherPlatformDuringAClearAllsCheckNeverRunsBesideTheClearAsync()
    {
        await using var prefill = await RunFixture.CreateAsync();
        var (tracker, queue) = NewQueue();
        var lookup = new DaemonLookup();
        var gated = new GatedLookup(lookup, queue);
        var epic = PrefillRunTests.NewDaemon(prefill, PrefillPlatform.Epic, gated);
        lookup.Daemons.Add(prefill.Daemon);
        lookup.Daemons.Add(epic);
        UseGate(prefill.Daemon, tracker, gated);
        PrefillRunTests.SetField(epic, "_operationTracker", tracker);
        var (epicSession, _) = PrefillRunTests.AddSession<RunClient>(epic, []);

        var outcome = await StartDuringClearAsync(queue, tracker, [prefill.Daemon, epic],
            () => epic.PrefillAsync(epicSession.Id, appIds: ["fortnite"], notificationMode: "silent"));

        Assert.False(outcome.BothRunning, outcome.Describe("an Epic Start"));
    }

    [Fact]
    public async Task AClearAskedForWhileAStoppingSessionsRunGoesOnWaitsOnItsCardAsync()
    {
        await using var prefill = await RunFixture.CreateAsync();
        var (tracker, queue) = NewQueue();
        await prefill.StartAsync("10");

        // The person stopped the session: it left the session list, and its teardown has not ended its run yet.
        var sessions = (ConcurrentDictionary<string, DaemonSession>)typeof(PrefillDaemonServiceBase)
            .GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(prefill.Daemon)!;
        var terminations = (Dictionary<string, SessionTermination>)typeof(PrefillDaemonServiceBase)
            .GetField("_terminations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(prefill.Daemon)!;
        sessions.TryRemove(prefill.Session.Id, out _);
        terminations[prefill.Session.Id] = new SessionTermination
        {
            Session = prefill.Session,
            Reason = "Stopped",
            ReasonKey = "prefill.session.stopped"
        };

        var answer = await PlayClearAsync(queue, tracker, [prefill.Daemon], paused: null, Task.CompletedTask).WaitAsync(Bound);

        Assert.Equal(OperationStartStatus.Queued, answer.Status);
        Assert.DoesNotContain(tracker.GetActiveOperations(null),
            operation => operation.Type == OperationType.CacheClearing && operation.Status == OperationStatus.Running);
    }

    [Fact]
    public async Task ARetryOfAClearsRepairBesideAStartingRunIsRefusedAsync()
    {
        await using var prefill = await RunFixture.CreateAsync();
        var client = PrefillRunTests.Script(prefill);
        await using var gate = await FailedOutFullRepairAsync(prefill);

        // A Start waits for the daemon's admission of its run.
        client.PrefillHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: ["10"], notificationMode: "silent");
        await client.PrefillEntered.Task.WaitAsync(Bound);

        var refusal = await Assert.ThrowsAsync<ConflictException>(
            () => gate.Harness.Owner.RetryRepairAsync(gate.RepairId).WaitAsync(Bound));
        Assert.Equal("errors.conflict.overlappingEntity", refusal.StageKey);
        Assert.False(gate.Harness.Repairs.Tracker.GetOperation(gate.RepairId)?.Repairing);

        client.PrefillHold.SetResult();
        await start.WaitAsync(Bound);
    }

    [Fact]
    public async Task ARetryClickedWhileADetectionStartHoldsTheQueueAndPreparesItsRepairBothFinishAsync()
    {
        await using var prefill = await RunFixture.CreateAsync();
        await using var gate = await FailedOutFullRepairAsync(prefill);
        var harness = gate.Harness;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A detection start holds the queue's gate while it prepares its repair (GameCacheDetectionService's order).
        var detection = gate.Queue.EnqueueAsync(OperationType.GameRemoval, ConflictScope.Bulk(), "Held start", async () =>
        {
            paused.TrySetResult();
            await release.Task;
            await harness.Owner.PrepareRepairAsync(harness.NewRemoval(OperationType.GameRemoval), CancellationToken.None);
            return harness.Repairs.Tracker.RegisterOperation(OperationType.GameRemoval, "Held start", new CancellationTokenSource());
        }, OperationRequestKey.Plain);
        await paused.Task.WaitAsync(Bound);

        var retry = harness.Owner.RetryRepairAsync(gate.RepairId);
        await Task.WhenAny(retry, Task.Delay(200));
        release.SetResult();

        Assert.Equal(OperationStartStatus.Started, (await detection.WaitAsync(Bound)).Status);
        Assert.True(await retry.WaitAsync(Bound));
    }

    [Fact]
    public async Task ARecoveredClearRepairBesideAnActiveRunIsRefusedAsync()
    {
        await using var prefill = await RunFixture.CreateAsync();
        await prefill.StartAsync("10");
        var root = Path.Combine(Path.GetTempPath(), "lm-recovered-clear-beside-prefill-" + Guid.NewGuid().ToString("N"));
        OperationRepairTests.DispatchHarness? created = null;
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, start: false,
            registrations: services => services
                .AddSingleton(prefill.Daemon)
                .AddSingleton<IOperationWaitlist>(_ => NewQueue(created!.Repairs.Tracker)));
        created = harness;
        // An unreadable repair file leaves a full repair to run at start, the clear's repair of every datasource.
        var path = OperationRepairTests.RepairFilePath(Path.Combine(root, "state"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not-json");

        await harness.Owner.StartAsync(CancellationToken.None);
        var fullRepair = Assert.Single(harness.Owner.GetPendingRepairs());
        await OperationRepairTests.WaitForAsync(() => harness.Scans > 0
            || harness.Repairs.Tracker.GetRuns().Runs.SingleOrDefault(run => run.OperationId == fullRepair.Id)?.RepairError is not null);

        var row = harness.Repairs.Tracker.GetRuns().Runs.Single(run => run.OperationId == fullRepair.Id);
        Assert.True(harness.Scans == 0 && row.RepairError == "errors.conflict.overlappingEntity",
            $"the recovered clear repair ran beside an active prefill run (repair scans {harness.Scans}, "
            + $"repair error {row.RepairError}) instead of waiting for a Retry");
    }

    [Fact]
    public async Task ARemovalStartWaitsForASteamStartsSendWhileOtherRepairsAndTheLogLockGoOnAsync()
    {
        await using var prefill = await RunFixture.CreateAsync();
        var client = PrefillRunTests.Script(prefill);
        var root = CanceledClearCacheScanTests.NewRoot("generation-beside-start");
        await using var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, unmappedDatasource: true);
        harness.State.SetDefaultPrefillMode("incremental");
        await harness.State.BumpCacheGenerationAsync();
        var before = harness.State.GetCacheGeneration();
        PrefillRunTests.SetField(prefill.Daemon, "_stateService", harness.State);
        client.ExtraFeatures = ["prefillMode"];
        prefill.Session.Capabilities = client.Advertised();

        // The Steam Start has read the generation and waits for the daemon's answer.
        client.PrefillHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = prefill.Daemon.PrefillAsync(prefill.Session.Id, appIds: ["10"], notificationMode: "silent");
        await client.PrefillEntered.Task.WaitAsync(Bound);

        var removalStart = harness.Owner.PrepareRepairAsync(harness.NewRemoval(OperationType.GameRemoval), CancellationToken.None);
        await Task.WhenAny(removalStart, Task.Delay(200));
        // The live ingest's log lock and another job's repair go on while that removal start waits.
        await using (await harness.Owner.LockLogFilesAsync(null, OperationType.LogProcessing, LogFileLockKind.Ingest,
                         CancellationToken.None).WaitAsync(Bound))
        {
        }
        await harness.Owner.PrepareRepairAsync(OperationRepairTests.NewLogProcessingRepair(), CancellationToken.None)
            .WaitAsync(Bound);
        Assert.False(removalStart.IsCompleted,
            "a removal start changed the cache generation while a Steam Start that read it waited for the daemon's answer");
        Assert.Equal(before, harness.State.GetCacheGeneration());

        client.PrefillHold.SetResult();
        var started = await start.WaitAsync(Bound);
        await removalStart.WaitAsync(Bound);
        Assert.Equal(before, client.Pages[started.RunId!.Value].Options.CacheGeneration);
        Assert.NotEqual(before, harness.State.GetCacheGeneration());
    }

    /// <summary>A repair deletes only the Cached records of what its removal removed, so other services' prefills go on.</summary>
    [Theory]
    [InlineData(OperationType.ServiceRemoval, "steam", "service", true)]
    [InlineData(OperationType.ServiceRemoval, "epicgames", "service", false)]
    [InlineData(OperationType.ServiceRemoval, "wsus", "service", false)]
    [InlineData(OperationType.GameRemoval, "570", "steam", true)]
    [InlineData(OperationType.GameRemoval, "Fortnite", "epic", false)]
    public async Task ASteamStartIsRefusedOnlyWhileARepairOfASteamRemovalRunsAsync(
        OperationType type, string removedKey, string removedKind, bool refused)
    {
        await using RunFixture prefill = await RunFixture.CreateAsync();
        (UnifiedOperationTracker tracker, OperationWaitlistService queue) = NewQueue();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton(prefill.Daemon)
            .AddSingleton<IOperationWaitlist>(queue)
            .BuildServiceProvider();
        UseGate(prefill.Daemon, tracker, services);
        using CancellationTokenSource removalStop = new();
        Guid removalId = tracker.RegisterOperation(type, "Removal", removalStop,
            metadata: new RemovalMetrics { EntityKey = removedKey, EntityName = removedKey, EntityKind = removedKind });
        tracker.BeginRepair(removalId);
        tracker.CompleteOperation(removalId, success: true);

        if (refused)
        {
            ConflictException refusal = await Assert.ThrowsAsync<ConflictException>(() => prefill.StartAsync("10").WaitAsync(Bound));
            Assert.Equal("errors.conflict.overlappingEntity", refusal.StageKey);
            tracker.EndRepair(removalId, error: null);
        }

        await prefill.StartAsync("10").WaitAsync(Bound);
        Assert.True(prefill.Daemon.HasActiveRun());
    }

    private static (UnifiedOperationTracker Tracker, OperationWaitlistService Queue) NewQueue()
    {
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        return (tracker, NewQueue(tracker));
    }

    private static OperationWaitlistService NewQueue(UnifiedOperationTracker tracker) => new(
        tracker,
        System.Reflection.DispatchProxy.Create<IOperationConflictChecker, NullReturningProxy>(),
        NullLogger<OperationWaitlistService>.Instance);

    // The daemon sees the removals' tracker and resolves the app's services, the wait queue among them.
    private static void UseGate(PrefillDaemonServiceBase daemon, UnifiedOperationTracker tracker, IServiceProvider services)
    {
        PrefillRunTests.SetField(daemon, "_operationTracker", tracker);
        PrefillRunTests.SetField(daemon, "_services", services);
    }

    /// <summary>
    /// A clear through the wait queue, as the Cache controller asks for one: under the queue's gate it checks every
    /// daemon for a prefill run, pauses until <paramref name="release"/>, then registers its run.
    /// </summary>
    private static Task<OperationStartResponse> PlayClearAsync(OperationWaitlistService queue, UnifiedOperationTracker tracker,
        IReadOnlyList<PrefillDaemonServiceBase> daemons, TaskCompletionSource? paused, Task release)
        => queue.EnqueueAsync(OperationType.CacheClearing, ConflictScope.Bulk(), "Clear all", async () =>
        {
            foreach (var daemon in daemons)
                daemon.BlockWhileRunning(ConflictScope.Bulk());
            paused?.TrySetResult();
            await release;
            return tracker.RegisterOperation(OperationType.CacheClearing, "Clear all", new CancellationTokenSource());
        }, OperationRequestKey.Plain);

    private sealed record GateOutcome(PrefillResult? Started, string? Refusal, OperationStartResponse Clear, bool ClearRunning)
    {
        public bool BothRunning => Started is { Success: true } && ClearRunning;

        public string Describe(string start) => $"{start} asked for while a clear had passed its prefill check and not "
            + $"registered yet ran ({Started?.State}) beside the clear ({Clear.Status}), instead of one refused or waiting "
            + $"(refusal {Refusal})";
    }

    // Asks for the Start at the clear's pause, gives an ungated Start time to finish, then lets the clear register.
    private static async Task<GateOutcome> StartDuringClearAsync(OperationWaitlistService queue,
        UnifiedOperationTracker tracker, IReadOnlyList<PrefillDaemonServiceBase> daemons, Func<Task<PrefillResult>> ask)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clear = PlayClearAsync(queue, tracker, daemons, paused, release.Task);
        await paused.Task.WaitAsync(Bound);

        var start = ask();
        await Task.WhenAny(start, Task.Delay(500));
        release.SetResult();
        var answer = await clear.WaitAsync(Bound);

        PrefillResult? started = null;
        string? refusal = null;
        try
        {
            started = await start.WaitAsync(Bound);
        }
        catch (ConflictException ex)
        {
            refusal = ex.StageKey;
        }
        var running = answer.Status == OperationStartStatus.Started
            && tracker.GetOperation(answer.OperationId) is { } operation && !operation.Status.IsTerminal();
        return new GateOutcome(started, refusal, answer, running);
    }

    private sealed class FailedOutRepair(OperationRepairTests.DispatchHarness harness, Guid repairId, OperationWaitlistService queue)
        : IAsyncDisposable
    {
        public OperationRepairTests.DispatchHarness Harness { get; } = harness;
        public Guid RepairId { get; } = repairId;
        public OperationWaitlistService Queue { get; } = queue;

        public ValueTask DisposeAsync() => Harness.DisposeAsync();
    }

    // The startup full repair, a clear's repair, fails out; its Retry and the prefill daemon share one wait queue.
    private static async Task<FailedOutRepair> FailedOutFullRepairAsync(RunFixture prefill)
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-retry-beside-prefill-" + Guid.NewGuid().ToString("N"));
        OperationWaitlistService? queue = null;
        OperationRepairTests.DispatchHarness? created = null;
        var harness = await OperationRepairTests.DispatchHarness.CreateAsync(root, start: false,
            registrations: services => services
                .AddSingleton(prefill.Daemon)
                .AddSingleton<IOperationWaitlist>(_ => queue ??= NewQueue(created!.Repairs.Tracker)));
        created = harness;
        queue ??= NewQueue(harness.Repairs.Tracker);
        UseGate(prefill.Daemon, harness.Repairs.Tracker, new GatedLookup(new DaemonLookup { Daemons = { prefill.Daemon } }, queue));

        var path = OperationRepairTests.RepairFilePath(Path.Combine(root, "state"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not-json");
        harness.FailScans = 3;
        await harness.Owner.StartAsync(CancellationToken.None);
        var fullRepair = Assert.Single(harness.Owner.GetPendingRepairs());
        await OperationRepairTests.WaitForAsync(() => harness.Repairs.Tracker.GetRuns().Runs
            .SingleOrDefault(run => run.OperationId == fullRepair.Id)?.RepairError is not null);
        return new FailedOutRepair(harness, fullRepair.Id, queue);
    }

    /// <summary>Answers each daemon lookup from <paramref name="daemons"/> and the wait queue with <paramref name="queue"/>.</summary>
    private sealed class GatedLookup(DaemonLookup daemons, IOperationWaitlist queue) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IOperationWaitlist) ? queue : daemons.GetService(serviceType);
    }
}
