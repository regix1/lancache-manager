using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class EvictionAndDetectionMessageJsonTests(ITestOutputHelper output)
{
    private static readonly Type PhaseContextType = typeof(CacheScanDetectionPhaseTests)
        .GetNestedType("PhaseContext", BindingFlags.NonPublic)!;

    private static readonly FieldInfo DetectionRustField = typeof(GameCacheDetectionService)
        .GetField("_rustProcessHelper", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public async Task ScanProgressWithWalkCountThenEmptyTickMatchesExpectedJsonAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("default", ["access.log"], false));
        CreateDetectorBinary(run.Root);

        var firstWalkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldTickSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sentAfterEmpty = 0;
        int emptyTickWritten = 0;
        EvictionScanProgress? firstWalk = null;
        EvictionScanProgress? heldWalk = null;

        run.Notifications.OnSent = (eventName, value) =>
        {
            if (eventName != SignalREvents.EvictionScanProgress
                || value is not EvictionScanProgress progress
                || progress.StageKey != "signalr.evictionScan.detectingGamesScanned")
            {
                return;
            }

            if (Volatile.Read(ref emptyTickWritten) == 0)
            {
                firstWalk ??= progress;
                firstWalkSent.TrySetResult();
                return;
            }

            if (Interlocked.Increment(ref sentAfterEmpty) >= 2)
            {
                heldWalk ??= progress;
                heldTickSent.TrySetResult();
            }
        };

        var detectionRust = new ScriptedDetectionRust(
            run.Root,
            run.Tracker,
            async (progressFile, onProgressEvent, cancellationToken) =>
            {
                await File.WriteAllTextAsync(
                    progressFile,
                    """{"status":"scanning","stageKey":"signalr.gameDetect.scan.counting","context":{"filesScanned":1234,"gbScanned":5.6,"bytesScanned":6012954214},"percentComplete":5.0}""",
                    cancellationToken);
                await onProgressEvent!(new RustProgressEvent { Event = "progress" });
                // TaskCompletionSource.Task takes no token
                await firstWalkSent.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

                await File.WriteAllTextAsync(
                    progressFile,
                    """{"status":"scanning","stageKey":"signalr.gameDetect.scan.counting","context":{},"percentComplete":10.0}""",
                    cancellationToken);
                Volatile.Write(ref emptyTickWritten, 1);
                await onProgressEvent(new RustProgressEvent { Event = "progress" });
                // TaskCompletionSource.Task takes no token
                await heldTickSent.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

                throw new InvalidOperationException("Walk test stop");
            });
        DetectionRustField.SetValue(run.Detection, detectionRust);

        var scanRust = new CompletingEvictionScanRust(
            run.Root,
            run.Tracker,
            async (scanId, cancellationToken) =>
            {
                await using AppDbContext db = run.Database.Factory.CreateDbContext();
                EvictionScanCheckpoint checkpoint = await db.EvictionScanCheckpoints
                    .SingleAsync(entry => entry.OperationId == scanId, cancellationToken);
                checkpoint.FinalizedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return """{"success":true,"processed":2,"evicted":0,"unEvicted":0}""";
            });
        CacheScanDetectionPhaseTests.PhaseContext.SetField(run.Scan, "_rustProcessHelper", scanRust);

        Guid scanId = run.Scan.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))!.Value;
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, scanId);
        await run.WaitForCompletedRepairAsync(scanId);

        Assert.NotNull(firstWalk);
        Assert.NotNull(heldWalk);
        const string expectedFirst =
            """{"operationId":"ID","status":"running","stageKey":"signalr.evictionScan.detectingGamesScanned","percentComplete":2.45,"processed":0,"totalEstimate":0,"evicted":0,"unEvicted":0,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"filesScanned":1234,"gbScanned":5.6}}""";
        const string expectedHeld =
            """{"operationId":"ID","status":"running","stageKey":"signalr.evictionScan.detectingGamesScanned","percentComplete":3.9,"processed":0,"totalEstimate":0,"evicted":0,"unEvicted":0,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"filesScanned":1234,"gbScanned":5.6}}""";
        Assert.Equal(expectedFirst, NormalizeJson(Serialize(firstWalk!), (scanId, "ID")));
        Assert.Equal(expectedHeld, NormalizeJson(Serialize(heldWalk!), (scanId, "ID")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScanAfterFailedDetectionMatchesExpectedJsonAsync(bool timedOut)
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("default", ["access.log"], false));
        CreateDetectorBinary(run.Root);

        Guid scanId = Guid.Empty;
        var updatedWhileRunning = new List<OperationRun>();
        run.Notifications.OnSent = (eventName, value) =>
        {
            if (eventName == SignalREvents.OperationUpdated
                && value is OperationRun row
                && row.OperationId == scanId
                && row.Status == "running")
            {
                updatedWhileRunning.Add(row);
            }
        };

        var detectionRust = new ScriptedDetectionRust(
            run.Root,
            run.Tracker,
            (_, _, _) => timedOut
                ? Task.FromException(new OperationCanceledException())
                : Task.FromException(new InvalidOperationException("Cache index could not be read")));
        DetectionRustField.SetValue(run.Detection, detectionRust);

        OperationRun? runningRow = null;
        EvictionScanStatusResponse? statusResponse = null;
        int updatedCountAtScanStart = 0;
        var scanRust = new CompletingEvictionScanRust(
            run.Root,
            run.Tracker,
            async (id, cancellationToken) =>
            {
                runningRow = run.Tracker.GetRuns().Runs.Single(item => item.OperationId == id);
                updatedCountAtScanStart = updatedWhileRunning.Count;
                statusResponse = ReadScanStatus(run.Scan, run.Tracker);

                await using AppDbContext db = run.Database.Factory.CreateDbContext();
                EvictionScanCheckpoint checkpoint = await db.EvictionScanCheckpoints
                    .SingleAsync(entry => entry.OperationId == id, cancellationToken);
                checkpoint.Processed = 4;
                checkpoint.Evicted = 1;
                checkpoint.UnEvicted = 2;
                checkpoint.FinalizedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return """{"success":true,"processed":4,"evicted":1,"unEvicted":2}""";
            });
        CacheScanDetectionPhaseTests.PhaseContext.SetField(run.Scan, "_rustProcessHelper", scanRust);

        scanId = run.Scan.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))!.Value;
        EvictionScanComplete terminal = Assert.IsType<EvictionScanComplete>(await run.Notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete complete && complete.OperationId == scanId));
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, scanId);
        await run.WaitForCompletedRepairAsync(scanId);

        EvictionScanProgress scanning = Assert.IsType<EvictionScanProgress>(await run.Notifications.WaitForAsync(
            SignalREvents.EvictionScanProgress,
            value => value is EvictionScanProgress { StageKey: "signalr.evictionScan.scanning" } progress
                && progress.OperationId == scanId));
        OperationRun endedRow = run.Tracker.GetRuns().Runs.Single(item => item.OperationId == scanId);

        output.WriteLine($"timedOut={timedOut} runningOperationUpdatedCount={updatedCountAtScanStart}");
        Assert.NotNull(runningRow);
        Assert.NotNull(statusResponse);
        foreach (OperationRun emitted in updatedWhileRunning)
        {
            output.WriteLine($"OperationUpdated warning JSON: {Serialize(emitted.Warnings)}");
        }

        string expectedProgress = timedOut
            ? """{"operationId":"ID","status":"running","stageKey":"signalr.evictionScan.scanning","percentComplete":0,"processed":0,"totalEstimate":0,"evicted":0,"unEvicted":0,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"detectionStageKey":"signalr.gameDetect.error.timedOut"}}"""
            : """{"operationId":"ID","status":"running","stageKey":"signalr.evictionScan.scanning","percentComplete":0,"processed":0,"totalEstimate":0,"evicted":0,"unEvicted":0,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"detectionError":"Cache index could not be read"}}""";
        string expectedComplete = timedOut
            ? """{"success":true,"operationId":"ID","stageKey":"signalr.evictionScan.complete","processed":4,"evicted":1,"unEvicted":2,"error":null,"context":{"totalProcessed":4,"totalEvicted":1,"totalUnEvicted":2,"detectionStageKey":"signalr.gameDetect.error.timedOut"},"canceled":false,"skipped":false,"status":"completed"}"""
            : """{"success":true,"operationId":"ID","stageKey":"signalr.evictionScan.complete","processed":4,"evicted":1,"unEvicted":2,"error":null,"context":{"totalProcessed":4,"totalEvicted":1,"totalUnEvicted":2,"detectionError":"Cache index could not be read"},"canceled":false,"skipped":false,"status":"completed"}""";

        string expectedStatus = timedOut
            ? """{"isProcessing":true,"status":"running","percentComplete":0,"message":"signalr.evictionScan.scanning","stageKey":"signalr.evictionScan.scanning","context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"detectionStageKey":"signalr.gameDetect.error.timedOut"},"operationId":"ID"}"""
            : """{"isProcessing":true,"status":"running","percentComplete":0,"message":"signalr.evictionScan.scanning","stageKey":"signalr.evictionScan.scanning","context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"detectionError":"Cache index could not be read"},"operationId":"ID"}""";
        string expectedWarning = timedOut
            ? """[{"stageKey":"signalr.gameDetect.error.timedOut","context":{}}]"""
            : """[{"stageKey":"signalr.gameDetect.error.fatal","context":{"errorDetail":"Cache index could not be read"}}]""";
        string expectedRunningRow =
            $$"""{"operationId":"ID","operationType":"evictionScan","name":"Eviction Scan","target":null,"scheduleKey":"cacheReconciliation","status":"running","visibility":"card","percentComplete":0,"message":"signalr.evictionScan.scanning","error":null,"blockedByName":null,"blockedByOperationType":null,"blockedByTarget":null,"blockedByTargetKind":null,"blockedByDatasource":null,"previousOperationId":null,"parentOperationId":null,"nextOperationId":null,"warnings":{{expectedWarning}},"retained":false,"closed":false,"repairing":false,"repairError":null,"repairFailureReason":null,"fullRepair":false,"consecutiveFailures":0,"latestRunSucceeded":false,"scheduleId":null,"serviceId":null,"liveIngest":false,"integrationLogin":false,"ownerSessionId":null,"completedRevision":null,"startedAt":"TIME","revision":0,"scanMode":null,"blockedByFullRepair":false,"scanThreshold":null,"scanLookbackDays":null,"waitingForDownload":false,"failedDatasource":null,"datasource":null,"databaseError":null,"failureReason":null,"waitingForLogLock":false,"targetKind":null,"targetKey":null,"resultExpiresAt":null,"filesDeleted":null,"bytesFreed":null}""";
        string expectedEndedRow =
            $$"""{"operationId":"ID","operationType":"evictionScan","name":"Eviction Scan","target":null,"scheduleKey":"cacheReconciliation","status":"completed","visibility":"card","percentComplete":100,"message":"signalr.generic.complete","error":null,"blockedByName":null,"blockedByOperationType":null,"blockedByTarget":null,"blockedByTargetKind":null,"blockedByDatasource":null,"previousOperationId":null,"parentOperationId":null,"nextOperationId":null,"warnings":{{expectedWarning}},"retained":true,"closed":false,"repairing":false,"repairError":null,"repairFailureReason":null,"fullRepair":false,"consecutiveFailures":0,"latestRunSucceeded":false,"scheduleId":null,"serviceId":null,"liveIngest":false,"integrationLogin":false,"ownerSessionId":null,"completedRevision":0,"startedAt":"TIME","revision":0,"scanMode":null,"blockedByFullRepair":false,"scanThreshold":null,"scanLookbackDays":null,"waitingForDownload":false,"failedDatasource":null,"datasource":null,"databaseError":null,"failureReason":null,"waitingForLogLock":false,"targetKind":null,"targetKey":null,"resultExpiresAt":null,"filesDeleted":null,"bytesFreed":null}""";

        Assert.Equal(expectedProgress, NormalizeJson(Serialize(scanning), (scanId, "ID")));
        Assert.Equal(expectedComplete, NormalizeJson(Serialize(terminal), (scanId, "ID")));
        Assert.Equal(expectedStatus, NormalizeJson(Serialize(statusResponse!), (scanId, "ID")));
        Assert.Equal(expectedRunningRow, NormalizeJson(Serialize(runningRow!), (scanId, "ID")));
        Assert.Equal(expectedEndedRow, NormalizeJson(Serialize(endedRow), (scanId, "ID")));
        if (updatedWhileRunning.Count > 0)
        {
            Assert.Equal(expectedWarning, Serialize(updatedWhileRunning[^1].Warnings));
        }
    }

    [Fact]
    public async Task FailedScanWithTextMatchesExpectedJsonAndLogErrorAsync()
    {
        using var ctx = (IDisposable)Activator.CreateInstance(PhaseContextType)!;
        var scan = (CacheReconciliationService)PhaseContextType.GetProperty("Scan")!.GetValue(ctx)!;
        var fakeTracker = (CacheScanDetectionPhaseTests.FakeTracker)PhaseContextType.GetProperty("Tracker")!.GetValue(ctx)!;
        var notifications = (CacheScanDetectionPhaseTests.RecordingNotifications)PhaseContextType.GetProperty("Notifications")!.GetValue(ctx)!;
        object state = PhaseContextType.GetProperty("State")!.GetValue(ctx)!;
        object datasources = PhaseContextType.GetProperty("Datasources")!.GetValue(ctx)!;
        var root = (string)PhaseContextType.GetProperty("Root")!.GetValue(ctx)!;

        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_operationTracker", tracker);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_stateService", state);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_datasourceService", datasources);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_cacheScanGate", Idle());
        CacheScanDetectionPhaseTests.PhaseContext.SetField(
            scan,
            "_rustProcessHelper",
            new FailingOutputEvictionRust(
                root,
                exitCode: 1,
                output: """{"success":false,"processed":0,"evicted":0,"unEvicted":0,"filesOnDisk":0,"error":"database connection lost"}""",
                error: "database connection lost\n"));

        Guid scanId = scan.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))!.Value;
        OperationInfo detection = await fakeTracker.WaitForOperationAsync(OperationType.GameDetection);
        await (Task)PhaseContextType.GetMethod("CompleteDetectionAsync")!.Invoke(ctx, [detection.Id])!;

        EvictionScanComplete terminal = Assert.IsType<EvictionScanComplete>(await notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete complete && complete.OperationId == scanId));
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, scanId);
        OperationRun endedRow = tracker.GetRuns().Runs.Single(item => item.OperationId == scanId);

        const string expectedComplete =
            """{"success":false,"operationId":"ID","stageKey":"signalr.evictionScan.error.fatal","processed":0,"evicted":0,"unEvicted":0,"error":null,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"errorDetail":"database connection lost"},"canceled":false,"skipped":false,"status":"failed"}""";
        const string expectedRow =
            """{"operationId":"ID","operationType":"evictionScan","name":"Eviction Scan","target":null,"scheduleKey":"cacheReconciliation","status":"failed","visibility":"card","percentComplete":0,"message":"signalr.evictionScan.error.fatal","error":"signalr.evictionScan.error.fatal","blockedByName":null,"blockedByOperationType":null,"blockedByTarget":null,"blockedByTargetKind":null,"blockedByDatasource":null,"previousOperationId":null,"parentOperationId":null,"nextOperationId":null,"warnings":[],"retained":true,"closed":false,"repairing":false,"repairError":null,"repairFailureReason":null,"fullRepair":false,"consecutiveFailures":0,"latestRunSucceeded":false,"scheduleId":null,"serviceId":null,"liveIngest":false,"integrationLogin":false,"ownerSessionId":null,"completedRevision":0,"startedAt":"TIME","revision":0,"scanMode":null,"blockedByFullRepair":false,"scanThreshold":null,"scanLookbackDays":null,"waitingForDownload":false,"failedDatasource":null,"datasource":null,"databaseError":null,"failureReason":{"stageKey":"signalr.evictionScan.error.fatal","context":{"errorDetail":"database connection lost"}},"waitingForLogLock":false,"targetKind":null,"targetKey":null,"resultExpiresAt":null,"filesDeleted":null,"bytesFreed":null}""";

        Assert.Equal(expectedComplete, NormalizeJson(Serialize(terminal), (scanId, "ID")));
        Assert.Equal(expectedRow, NormalizeJson(Serialize(endedRow), (scanId, "ID")));
        Assert.Equal("database connection lost", ((IOperationComplete)terminal).Error);
    }

    [Fact]
    public async Task RefusedScanMatchesExpectedJsonAndLogErrorAsync()
    {
        using var ctx = (IDisposable)Activator.CreateInstance(PhaseContextType)!;
        var scan = (CacheReconciliationService)PhaseContextType.GetProperty("Scan")!.GetValue(ctx)!;
        var fakeTracker = (CacheScanDetectionPhaseTests.FakeTracker)PhaseContextType.GetProperty("Tracker")!.GetValue(ctx)!;
        var notifications = (CacheScanDetectionPhaseTests.RecordingNotifications)PhaseContextType.GetProperty("Notifications")!.GetValue(ctx)!;
        object state = PhaseContextType.GetProperty("State")!.GetValue(ctx)!;
        var datasources = (DatasourceService)PhaseContextType.GetProperty("Datasources")!.GetValue(ctx)!;

        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_operationTracker", tracker);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_stateService", state);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_datasourceService", datasources);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_cacheScanGate", Idle());

        ResolvedDatasource source = Assert.Single(datasources.GetDatasources());
        File.Delete(Path.Combine(source.LogPath, "access.log"));

        Guid scanId = scan.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))!.Value;
        EvictionScanComplete terminal = Assert.IsType<EvictionScanComplete>(await notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete complete && complete.OperationId == scanId));
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(tracker, scanId);
        Assert.Empty(fakeTracker.Waiting);

        const string expectedComplete =
            """{"success":false,"operationId":"ID","stageKey":"signalr.evictionScan.capabilityRefused","processed":0,"evicted":0,"unEvicted":0,"error":null,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0},"canceled":false,"skipped":false,"status":"failed"}""";
        Assert.Equal(expectedComplete, NormalizeJson(Serialize(terminal), (scanId, "ID")));
        Assert.Equal("signalr.evictionScan.capabilityRefused", ((IOperationComplete)terminal).Error);
    }

    [Fact]
    public async Task PlainTextFailureWithoutReasonLogsPlainTextAsync()
    {
        using var ctx = (IDisposable)Activator.CreateInstance(PhaseContextType)!;
        var scan = (CacheReconciliationService)PhaseContextType.GetProperty("Scan")!.GetValue(ctx)!;
        var notifications = (CacheScanDetectionPhaseTests.RecordingNotifications)PhaseContextType.GetProperty("Notifications")!.GetValue(ctx)!;
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(scan, "_operationTracker", tracker);

        Guid scanId = (Guid)PhaseContextType.GetMethod("RegisterScan")!.Invoke(ctx, [new RunNotice(NotificationMode.All, RunTrigger.Manual)])!;
        tracker.CompleteOperation(scanId, success: false, error: "Plain failure without reason");

        EvictionScanComplete terminal = Assert.IsType<EvictionScanComplete>(await notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete complete && complete.OperationId == scanId));

        const string expectedComplete =
            """{"success":false,"operationId":"ID","stageKey":"signalr.evictionScan.error.fatal","processed":0,"evicted":0,"unEvicted":0,"error":null,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"errorDetail":"Plain failure without reason"},"canceled":false,"skipped":false,"status":"failed"}""";
        Assert.Equal(expectedComplete, NormalizeJson(Serialize(terminal), (scanId, "ID")));
        Assert.Equal("Plain failure without reason", ((IOperationComplete)terminal).Error);
    }

    [Fact]
    public async Task CanceledScanMatchesExpectedJsonAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("default", ["access.log"], false));
        CreateDetectorBinary(run.Root);

        var detectionRust = new ScriptedDetectionRust(
            run.Root,
            run.Tracker,
            (_, _, _) => Task.FromException(new InvalidOperationException("Stopped before scan")));
        DetectionRustField.SetValue(run.Detection, detectionRust);

        var scanRust = new CompletingEvictionScanRust(
            run.Root,
            run.Tracker,
            async (scanId, cancellationToken) =>
            {
                run.Tracker.CancelOperation(scanId);
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                return """{"success":false,"processed":0,"evicted":0,"unEvicted":0}""";
            });
        CacheScanDetectionPhaseTests.PhaseContext.SetField(run.Scan, "_rustProcessHelper", scanRust);

        Guid scanId = run.Scan.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))!.Value;
        EvictionScanComplete terminal = Assert.IsType<EvictionScanComplete>(await run.Notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete complete && complete.OperationId == scanId));
        await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, scanId);

        const string expectedComplete =
            """{"success":false,"operationId":"ID","stageKey":"signalr.evictionScan.canceled","processed":0,"evicted":0,"unEvicted":0,"error":null,"context":{"totalProcessed":0,"totalEvicted":0,"totalUnEvicted":0,"detectionError":"Stopped before scan"},"canceled":true,"skipped":false,"status":"canceled"}""";
        Assert.Equal(expectedComplete, NormalizeJson(Serialize(terminal), (scanId, "ID")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoredScanAfterRestartMatchesExpectedJsonAsync(bool hasSavedReason)
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(("default", ["access.log"], false));

        Guid scanId = Guid.NewGuid();
        string repairJson = hasSavedReason
            ? $$$"""{"Id":"{{{scanId}}}","Type":"EvictionScan","Name":"Eviction Scan","StartedAt":"2026-12-27T00:00:00Z","Outcome":"Failed","Error":"signalr.evictionScan.error.fatal","FailureReason":{"StageKey":"signalr.evictionScan.error.fatal","Context":{"errorDetail":"Saved scan failure"}},"EvictionScan":{"Processed":5,"Evicted":1,"UnEvicted":2,"DetectionError":"Cache index could not be read"}}"""
            : $$$"""{"Id":"{{{scanId}}}","Type":"EvictionScan","Name":"Eviction Scan","StartedAt":"2026-12-27T00:00:00Z","Outcome":"Failed","Error":"Legacy plain failure","EvictionScan":{"Processed":5,"Evicted":1,"UnEvicted":2,"DetectionStageKey":"signalr.gameDetect.error.timedOut"}}""";
        OperationRepair repair = JsonSerializer.Deserialize<OperationRepair>(repairJson)!;

        await run.Scan.RestoreRepairAsync(repair, CancellationToken.None);
        CacheClearRestoredWordingTests.CompleteRunFromRecord.Invoke(run.Repairs, [repair]);

        EvictionScanComplete terminal = Assert.IsType<EvictionScanComplete>(await run.Notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete complete && complete.OperationId == scanId));

        string expectedComplete = hasSavedReason
            ? """{"success":false,"operationId":"ID","stageKey":"signalr.evictionScan.error.fatal","processed":5,"evicted":1,"unEvicted":2,"error":null,"context":{"totalProcessed":5,"totalEvicted":1,"totalUnEvicted":2,"detectionError":"Cache index could not be read","errorDetail":"Saved scan failure"},"canceled":false,"skipped":false,"status":"failed"}"""
            : """{"success":false,"operationId":"ID","stageKey":"signalr.evictionScan.error.fatal","processed":5,"evicted":1,"unEvicted":2,"error":null,"context":{"totalProcessed":5,"totalEvicted":1,"totalUnEvicted":2,"detectionStageKey":"signalr.gameDetect.error.timedOut","errorDetail":"Legacy plain failure"},"canceled":false,"skipped":false,"status":"failed"}""";
        Assert.Equal(expectedComplete, NormalizeJson(Serialize(terminal), (scanId, "ID")));
    }

    [Theory]
    [InlineData("full", false, """{"success":true,"operationId":"ID","stageKey":"signalr.gameDetect.complete.full","status":"completed","canceled":false,"totalGamesDetected":1,"totalServicesDetected":0,"newGamesCount":null,"timestamp":"TIME","context":{"totalGamesDetected":1},"error":null,"parentOperationId":null}""")]
    [InlineData("quickWithNewGames", true, """{"success":true,"operationId":"ID","stageKey":"signalr.gameDetect.complete.newGames","status":"completed","canceled":false,"totalGamesDetected":2,"totalServicesDetected":0,"newGamesCount":1,"timestamp":"TIME","context":{"newGamesCount":1,"totalGamesDetected":2},"error":null,"parentOperationId":null}""")]
    [InlineData("quickWithoutNewGames", true, """{"success":true,"operationId":"ID","stageKey":"signalr.gameDetect.complete.noNewGames","status":"completed","canceled":false,"totalGamesDetected":1,"totalServicesDetected":0,"newGamesCount":0,"timestamp":"TIME","context":{"newGamesCount":0,"totalGamesDetected":1},"error":null,"parentOperationId":null}""")]
    [InlineData("failedWithText", false, """{"success":false,"operationId":"ID","stageKey":"signalr.generic.failed","status":"failed","canceled":false,"totalGamesDetected":0,"totalServicesDetected":0,"newGamesCount":null,"timestamp":"TIME","context":{"errorDetail":"Detector broke"},"error":"Detector broke","parentOperationId":null}""")]
    [InlineData("timedOut", false, """{"success":false,"operationId":"ID","stageKey":"signalr.gameDetect.error.timedOut","status":"failed","canceled":false,"totalGamesDetected":0,"totalServicesDetected":0,"newGamesCount":null,"timestamp":"TIME","context":{"errorDetail":"signalr.gameDetect.error.timedOut"},"error":"signalr.gameDetect.error.timedOut","parentOperationId":null}""")]
    [InlineData("refused", false, """{"success":false,"operationId":"ID","stageKey":"errors.corruption.keySchemeUnavailable","status":"failed","canceled":false,"totalGamesDetected":0,"totalServicesDetected":0,"newGamesCount":null,"timestamp":"TIME","context":{"errorDetail":"errors.corruption.keySchemeUnavailable"},"error":"errors.corruption.keySchemeUnavailable","parentOperationId":null}""")]
    public async Task GameDetectionEndingMatchesExpectedJsonAsync(string scenario, bool incremental, string expectedJson)
    {
        await using GameDetectionVisibilityRaceTests.DetectionRun run =
            await GameDetectionVisibilityRaceTests.DetectionRun.CreateAsync();

        if (incremental)
        {
            await using AppDbContext seed = run.CreateContext();
            seed.CachedGameDetections.Add(new CachedGameDetection
            {
                SteamAppId = 440,
                GameName = "Team Fortress 2",
                Service = "steam",
                CacheFilesFound = 1,
                TotalSizeBytes = 1024,
                IsEvicted = false
            });
            await seed.SaveChangesAsync();
        }

        run.Measure = scenario switch
        {
            "quickWithNewGames" => (_, _) => ([new GameCacheInfo
            {
                SteamAppId = 570,
                GameName = "Dota 2",
                CacheFilesFound = 1,
                TotalSizeBytes = 1024,
                Service = "steam"
            }], []),
            "quickWithoutNewGames" => (_, _) => ([], []),
            "failedWithText" => (_, _) => throw new InvalidOperationException("Detector broke"),
            "timedOut" => (_, _) => throw new OperationCanceledException(),
            "refused" => (_, _) => throw new ValidationException("Missing key scheme")
            {
                StageKey = "errors.corruption.keySchemeUnavailable"
            },
            _ => null
        };

        var received = new TaskCompletionSource<SignalRNotifications.GameDetectionComplete>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, object?, Task>? previousOnSend = run.Notifications.OnSend;
        run.Notifications.OnSend = (eventName, value) =>
        {
            if (eventName == SignalREvents.GameDetectionComplete
                && value is SignalRNotifications.GameDetectionComplete complete)
            {
                received.TrySetResult(complete);
            }
            return previousOnSend is null ? Task.CompletedTask : previousOnSend(eventName, value);
        };

        Guid? operationId = await run.Detection.StartDetectionAsync(
            new RunNotice(NotificationMode.All, RunTrigger.Manual),
            incremental: incremental);
        Assert.NotNull(operationId);

        SignalRNotifications.GameDetectionComplete ended = await received.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await run.WaitForTerminalAsync(operationId!.Value);

        Assert.Equal(expectedJson, NormalizeJson(Serialize(ended), (operationId.Value, "ID")));
    }

    [Fact]
    public async Task RestoredQuickDetectionEndsWithMessageAndNewGamesCountAsync()
    {
        await using CacheFileCountBackgroundTests.CountRunHarness harness =
            await CacheFileCountBackgroundTests.CountRunHarness.CreateAsync();

        const string savedMetricsJson = """
            {
              "ScanType": "Incremental",
              "CompletionStageKey": "signalr.gameDetect.complete.newGames",
              "TotalGamesDetected": 5,
              "TotalServicesDetected": 1,
              "NewGamesCount": 3,
              "CompletionContext": {
                "newGamesCount": 3,
                "totalGamesDetected": 5
              },
              "StartTime": "2026-12-27T00:00:00Z"
            }
            """;
        GameDetectionMetrics metrics = JsonSerializer.Deserialize<GameDetectionMetrics>(savedMetricsJson)!;
        var saved = new OperationRepair
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameDetection,
            Name = "Game Detection",
            StartedAt = DateTime.UtcNow,
            Outcome = OperationStatus.Completed,
            GameDetection = metrics
        };

        await harness.Detection.RestoreRepairAsync(saved, CancellationToken.None);
        harness.Tracker.CompleteOperation(saved.Id, success: true, canceled: false);

        ScheduledRunReporterTests.CapturedEvent sent = await harness.Notifications
            .WhenEventAsync(SignalREvents.GameDetectionComplete)
            .WaitAsync(TimeSpan.FromSeconds(5));
        SignalRNotifications.GameDetectionComplete ended = Assert.IsType<SignalRNotifications.GameDetectionComplete>(sent.Payload);

        const string expectedJson =
            """{"success":true,"operationId":"ID","stageKey":"signalr.gameDetect.complete.newGames","status":"completed","canceled":false,"totalGamesDetected":5,"totalServicesDetected":1,"newGamesCount":3,"timestamp":"TIME","context":{"newGamesCount":3,"totalGamesDetected":5},"error":null,"parentOperationId":null}""";
        Assert.Equal(expectedJson, NormalizeJson(Serialize(ended), (saved.Id, "ID")));
    }

    private static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, OperationStatusAliasTests.HubJsonOptions);

    private static string NormalizeJson(string json, params (Guid Id, string Token)[] replacements)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteNormalized(writer, document.RootElement, propertyName: null, replacements);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteNormalized(
        Utf8JsonWriter writer,
        JsonElement element,
        string? propertyName,
        (Guid Id, string Token)[] replacements)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteNormalized(writer, property.Value, property.Name, replacements);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteNormalized(writer, item, propertyName: null, replacements);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                string text = element.GetString()!;
                if (propertyName is "timestamp" or "startedAt")
                {
                    writer.WriteStringValue("TIME");
                    return;
                }
                foreach ((Guid id, string token) in replacements)
                {
                    if (string.Equals(text, id.ToString(), StringComparison.OrdinalIgnoreCase))
                    {
                        writer.WriteStringValue(token);
                        return;
                    }
                }
                writer.WriteStringValue(text);
                break;
            case JsonValueKind.Number:
                if (propertyName is "revision" or "completedRevision")
                {
                    writer.WriteNumberValue(0);
                    return;
                }
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static EvictionScanStatusResponse ReadScanStatus(
        CacheReconciliationService scan,
        IUnifiedOperationTracker tracker)
    {
        var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
        typeof(StatsController).GetField("_reconciliationService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(controller, scan);
        typeof(StatsController).GetField("_operationTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(controller, tracker);
        return Assert.IsType<EvictionScanStatusResponse>(
            Assert.IsType<OkObjectResult>(controller.EvictionScanStatus().Result).Value);
    }

    private static void CreateDetectorBinary(string root)
    {
        string detector = new CacheScanDetectionPhaseTests.TempDirPathResolver(root).GetRustGameDetectorPath();
        Directory.CreateDirectory(Path.GetDirectoryName(detector)!);
        File.WriteAllText(detector, string.Empty);
    }

    private sealed class ScriptedDetectionRust(
        string root,
        IUnifiedOperationTracker tracker,
        Func<string, Func<RustProgressEvent, Task>?, CancellationToken, Task> run) : RustProcessHelper(
        NullLogger<RustProcessHelper>.Instance,
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        new CacheScanDetectionPhaseTests.TempDirPathResolver(root),
        tracker)
    {
        public override async Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            System.Diagnostics.ProcessStartInfo process,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            Match match = Regex.Match(process.Arguments, "--progress-file \"([^\"]+)\"");
            Assert.True(match.Success, $"Missing --progress-file argument: {process.Arguments}");
            await run(match.Groups[1].Value, onProgressEvent, cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        }
    }

    private sealed class CompletingEvictionScanRust(
        string root,
        IUnifiedOperationTracker tracker,
        Func<Guid, CancellationToken, Task<string>> run) : RustProcessHelper(
        NullLogger<RustProcessHelper>.Instance,
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        new CacheScanDetectionPhaseTests.TempDirPathResolver(root),
        tracker)
    {
        public override async Task<RustExecutionResult> RunEvictionScanAsync(
            string datasourceConfigPath,
            string? progressFile = null,
            Guid? operationId = null,
            Func<RustProgressEvent, Task>? onProgressEvent = null,
            Guid? scanId = null,
            string? repairPath = null,
            CancellationToken cancellationToken = default)
        {
            string resultJson = await run(Assert.IsType<Guid>(scanId), cancellationToken);
            return new RustExecutionResult
            {
                Success = true,
                Data = resultJson
            };
        }
    }

    private sealed class FailingOutputEvictionRust : RustProcessHelper
    {
        private readonly ProcessExecutionResult _ending;

        public FailingOutputEvictionRust(string root, int exitCode, string output, string error)
            : base(
                NullLogger<RustProcessHelper>.Instance,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                new CacheScanDetectionPhaseTests.TempDirPathResolver(root),
                operationTracker: null!)
        {
            var paths = new CacheScanDetectionPhaseTests.TempDirPathResolver(root);
            string binary = paths.GetRustEvictionScanPath();
            Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
            File.WriteAllText(binary, string.Empty);
            _ending = new ProcessExecutionResult
            {
                ExitCode = exitCode,
                Output = output,
                Error = error
            };
        }

        public override Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            System.Diagnostics.ProcessStartInfo process,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
            => Task.FromResult(_ending);
    }
}
