using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Once a datasource's cache_cleaner child exits 0, its files are deleted, so a Cancel that lands before
/// SaveRepairAsync runs must still record NativeCompletionAccepted for that datasource: finishing Completed when no
/// datasource remains, or stopping cleanly before the next datasource while keeping the finished datasource's record.
/// </summary>
public sealed class CacheClearCanceledAfterCleanerExitTests
{
    private enum ClearCancelCase
    {
        SingleDatasourceCanceledWhileCleanerRuns,
        SingleDatasourceCanceledAfterCleanerExitsZero,
        TwoDatasourcesCanceledAfterLastCleanerExitsZero,
        TwoDatasourcesCanceledAfterFirstCleanerExitsZero
    }

    [Fact]
    public async Task ACacheClearCanceledAfterItsCleanerExitsZeroRecordsTheClearedDatasourceAsync()
    {
        var wrong = new List<string>();

        foreach (var step in Enum.GetValues<ClearCancelCase>())
        {
            var datasources = step is ClearCancelCase.SingleDatasourceCanceledWhileCleanerRuns
                or ClearCancelCase.SingleDatasourceCanceledAfterCleanerExitsZero
                ? new[] { ("alpha", new[] { "access.log" }, true) }
                : new[] { ("alpha", new[] { "access.log" }, true), ("beta", new[] { "access.log" }, true) };

            await using var run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(datasources);
            var cleanerCalls = 0;
            run.Rust.OnClear = (_, operationId) =>
            {
                var call = Interlocked.Increment(ref cleanerCalls);
                switch (step)
                {
                    case ClearCancelCase.SingleDatasourceCanceledWhileCleanerRuns:
                    {
                        run.Tracker.CancelOperation(operationId);
                        var token = run.Tracker.GetOperation(operationId)!.CancellationTokenSource!.Token;
                        token.ThrowIfCancellationRequested();
                        break;
                    }
                    case ClearCancelCase.SingleDatasourceCanceledAfterCleanerExitsZero:
                    case ClearCancelCase.TwoDatasourcesCanceledAfterFirstCleanerExitsZero when call == 1:
                    case ClearCancelCase.TwoDatasourcesCanceledAfterLastCleanerExitsZero when call == 2:
                    {
                        run.Tracker.CancelOperation(operationId);
                        break;
                    }
                }

                return Task.CompletedTask;
            };

            var clearId = Assert.IsType<Guid>(await run.Clearing.StartCacheClearAsync());
            var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, clearId)).Status;
            OperationRepair? repair = null;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                repair = run.ReadRepair(clearId);
                if (repair.Outcome.HasValue)
                {
                    break;
                }
                await Task.Delay(25);
            }

            Assert.NotNull(repair);
            var alpha = repair!.Sources.Single(source => source.Datasource == "alpha");
            var beta = repair.Sources.FirstOrDefault(source => source.Datasource == "beta");

            switch (step)
            {
                case ClearCancelCase.SingleDatasourceCanceledWhileCleanerRuns:
                    if (ended != OperationStatus.Canceled || alpha.NativeCompletionAccepted)
                    {
                        wrong.Add($"{step}: ended={ended}, alphaAccepted={alpha.NativeCompletionAccepted}");
                    }
                    break;

                case ClearCancelCase.SingleDatasourceCanceledAfterCleanerExitsZero:
                    if (ended != OperationStatus.Completed
                        || repair.Outcome != OperationStatus.Completed
                        || !alpha.NativeCompletionAccepted)
                    {
                        wrong.Add($"{step}: ended={ended}, outcome={repair.Outcome}, alphaAccepted={alpha.NativeCompletionAccepted}");
                    }
                    break;

                case ClearCancelCase.TwoDatasourcesCanceledAfterLastCleanerExitsZero:
                    if (ended != OperationStatus.Completed
                        || repair.Outcome != OperationStatus.Completed
                        || !alpha.NativeCompletionAccepted
                        || beta is not { NativeCompletionAccepted: true })
                    {
                        wrong.Add($"{step}: ended={ended}, outcome={repair.Outcome}, alphaAccepted={alpha.NativeCompletionAccepted}, betaAccepted={beta?.NativeCompletionAccepted}");
                    }
                    break;

                case ClearCancelCase.TwoDatasourcesCanceledAfterFirstCleanerExitsZero:
                    if (ended != OperationStatus.Canceled
                        || !alpha.NativeCompletionAccepted
                        || beta is not { NativeCompletionAccepted: false }
                        || run.Rust.ClearedPaths.Count != 1)
                    {
                        wrong.Add($"{step}: ended={ended}, alphaAccepted={alpha.NativeCompletionAccepted}, betaAccepted={beta?.NativeCompletionAccepted}, clearedCount={run.Rust.ClearedPaths.Count}");
                    }
                    break;
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a cache clear canceled after a datasource's cache_cleaner exited 0 dropped the completed datasource or ended Canceled:\n"
            + string.Join("\n", wrong));
    }
}
