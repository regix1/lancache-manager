using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// The corrupted-chunk removals (one service, and every service of a scan) and the unmapped-file
/// removal each keep the saved Cache Size scan and mark it outdated when they start, so the dashboard card
/// shows the scan marked outdated until the next scan, whatever count of deleted files the removal reports:
/// the corruption runs here end before they delete any file, and the unmapped-file removal deletes some. The
/// removals run on the fixtures their own contract tests use: RemovalRun in CorruptionRemovalContractTests.cs
/// and Run in UnmappedFileRemovalTests.cs.
/// </summary>
public sealed class CorruptedAndUnmappedRemovalCacheScanTests
{
    private enum CleanupRemoval
    {
        CorruptedChunksOfOneService,
        CorruptedChunksOfEveryService,
        UnmappedFiles
    }

    [Fact]
    public async Task ACorruptedChunkOrUnmappedFileRemovalMarksTheScanWhateverItsCountSaysAsync()
    {
        var wrong = new List<string>();
        foreach (var removal in Enum.GetValues<CleanupRemoval>())
        {
            var (problem, card) = removal == CleanupRemoval.UnmappedFiles
                ? await RemoveUnmappedFilesAsync()
                : await RemoveCorruptedChunksAsync(removal == CleanupRemoval.CorruptedChunksOfEveryService);
            if (problem is not null)
            {
                wrong.Add($"{removal}: {problem}");
            }
            else if (removal != CleanupRemoval.UnmappedFiles)
            {
                // The corruption run is ended as soon as it starts, before its program deletes any file.
                if (!card!.HasCacheScan || !card.ScanStale)
                    wrong.Add($"{removal}: after a removal that started and ended before deleting any file the card showed scan "
                        + $"{card.HasCacheScan}, outdated {card.ScanStale}, instead of the last scan's figure marked outdated, since it started");
            }
            else if (!card!.HasCacheScan || !card.ScanStale)
            {
                wrong.Add($"{removal}: after a removal that deleted some cache files the card showed scan {card.HasCacheScan}, "
                    + $"outdated {card.ScanStale}, instead of the last scan's figure marked outdated");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Removes the stored scan's corrupted chunks of Steam, or of every service, through the shipped
    // routes; each removal run is ended as completed when it starts, as the contract tests do.
    private static async Task<(string? Problem, CacheInfo? Card)> RemoveCorruptedChunksAsync(bool everyService)
    {
        await using var run = new CorruptionRemovalContractTests.RemovalRun(CorruptionDetectionMethod.RepeatedMiss);
        var controller = run.Controller;
        var tracker = run.Tracker;
        var messages = run.Messages;
        var scanId = run.ScanId;
        // RemovalRun exposes no cache service, so the controller's own one is read.
        var cache = (CacheManagementService)typeof(CacheController)
            .GetField("_cacheService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(controller)!;
        if (await StateTestMethods.SaveScanAtTodaysUsageAsync(cache) is { } notProving)
        {
            return (notProving, null);
        }

        messages.Resume.TrySetResult();
        messages.OnStarted = id => tracker.CompleteOperation(id, true);
        var answer = everyService
            ? await controller.RemoveAllCorruptedChunksAsync(CancellationToken.None, scanId)
            : await controller.RemoveCorruptedChunksAsync("steam", CancellationToken.None, scanId);
        var complete = await messages.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!complete.Success)
        {
            return ($"the removal (answer {answer.GetType().Name}) did not complete, so this case proves nothing", null);
        }
        var card = await cache.GetCacheInfoAsync();
        // The route runs the removal in the background, which goes on past the Complete event: it saves each
        // step's outcome, and that step's repair then writes into the fixture folder. The fixture deletes the
        // folder when it is disposed, so every step's repair has to finish first.
        foreach (var operationId in messages.Started)
        {
            await run.WaitForCompletedRepairAsync(operationId);
        }
        return (null, card);
    }

    // Removes the unmapped files of the stored detection; its scripted detector reports 3 files removed.
    private static async Task<(string? Problem, CacheInfo? Card)> RemoveUnmappedFilesAsync()
    {
        await using var run = await UnmappedFileRemovalTests.Run.CreateAsync();
        var cache = run.Service;
        Directory.CreateDirectory(run.Datasource.CachePath);
        if (await StateTestMethods.SaveScanAtTodaysUsageAsync(cache) is { } notProving)
        {
            return (notProving, null);
        }

        var ended = await run.RemoveAsync();
        if (ended.Status != OperationStatus.Completed)
        {
            return ($"the removal ended {ended.Status}, so this case proves nothing", null);
        }
        return (null, await cache.GetCacheInfoAsync());
    }
}
