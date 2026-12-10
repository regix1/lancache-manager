using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LancacheManager.Tests;

public class OperationConflictCheckerTests
{
    [Fact]
    public async Task Blocks_EveryNewOperation_When_DownloadHistoryUpgrade_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        var blockerId = RegisterBulkOperation(
            tracker.Tracker,
            OperationType.DownloadHistoryUpgrade,
            "Upgrading download history");

        var operationTypes = Enum.GetValues<OperationType>();
        for (var index = 0; index < operationTypes.Length; index++)
        {
            var requestedType = operationTypes[index];
            var requestedScope = index % 2 == 0
                ? ConflictScope.Bulk()
                : ConflictScope.NamedGame("blizzard", "Diablo IV");

            var response = await tracker.Checker.CheckAsync(
                requestedType,
                requestedScope,
                CancellationToken.None);

            Assert.NotNull(response);
            Assert.Equal("OPERATION_CONFLICT", response!.Code);
            Assert.Equal("errors.conflict.downloadHistoryUpgradeActive", response.StageKey);
            Assert.False(string.IsNullOrWhiteSpace(response.StageKey));
            Assert.Null(response.Error);
            Assert.Equal(blockerId, response.ActiveOperationId);
            Assert.Equal(nameof(OperationType.DownloadHistoryUpgrade), response.ActiveOperationType);
            Assert.Equal("bulk", response.ActiveOperationScope);
        }
    }

    [Fact]
    public async Task Blocks_DownloadHistoryUpgrade_When_AnyOperation_IsActiveAsync()
    {
        foreach (var activeType in Enum.GetValues<OperationType>())
        {
            using var tracker = new TrackerHarness();
            var blockerId = RegisterBulkOperation(tracker.Tracker, activeType, activeType.ToString());

            var response = await tracker.Checker.CheckAsync(
                OperationType.DownloadHistoryUpgrade,
                ConflictScope.Bulk(),
                CancellationToken.None);

            Assert.NotNull(response);
            Assert.Equal("OPERATION_CONFLICT", response!.Code);
            Assert.Equal(
                activeType == OperationType.DownloadHistoryUpgrade
                    ? "errors.conflict.downloadHistoryUpgradeActive"
                    : "errors.conflict.globalOperationActive",
                response.StageKey);
            Assert.False(string.IsNullOrWhiteSpace(response.StageKey));
            Assert.Null(response.Error);
            Assert.Equal(blockerId, response.ActiveOperationId);
            Assert.Equal(activeType.ToString(), response.ActiveOperationType);
            Assert.Equal("bulk", response.ActiveOperationScope);
        }
    }

    [Fact]
    public async Task Waiting_DownloadHistoryUpgrade_DoesNotBlockAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(
            tracker.Tracker,
            OperationType.DownloadHistoryUpgrade,
            "Upgrading download history",
            OperationStatus.Queued);

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Theory]
    [InlineData(OperationType.CacheClearing, OperationType.GameDetection,
        "Cannot start GameDetection: a CacheClearing operation is in progress.")]
    [InlineData(OperationType.DatabaseReset, OperationType.GameDetection,
        "Cannot start GameDetection: a DatabaseReset operation is in progress.")]
    [InlineData(OperationType.LogProcessing, OperationType.CacheClearing,
        "Cannot start CacheClearing: another operation (LogProcessing) is still running.")]
    [InlineData(OperationType.LogProcessing, OperationType.DatabaseReset,
        "Cannot start DatabaseReset: another operation (LogProcessing) is still running.")]
    public async Task ExistingGlobalConflictsKeepLegacyEnglishErrorAsync(
        OperationType activeType,
        OperationType requestedType,
        string expectedError)
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, activeType, activeType.ToString());

        var response = await tracker.Checker.CheckAsync(
            requestedType,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.globalOperationActive", response!.StageKey);
        Assert.Equal(expectedError, response.Error);

        var json = JsonSerializer.Serialize(response, ConflictJsonOptions());
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expectedError, document.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.EvictionScan)]
    [InlineData(OperationType.GameDetection)]
    public async Task Allows_LogProcessing_Beside_ActiveOperationAsync(OperationType activeType)
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, activeType, activeType.ToString());

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.Null(response);
    }

    // The live ingest and the log position reset keep today's rule: they step aside for no job but
    // another log pass.
    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.EvictionScan)]
    [InlineData(OperationType.GameDetection)]
    [InlineData(OperationType.CacheClearing)]
    [InlineData(OperationType.DatabaseReset)]
    [InlineData(OperationType.DownloadHistoryUpgrade)]
    public async Task CheckForLogPass_Allows_Beside_ActiveOperationAsync(OperationType activeType)
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, activeType, activeType.ToString());

        Assert.Null(await tracker.Checker.CheckForLogPassAsync(CancellationToken.None));
    }

    // Another log pass is the one job the live ingest and the log position reset step aside for.
    [Fact]
    public async Task CheckForLogPass_Blocks_When_LogProcessing_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        var blockerId = RegisterBulkOperation(tracker.Tracker, OperationType.LogProcessing, "Log Processing");

        var response = await tracker.Checker.CheckForLogPassAsync(CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal(blockerId, response!.ActiveOperationId);
    }

    // A manual log run waits for a running cache clear, database reset or history upgrade like any
    // other job, so it never starts beside one.
    [Theory]
    [InlineData(OperationType.CacheClearing, "errors.conflict.globalOperationActive")]
    [InlineData(OperationType.DatabaseReset, "errors.conflict.globalOperationActive")]
    [InlineData(OperationType.DownloadHistoryUpgrade, "errors.conflict.downloadHistoryUpgradeActive")]
    public async Task Blocks_LogProcessing_When_GlobalOperation_IsActiveAsync(OperationType activeType, string stageKey)
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, activeType, activeType.ToString());

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal(activeType.ToString(), response!.ActiveOperationType);
        Assert.Equal(stageKey, response.StageKey);
    }

    [Fact]
    public async Task Allows_LogProcessing_Beside_GameDetectionAndGameRemovalAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.GameDetection, "Game Detection");
        RegisterNamedGameRemoval(tracker.Tracker, service: "blizzard", gameName: "Diablo IV");

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task UpgradeConflictSerializationOmitsLegacyEnglishErrorAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(
            tracker.Tracker,
            OperationType.DownloadHistoryUpgrade,
            "Upgrading download history");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameRemoval,
            ConflictScope.NamedGame("blizzard", "Diablo IV"),
            CancellationToken.None);

        Assert.NotNull(response);
        var json = JsonSerializer.Serialize(response, ConflictJsonOptions());
        using var document = JsonDocument.Parse(json);
        Assert.Equal("OPERATION_CONFLICT", document.RootElement.GetProperty("code").GetString());
        Assert.Equal(
            "errors.conflict.downloadHistoryUpgradeActive",
            document.RootElement.GetProperty("stageKey").GetString());
        Assert.False(document.RootElement.TryGetProperty("error", out _));
    }


    [Fact]
    public async Task ExpectedConflict_IsLoggedAtDebug_NotInformationAsync()
    {
        var logger = new CapturingLogger<OperationConflictChecker>();
        using var tracker = new TrackerHarness(logger);
        RegisterBulkOperation(tracker.Tracker, OperationType.CacheSizeScan, "Cache Size Scan");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal([LogLevel.Debug], logger.Levels);
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.DatabaseReset)]
    [InlineData(OperationType.DownloadHistoryUpgrade)]
    public async Task RepairingRecordBlocksAffectedWorkWithOriginalOperationIdAsync(
        OperationType requestedType)
    {
        using var tracker = new TrackerHarness();
        var repairId = await tracker.AddRepairBlockerAsync();

        var response = await tracker.Checker.CheckAsync(
            requestedType,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal(repairId, response!.ActiveOperationId);
        Assert.Equal(nameof(OperationType.CacheClearing), response.ActiveOperationType);
        Assert.Equal("repair", response.ActiveOperationScope);
        Assert.Equal(true, response.Context!["repairPending"]);
    }

    [Fact]
    public async Task Allows_LogProcessing_When_Repair_IsRepairingAsync()
    {
        using var tracker = new TrackerHarness();
        await tracker.AddRepairBlockerAsync();

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task PendingRepairOutcomeBlocksGameRemovalAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-conflict-pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var state = OperationRepairTests.CreateFailingStateService(root);
            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
                root,
                stateService: state,
                waitUntil: (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken));
            var checker = new OperationConflictChecker(
                harness.Tracker,
                harness.Owner,
                NullLogger<OperationConflictChecker>.Instance);
            var repair = OperationConflictTestServices.NewCacheClearRepair(Guid.NewGuid());
            await harness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
            await harness.Owner.StartWorkAsync(repair.Id, "alpha", CancellationToken.None);
            state.FailNextRepairWrite = true;
            await harness.Owner.FinishRepairAsync(repair.Id, success: false, canceled: false, error: "interrupted");

            var response = await checker.CheckAsync(
                OperationType.GameRemoval,
                ConflictScope.NamedGame("blizzard", "Diablo IV"),
                CancellationToken.None);

            Assert.NotNull(response);
            Assert.Equal(repair.Id, response!.ActiveOperationId);
            Assert.Equal("repair", response.ActiveOperationScope);
            Assert.Equal(true, response.Context!["repairPending"]);
            Assert.Equal(OperationRepairPhase.Running, Assert.Single(harness.Owner.GetPendingRepairs()).Phase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Blocks_ServiceRemoval_When_ServiceScopedEvictionRemoval_IsActive_ForSameServiceAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterEvictionRemoval(tracker.Tracker, scope: "service", key: "steam");

        var response = await tracker.Checker.CheckAsync(
            OperationType.ServiceRemoval,
            ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.serviceWideActive", response!.StageKey);
        Assert.Equal("service:steam", response.ActiveOperationScope);
        Assert.Equal(nameof(OperationType.EvictionRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Blocks_CorruptionRemoval_When_ServiceRemoval_IsActive_ForSameServiceAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterServiceRemoval(tracker.Tracker, serviceName: "steam");

        var response = await tracker.Checker.CheckAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.serviceWideActive", response!.StageKey);
        Assert.Equal("service:steam", response.ActiveOperationScope);
        Assert.Equal(nameof(OperationType.ServiceRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Blocks_CorruptionDetection_When_ServiceRemoval_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterServiceRemoval(tracker.Tracker, serviceName: "steam");

        var response = await tracker.Checker.CheckAsync(
            OperationType.CorruptionDetection,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.overlappingEntity", response!.StageKey);
        Assert.Equal(nameof(OperationType.ServiceRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Allows_ServiceScopedCrossTypeRemoval_When_ServiceDiffersAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterServiceRemoval(tracker.Tracker, serviceName: "steam");

        var response = await tracker.Checker.CheckAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("epicgames"),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task Blocks_LogRemoval_When_SameServiceLogRemoval_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterLogRemoval(tracker.Tracker, serviceName: "steam");

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogRemoval,
            ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.duplicate", response!.StageKey);
        Assert.Equal("service:steam", response.ActiveOperationScope);
        Assert.Equal(nameof(OperationType.LogRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Blocks_LogRemoval_When_DifferentServiceLogRemoval_IsActiveAsync()
    {
        // Heavy data ops run one at a time: both log removals rewrite the same access.log,
        // so the second one queues instead of running concurrently.
        using var tracker = new TrackerHarness();
        RegisterLogRemoval(tracker.Tracker, serviceName: "steam");

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogRemoval,
            ConflictScope.Service("epicgames"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
        Assert.Equal(nameof(OperationType.LogRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Allows_LogProcessing_When_BulkCorruptionScan_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkCorruptionDetection(tracker.Tracker);

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Theory]
    [InlineData(OperationType.GameRemoval)]
    [InlineData(OperationType.ServiceRemoval)]
    [InlineData(OperationType.CorruptionRemoval)]
    [InlineData(OperationType.EvictionRemoval)]
    public async Task CorruptionDetection_BlocksCacheMutatingRemovalInBothDirectionsAsync(
        OperationType removalType)
    {
        using (var activeRemoval = new TrackerHarness())
        {
            RegisterCacheMutatingRemoval(activeRemoval.Tracker, removalType);
            var scanResponse = await activeRemoval.Checker.CheckAsync(
                OperationType.CorruptionDetection,
                ConflictScope.Bulk(),
                CancellationToken.None);
            Assert.NotNull(scanResponse);
            Assert.Equal("errors.conflict.overlappingEntity", scanResponse!.StageKey);
        }

        using var activeScan = new TrackerHarness();
        RegisterBulkCorruptionDetection(activeScan.Tracker);
        var removalResponse = await activeScan.Checker.CheckAsync(
            removalType,
            ConflictScope.Service("steam"),
            CancellationToken.None);
        Assert.NotNull(removalResponse);
        Assert.Equal("errors.conflict.overlappingEntity", removalResponse!.StageKey);
    }

    [Fact]
    public async Task GameDetection_BlocksEvictionRemovalInBothDirectionsAsync()
    {
        using (var activeRemoval = new TrackerHarness())
        {
            RegisterCacheMutatingRemoval(activeRemoval.Tracker, OperationType.EvictionRemoval);
            var detectionResponse = await activeRemoval.Checker.CheckAsync(
                OperationType.GameDetection,
                ConflictScope.Bulk(),
                CancellationToken.None);
            Assert.NotNull(detectionResponse);
            Assert.Equal("errors.conflict.overlappingEntity", detectionResponse!.StageKey);
        }

        using var activeDetection = new TrackerHarness();
        RegisterBulkOperation(activeDetection.Tracker, OperationType.GameDetection, "Game Detection");
        var removalResponse = await activeDetection.Checker.CheckAsync(
            OperationType.EvictionRemoval,
            ConflictScope.Service("steam"),
            CancellationToken.None);
        Assert.NotNull(removalResponse);
        Assert.Equal("errors.conflict.overlappingEntity", removalResponse!.StageKey);
    }

    // A detection writes back every game and service its cache walk found, and an eviction scan
    // runs one first, so a removal that deletes a detection row in between would be undone.
    [Theory]
    [InlineData(OperationType.GameDetection)]
    [InlineData(OperationType.EvictionScan)]
    public async Task Detection_AndDetectionRowRemovals_WaitForEachOtherAsync(OperationType detectionType)
    {
        using (var activeDetection = new TrackerHarness())
        {
            RegisterBulkOperation(activeDetection.Tracker, detectionType, detectionType.ToString());
            var gameResponse = await activeDetection.Checker.CheckAsync(
                OperationType.GameRemoval,
                ConflictScope.SteamGame(480),
                CancellationToken.None);
            var serviceResponse = await activeDetection.Checker.CheckAsync(
                OperationType.ServiceRemoval,
                ConflictScope.Service("steam"),
                CancellationToken.None);
            Assert.Equal("errors.conflict.overlappingEntity", gameResponse?.StageKey);
            Assert.Equal("errors.conflict.overlappingEntity", serviceResponse?.StageKey);
        }

        using (var activeGameRemoval = new TrackerHarness())
        {
            RegisterNamedGameRemoval(activeGameRemoval.Tracker, service: "blizzard", gameName: "Diablo IV");
            var response = await activeGameRemoval.Checker.CheckAsync(
                detectionType,
                ConflictScope.Bulk(),
                CancellationToken.None);
            Assert.Equal("errors.conflict.overlappingEntity", response?.StageKey);
        }

        using var activeServiceRemoval = new TrackerHarness();
        RegisterServiceRemoval(activeServiceRemoval.Tracker, "steam");
        var detectionResponse = await activeServiceRemoval.Checker.CheckAsync(
            detectionType,
            ConflictScope.Bulk(),
            CancellationToken.None);
        Assert.Equal("errors.conflict.overlappingEntity", detectionResponse?.StageKey);
    }

    [Fact]
    public async Task Blocks_GameDetection_When_LogProcessing_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.LogProcessing, "Log Processing");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameDetection,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
        Assert.Equal(nameof(OperationType.LogProcessing), response.ActiveOperationType);
    }

    [Fact]
    public async Task Allows_LogRemoval_When_LogProcessing_IsActiveAsync()
    {
        // The log file lock orders the log removal's rewrite after the datasource the log pass
        // is reading, so the removal starts at once.
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.LogProcessing, "Log Processing");

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogRemoval,
            ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Theory]
    [InlineData(OperationType.ServiceRemoval)]
    [InlineData(OperationType.CorruptionRemoval)]
    [InlineData(OperationType.EvictionRemoval)]
    [InlineData(OperationType.EvictionScan)]
    public async Task Allows_RemovalOrEvictionScan_When_LogProcessing_IsActiveAsync(OperationType requestedType)
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.LogProcessing, "Log Processing");

        var response = await tracker.Checker.CheckAsync(
            requestedType,
            requestedType == OperationType.EvictionScan ? ConflictScope.Bulk() : ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task Blocks_CacheSizeScan_When_EvictionScan_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.EvictionScan, "Eviction Scan");

        var response = await tracker.Checker.CheckAsync(
            OperationType.CacheSizeScan,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
    }

    [Fact]
    public async Task Duplicate_LogProcessing_Reports_Duplicate_Not_HeavyAsync()
    {
        // The queue relies on the "duplicate" stage key to idempotently return the active op
        // instead of parking a second copy - the heavy section must preserve it.
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.LogProcessing, "Log Processing");

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.duplicate", response!.StageKey);
    }

    [Fact]
    public async Task LiveLogPass_Reports_Heavy_Not_DuplicateAsync()
    {
        // A live pass reads only the datasources with new log lines, so "Process logs" queues and
        // runs on its own instead of being handed to it.
        using var tracker = new TrackerHarness();
        tracker.Tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource(),
            liveIngest: true);

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
    }


    [Fact]
    public async Task Blocks_ServiceRemoval_When_LogRemoval_IsActiveAsync()
    {
        // Service removal rewrites access.log to prune the service's log lines - the same
        // file the active log removal is rewriting - so it queues instead of racing it.
        using var tracker = new TrackerHarness();
        RegisterLogRemoval(tracker.Tracker, serviceName: "steam");

        var response = await tracker.Checker.CheckAsync(
            OperationType.ServiceRemoval,
            ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
        Assert.Equal(nameof(OperationType.LogRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Blocks_LogRemoval_When_GameRemoval_IsActiveAsync()
    {
        // The game removal's Rust worker rewrites access.log too (prunes the game's lines),
        // so a new log removal must queue behind it, not silently stall on the internal lock.
        using var tracker = new TrackerHarness();
        RegisterNamedGameRemoval(tracker.Tracker, service: "blizzard", gameName: "Diablo IV");

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogRemoval,
            ConflictScope.Service("teso"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
        Assert.Equal(nameof(OperationType.GameRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Allows_GameRemoval_When_LogProcessing_IsActiveAsync()
    {
        // The removal's log rewrite waits at the log file lock for the datasource the log pass is
        // reading, so the removal starts at once instead of queuing behind the whole pass.
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.LogProcessing, "Log Processing");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameRemoval,
            ConflictScope.NamedGame("blizzard", "Diablo IV"),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task Blocks_NamedGameRemoval_When_ServiceRemoval_IsActive_ForSameServiceAsync()
    {
        // A service-wide removal for "blizzard" must cover (block) a named Blizzard game removal.
        using var tracker = new TrackerHarness();
        RegisterServiceRemoval(tracker.Tracker, serviceName: "blizzard");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameRemoval,
            ConflictScope.NamedGame("blizzard", "Diablo IV"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.serviceWideActive", response!.StageKey);
        Assert.Equal("service:blizzard", response.ActiveOperationScope);
        Assert.Equal(nameof(OperationType.ServiceRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Blocks_NamedGameRemoval_When_ServiceRemoval_IsActive_ForDifferentServiceAsync()
    {
        // Both removals hold the cache lock, so the second queues instead of starting at 0%.
        using var tracker = new TrackerHarness();
        RegisterServiceRemoval(tracker.Tracker, serviceName: "riot");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameRemoval,
            ConflictScope.NamedGame("blizzard", "Diablo IV"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.overlappingEntity", response!.StageKey);
        Assert.Equal(nameof(OperationType.ServiceRemoval), response.ActiveOperationType);
    }

    [Fact]
    public async Task Blocks_NamedGameRemoval_When_SameNamedGameRemoval_IsActiveAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterNamedGameRemoval(tracker.Tracker, service: "blizzard", gameName: "Diablo IV");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameRemoval,
            ConflictScope.NamedGame("blizzard", "Diablo IV"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.duplicate", response!.StageKey);
    }

    [Fact]
    public async Task Blocks_NamedGameRemoval_When_DifferentNamedGameRemoval_IsActiveAsync()
    {
        // Both game removals hold the cache lock, so the second queues instead of starting at 0%.
        using var tracker = new TrackerHarness();
        RegisterNamedGameRemoval(tracker.Tracker, service: "blizzard", gameName: "Diablo IV");

        var response = await tracker.Checker.CheckAsync(
            OperationType.GameRemoval,
            ConflictScope.NamedGame("blizzard", "Overwatch"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.overlappingEntity", response!.StageKey);
        Assert.Equal(nameof(OperationType.GameRemoval), response.ActiveOperationType);
    }




    [Fact]
    public async Task UnmappedFileRemoval_WaitsForGameDetectionAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.GameDetection, "Game Detection");

        var response = await tracker.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
    }

    [Fact]
    public async Task UnmappedFileRemoval_WaitsForALiveLogPassAsync()
    {
        using var tracker = new TrackerHarness();
        tracker.Tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            new CancellationTokenSource(),
            liveIngest: true);

        var response = await tracker.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.heavyOperationActive", response!.StageKey);
    }

    [Fact]
    public async Task LogProcessing_StartsBesideUnmappedFileRemovalAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.UnmappedFileRemoval, "Unmapped File Removal");

        var response = await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task UnmappedCount_WaitsForGameDetectionAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.GameDetection, "Game Detection");

        var unmappedCount = await tracker.Checker.CheckAsync(
            OperationType.CacheFileCount,
            ConflictScope.Bulk(),
            CancellationToken.None);
        var serviceCount = await tracker.Checker.CheckAsync(
            OperationType.CacheFileCount,
            ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.NotNull(unmappedCount);
        Assert.Equal("errors.conflict.heavyOperationActive", unmappedCount!.StageKey);
        Assert.Null(serviceCount);
    }

    [Fact]
    public async Task UnmappedFileRemoval_IsBlockedByAPendingRepairAsync()
    {
        using var tracker = new TrackerHarness();
        var repairId = await tracker.AddRepairBlockerAsync();

        var response = await tracker.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal(repairId, response!.ActiveOperationId);
        Assert.Equal("repair", response.ActiveOperationScope);
    }

    [Fact]
    public async Task UnmappedFileRemoval_WaitsForAGameRemovalAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterCacheMutatingRemoval(tracker.Tracker, OperationType.GameRemoval);

        var response = await tracker.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.overlappingEntity", response!.StageKey);
    }

    [Fact]
    public async Task AServiceRemovalWaitsForUnmappedFileRemovalAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.UnmappedFileRemoval, "Unmapped File Removal");

        var response = await tracker.Checker.CheckAsync(
            OperationType.ServiceRemoval,
            ConflictScope.Service("steam"),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.overlappingEntity", response!.StageKey);
    }

    [Fact]
    public async Task AGameCountWaitsForUnmappedFileRemovalAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterBulkOperation(tracker.Tracker, OperationType.UnmappedFileRemoval, "Unmapped File Removal");

        var response = await tracker.Checker.CheckAsync(
            OperationType.CacheFileCount,
            ConflictScope.SteamGame(480),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.overlappingEntity", response!.StageKey);
    }

    [Fact]
    public async Task AHeldRun_KeepsEveryServiceInTheCheckBetweenItsStepsAsync()
    {
        using var tracker = new TrackerHarness();
        var stepId = RegisterCorruptionStep(tracker.Tracker, "steam");
        using var hold = tracker.Checker.HoldRun(
            OperationType.CorruptionRemoval,
            [ConflictScope.Service("steam"), ConflictScope.Service("epicgames")],
            () => stepId);
        tracker.Tracker.CompleteOperation(stepId, success: true);

        var unmapped = await tracker.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            CancellationToken.None);
        var laterService = await tracker.Checker.CheckAsync(
            OperationType.GameRemoval,
            ConflictScope.EpicGame("fn"),
            CancellationToken.None);

        Assert.Equal("errors.conflict.overlappingEntity", unmapped?.StageKey);
        Assert.Equal(stepId, unmapped!.ActiveOperationId);
        Assert.Equal("errors.conflict.serviceWideActive", laterService?.StageKey);
    }

    [Fact]
    public async Task ReleasingAHeldRun_ClearsItsServicesAndWakesParkedOperationsAsync()
    {
        using var tracker = new TrackerHarness();
        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = tracker.Checker.HoldRun(
            OperationType.CorruptionRemoval,
            [ConflictScope.Service("steam")],
            () => Guid.Empty);
        tracker.Tracker.BlockerCleared += () => woken.TrySetResult();

        // Held before its first step registers: the conflict names no operation.
        var beforeFirstStep = await tracker.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            CancellationToken.None);
        hold.Dispose();

        Assert.Equal(Guid.Empty, beforeFirstStep?.ActiveOperationId);
        await woken.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await tracker.Checker.CheckAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            CancellationToken.None));
    }

    [Fact]
    public async Task AnUnmappedRemovalParkedBehindAHeldRun_StartsOnlyOnceTheRunEndsAsync()
    {
        using var tracker = new TrackerHarness();
        var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);
        var currentStep = RegisterCorruptionStep(tracker.Tracker, "steam");
        var hold = tracker.Checker.HoldRun(
            OperationType.CorruptionRemoval,
            [ConflictScope.Service("steam"), ConflictScope.Service("epicgames")],
            () => currentStep);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = await queue.EnqueueAsync(
            OperationType.UnmappedFileRemoval,
            ConflictScope.Bulk(),
            "Unmapped File Removal",
            () =>
            {
                started.TrySetResult();
                return Task.FromResult<Guid?>(RegisterBulkOperation(
                    tracker.Tracker, OperationType.UnmappedFileRemoval, "Unmapped File Removal"));
            },
            CancellationToken.None, new UnmappedFileRemovalRequestKey(new UnmappedFilesLimits(MaxFiles: 1000, MaxBytes: 0)));
        Assert.Equal(OperationStartStatus.Queued, parked.Status);

        // Each step's end runs a promotion pass, and the run still holds its services there.
        tracker.Tracker.CompleteOperation(currentStep, success: true);
        await Assert.ThrowsAsync<TimeoutException>(() => started.Task.WaitAsync(TimeSpan.FromMilliseconds(500)));
        currentStep = RegisterCorruptionStep(tracker.Tracker, "epicgames");
        tracker.Tracker.CompleteOperation(currentStep, success: true);
        await Assert.ThrowsAsync<TimeoutException>(() => started.Task.WaitAsync(TimeSpan.FromMilliseconds(500)));

        hold.Dispose();

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ARunParkedOnOneService_ParksAgainOnTheNextBusyServiceAtPromotionAsync()
    {
        using var tracker = new TrackerHarness();
        var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);
        var steamBlocker = RegisterServiceRemoval(tracker.Tracker, "steam");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = await queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal (all services)",
            StartCheckingEveryService(tracker.Checker, started, "steam", "epicgames"),
            CancellationToken.None, new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        var epicBlocker = RegisterServiceRemoval(tracker.Tracker, "epicgames");

        tracker.Tracker.CompleteOperation(steamBlocker, success: true);

        var waiting = await WaitForBlockerAsync(tracker.Tracker, parked.OperationId, "Service removal: epicgames");
        Assert.Equal(OperationStatus.Queued, waiting.Status);
        Assert.False(started.Task.IsCompleted);
        tracker.Tracker.CompleteOperation(epicBlocker, success: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ARunWhoseFirstServiceIsFree_ParksOnTheLaterBusyServiceAsync()
    {
        using var tracker = new TrackerHarness();
        var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);
        var epicBlocker = RegisterServiceRemoval(tracker.Tracker, "epicgames");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var parked = await queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal (all services)",
            StartCheckingEveryService(tracker.Checker, started, "steam", "epicgames"),
            CancellationToken.None, new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));

        Assert.Equal(OperationStartStatus.Queued, parked.Status);
        Assert.Equal("Service removal: epicgames", tracker.Tracker.GetOperation(parked.OperationId)?.BlockedByName);
        tracker.Tracker.CompleteOperation(epicBlocker, success: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CancelingARunParkedAgain_EndsItWithoutStartingAsync()
    {
        using var tracker = new TrackerHarness();
        var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);
        var steamBlocker = RegisterServiceRemoval(tracker.Tracker, "steam");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = await queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal (all services)",
            StartCheckingEveryService(tracker.Checker, started, "steam", "epicgames"),
            CancellationToken.None, new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        var epicBlocker = RegisterServiceRemoval(tracker.Tracker, "epicgames");
        tracker.Tracker.CompleteOperation(steamBlocker, success: true);
        var waitingId = parked.OperationId;
        await WaitForBlockerAsync(tracker.Tracker, waitingId, "Service removal: epicgames");

        tracker.Tracker.CancelOperation(waitingId);
        await WaitForStatusAsync(tracker.Tracker, waitingId, OperationStatus.Canceled);
        tracker.Tracker.CompleteOperation(epicBlocker, success: true);

        await Assert.ThrowsAsync<TimeoutException>(() => started.Task.WaitAsync(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task ACancelDuringTheStart_EndsTheRunInsteadOfParkingItAgainAsync()
    {
        using var tracker = new TrackerHarness();
        var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);
        var steamBlocker = RegisterServiceRemoval(tracker.Tracker, "steam");
        var waitingId = Guid.Empty;
        var starts = 0;
        var parked = await queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal (all services)",
            async () =>
            {
                starts++;
                var scope = ConflictScope.Service("epicgames");
                var conflict = await tracker.Checker.CheckAsync(OperationType.CorruptionRemoval, scope, CancellationToken.None);
                // The person's X lands while the start runs, before it reports the busy service.
                tracker.Tracker.CancelOperation(waitingId);
                throw new OperationBlockedException(scope, conflict!);
            },
            CancellationToken.None,
            new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        waitingId = parked.OperationId;
        var epicBlocker = RegisterServiceRemoval(tracker.Tracker, "epicgames");

        tracker.Tracker.CompleteOperation(steamBlocker, success: true);

        await WaitForStatusAsync(tracker.Tracker, waitingId, OperationStatus.Canceled);
        tracker.Tracker.CompleteOperation(epicBlocker, success: true);
        await Task.Delay(500);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task WaitingRemoveAll_ParkedOnFirstServiceCount_BlocksOtherServiceCounts_WhileSingleServiceAndUnmappedCountsStartAsync()
    {
        using var tracker = new TrackerHarness();
        var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);

        var steamCountId = tracker.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache File Count (Dota 2)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2", Service = "steam" },
            target: "Dota 2");

        var removeAllStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removeAll = await queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal (all services)",
            async () =>
            {
                foreach (var service in new[] { "steam", "epicgames", "riot" })
                {
                    var scope = ConflictScope.Service(service);
                    if (await tracker.Checker.CheckAsync(OperationType.CorruptionRemoval, scope, CancellationToken.None) is { } conflict)
                    {
                        throw new OperationBlockedException(scope, conflict);
                    }
                }

                var stepId = RegisterCorruptionStep(tracker.Tracker, "epicgames");
                removeAllStarted.TrySetResult(stepId);
                return stepId;
            },
            CancellationToken.None,
            new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        Assert.Equal(OperationStartStatus.Queued, removeAll.Status);

        var epicCountStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var epicCount = await queue.EnqueueAsync(
            OperationType.CacheFileCount,
            ConflictScope.EpicGame("fn"),
            "Cache File Count (Fortnite)",
            () =>
            {
                epicCountStarted.TrySetResult();
                return Task.FromResult<Guid?>(Guid.NewGuid());
            },
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Fortnite");
        Assert.Equal(OperationStartStatus.Queued, epicCount.Status);
        Assert.Equal("Cache File Count (Dota 2)", tracker.Tracker.GetOperation(epicCount.OperationId)?.BlockedByName);

        var unmappedCount = await queue.EnqueueAsync(
            OperationType.CacheFileCount,
            ConflictScope.Bulk(),
            "Cache File Count (unmapped)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            OperationRequestKey.Plain);
        Assert.Equal(OperationStartStatus.Started, unmappedCount.Status);

        tracker.Tracker.CompleteOperation(steamCountId, success: true);
        var activeRemoveAllStep = await removeAllStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForBlockerAsync(tracker.Tracker, epicCount.OperationId, "Corruption removal: epicgames");
        Assert.False(epicCountStarted.Task.IsCompleted);

        tracker.Tracker.CompleteOperation(activeRemoveAllStep, success: true);
        await epicCountStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Scoped counts serialize on the cache lock while another scoped count is active.
        var secondSteamCountId = tracker.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache File Count (Dota 2)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2", Service = "steam" },
            target: "Dota 2");
        var singleService = await queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal (steam)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss),
            target: "steam");
        Assert.Equal(OperationStartStatus.Queued, singleService.Status);

        var unrelatedRiotCount = await queue.EnqueueAsync(
            OperationType.CacheFileCount,
            ConflictScope.NamedGame("riot", "valorant"),
            "Cache File Count (Valorant)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Valorant");
        Assert.Equal(OperationStartStatus.Queued, unrelatedRiotCount.Status);

        var sameServiceSteamCount = await queue.EnqueueAsync(
            OperationType.CacheFileCount,
            ConflictScope.SteamGame(440),
            "Cache File Count (Team Fortress 2)",
            () => Task.FromResult<Guid?>(Guid.NewGuid()),
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Team Fortress 2");
        Assert.Equal(OperationStartStatus.Queued, sameServiceSteamCount.Status);

        tracker.Tracker.CancelOperation(sameServiceSteamCount.OperationId);
        tracker.Tracker.CancelOperation(unrelatedRiotCount.OperationId);
        tracker.Tracker.CancelOperation(singleService.OperationId);
        tracker.Tracker.CompleteOperation(secondSteamCountId, success: true);
    }

    [Fact]
    public async Task WaitingRemoval_WhenBlockerTransitionsBetweenCountAndDetection_UpdatesCountAdmissionAsync()
    {
        // Transition 1: removal parked on a count switches to an active detection when the count ends,
        // and a later count stays parked behind the removal until the removal runs and completes.
        using (var tracker = new TrackerHarness())
        {
            var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);
            var firstCountId = tracker.Tracker.RegisterOperation(
                OperationType.CacheFileCount,
                "Cache File Count (Dota 2)",
                new CancellationTokenSource(),
                new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2", Service = "steam" },
                target: "Dota 2");

            var removalStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var removal = await queue.EnqueueAsync(
                OperationType.GameRemoval,
                ConflictScope.SteamGame(440),
                "Game Removal (Team Fortress 2)",
                () =>
                {
                    var id = tracker.Tracker.RegisterOperation(
                        OperationType.GameRemoval,
                        "Game Removal (Team Fortress 2)",
                        new CancellationTokenSource(),
                        new RemovalMetrics { EntityKind = "steam", EntityKey = "440", EntityName = "Team Fortress 2", Service = "steam" },
                        target: "Team Fortress 2");
                    removalStarted.TrySetResult(id);
                    return Task.FromResult<Guid?>(id);
                },
                CancellationToken.None,
                OperationRequestKey.Plain,
                target: "Team Fortress 2");
            Assert.Equal(OperationStartStatus.Queued, removal.Status);

            var detectionId = RegisterBulkOperation(tracker.Tracker, OperationType.GameDetection, "Game Detection");

            var secondCountStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondCount = await queue.EnqueueAsync(
                OperationType.CacheFileCount,
                ConflictScope.NamedGame("riot", "valorant"),
                "Cache File Count (Valorant)",
                () =>
                {
                    secondCountStarted.TrySetResult();
                    return Task.FromResult<Guid?>(Guid.NewGuid());
                },
                CancellationToken.None,
                OperationRequestKey.Plain,
                target: "Valorant");
            Assert.Equal(OperationStartStatus.Queued, secondCount.Status);

            tracker.Tracker.CompleteOperation(firstCountId, success: true);
            await WaitForBlockerAsync(tracker.Tracker, removal.OperationId, "Game Detection");
            await WaitForBlockerAsync(tracker.Tracker, secondCount.OperationId, "Game Removal (Team Fortress 2)");
            Assert.False(secondCountStarted.Task.IsCompleted);

            tracker.Tracker.CompleteOperation(detectionId, success: true);
            var startedRemovalId = await removalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(secondCountStarted.Task.IsCompleted);
            tracker.Tracker.CompleteOperation(startedRemovalId, success: true);
            await secondCountStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Transition 2: a count asked while a removal is parked on detection parks behind the removal
        // instead of jumping ahead of it, and promotes only after the removal completes.
        using (var tracker = new TrackerHarness())
        {
            var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);
            var detectionId = RegisterBulkOperation(tracker.Tracker, OperationType.GameDetection, "Game Detection");

            var removalStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var removal = await queue.EnqueueAsync(
                OperationType.GameRemoval,
                ConflictScope.SteamGame(440),
                "Game Removal (Team Fortress 2)",
                () =>
                {
                    var id = tracker.Tracker.RegisterOperation(
                        OperationType.GameRemoval,
                        "Game Removal (Team Fortress 2)",
                        new CancellationTokenSource(),
                        new RemovalMetrics { EntityKind = "steam", EntityKey = "440", EntityName = "Team Fortress 2", Service = "steam" },
                        target: "Team Fortress 2");
                    removalStarted.TrySetResult(id);
                    return Task.FromResult<Guid?>(id);
                },
                CancellationToken.None,
                OperationRequestKey.Plain,
                target: "Team Fortress 2");
            Assert.Equal(OperationStartStatus.Queued, removal.Status);

            var firstCountStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstCount = await queue.EnqueueAsync(
                OperationType.CacheFileCount,
                ConflictScope.NamedGame("riot", "valorant"),
                "Cache File Count (Valorant)",
                () =>
                {
                    var id = tracker.Tracker.RegisterOperation(
                        OperationType.CacheFileCount,
                        "Cache File Count (Valorant)",
                        new CancellationTokenSource(),
                        new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant", Service = "riot" },
                        target: "Valorant");
                    firstCountStarted.TrySetResult(id);
                    return Task.FromResult<Guid?>(id);
                },
                CancellationToken.None,
                OperationRequestKey.Plain,
                target: "Valorant");
            Assert.Equal(OperationStartStatus.Queued, firstCount.Status);

            var laterCountStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var laterCount = await queue.EnqueueAsync(
                OperationType.CacheFileCount,
                ConflictScope.NamedGame("blizzard", "fenris"),
                "Cache File Count (Diablo IV)",
                () =>
                {
                    laterCountStarted.TrySetResult();
                    return Task.FromResult<Guid?>(Guid.NewGuid());
                },
                CancellationToken.None,
                OperationRequestKey.Plain,
                target: "Diablo IV");
            Assert.Equal(OperationStartStatus.Queued, laterCount.Status);

            tracker.Tracker.CompleteOperation(detectionId, success: true);
            var startedRemovalId = await removalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(firstCountStarted.Task.IsCompleted);
            Assert.False(laterCountStarted.Task.IsCompleted);

            tracker.Tracker.CompleteOperation(startedRemovalId, success: true);
            var startedFirstCountId = await firstCountStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(laterCountStarted.Task.IsCompleted);

            tracker.Tracker.CompleteOperation(startedFirstCountId, success: true);
            await laterCountStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(OperationType.CacheFileCount, "epic", "fn", OperationType.CacheFileCount, "steam", "570")]
    [InlineData(OperationType.CacheFileCount, "epic", "fn", OperationType.GameRemoval, "named", "blizzard:Diablo IV")]
    [InlineData(OperationType.CacheFileCount, "service", "epicgames", OperationType.ServiceRemoval, "service", "steam")]
    [InlineData(OperationType.CacheFileCount, "steam", "480", OperationType.LogRemoval, "service", "steam")]
    [InlineData(OperationType.GameRemoval, "named", "blizzard:Overwatch", OperationType.GameRemoval, "named", "blizzard:Diablo IV")]
    [InlineData(OperationType.ServiceRemoval, "service", "epicgames", OperationType.ServiceRemoval, "service", "steam")]
    [InlineData(OperationType.GameRemoval, "named", "blizzard:Diablo IV", OperationType.ServiceRemoval, "service", "riot")]
    [InlineData(OperationType.ServiceRemoval, "service", "epicgames", OperationType.GameRemoval, "named", "blizzard:Diablo IV")]
    public async Task CacheLock_ParksSecondJobAcrossDisjointTargetsAsync(
        OperationType requestedType,
        string requestedKind,
        string requestedKey,
        OperationType activeType,
        string activeKind,
        string activeKey)
    {
        using var tracker = new TrackerHarness();
        tracker.Tracker.RegisterOperation(
            activeType,
            $"{activeType}: {activeKey}",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = activeKind,
                EntityKey = activeKey,
                EntityName = activeKey
            });

        var response = await tracker.Checker.CheckAsync(
            requestedType,
            new ConflictScope(requestedKind, requestedKey),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.overlappingEntity", response!.StageKey);
        Assert.Equal(activeType.ToString(), response.ActiveOperationType);
        Assert.Equal(activeType.ToString(), response.Context!["activeType"]);
    }

    [Theory]
    [InlineData(OperationType.CacheFileCount, "steam", "570")]
    [InlineData(OperationType.GameRemoval, "named", "blizzard:Diablo IV")]
    [InlineData(OperationType.ServiceRemoval, "service", "steam")]
    [InlineData(OperationType.LogRemoval, "service", "steam")]
    public async Task CacheLock_SameTargetRepeat_StillReportsDuplicateAsync(
        OperationType type,
        string kind,
        string key)
    {
        using var tracker = new TrackerHarness();
        tracker.Tracker.RegisterOperation(
            type,
            $"{type}: {key}",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = kind,
                EntityKey = key,
                EntityName = key
            });

        var response = await tracker.Checker.CheckAsync(
            type,
            new ConflictScope(kind, key),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("errors.conflict.duplicate", response!.StageKey);
    }

    [Fact]
    public async Task CacheLock_PreservesExistingStageKeysAndContextAsync()
    {
        using (var logTracker = new TrackerHarness())
        {
            RegisterLogRemoval(logTracker.Tracker, serviceName: "steam");
            var gameResponse = await logTracker.Checker.CheckAsync(
                OperationType.GameRemoval,
                ConflictScope.NamedGame("blizzard", "Diablo IV"),
                CancellationToken.None);
            var serviceResponse = await logTracker.Checker.CheckAsync(
                OperationType.ServiceRemoval,
                ConflictScope.Service("epicgames"),
                CancellationToken.None);

            Assert.Equal("errors.conflict.heavyOperationActive", gameResponse?.StageKey);
            Assert.Equal("errors.conflict.heavyOperationActive", serviceResponse?.StageKey);
        }

        using (var serviceTracker = new TrackerHarness())
        {
            RegisterServiceRemoval(serviceTracker.Tracker, serviceName: "blizzard");
            var response = await serviceTracker.Checker.CheckAsync(
                OperationType.GameRemoval,
                ConflictScope.NamedGame("blizzard", "Diablo IV"),
                CancellationToken.None);

            Assert.Equal("errors.conflict.serviceWideActive", response?.StageKey);
            Assert.Equal("blizzard", response?.Context?["serviceName"]);
        }

        using var gameTracker = new TrackerHarness();
        RegisterNamedGameRemoval(gameTracker.Tracker, service: "blizzard", gameName: "Diablo IV");
        var countResponse = await gameTracker.Checker.CheckAsync(
            OperationType.CacheFileCount,
            ConflictScope.NamedGame("blizzard", "Diablo IV"),
            CancellationToken.None);

        Assert.Equal("errors.conflict.overlappingEntity", countResponse?.StageKey);
        Assert.Equal("Diablo IV", countResponse?.Context?["gameName"]);
    }

    [Theory]
    [InlineData(OperationType.CacheFileCount, "steam", "570")]
    [InlineData(OperationType.GameRemoval, "named", "blizzard:Diablo IV")]
    [InlineData(OperationType.ServiceRemoval, "service", "steam")]
    [InlineData(OperationType.LogRemoval, "service", "steam")]
    public async Task LogProcessing_AndLiveIngest_NeverParkBehindCacheLockJobsAsync(
        OperationType activeType,
        string activeKind,
        string activeKey)
    {
        using var tracker = new TrackerHarness();
        tracker.Tracker.RegisterOperation(
            activeType,
            $"{activeType}: {activeKey}",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = activeKind,
                EntityKey = activeKey,
                EntityName = activeKey
            });

        Assert.Null(await tracker.Checker.CheckAsync(
            OperationType.LogProcessing,
            ConflictScope.Bulk(),
            CancellationToken.None));
        Assert.Null(await tracker.Checker.CheckForLogPassAsync(CancellationToken.None));
    }

    // While a service removal is registered, nothing that deletes that service family's LogEntries rows may start beside it.
    [Fact]
    public async Task ActiveServiceRemoval_BlocksLogRemovalAndSameFamilyCorruptionRemovalAsync()
    {
        using var tracker = new TrackerHarness();
        RegisterServiceRemoval(tracker.Tracker, serviceName: "epicgames");

        var logResponse = await tracker.Checker.CheckAsync(
            OperationType.LogRemoval,
            ConflictScope.Service("epicgames"),
            CancellationToken.None);
        var corruptionResponse = await tracker.Checker.CheckAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("epicgames"),
            CancellationToken.None);

        Assert.NotNull(logResponse);
        Assert.Equal("errors.conflict.heavyOperationActive", logResponse!.StageKey);
        Assert.Equal(nameof(OperationType.ServiceRemoval), logResponse.ActiveOperationType);

        Assert.NotNull(corruptionResponse);
        Assert.Equal("errors.conflict.serviceWideActive", corruptionResponse!.StageKey);
        Assert.Equal("epicgames", corruptionResponse.Context?["serviceName"]);
        Assert.Equal(nameof(OperationType.ServiceRemoval), corruptionResponse.ActiveOperationType);
    }

    [Fact]
    public async Task ScopedCount_ParksBehindRunningCount_WhileMultiServiceCorruptionRemovalWaitsAsync()
    {
        using var tracker = new TrackerHarness();
        var queue = new OperationWaitlistService(tracker.Tracker, tracker.Checker, NullLogger<OperationWaitlistService>.Instance);

        var runningCountId = tracker.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache File Count (Dota 2)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "steam", EntityKey = "570", EntityName = "Dota 2", Service = "steam" },
            target: "Dota 2");

        var removeAllStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removeAll = await queue.EnqueueAsync(
            OperationType.CorruptionRemoval,
            ConflictScope.Service("steam"),
            "Corruption Removal (all services)",
            async () =>
            {
                foreach (var service in new[] { "steam", "epicgames" })
                {
                    var scope = ConflictScope.Service(service);
                    if (await tracker.Checker.CheckAsync(OperationType.CorruptionRemoval, scope, CancellationToken.None) is { } conflict)
                    {
                        throw new OperationBlockedException(scope, conflict);
                    }
                }

                var stepId = RegisterCorruptionStep(tracker.Tracker, "epicgames");
                removeAllStarted.TrySetResult(stepId);
                return stepId;
            },
            CancellationToken.None,
            new CorruptionRemovalRequestKey(CorruptionDetectionMethod.RepeatedMiss));
        Assert.Equal(OperationStartStatus.Queued, removeAll.Status);

        var secondCountStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCount = await queue.EnqueueAsync(
            OperationType.CacheFileCount,
            ConflictScope.EpicGame("fn"),
            "Cache File Count (Fortnite)",
            () =>
            {
                secondCountStarted.TrySetResult();
                return Task.FromResult<Guid?>(Guid.NewGuid());
            },
            CancellationToken.None,
            OperationRequestKey.Plain,
            target: "Fortnite");

        Assert.Equal(OperationStartStatus.Queued, secondCount.Status);
        Assert.Equal("Cache File Count (Dota 2)", tracker.Tracker.GetOperation(secondCount.OperationId)?.BlockedByName);

        tracker.Tracker.CompleteOperation(runningCountId, success: true);
        var activeRemoveAllStep = await removeAllStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForBlockerAsync(tracker.Tracker, secondCount.OperationId, "Corruption removal: epicgames");
        Assert.False(secondCountStarted.Task.IsCompleted);

        tracker.Tracker.CompleteOperation(activeRemoveAllStep, success: true);
        await secondCountStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Starts the way Remove all does: checks every service and parks again on a busy one.
    private static Func<Task<Guid?>> StartCheckingEveryService(
        OperationConflictChecker checker,
        TaskCompletionSource started,
        params string[] services) => async () =>
    {
        foreach (var service in services)
        {
            var scope = ConflictScope.Service(service);
            if (await checker.CheckAsync(OperationType.CorruptionRemoval, scope, CancellationToken.None) is { } conflict)
            {
                throw new OperationBlockedException(scope, conflict);
            }
        }
        started.TrySetResult();
        return Guid.NewGuid();
    };

    internal static async Task<OperationInfo> WaitForBlockerAsync(
        UnifiedOperationTracker tracker,
        Guid waitingId,
        string blockerName)
    {
        for (var attempt = 0; attempt < 200 && tracker.GetOperation(waitingId)?.BlockedByName != blockerName; attempt++)
        {
            await Task.Delay(25);
        }
        var waiting = tracker.GetOperation(waitingId);
        Assert.Equal(blockerName, waiting?.BlockedByName);
        return waiting!;
    }

    internal static async Task WaitForStatusAsync(UnifiedOperationTracker tracker, Guid operationId, OperationStatus status)
    {
        for (var attempt = 0; attempt < 200 && tracker.GetOperation(operationId)?.Status != status; attempt++)
        {
            await Task.Delay(25);
        }
        Assert.Equal(status, tracker.GetOperation(operationId)?.Status);
    }


    private static Guid RegisterCorruptionStep(UnifiedOperationTracker tracker, string service) =>
        tracker.RegisterOperation(
            OperationType.CorruptionRemoval,
            $"Corruption removal: {service}",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "service", EntityKey = service, EntityName = service });

    private static Guid RegisterBulkOperation(
        UnifiedOperationTracker tracker,
        OperationType type,
        string name,
        OperationStatus initialStatus = OperationStatus.Running)
    {
        // Bulk-scope heavy ops (LogProcessing / GameDetection / EvictionScan / CacheSizeScan)
        // register without metadata, so DeriveScope falls back to Bulk().
        return tracker.RegisterOperation(
            type,
            name,
            new CancellationTokenSource(),
            initialStatus: initialStatus);
    }

    private static JsonSerializerOptions ConflictJsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static void RegisterBulkCorruptionDetection(UnifiedOperationTracker tracker)
    {
        tracker.RegisterOperation(
            OperationType.CorruptionDetection,
            "Corruption Detection",
            new CancellationTokenSource(),
            new CorruptionDetectionMetrics());
    }

    private static void RegisterNamedGameRemoval(UnifiedOperationTracker tracker, string service, string gameName)
    {
        // Mirrors GamesController.RemoveNamedGameFromCacheAsync: entityKind "named",
        // entityKey "{service}:{gameName}".
        tracker.RegisterOperation(
            OperationType.GameRemoval,
            $"Game Removal: {gameName}",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = "named",
                EntityKey = $"{service}:{gameName}",
                EntityName = gameName
            });
    }

    private static void RegisterLogRemoval(UnifiedOperationTracker tracker, string serviceName)
    {
        tracker.RegisterOperation(
            OperationType.LogRemoval,
            "Log Removal",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKind = "service",
                EntityKey = serviceName.ToLowerInvariant(),
                EntityName = serviceName
            });
    }

    internal static Guid RegisterServiceRemoval(UnifiedOperationTracker tracker, string serviceName)
    {
        return tracker.RegisterOperation(
            OperationType.ServiceRemoval,
            $"Service removal: {serviceName}",
            new CancellationTokenSource(),
            new RemovalMetrics
            {
                EntityKey = serviceName.ToLowerInvariant(),
                EntityName = serviceName
            });
    }

    private static void RegisterEvictionRemoval(
        UnifiedOperationTracker tracker,
        string scope,
        string key)
    {
        tracker.RegisterOperation(
            OperationType.EvictionRemoval,
            $"Eviction removal: {scope}:{key}",
            new CancellationTokenSource(),
            new EvictionRemovalMetadata
            {
                Scope = scope,
                Key = key
            });
    }

    private sealed class TrackerHarness : IDisposable
    {
        private readonly string _root;
        private readonly OperationRepairTests.RepairHarness _repairHarness;
        private readonly TaskCompletionSource<bool> _repairEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseRepair =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _repairFinish;

        public UnifiedOperationTracker Tracker { get; }

        public OperationConflictChecker Checker { get; }

        public TrackerHarness(ILogger<OperationConflictChecker>? logger = null)
        {
            _root = Path.Combine(Path.GetTempPath(), "lm-conflict-repair-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _repairHarness = OperationRepairTests.RepairHarness.CreateAsync(
                    _root,
                    apply: async (_, cancellationToken) =>
                    {
                        _repairEntered.TrySetResult(true);
                        await _releaseRepair.Task.WaitAsync(cancellationToken);
                    })
                .GetAwaiter().GetResult();
            var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
            Tracker = tracker;
            Checker = new OperationConflictChecker(
                tracker,
                _repairHarness.Owner,
                logger ?? NullLogger<OperationConflictChecker>.Instance);
        }

        public void Dispose()
        {
            foreach (var operation in Tracker.GetActiveOperations())
            {
                Tracker.CompleteOperation(operation.Id, success: false, error: "Disposed test harness");
            }
            _releaseRepair.TrySetResult(true);
            _repairFinish?.GetAwaiter().GetResult();
            _repairHarness.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        public async Task<Guid> AddRepairBlockerAsync()
        {
            // A log pass with no source flags completes without a repair, so the blocker is a cache
            // clear, whose failed outcome always owes one.
            var repair = OperationConflictTestServices.NewCacheClearRepair(Guid.NewGuid());
            await _repairHarness.Owner.PrepareRepairAsync(repair, CancellationToken.None);
            await _repairHarness.Owner.StartWorkAsync(repair.Id, "alpha", CancellationToken.None);
            _repairFinish = _repairHarness.Owner.FinishRepairAsync(
                repair.Id,
                success: false,
                canceled: false,
                error: "interrupted");
            await _repairEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return repair.Id;
        }
    }

    private static void RegisterCacheMutatingRemoval(
        UnifiedOperationTracker tracker,
        OperationType type)
    {
        tracker.RegisterOperation(
            type,
            $"{type}: steam",
            new CancellationTokenSource(),
            type == OperationType.EvictionRemoval
                ? new EvictionRemovalMetadata { Scope = "service", Key = "steam" }
                : new RemovalMetrics
                {
                    EntityKind = "service",
                    EntityKey = "steam",
                    EntityName = "steam"
                });
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
        }
    }
}

internal static class OperationConflictTestServices
{
    private static readonly Lazy<OperationRepairTests.RepairHarness> _repair = new(() =>
        OperationRepairTests.RepairHarness.CreateAsync(
                Path.Combine(Path.GetTempPath(), "lm-operation-conflict-owner-" + Guid.NewGuid().ToString("N")))
            .GetAwaiter()
            .GetResult());

    public static OperationStateService Owner => _repair.Value.Owner;

    public static OperationConflictChecker Create(
        IUnifiedOperationTracker tracker,
        ILogger<OperationConflictChecker> logger)
    {
        return new OperationConflictChecker(tracker, _repair.Value.Owner, logger);
    }

    // The request key a test of several operation types asks with: a full detection, a corruption scan with no
    // settings, the plain key for the scans that have none.
    public static OperationRequestKey RequestKeyFor(OperationType type) => type switch
    {
        OperationType.GameDetection => new GameDetectionRequestKey(DetectionScanType.Full),
        OperationType.CorruptionDetection => new CorruptionDetectionRequestKey(null, null, null),
        _ => OperationRequestKey.Plain
    };

    // A cache clear record whose failed or canceled outcome owes a repair; the id lets a test
    // give it the id of a tracked operation.
    public static OperationRepair NewCacheClearRepair(Guid id) => new()
    {
        Id = id,
        Type = OperationType.CacheClearing,
        Name = "Cache clear",
        StartedAt = DateTime.UtcNow,
        Sources =
        [
            new OperationRepairSource
            {
                Datasource = "alpha",
                LogRoot = "logs/alpha",
                CacheRoot = "cache/alpha",
                KeyScheme = "steam",
                ReconcileCache = true
            }
        ],
        CacheClearing = new CacheClearingRepair { EntityKey = "bulk" }
    };
}
