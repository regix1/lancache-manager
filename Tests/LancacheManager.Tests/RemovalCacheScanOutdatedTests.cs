using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// The dashboard Cache Size card shows the saved Cache Size scan. A removal keeps that scan, and the
/// card shows it marked outdated until the next scan whatever the removal's count of deleted files
/// says, however little the used space moved. A clear refused before its repair record exists, Clear
/// All Cache too, keeps the figure unmarked.
/// The removals run through the shipped Cache controller routes on RemovalRepairHarness
/// (GamesControllerGameRemovalWaitlistTests.cs), and the card's figures are read the way the
/// dashboard reads them.
/// </summary>
public sealed class RemovalCacheScanOutdatedTests
{
    private enum ClickedRemoval
    {
        ServiceRemoval,
        ServiceRemovalCountingNoFile,
        DatasourceClear,
        ClearAll
    }

    [Fact]
    public async Task ARemovalMarksTheScanOutdatedWhateverItsCountOfDeletedFilesSaysAsync()
    {
        var wrong = new List<string>();
        foreach (var removal in Enum.GetValues<ClickedRemoval>())
        {
            var root = Path.Combine(Path.GetTempPath(), "lm-removal-scan-outdated-" + Guid.NewGuid().ToString("N"));
            await using var harness = await RemovalRepairHarness.CreateProducerAsync(root, OperationType.ServiceRemoval);
            harness.Rust.BetaSucceeds = true;
            await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(harness.Rust.Contexts);
            // A count can be wrong (a file deleted meanwhile, a partial report), so it decides nothing.
            if (removal == ClickedRemoval.ServiceRemovalCountingNoFile)
                harness.Rust.ReportedFiles = 0;

            // A Cache Size scan saved at today's used space, so the used space alone does not mark it outdated.
            if (await SaveScanAtTodaysUsageAsync(harness.Manager) is { } notProving)
            {
                wrong.Add($"{removal}: {notProving}");
                continue;
            }

            var ended = await RunAsync(harness, root, removal);
            var after = await harness.Manager.GetCacheInfoAsync();
            if (removal is ClickedRemoval.ClearAll or ClickedRemoval.DatasourceClear)
            {
                // Both clears have no cleaner program here, so each is refused before its repair record exists and
                // the scan rule at a clear's end never runs for it. These members check only that a clear changes
                // nothing before that record, at its start included: the card keeps the last scan's figure unmarked.
                // The rule at a clear's end is pinned in CanceledClearCacheScanTests.
                if (ended != $"run {OperationStatus.Failed}")
                    wrong.Add($"{removal}: the clear ended {ended} instead of failing before it deleted anything, so this case proves nothing");
                else if (!after.HasCacheScan || after.ScanStale)
                    wrong.Add($"{removal}: after a clear that failed before deleting any file ({ended}) the card showed scan "
                        + $"{after.HasCacheScan}, outdated {after.ScanStale}, instead of the last scan's figure unmarked");
            }
            else if (!after.HasCacheScan || !after.ScanStale)
            {
                wrong.Add($"{removal}: after a removal ({ended}, {harness.Rust.ReportedFiles} files counted) the card showed scan "
                    + $"{after.HasCacheScan}, outdated {after.ScanStale}, instead of the last scan's figure marked outdated");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // Clicks the removal and waits for its run to end; returns how the run ended.
    private static async Task<string> RunAsync(RemovalRepairHarness harness, string root, ClickedRemoval removal)
    {
        IActionResult answer;
        if (removal is ClickedRemoval.ServiceRemoval or ClickedRemoval.ServiceRemovalCountingNoFile)
        {
            answer = await harness.CreateCacheController()
                .ClearServiceCacheAsync("steam", CancellationToken.None, CacheRemovalScope.CacheFiles);
        }
        else
        {
            var paths = System.Reflection.DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = Path.Combine(root, "clear");
            Directory.CreateDirectory(Path.Combine(root, "clear"));
            var queue = RemovalBesideSteamPrefillRunTests.ShippedQueue(harness);
            var clearing = harness.CreateClearingService(
                harness.NotificationService, paths, CreateStateService(Path.Combine(root, "clear-state")), queue.Checker);
            var controller = harness.CreateCacheController(clearing: clearing);
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            answer = removal == ClickedRemoval.ClearAll
                ? await controller.ClearAllCacheAsync(CancellationToken.None)
                : await controller.ClearDatasourceCacheAsync("alpha", CancellationToken.None);
        }

        if (answer is not AcceptedResult { Value: CacheOperationResponse { OperationId: { } operationId } })
        {
            return $"the route answered {answer.GetType().Name}";
        }

        // This harness has no detection or cache scan service, so the run's repair is not waited for.
        var terminal = await harness.WaitForTerminalAsync(operationId);
        return $"run {terminal.Status}";
    }
}
