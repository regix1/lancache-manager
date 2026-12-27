using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;
using static LancacheManager.Tests.EventWindowLinkTests;

namespace LancacheManager.Tests;

/// <summary>
/// Only empty folders may be excused when no live downloads remain; unreadable folders must still warn.
/// </summary>
public sealed class EvictionScanUnreadableFolderTests
{
    [Fact]
    public async Task AnUnreadableFolderWithoutLiveDownloadsStillWarnsAndFailsWhenAloneAsync()
    {
        using CacheScanDetectionPhaseTests.PhaseContext ctx = new();
        string logs = Path.Combine(ctx.Root, "first", "logs");
        string cache = Path.Combine(ctx.Root, "first", "cache");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(cache);
        await File.WriteAllTextAsync(Path.Combine(logs, "access.log"), string.Empty);

        OperationRun run = await RunScanAsync(
            ctx,
            [("first", cache, logs, true, "auto")],
            [CacheScanDetectionPhaseTests.ClearedDownload("evicted", "first", DateTime.UtcNow.AddHours(-2), steamAppId: 100, isEvicted: true)],
            uncheckedFolders: [cache],
            emptyFolders: null);

        RunWarning warning = Assert.Single(run.Warnings);
        Assert.Equal("common.notifications.warnings.cacheFoldersUnchecked", warning.StageKey);
        Assert.Equal(cache, warning.Context["folders"]);
        Assert.Equal(OperationStatus.Failed.ToWireString(), run.Status);
        Assert.Equal("signalr.evictionScan.noFolderChecked", run.Error);
    }

    [Fact]
    public async Task AnEmptyFolderIsExcusedWhileAnUnreadableSiblingStillWarnsAsync()
    {
        using CacheScanDetectionPhaseTests.PhaseContext ctx = new();
        string firstLogs = Path.Combine(ctx.Root, "first", "logs");
        string firstCache = Path.Combine(ctx.Root, "first", "cache");
        string secondLogs = Path.Combine(ctx.Root, "second", "logs");
        string secondCache = Path.Combine(ctx.Root, "second", "cache");
        Directory.CreateDirectory(firstLogs);
        Directory.CreateDirectory(firstCache);
        Directory.CreateDirectory(secondLogs);
        Directory.CreateDirectory(secondCache);
        await File.WriteAllTextAsync(Path.Combine(firstLogs, "access.log"), string.Empty);
        await File.WriteAllTextAsync(Path.Combine(secondLogs, "access.log"), string.Empty);

        OperationRun run = await RunScanAsync(
            ctx,
            [("first", firstCache, firstLogs, true, "auto"), ("second", secondCache, secondLogs, true, "auto")],
            [
                CacheScanDetectionPhaseTests.ClearedDownload("evicted-first", "first", DateTime.UtcNow.AddHours(-2), steamAppId: 100, isEvicted: true),
                CacheScanDetectionPhaseTests.ClearedDownload("evicted-second", "second", DateTime.UtcNow.AddHours(-2), steamAppId: 200, isEvicted: true)
            ],
            uncheckedFolders: [firstCache, secondCache],
            emptyFolders: [firstCache]);

        RunWarning warning = Assert.Single(run.Warnings);
        Assert.Equal("common.notifications.warnings.cacheFoldersUnchecked", warning.StageKey);
        Assert.Equal(secondCache, warning.Context["folders"]);
        Assert.Equal(OperationStatus.Completed.ToWireString(), run.Status);
    }

    private static async Task<OperationRun> RunScanAsync(
        CacheScanDetectionPhaseTests.PhaseContext ctx,
        (string Name, string CachePath, string LogPath, bool Enabled, string SchemeOverride)[] sources,
        List<Download> downloads,
        string[] uncheckedFolders,
        string[]? emptyFolders)
    {
        UnifiedOperationTracker tracker = new(
            new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
        DatasourceService datasources = DatasourceServiceWith(sources);
        await using (AppDbContext seed = ctx.CreateContext())
        {
            seed.Downloads.AddRange(downloads);
            await seed.SaveChangesAsync();
        }
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_operationTracker", tracker);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_stateService", ctx.State);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_datasourceService", datasources);
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_cacheScanGate", Idle());
        string serialized = JsonSerializer.Serialize(
            new
            {
                success = true,
                processed = downloads.Count,
                evicted = 0,
                unEvicted = 0,
                uncheckedFolders,
                emptyFolders
            },
            new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        CacheScanDetectionPhaseTests.PhaseContext.SetField(ctx.Scan, "_rustProcessHelper",
            new CacheScanDetectionPhaseTests.ScanResultRustProcessHelper(
                async (scanId, cancellationToken) =>
                {
                    await using AppDbContext scanner = ctx.CreateContext();
                    EvictionScanCheckpoint checkpoint = await scanner.EvictionScanCheckpoints
                        .SingleAsync(row => row.OperationId == scanId, cancellationToken);
                    checkpoint.FinalizedAtUtc = DateTime.UtcNow;
                    await scanner.SaveChangesAsync(cancellationToken);
                },
                serialized));

        Guid scanId = ctx.Scan.RunManualAsync(new RunNotice(NotificationMode.All, RunTrigger.Manual))!.Value;
        OperationInfo detection = await ctx.Tracker.WaitForOperationAsync(OperationType.GameDetection);
        await ctx.CompleteDetectionAsync(detection.Id);
        await ctx.Notifications.WaitForAsync(
            SignalREvents.EvictionScanComplete,
            value => value is EvictionScanComplete { OperationId: var ended } && ended == scanId);

        return Assert.Single(tracker.GetRuns().Runs, row => row.OperationId == scanId);
    }
}
