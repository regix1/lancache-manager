using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Controllers;
using LancacheManager.Configuration;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// A cache scan walks a directory tree a client download is still writing into, so every scan
/// entry point asks one shared question first. These tests pin the three behaviors that are easy
/// to get wrong: a dead speed tracker must read as idle rather than blocking scans forever, the
/// ordinary cache-size read must keep answering while a download runs because the Cache card calls
/// it on mount and on reconnect, and an eviction request parked behind another operation must ask
/// again when it is promoted.
/// </summary>
public sealed class CacheScanGateTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task CacheFileScanPublishesItsRegisteredPredecessor(bool waitingRun, bool visible)
    {
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var notice = new RunNotice(visible ? NotificationMode.All : NotificationMode.Silent, RunTrigger.Manual);
        // Parked the way the queue parks it: under the same notice the promoted run carries.
        Guid? previous = waitingRun ? tracker.RegisterOperation(OperationType.CacheSizeScan,
            "Cache File Scan", new CancellationTokenSource(), initialStatus: OperationStatus.Queued, notice: notice) : null;
        if (previous.HasValue) notice.Attach(tracker, previous.Value);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        var recorder = (RecordingNotifications)(object)notifications;
        var service = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
        SetField(service, "_logger", NullLogger<CacheManagementService>.Instance);
        using var scanLock = new SemaphoreSlim(1, 1);
        SetField(service, "_scanCacheLock", scanLock);
        SetField(service, "_operationTracker", tracker);
        SetField(service, "_notifications", notifications);
        SetField(service, "_conflictChecker", OperationConflictTestServices.Create(tracker,
            NullLogger<OperationConflictChecker>.Instance));
        SetField(service, "_operationStateService", OperationConflictTestServices.Owner);
        var run = typeof(CacheManagementService).GetMethod("RunFullScanAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)run.Invoke(service, [new List<string>(), CancellationToken.None, null, notice])!;
        var started = Assert.IsType<CacheSizeScanStarted>(await recorder.FirstPayload.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(started.OperationId, notice.OperationId);
        var operation = tracker.GetOperation(started.OperationId)!;
        Assert.Same(notice, operation.Notice);
        var row = Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == started.OperationId);
        Assert.Equal(previous, row.PreviousOperationId);
        Assert.Equal(visible ? RunVisibility.Card : RunVisibility.Background, row.Visibility);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectSilentScanCarriesItsAdmittedNotice(bool blocked)
    {
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        var gate = Idle();
        var service = ReconciliationServiceWith(gate);
        using var services = new ServiceCollection()
            .AddSingleton(OperationConflictTestServices.Owner)
            .BuildServiceProvider();
        service.SetNotificationMode(NotificationMode.Silent);
        SetField(service, "_serviceProvider", services);
        SetField(service, "_operationTracker", tracker);
        SetField(service, "_notifications", notifications);
        SetField(service, "_applicationLifetime", DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>());
        var sources = (DatasourceService)RuntimeHelpers.GetUninitializedObject(typeof(DatasourceService));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        SetField(sources, "_datasources", new List<ResolvedDatasource>
        {
            new() { Name = "test", Enabled = true, CachePath = path, LogPath = path, ConfiguredLogPath = path,
                SchemeOverride = DatasourceSchemeOverride.Monolithic }
        });
        var capability = new DatasourceCapabilityService(sources);
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        SetField(controller, "_reconciliationService", service);
        SetField(controller, "_operationQueue", queue);
        SetField(controller, "_capabilityService", capability);
        Guid? blocker = blocked
            ? tracker.RegisterOperation(OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource())
            : null;
        var registered = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.OperationTerminal += operation =>
        {
            if (operation.Type == OperationType.EvictionScan && operation.Status != OperationStatus.Queued
                && operation.Notice is not null)
                registered.TrySetResult(operation);
        };
        var result = await controller.ReconcileAsync();
        RunNotice? admitted = null;
        if (blocker.HasValue)
        {
            var waitingRun = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>(result.Result).Value);
            Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);
            admitted = Assert.IsType<RunNotice>(tracker.GetOperation(waitingRun.OperationId)!.Notice);
            var duplicate = Assert.IsType<OperationStartResponse>(Assert.IsType<AcceptedResult>((await controller.ReconcileAsync()).Result).Value);
            Assert.Equal(waitingRun.OperationId, duplicate.OperationId);
            var waiting = Assert.Single(tracker.GetWaitingOperations());
            Assert.Equal(waitingRun.OperationId, waiting.Id);
            Assert.Equal(RunVisibility.Background,
                Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == waiting.Id).Visibility);
            service.SetNotificationMode(NotificationMode.All);
            tracker.CompleteOperation(blocker.Value, success: true);
        }
        else
        {
            var started = Assert.IsType<EvictionScanStartedResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Equal(RunVisibility.Background,
                Assert.Single(tracker.GetRuns().Runs, run => run.OperationId == started.OperationId).Visibility);
            Assert.Empty(tracker.GetWaitingOperations());
        }
        var operation = await registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var notice = Assert.IsType<RunNotice>(operation.Notice);
        Assert.Equal(NotificationMode.Silent, notice.Mode);
        Assert.Equal(RunTrigger.Manual, notice.Trigger);
        Assert.False(notice.ShowNotification);
        if (admitted is not null) Assert.Same(admitted, notice);
        SetField(sources, "_datasources", new List<ResolvedDatasource>());
        var invalid = Assert.IsType<BadRequestObjectResult>((await controller.ReconcileAsync()).Result);
        Assert.Null(Assert.IsType<ErrorResponse>(invalid.Value).Code);
        Assert.Empty(tracker.GetWaitingOperations());
    }

    [Fact]
    public void EmptySnapshotReadsAsIdle()
    {
        Assert.Null(Idle().CheckDownloadInProgress());
    }

    [Fact]
    public void ActiveDownloadIsRefusedWithAReason()
    {
        var reason = Downloading().CheckDownloadInProgress();

        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public async Task ADownloadActiveWhenAStepStoppedTheTrackerKeepsTheGateShut()
    {
        var snapshot = new DownloadSpeedSnapshot();
        MakeBusy(snapshot);
        var clock = new CacheStatusClock(snapshot.TimestampUtc);
        var tracker = TrackerWith(snapshot, [], clock);
        var gate = GateOver(tracker);

        // A child stopped for a log step cannot report a download that is still running, so the
        // download it last reported must outlive its own window until the next child can.
        SetField(tracker, "_childStoppedForStep", true);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.NotNull(gate.CheckDownloadInProgress());

        // The step's time does not count against the row's window when the next child starts, so the
        // row keeps what was left of it for that child to report the download.
        var begin = typeof(RustSpeedTrackerService).GetMethod("BeginRunAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)begin.Invoke(tracker,
            [Guid.NewGuid(), new Dictionary<string, string>(), CancellationToken.None])!;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(gate.CheckDownloadInProgress());

        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(gate.CheckDownloadInProgress());
    }

    [Fact]
    public async Task ASecondStepBeforeAgingAddsOnlyItsOwnTime()
    {
        var snapshot = new DownloadSpeedSnapshot();
        MakeBusy(snapshot);
        var clock = new CacheStatusClock(snapshot.TimestampUtc);
        var tracker = TrackerWith(snapshot, [], clock);
        var gate = GateOver(tracker);
        var begin = typeof(RustSpeedTrackerService).GetMethod("BeginRunAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        SetField(tracker, "_childStoppedForStep", true);
        clock.Advance(TimeSpan.FromSeconds(30));
        await (Task)begin.Invoke(tracker,
            [Guid.NewGuid(), new Dictionary<string, string>(), CancellationToken.None])!;

        // The next step stops the child again before anything reads the gate, so nothing ages
        // between the two restarts. The second restart must add only the second step's time.
        SetField(tracker, "_childStoppedForStep", true);
        clock.Advance(TimeSpan.FromSeconds(30));
        await (Task)begin.Invoke(tracker,
            [Guid.NewGuid(), new Dictionary<string, string>(), CancellationToken.None])!;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(gate.CheckDownloadInProgress());

        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(gate.CheckDownloadInProgress());
    }

    /// <summary>
    /// While a step has the child stopped, aging is held, so a row whose window has already passed
    /// cannot expire. The aging loop has to wait for the next child then, rather than read the
    /// clock against the same past boundary for the whole step.
    /// </summary>
    [Fact]
    public async Task AgingWaitsWhileAStepHasTheTrackerStoppedAsync()
    {
        var snapshot = new DownloadSpeedSnapshot();
        MakeBusy(snapshot);
        // Five seconds on, the row's measured window has passed.
        var clock = new CountingClock(snapshot.TimestampUtc.AddSeconds(5));
        var tracker = TrackerWith(snapshot, [], clock);
        SetField(tracker, "_childStoppedForStep", true);
        var age = typeof(RustSpeedTrackerService).GetMethod("AgeSnapshotsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var stop = new CancellationTokenSource();
        var loop = Task.Run(() => (Task)age.Invoke(tracker, [stop.Token])!);
        try
        {
            await Task.Delay(200);
            var before = Interlocked.Read(ref clock.Calls);
            await Task.Delay(1000);
            Assert.InRange(Interlocked.Read(ref clock.Calls) - before, 0L, 99L);
        }
        finally
        {
            await stop.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Fact]
    public void ScanIsRefusedWhileTheTrackerHasNotReportedYet()
    {
        var tracker = TrackerWith(new DownloadSpeedSnapshot(), []);
        SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow);

        // The snapshot is empty because nothing has been published, not because the cache is quiet.
        Assert.NotNull(GateOver(tracker).CheckDownloadInProgress());
    }

    [Fact]
    public void ScanProceedsOnceTheTrackerHasHadLongEnoughToReport()
    {
        var tracker = TrackerWith(new DownloadSpeedSnapshot(), []);
        SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow.AddMinutes(-5));

        // A tracker that never starts, or that dies for good, must not block scans for the life
        // of the process.
        Assert.Null(GateOver(tracker).CheckDownloadInProgress());
    }

    [Fact]
    public void ScanIsRefusedAgainAfterAPublishingTrackerDies()
    {
        var tracker = TrackerWith(new DownloadSpeedSnapshot(), []);
        SetField(tracker, "_unreportedSinceUtc", null);

        // While it is publishing, an empty snapshot is a real answer.
        Assert.Null(GateOver(tracker).CheckDownloadInProgress());

        // The death path empties the snapshot and re-arms the clock, so the same empty snapshot
        // stops counting as an answer.
        SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow);
        Assert.NotNull(GateOver(tracker).CheckDownloadInProgress());
    }

    /// <summary>
    /// The tracker writes the snapshot and the no-answer clock together under one lock, so a
    /// reader that takes them in two separate reads can see the clock from before a transition and
    /// the snapshot from after it. Both states the writer alternates between must refuse a scan:
    /// publishing with a download running, and just died with the clock armed. A single null
    /// answer means the reader saw half of each.
    /// </summary>
    [Fact]
    public async Task ScanIsRefusedWhileTheTrackerFlipsBetweenBusyAndDeadAsync()
    {
        var snapshotLock = new object();
        var tracker = TrackerWith(new DownloadSpeedSnapshot(), []);
        SetField(tracker, "_snapshotLock", snapshotLock);

        var busy = new DownloadSpeedSnapshot();
        MakeBusy(busy);
        var dead = new DownloadSpeedSnapshot { WindowSeconds = 2 };

        // Start in the publishing state, so the reader never sees the empty snapshot the harness
        // builds a tracker with. That one reads as idle for the honest reason: nothing was written.
        SetField(tracker, "_currentSnapshot", busy);

        var gate = GateOver(tracker);
        using CancellationTokenSource stop = new();
        var allowed = false;

        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (gate.CheckDownloadInProgress() == null)
                {
                    allowed = true;
                    return;
                }
            }
        });

        var flipper = Task.Run(() =>
        {
            for (var i = 0; i < 20_000 && !allowed; i++)
            {
                // The publishing state: a download is running and the clock is clear.
                lock (snapshotLock)
                {
                    SetField(tracker, "_currentSnapshot", busy);
                    SetField(tracker, "_unreportedSinceUtc", null);
                }

                // The death state: the snapshot is emptied and the clock is armed, exactly as
                // RunTrackerAsync does when the child process exits.
                lock (snapshotLock)
                {
                    SetField(tracker, "_currentSnapshot", dead);
                    SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow);
                }
            }
        });

        await flipper;
        await stop.CancelAsync();
        await reader;

        Assert.False(allowed);
    }

    /// <summary>
    /// A startup run asks at the one moment the tracker cannot have answered yet, so the ask waits
    /// for it first. Both directions have to survive that wait: a restart with nothing downloading
    /// runs the startup scan, and a restart during a download still refuses it. Asked without the
    /// wait, both answer "the tracker has not reported yet", which is a refusal either way.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupAsksTheTrackerRatherThanItsSilenceAsync(bool downloading)
    {
        var tracker = TrackerWith(new DownloadSpeedSnapshot(), []);

        // The state every restart begins in: the clock was armed when the tracker was built and
        // nothing has been published yet, which on its own refuses.
        SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow);
        var gate = GateOver(tracker);
        Assert.NotNull(gate.CheckDownloadInProgress());

        var published = new DownloadSpeedSnapshot();
        if (downloading)
        {
            MakeBusy(published);
        }

        var publish = Task.Run(async () =>
        {
            await Task.Delay(150);
            // Snapshot before clock, the order the tracker writes them in, so a reader that sees
            // the clock cleared can never be looking at the placeholder that preceded it.
            SetField(tracker, "_currentSnapshot", published);
            SetField(tracker, "_unreportedSinceUtc", null);
        });

        await gate.WaitForDownloadAnswerAsync(CancellationToken.None);

        // Asked the instant the wait returns, which is the answer the startup run acts on. Asking
        // before the wait would still be inside the window and would refuse in both directions.
        Assert.Equal(downloading, gate.CheckDownloadInProgress() is not null);

        await publish;
    }

    /// <summary>
    /// The wait ends at the tracker's stored no-answer boundary, the one the refusal compares against.
    /// A child that dies during the wait re-arms that boundary, so a wait that counted the window from
    /// its own start would return while the gate still refuses, and a held run released on that answer
    /// would stay held.
    /// </summary>
    [Fact]
    public async Task AWaitThatSeesTheTrackerReArmed_EndsWhenTheGateAnswersAsync()
    {
        var tracker = TrackerWith(new DownloadSpeedSnapshot(), []);
        SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow);
        var gate = GateOver(tracker);

        var rearm = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow);
        });

        await gate.WaitForDownloadAnswerAsync(CancellationToken.None);

        Assert.Null(gate.CheckDownloadInProgress());
        await rearm;
    }

    /// <summary>
    /// The gate stops refusing the moment the no-answer window expires, and nothing the tracker
    /// does marks that moment: no spawn, no parsed line and no death lines up with it. Without an
    /// announcement booked for it the browser keeps the refusal it was last told about, so the
    /// scan buttons stay disabled while the server would accept a scan.
    /// </summary>
    [Fact]
    public async Task ScanBlockedIsAnnouncedWhenTheNoAnswerWindowExpiresAsync()
    {
        var tracker = TrackerWith(new DownloadSpeedSnapshot(), []);

        // The clock was armed long enough ago that the gate now allows a scan, while the refusal
        // the arming announced is still the last thing the browser was told.
        SetField(tracker, "_unreportedSinceUtc", DateTime.UtcNow.AddMinutes(-5));
        SetField(tracker, "_previouslyScanBlocked", true);

        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        SetField(tracker, "_notifications", notifications);

        var gate = GateOver(tracker);
        var previousAnswer = RustSpeedTrackerService.ScanBlockedAnswer;
        var previousDelay = RustSpeedTrackerService.ScanBlockedRecheckDelay;
        try
        {
            // Both are process-wide, so they are pointed at this tracker's gate here rather than
            // relying on the construction above, and put back for whatever else is running.
            RustSpeedTrackerService.ScanBlockedAnswer = gate.CheckDownloadInProgress;
            RustSpeedTrackerService.ScanBlockedRecheckDelay = TimeSpan.Zero;

            await tracker.AnnounceScanBlockedWhenWindowExpiresAsync(CancellationToken.None);
        }
        finally
        {
            RustSpeedTrackerService.ScanBlockedAnswer = previousAnswer;
            RustSpeedTrackerService.ScanBlockedRecheckDelay = previousDelay;
        }

        Assert.Equal(
            [SignalREvents.CacheScanBlockedChanged],
            ((RecordingNotifications)(object)notifications).Sent);
    }

    /// <summary>
    /// The delay handed to the tracker has to outlast the window the gate refuses over. A re-check
    /// landing on the boundary would read the window as still running, announce nothing, and leave
    /// nothing to ask again.
    /// </summary>
    [Fact]
    public void TheRecheckDelayOutlastsTheWindowItWaitsFor()
    {
        var window = (TimeSpan)typeof(CacheScanGate)
            .GetField("_trackerStartupWindow", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;

        var previousAnswer = RustSpeedTrackerService.ScanBlockedAnswer;
        var previousDelay = RustSpeedTrackerService.ScanBlockedRecheckDelay;
        try
        {
            // Built directly rather than through the harness, which puts the hooks back: what this
            // test reads is the value the real constructor installs.
            _ = new CacheScanGate(
                TrackerWith(new DownloadSpeedSnapshot(), []), NullLogger<CacheScanGate>.Instance);

            Assert.True(RustSpeedTrackerService.ScanBlockedRecheckDelay > window);
        }
        finally
        {
            RustSpeedTrackerService.ScanBlockedAnswer = previousAnswer;
            RustSpeedTrackerService.ScanBlockedRecheckDelay = previousDelay;
        }
    }

    /// <summary>
    /// A download refusal and a configuration failure leave by the same door: a 400 whose body is a
    /// sentence. One has to render as "try again later" and the other as something broken, so the
    /// refusal carries a code and the failure does not. The same code has to appear whether the
    /// refusal was returned by a route or thrown from a service, because both paths exist and the
    /// caller cannot be asked to know which one answered it.
    /// </summary>
    [Fact]
    public async Task TheDownloadRefusalIsCodedOnTheWireAndAConfigurationFailureIsNotAsync()
    {
        // Returned directly, which is what the four scan-start routes do.
        Assert.Equal(
            ErrorResponse.DownloadInProgressCode,
            ApiResponse.DownloadInProgress("A client download is writing to the cache right now.").Code);
        Assert.Null(ApiResponse.Error("Every datasource must use one key scheme").Code);

        // Thrown, which is what the services behind the queue do. That body is built by the
        // middleware from the exception, so the marker has to survive the trip through it.
        Assert.Equal(
            ErrorResponse.DownloadInProgressCode,
            await ErrorBodyCodeAsync(new DownloadInProgressException(
                "A client download is writing", "errors.unmappedRemoval.downloadInProgress")));
        Assert.Null(await ErrorBodyCodeAsync(new ValidationException("Detection method must be repeated_miss")));
    }

    /// <summary>
    /// A refused eviction scan announces the generic skip key and no error: its waiting card keeps the
    /// sentence that says why only while the event names none. The reason stays on the scan's row,
    /// where Schedule History reads it.
    /// </summary>
    [Fact]
    public async Task RefusedEvictionScanAnnouncesTheReasonAsync()
    {
        var service = (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(typeof(CacheReconciliationService));
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var operationTracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();

        SetField(service, "_operationTracker", operationTracker);
        SetField(service, "_notifications", notifications);
        SetEmptyInstance(service, "_evictionScanTerminalStates");

        // The terminal is raised from inside CompleteOperation, so the registration that wires it
        // is what has to be driven here rather than the event being built by hand.
        var register = typeof(CacheReconciliationService).GetMethod(
            "RegisterEvictionScanOperation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var operationId = (Guid)register.Invoke(
            service, ["Eviction Scan", new CancellationTokenSource(), new RunNotice(NotificationMode.All, RunTrigger.Scheduled)])!;

        const string reason = "management.sections.data.runEvictionScanWaitsForDownload";
        operationTracker.CompleteOperation(operationId, success: true, error: reason, skipped: true);

        var terminal = Assert.IsType<EvictionScanComplete>(
            await ((RecordingNotifications)(object)notifications).FirstPayload.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(terminal.Skipped);
        Assert.Null(terminal.Error);
        Assert.Equal("signalr.generic.skipped", terminal.StageKey);
        Assert.Equal(reason, operationTracker.GetOperation(operationId)!.Message);
    }

    /// <summary>
    /// Runs one exception through the middleware that builds every thrown error body, and returns
    /// the code it wrote, or null when it wrote none.
    /// </summary>
    private static async Task<string?> ErrorBodyCodeAsync(Exception thrown)
    {
        Task Throw(HttpContext context) => throw thrown;

        var middleware = new GlobalExceptionMiddleware(
            Throw,
            NullLogger<GlobalExceptionMiddleware>.Instance,
            DispatchProxy.Create<IHostEnvironment, NullReturningProxy>());

        var httpContext = new DefaultHttpContext();
        httpContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(httpContext);

        httpContext.Response.Body.Position = 0;
        using var body = await System.Text.Json.JsonDocument.ParseAsync(httpContext.Response.Body);
        return body.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    [Fact]
    public void RefusedEvictionScanTellsTheBrowserItWasSkipped()
    {
        var payload = new EvictionScanComplete(
            Success: true,
            OperationId: Guid.NewGuid(),
            // Built the way the service builds it: the generic skip key beside the reason the card renders.
            StageKey: "signalr.generic.skipped",
            Processed: 0,
            Evicted: 0,
            UnEvicted: 0,
            Error: "A client download is writing to the cache right now.",
            Skipped: true);

        var json = System.Text.Json.JsonSerializer.Serialize(
            payload, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        // Without both of these the card reads the run as a completed scan that found nothing.
        Assert.Contains("\"status\":\"skipped\"", json);
        Assert.Contains("\"skipped\":true", json);
    }

    [Fact]
    public void ScanBlockedRouteAnswersFromTheSameGateTheScanRoutesUse()
    {
        var snapshot = new DownloadSpeedSnapshot();
        var controller = (SpeedsController)RuntimeHelpers.GetUninitializedObject(typeof(SpeedsController));
        SetField(controller, "_cacheScanGate", With(snapshot));

        var idle = Assert.IsType<CacheScanBlockedResponse>(
            Assert.IsType<OkObjectResult>(controller.GetCacheScanBlocked().Result).Value);
        Assert.False(idle.Blocked);
        Assert.Null(idle.Reason);

        // A hidden client's download must block the buttons, which is the whole point of reading
        // this route rather than the client-visible speeds.
        MakeBusy(snapshot);
        var busy = Assert.IsType<CacheScanBlockedResponse>(
            Assert.IsType<OkObjectResult>(controller.GetCacheScanBlocked().Result).Value);
        Assert.True(busy.Blocked);
        Assert.False(string.IsNullOrWhiteSpace(busy.Reason));
    }

    [Fact]
    public void HidingAClientDoesNotHideItsDownloadFromTheGate()
    {
        var snapshot = new DownloadSpeedSnapshot();
        MakeBusy(snapshot);
        var tracker = TrackerWith(snapshot, ["10.0.0.5"]);

        // The dashboard projection drops the hidden client and recounts, so it reports quiet.
        Assert.False(tracker.GetCurrentSnapshot().HasActiveDownloads);

        // The gate must not, because those bytes are still being written to the cache.
        Assert.NotNull(GateOver(tracker).CheckDownloadInProgress());
    }

    [Fact]
    public async Task CacheSizeReadWithoutForceStillAnswersDuringADownloadAsync()
    {
        var cacheService = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
        SetField(cacheService, "_logger", NullLogger<CacheManagementService>.Instance);
        SetField(cacheService, "_cachedScanFilePath", Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json"));

        var controller = (CacheController)RuntimeHelpers.GetUninitializedObject(typeof(CacheController));
        SetField(controller, "_cacheService", cacheService);
        SetField(controller, "_cacheScanGate", Downloading());
        SetField(controller, "_operationTracker", OperationTrackerWithNothingRunning());

        IActionResult result = await controller.GetCacheSizeAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.IsType<CacheSizeUnavailableResponse>(ok.Value);
    }

    // A scan a person started waits for downloads the same way a scheduled one does.
    [Theory]
    [InlineData(RunTrigger.Scheduled)]
    [InlineData(RunTrigger.Manual)]
    public async Task PromotedEvictionScanRechecksTheDownloadStateAsync(RunTrigger trigger)
    {
        var snapshot = new DownloadSpeedSnapshot();
        var reconciliationService = ReconciliationServiceWith(With(snapshot));

        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.CacheSizeScan, "Cache File Scan", new CancellationTokenSource());

        (bool Success, string? Error, bool Skipped)? promotedOutcome = null;
        var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<Guid?> StartScanAsync()
        {
            promotedOutcome = await RunReconcileAsync(reconciliationService, trigger);
            promoted.TrySetResult();
            return Guid.NewGuid();
        }

        var waitingRun = await queue.EnqueueAsync(
            OperationType.EvictionScan, ConflictScope.Bulk(), "Eviction Scan", StartScanAsync, OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);

        // Nothing was downloading when the request was accepted. The download starts while the
        // request sits in the queue, which is the whole point of asking again at promotion.
        MakeBusy(snapshot);

        tracker.CompleteOperation(blockerId, success: true);
        await promoted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(promotedOutcome);
        Assert.False(promotedOutcome!.Value.Success);
        // The key of the sentence the waiting card shows, never the gate's own English text.
        Assert.Equal("management.sections.data.runEvictionScanWaitsForDownload", promotedOutcome.Value.Error);
        // The scan's own refusal is what marks its row as turned away for a download.
        Assert.True(promotedOutcome.Value.Skipped);
    }

    [Fact]
    public async Task PromotedCacheSizeScanRechecksTheDownloadStateAsync()
    {
        var snapshot = new DownloadSpeedSnapshot();
        var cacheService = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
        SetField(cacheService, "_logger", NullLogger<CacheManagementService>.Instance);
        SetField(cacheService, "_cacheScanGate", With(snapshot));

        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.GameDetection, "Game Detection", new CancellationTokenSource());

        Exception? promotionError = null;
        var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<Guid?> StartScanAsync()
        {
            try
            {
                return await cacheService.StartCacheSizeScanInBackgroundAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual));
            }
            catch (Exception ex)
            {
                promotionError = ex;
                throw;
            }
            finally
            {
                promoted.TrySetResult();
            }
        }

        var waitingRun = await queue.EnqueueAsync(
            OperationType.CacheSizeScan, ConflictScope.Bulk(), "Cache File Scan", StartScanAsync, OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.Queued, waitingRun.Status);

        // Nothing was downloading when Refresh cache size was accepted. The download starts while
        // the request sits in the queue, so only a re-check at promotion can catch it.
        MakeBusy(snapshot);

        tracker.CompleteOperation(blockerId, success: true);
        await promoted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The distinct type is what lets the queue tell a refusal apart from the other stated
        // preconditions that throw the ValidationException base type.
        var refusal = Assert.IsType<DownloadInProgressException>(promotionError);
        Assert.False(string.IsNullOrWhiteSpace(refusal.Message));
        Assert.IsAssignableFrom<ValidationException>(refusal);
    }

    [Fact]
    public async Task PromotedGameDetectionRechecksTheDownloadStateAsync()
    {
        var snapshot = new DownloadSpeedSnapshot();
        var detectionService = (GameCacheDetectionService)RuntimeHelpers.GetUninitializedObject(typeof(GameCacheDetectionService));
        SetField(detectionService, "_cacheScanGate", With(snapshot));

        var refusal = await PromoteAndCaptureAsync(
            OperationType.GameDetection,
            "Game Detection",
            snapshot,
            () => detectionService.StartDetectionAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual), incremental: true));

        Assert.IsType<DownloadInProgressException>(refusal);
    }

    [Fact]
    public async Task PromotedCorruptionDetectionRechecksTheDownloadStateAsync()
    {
        var snapshot = new DownloadSpeedSnapshot();
        var corruptionService = (CorruptionDetectionService)RuntimeHelpers.GetUninitializedObject(typeof(CorruptionDetectionService));
        SetField(corruptionService, "_cacheScanGate", With(snapshot));

        var refusal = await PromoteAndCaptureAsync(
            OperationType.CorruptionDetection,
            "Corruption Detection",
            snapshot,
            async () => (Guid?)await corruptionService.StartDetectionAsync());

        Assert.IsType<DownloadInProgressException>(refusal);
    }

    /// <summary>
    /// A scheduled run refused the moment it tries to start has nobody waiting on a response, so
    /// the announcement is the only thing the reader ever sees. The scheduled callers opt in with
    /// <c>reportRefusal</c>; without it the refusal reaches only the log.
    /// </summary>
    [Fact]
    public async Task RefusedScheduledRunIsAnnouncedAsSkippedAsync()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        // The tracker raises OperationTerminal off the completing stack, so the announcement has to
        // be awaited rather than read straight after the call returns.
        var announced = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.OperationTerminal += operation => announced.TrySetResult(operation);

        Task<Guid?> RefuseAsync() => throw new DownloadInProgressException(
            "A download is in progress", "errors.unmappedRemoval.downloadInProgress");

        await Assert.ThrowsAsync<DownloadInProgressException>(() => queue.EnqueueAsync(
            OperationType.EvictionScan,
            ConflictScope.Bulk(),
            "Eviction Scan",
            RefuseAsync,
            OperationRequestKey.Plain,
            reportRefusal: true));

        var skipped = await announced.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Eviction Scan", skipped.Name);
        Assert.Equal(OperationStatus.Skipped, skipped.Status);
    }

    /// <summary>
    /// A download refusal is marked on its own skipped row, for every cache-reading type, at the start
    /// the queue runs at once and at the start it runs after parking. The schedule holds the run on
    /// that mark, so a download that ends before the schedule looks cannot lose the run.
    /// </summary>
    [Theory]
    [InlineData(OperationType.EvictionScan, false)]
    [InlineData(OperationType.CacheSizeScan, false)]
    [InlineData(OperationType.GameDetection, false)]
    [InlineData(OperationType.CacheSizeScan, true)]
    [InlineData(OperationType.GameDetection, true)]
    public async Task ADownloadRefusalMarksItsSkippedRowAsync(OperationType type, bool afterParking)
    {
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(
            tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var skipped = new TaskCompletionSource<OperationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.OperationTerminal += operation =>
        {
            if (operation.Status == OperationStatus.Skipped) skipped.TrySetResult(operation);
        };
        Task<Guid?> RefuseAsync() => throw new DownloadInProgressException(
            "A download is in progress", "errors.unmappedRemoval.downloadInProgress");

        if (afterParking)
        {
            var blockerId = tracker.RegisterOperation(OperationType.LogProcessing, "Blocker", new CancellationTokenSource());
            OperationStartResponse waiting = await queue.EnqueueAsync(type, ConflictScope.Bulk(), "Scan", RefuseAsync,
                OperationConflictTestServices.RequestKeyFor(type));
            Assert.Equal(OperationStartStatus.Queued, waiting.Status);
            tracker.CompleteOperation(blockerId, success: true);
        }
        else
        {
            await Assert.ThrowsAsync<DownloadInProgressException>(() => queue.EnqueueAsync(
                type, ConflictScope.Bulk(), "Scan", RefuseAsync,
                OperationConflictTestServices.RequestKeyFor(type), reportRefusal: true));
        }

        var row = await skipped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(row.SkippedForDownload);
        if (!afterParking)
        {
            Assert.Equal("management.sections.data.runEvictionScanWaitsForDownload", row.Message);
            Assert.Null(row.FailureReason);
        }
    }

    /// <summary>
    /// An eviction scan or removal reads the evicted flags while it runs, so a reset in that window
    /// leaves rows and log lines that disagree. The refusal carries only the stage key, which the
    /// browser translates.
    /// </summary>
    [Theory]
    [InlineData(OperationType.EvictionScan)]
    [InlineData(OperationType.EvictionRemoval)]
    public async Task ResetEvictionsIsRefusedWhileEvictionWorkRunsAsync(OperationType type)
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "steam", ClientIp = "127.0.0.1", Datasource = "Default", IsEvicted = true,
                StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        Guid activeId = tracker.RegisterOperation(type, "Eviction", new CancellationTokenSource());
        try
        {
            await using var requestContext = new AppDbContext(database.Options);
            StatsController controller = NewStatsController(requestContext, tracker, queue, OperationConflictTestServices.Owner);

            var result = await controller.ResetEvictionsAsync();

            var conflict = Assert.IsType<OperationConflictResponse>(Assert.IsType<ConflictObjectResult>(result.Result).Value);
            Assert.Equal("errors.conflict.evictionResetBusy", conflict.StageKey);
            Assert.Null(conflict.Error);
            await using var check = new AppDbContext(database.Options);
            Assert.True((await check.Downloads.SingleAsync()).IsEvicted);
        }
        finally
        {
            tracker.CompleteOperation(activeId, success: true);
        }
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    [InlineData(OperationType.CorruptionRemoval)]
    [InlineData(OperationType.CacheClearing)]
    [InlineData(OperationType.DatabaseReset)]
    [InlineData(OperationType.DownloadHistoryUpgrade)]
    public async Task ResetEvictionsIsRefusedWhileOtherMutatingWorkRunsAsync(OperationType type)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "steam", ClientIp = "127.0.0.1", Datasource = "Default", IsEvicted = true,
                StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        using var activeCts = new CancellationTokenSource();
        Guid activeId = tracker.RegisterOperation(type, "Active job", activeCts);
        try
        {
            await using var requestContext = new AppDbContext(database.Options);
            StatsController controller = NewStatsController(requestContext, tracker, queue, OperationConflictTestServices.Owner);

            ActionResult<EvictionResetResponse> result = await controller.ResetEvictionsAsync();

            OperationConflictResponse conflict = Assert.IsType<OperationConflictResponse>(
                Assert.IsType<ConflictObjectResult>(result.Result).Value);
            Assert.Equal("errors.conflict.evictionResetBusy", conflict.StageKey);
            Assert.Null(conflict.Error);
            await using var check = new AppDbContext(database.Options);
            Assert.True((await check.Downloads.SingleAsync()).IsEvicted);
        }
        finally
        {
            tracker.CompleteOperation(activeId, success: true);
        }
    }

    [Fact]
    public async Task ResetEvictions_HoldsEvictionScanStartUntilUpdateFinishesAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "steam", ClientIp = "127.0.0.1", Datasource = "Default", IsEvicted = true,
                StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new CleanupCommandGate
        {
            NonQueryStarting = async (command, cancellationToken) =>
            {
                if (command.CommandText.Contains("UPDATE \"Downloads\"", StringComparison.Ordinal))
                {
                    entered.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
            }
        };
        await using var requestContext = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(hold)
            .Options);
        var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        StatsController controller = NewStatsController(
            requestContext, tracker, queue, OperationConflictTestServices.Owner, NewReconciliation(database));

        Task<ActionResult<EvictionResetResponse>> resetTask = controller.ResetEvictionsAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<OperationStartResponse> enqueueTask = queue.EnqueueAsync(
                OperationType.EvictionScan,
                ConflictScope.Bulk(),
                "Eviction Scan",
                () =>
                {
                    scanStarted.TrySetResult();
                    return Task.FromResult<Guid?>(null);
                },
                OperationRequestKey.Plain,
                reportRefusal: false,
                notice: null,
                target: null);

            Task first = await Task.WhenAny(scanStarted.Task, Task.Delay(TimeSpan.FromMilliseconds(250)));
            Assert.NotSame(scanStarted.Task, first);

            release.TrySetResult();
            ActionResult<EvictionResetResponse> resetResult = await resetTask.WaitAsync(TimeSpan.FromSeconds(10));
            EvictionResetResponse reset = Assert.IsType<EvictionResetResponse>(
                Assert.IsType<OkObjectResult>(resetResult.Result).Value);
            Assert.Equal(1, reset.Reset);
            await enqueueTask.WaitAsync(TimeSpan.FromSeconds(5));
            await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            await Record.ExceptionAsync(() => resetTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task ResetEvictions_Returns409QuicklyWhenDownloadsTableIsLockedWithoutBlockingQueueAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        string connectionString;
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "steam", ClientIp = "127.0.0.1", Datasource = "Default", IsEvicted = true,
                StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
            connectionString = seed.Database.GetConnectionString()!;
        }
        await using var holder = new NpgsqlConnection(connectionString);
        await holder.OpenAsync();
        await using NpgsqlTransaction holderTx = await holder.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand("LOCK TABLE \"Downloads\" IN SHARE ROW EXCLUSIVE MODE", holder, holderTx))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }
        try
        {
            DbContextOptions<AppDbContext> retryingOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(connectionString, options => options.EnableRetryOnFailure(3, TimeSpan.Zero, null))
                .Options;
            await using var requestContext = new AppDbContext(retryingOptions);
            var tracker = new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            var queue = new OperationWaitlistService(tracker,
                OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
                NullLogger<OperationWaitlistService>.Instance);
            StatsController controller = NewStatsController(requestContext, tracker, queue, OperationConflictTestServices.Owner);

            var elapsed = Stopwatch.StartNew();
            ActionResult<EvictionResetResponse> result = await controller.ResetEvictionsAsync()
                .WaitAsync(TimeSpan.FromSeconds(8));
            elapsed.Stop();

            OperationConflictResponse conflict = Assert.IsType<OperationConflictResponse>(
                Assert.IsType<ConflictObjectResult>(result.Result).Value);
            Assert.Equal("errors.conflict.evictionResetBusy", conflict.StageKey);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(6), $"Reset waited {elapsed.Elapsed}");

            var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await queue.EnqueueAsync(
                OperationType.CacheSizeScan,
                ConflictScope.Bulk(),
                "Cache File Scan",
                () =>
                {
                    jobStarted.TrySetResult();
                    return Task.FromResult<Guid?>(null);
                },
                OperationRequestKey.Plain,
                reportRefusal: false,
                notice: null,
                target: null).WaitAsync(TimeSpan.FromSeconds(5));
            await jobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await using var check = new AppDbContext(database.Options);
            Assert.True((await check.Downloads.SingleAsync()).IsEvicted);
        }
        finally
        {
            await holderTx.RollbackAsync();
        }
    }

    [Fact]
    public async Task ResetEvictionsClearsTheFlagsWhenNothingRunsAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "steam", ClientIp = "127.0.0.1", Datasource = "Default", IsEvicted = true,
                StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }
        await using var requestContext = new AppDbContext(database.Options);
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        StatsController controller = NewStatsController(
            requestContext, tracker, queue, OperationConflictTestServices.Owner, NewReconciliation(database));

        var result = await controller.ResetEvictionsAsync();

        var reset = Assert.IsType<EvictionResetResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(1, reset.Reset);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetEvictionsNotifiesPrefillPagesAfterRowsChangeAsync(bool hasEvicted)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        if (hasEvicted)
        {
            await using var seed = new AppDbContext(database.Options);
            seed.Downloads.Add(new Download
            {
                Service = "steam", ClientIp = "127.0.0.1", Datasource = "Default", IsEvicted = true,
                SteamAppId = 570, CacheHitBytes = 1024,
                StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow
            });
            seed.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = 570,
                GameName = "Dota 2",
                Service = "steam",
                IsEvicted = true
            });
            await seed.SaveChangesAsync();
        }
        await using var requestContext = new AppDbContext(database.Options);
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
        var queue = new OperationWaitlistService(tracker,
            OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance),
            NullLogger<OperationWaitlistService>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        RecordingNotifications recorder = (RecordingNotifications)(object)notifications;
        bool? rowsResetWhenNotified = null;
        recorder.OnSend = eventName =>
        {
            if (eventName == SignalREvents.PrefillCacheChanged)
            {
                using var check = new AppDbContext(database.Options);
                rowsResetWhenNotified = !check.Downloads.Any(row => row.IsEvicted)
                    && !check.CachedGameDetections.Any(row => row.IsEvicted);
            }
        };
        StatsController controller = NewStatsController(
            requestContext, tracker, queue, OperationConflictTestServices.Owner, NewReconciliation(database), notifications);

        ActionResult<EvictionResetResponse> result = await controller.ResetEvictionsAsync();

        EvictionResetResponse reset = Assert.IsType<EvictionResetResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(hasEvicted ? 1 : 0, reset.Reset);
        Assert.Equal(1, recorder.Sent.Count(eventName => eventName == SignalREvents.PrefillCacheChanged));
        Assert.True(rowsResetWhenNotified);
    }

    /// <summary>
    /// A pending repair rewrites the evicted flags itself, so a reset is refused until the repair
    /// ends and accepted straight after.
    /// </summary>
    [Fact]
    public async Task ResetEvictionsIsRefusedWhileARepairIsPendingAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-eviction-reset-repair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
                root,
                apply: async (_, cancellationToken) =>
                {
                    entered.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    await release.Task.WaitAsync(cancellationToken);
                });
            await using var database = await TestDatabase.CreateAsync();
            await using (var seed = new AppDbContext(database.Options))
            {
                seed.Downloads.Add(new Download
                {
                    Service = "steam", ClientIp = "127.0.0.1", Datasource = "Default", IsEvicted = true,
                    StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow
                });
                await seed.SaveChangesAsync();
            }
            await using var requestContext = new AppDbContext(database.Options);
            var queue = new OperationWaitlistService(harness.Tracker,
                OperationConflictTestServices.Create(harness.Tracker, NullLogger<OperationConflictChecker>.Instance),
                NullLogger<OperationWaitlistService>.Instance);
            StatsController controller = NewStatsController(
                requestContext, harness.Tracker, queue, harness.Owner, NewReconciliation(database));
            var repair = OperationConflictTestServices.NewCacheClearRepair(Guid.NewGuid());
            await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
            await harness.Owner.StartWorkAsync(repair.Id, "alpha", CancellationToken.None);
            await harness.Owner.FinishRepairAsync(repair.Id, success: false, canceled: false, error: "interrupted");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var refused = Assert.IsType<ConflictObjectResult>((await controller.ResetEvictionsAsync()).Result);
            Assert.Equal("errors.conflict.evictionResetBusy", Assert.IsType<OperationConflictResponse>(refused.Value).StageKey);

            // The repair's end is announced off its own stack, so the second reset waits for it.
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Tracker.BlockerCleared += () =>
            {
                if (harness.Owner.GetBlockingRepair() is null) ended.TrySetResult();
            };
            release.TrySetResult();
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var accepted = Assert.IsType<OkObjectResult>((await controller.ResetEvictionsAsync()).Result);
            Assert.Equal(1, Assert.IsType<EvictionResetResponse>(accepted.Value).Reset);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Parks a request behind a live blocker with nothing downloading, starts a download while it
    /// waits, then releases the blocker and returns whatever the promoted delegate threw. This is
    /// the promotion path the queue actually drives, not a direct call to the service.
    /// </summary>
    private static async Task<Exception?> PromoteAndCaptureAsync(
        OperationType type, string name, DownloadSpeedSnapshot snapshot, Func<Task<Guid?>> start)
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var conflictChecker = OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var queue = new OperationWaitlistService(
            tracker, conflictChecker, NullLogger<OperationWaitlistService>.Instance);

        var blockerId = tracker.RegisterOperation(
            OperationType.LogProcessing, "Blocker", new CancellationTokenSource());

        Exception? promotionError = null;
        var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<Guid?> StartAsync()
        {
            try
            {
                return await start();
            }
            catch (Exception ex)
            {
                promotionError = ex;
                throw;
            }
            finally
            {
                promoted.TrySetResult();
            }
        }

        OperationStartResponse waiting = await queue.EnqueueAsync(type, ConflictScope.Bulk(), name, StartAsync,
            OperationConflictTestServices.RequestKeyFor(type));
        Assert.Equal(OperationStartStatus.Queued, waiting.Status);

        MakeBusy(snapshot);
        tracker.CompleteOperation(blockerId, success: true);
        await promoted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        return promotionError;
    }

    private static CacheReconciliationService ReconciliationServiceWith(CacheScanGate gate)
    {
        var service = (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(typeof(CacheReconciliationService));
        SetField(service, "_logger", NullLogger<CacheReconciliationService>.Instance);
        SetField(service, "_cacheScanGate", gate);
        SetEmptyInstance(service, "_evictionScanTerminalStates");
        SetField(service, "_stateService", VisibleClientsStateService());
        // No constructor runs on an uninitialized object, so no field initializer does either, and a
        // refused promoted scan now holds the run by waking its own loop. That wake takes this lock,
        // which every real instance gets from the base class and this one would otherwise reach as
        // null, failing as a timeout in whichever test awaits the run.
        SetField(service, "<IntervalLock>k__BackingField", new object());
        return service;
    }

    /// <summary>
    /// The outcome record is private to the service, so the run is driven and read reflectively.
    /// Reflection means a changed signature shows up as a timeout in whichever test awaits the run
    /// rather than as a compile error, so the argument list is spelled out against the parameters:
    /// context, operationId, token, notice. A scheduled run and a person's own scan are both held.
    /// </summary>
    private static async Task<(bool Success, string? Error, bool Skipped)> RunReconcileAsync(
        CacheReconciliationService service, RunTrigger trigger)
    {
        var reconcile = typeof(CacheReconciliationService).GetMethod(
            "ReconcileCacheFilesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var run = (Task)reconcile.Invoke(
            service,
            [null, Guid.NewGuid(), new RunNotice(NotificationMode.All, trigger), CancellationToken.None])!;
        await run;

        var outcome = run.GetType().GetProperty("Result")!.GetValue(run)!;
        return (
            (bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
            (string?)outcome.GetType().GetProperty("Error")!.GetValue(outcome),
            (bool)outcome.GetType().GetProperty("Skipped")!.GetValue(outcome)!);
    }

    private static IUnifiedOperationTracker OperationTrackerWithNothingRunning()
    {
        var proxy = DispatchProxy.Create<IUnifiedOperationTracker, EmptyOperationTracker>();
        return proxy;
    }

    private sealed class CountingClock(DateTimeOffset now) : TimeProvider
    {
        public long Calls;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref Calls);
            return now;
        }
    }

    private class EmptyOperationTracker : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name == nameof(IUnifiedOperationTracker.GetActiveOperations)
                ? new List<OperationInfo>()
                : null;
    }

    /// <summary>
    /// Records the event names broadcast to every client, so a test can assert on which
    /// announcement was made rather than on a count of calls, and hands back the first payload for
    /// the terminals that are raised off the completing stack rather than returned.
    /// </summary>
    public class RecordingNotifications : DispatchProxy
    {
        private readonly TaskCompletionSource<object?> _firstPayload =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal List<string> Sent { get; } = [];

        internal Action<string>? OnSend { get; set; }

        internal Task<object?> FirstPayload => _firstPayload.Task;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            string eventName = (string)args![0]!;
            Sent.Add(eventName);
            OnSend?.Invoke(eventName);
            _firstPayload.TrySetResult(args.Length > 1 ? args[1] : null);
            return Task.CompletedTask;
        }
    }

    internal static StatsController NewStatsController(
        AppDbContext requestContext,
        IUnifiedOperationTracker tracker,
        IOperationWaitlist queue,
        OperationStateService owner,
        CacheReconciliationService? reconciliation = null,
        ISignalRNotificationService? notifications = null)
    {
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        SetField(controller, "_context", requestContext);
        SetField(controller, "_notifications",
            notifications ?? DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>());
        SetField(controller, "_operationTracker", tracker);
        SetField(controller, "_operationQueue", queue);
        SetField(controller, "_operationStateService", owner);
        SetField(controller, "_reconciliationService", reconciliation);
        return controller;
    }

    /// <summary>
    /// A reset that succeeds also takes the evicted mark off the detected games and services, so the scan service
    /// behind it needs the parts that read and write those rows.
    /// </summary>
    internal static CacheReconciliationService WithDetectionRows(
        CacheReconciliationService reconciliation, TestDatabase database)
    {
        var rows = new GameCacheDetectionDataService(
            database.Factory, NullLogger<GameCacheDetectionDataService>.Instance);
        var detection = (GameCacheDetectionService)RuntimeHelpers.GetUninitializedObject(typeof(GameCacheDetectionService));
        SetField(detection, "_detectionDataService", rows);
        SetField(detection, "_detectionCacheLock", new SemaphoreSlim(1, 1));
        SetField(detection, "_logger", NullLogger<GameCacheDetectionService>.Instance);
        SetField(reconciliation, "_logger", NullLogger<CacheReconciliationService>.Instance);
        SetField(reconciliation, "_cacheDetections", rows);
        SetField(reconciliation, "_evictedDetectionPreservationService", new EvictedDetectionPreservationService());
        SetField(reconciliation, "_gameCacheDetectionService", detection);
        return reconciliation;
    }

    private static CacheReconciliationService NewReconciliation(TestDatabase database) =>
        WithDetectionRows(
            (CacheReconciliationService)RuntimeHelpers.GetUninitializedObject(typeof(CacheReconciliationService)),
            database);
}
