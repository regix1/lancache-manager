using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// While a log position reset waits behind a running log count, a manual import pass must wait
/// for the reset instead of importing the old lines the reset is about to skip. Live ingest keeps
/// running beside the count.
/// </summary>
public sealed class LogResetBlocksManualIngestTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-log-reset-ingest-" + Guid.NewGuid().ToString("N"));

    public LogResetBlocksManualIngestTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ManualIngestWaitsBehindResetWaitingOnCountWhileLiveIngestRunsAsync()
    {
        await using OperationRepairTests.RepairHarness harness =
            await OperationRepairTests.RepairHarness.CreateAsync(_root, start: false);
        OperationStateService owner = harness.Owner;
        var stepContext = new LogFileLockTests.PumpedContext();
        var manualContext = new LogFileLockTests.PumpedContext();

        LogFileLock reader = await owner.LockLogFilesAsync(
            null,
            OperationType.GameRemoval,
            LogFileLockKind.Read,
            CancellationToken.None);

        Assert.True(owner.TryBeginLogReset());
        try
        {
            Task<LogFileLock> resetStep = stepContext.Run(() => owner.LockLogFilesAsync(
                null,
                OperationType.LogProcessing,
                LogFileLockKind.Rows,
                CancellationToken.None,
                personLogAction: true));
            Assert.False(resetStep.IsCompleted);

            using CancellationTokenSource liveCts = new();
            Guid liveId = harness.Tracker.RegisterOperation(
                OperationType.LogProcessing,
                "Log Processing",
                liveCts,
                liveIngest: true);
            await using (await owner.LockLogFilesAsync(
                liveId,
                OperationType.LogProcessing,
                LogFileLockKind.Ingest,
                CancellationToken.None).WaitAsync(Wait))
            {
            }

            using CancellationTokenSource manualCts = new();
            Guid manualId = harness.Tracker.RegisterOperation(
                OperationType.LogProcessing,
                "Log Processing",
                manualCts);
            Task<LogFileLock> manualPass = manualContext.Run(() => owner.LockLogFilesAsync(
                manualId,
                OperationType.LogProcessing,
                LogFileLockKind.Ingest,
                CancellationToken.None));
            Assert.False(
                manualPass.IsCompleted,
                "a manual import pass was granted ahead of a log position reset waiting behind a count");

            await reader.DisposeAsync();
            await stepContext.RunNextAsync();
            await using (await resetStep.WaitAsync(Wait))
            {
                await manualContext.RunNextAsync();
                Assert.False(
                    manualPass.IsCompleted,
                    "a manual import pass entered while the log position reset held the logs");
            }

            owner.EndLogReset();
            await manualContext.RunNextAsync();
            await using LogFileLock manualLock = await manualPass.WaitAsync(Wait);
        }
        finally
        {
            owner.EndLogReset();
            await reader.DisposeAsync();
        }
    }
}
