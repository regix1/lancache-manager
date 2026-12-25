using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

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

    // The import registered and set the busy flag before it waits for the logs, so neither may refuse the reset.
    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(1L, 9L)]
    public async Task AResetGoesBeforeAnImportThatIsOwedTheNextTurnAsync(long requested, long stored)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetLogPosition("alpha", 7);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 }));
        var importContext = new LogFileLockTests.PumpedContext();
        LogFileLock step = await LogFileLockTests.LockAsync(fixture.RepairOwner, LogFileLockKind.Rewrite);
        using CancellationTokenSource importCts = new();
        Guid importId = RegisterImport(fixture.Tracker, importCts, liveIngest: false);
        LogsControllerRustFileOperationsTests.SetRunFlag(fixture.Processor, true);
        Task<LogFileLock> import = importContext.Run(() => LogFileLockTests.LockAsync(fixture.RepairOwner, LogFileLockKind.Ingest, importId));
        Assert.False(import.IsCompleted);
        // The end of the step owes the import the next turn, and the import has not taken it yet.
        await step.DisposeAsync();

        IActionResult answer = await fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = requested }).WaitAsync(Wait);

        Assert.IsType<OkObjectResult>(answer);
        Assert.Equal(stored, fixture.State.GetLogPosition("alpha"));
        Assert.False(import.IsCompleted);
        await importContext.RunNextAsync();
        await using LogFileLock importLock = await import.WaitAsync(Wait);
        Assert.Equal(stored, fixture.State.GetLogPosition("alpha"));
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(0L, true)]
    [InlineData(1L, false)]
    [InlineData(1L, true)]
    public async Task AnImportThatReadsTheLogsRefusesTheResetAsync(long requested, bool liveIngest)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetLogPosition("alpha", 7);
        using CancellationTokenSource importCts = new();
        Guid importId = RegisterImport(fixture.Tracker, importCts, liveIngest);
        LogsControllerRustFileOperationsTests.SetRunFlag(fixture.Processor, true);
        await using LogFileLock import = await LogFileLockTests.LockAsync(fixture.RepairOwner, LogFileLockKind.Ingest, importId);

        IActionResult answer = await fixture.Controller.ResetDatasourceLogPositionAsync(
            "alpha",
            new UpdateLogPositionRequest { Position = requested }).WaitAsync(Wait);

        ErrorResponse refusal = Assert.IsType<ErrorResponse>(Assert.IsType<ConflictObjectResult>(answer).Value);
        Assert.Equal("errors.logs.processingActive", refusal.StageKey);
        Assert.Equal(7, fixture.State.GetLogPosition("alpha"));
        Assert.Empty(fixture.RustHelper.CountRequests);
        Assert.False(fixture.RepairOwner.IsLogResetRunning);
    }

    // A reset is marked before it asks for the logs. From then on a manual import stands back, whether the logs are
    // free or its own turn is owed, and the reset does not wait for that turn.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AManualImportStandsBackFromTheStartOfAResetAsync(bool turnOwed)
    {
        await using OperationRepairTests.RepairHarness harness =
            await OperationRepairTests.RepairHarness.CreateAsync(_root, start: false);
        OperationStateService owner = harness.Owner;
        var importContext = new LogFileLockTests.PumpedContext();
        using CancellationTokenSource importCts = new();
        Guid importId = RegisterImport(harness.Tracker, importCts, liveIngest: false);
        LogFileLock step = await LogFileLockTests.LockAsync(owner, LogFileLockKind.Rows);
        Task<LogFileLock> import = importContext.Run(() => LogFileLockTests.LockAsync(owner, LogFileLockKind.Ingest, importId));
        if (turnOwed)
        {
            await step.DisposeAsync();
            Assert.True(owner.TryBeginLogReset());
        }
        else
        {
            Assert.True(owner.TryBeginLogReset());
            await step.DisposeAsync();
        }

        await importContext.RunNextAsync();
        Assert.False(import.IsCompleted, "the import took the logs while a log position reset runs");
        await using (await LogFileLockTests.LockAsync(owner, LogFileLockKind.Rows).WaitAsync(Wait))
        {
        }

        // Each change of the lock wakes the import once; only the end of the reset lets it in.
        await importContext.RunNextAsync();
        Assert.False(import.IsCompleted, "the import took the logs before the log position reset ended");
        owner.EndLogReset();
        await importContext.RunNextAsync();
        await using LogFileLock importLock = await import.WaitAsync(Wait);
    }

    // The turn belongs to the import that waited through a step. A live import that comes in during a reset must not
    // use it up, or the next job's step goes before the import that waited.
    [Fact]
    public async Task ALiveImportDuringAResetLeavesTheOwedTurnToTheWaitingImportAsync()
    {
        await using OperationRepairTests.RepairHarness harness =
            await OperationRepairTests.RepairHarness.CreateAsync(_root, start: false);
        OperationStateService owner = harness.Owner;
        var importContext = new LogFileLockTests.PumpedContext();
        var stepContext = new LogFileLockTests.PumpedContext();
        using CancellationTokenSource importCts = new();
        Guid importId = RegisterImport(harness.Tracker, importCts, liveIngest: false);
        LogFileLock step = await LogFileLockTests.LockAsync(owner, LogFileLockKind.Rows);
        Task<LogFileLock> import = importContext.Run(() => LogFileLockTests.LockAsync(owner, LogFileLockKind.Ingest, importId));
        Task<LogFileLock> nextStep = stepContext.Run(() => LogFileLockTests.LockAsync(owner, LogFileLockKind.Rows));
        await step.DisposeAsync();

        Assert.True(owner.TryBeginLogReset());
        using CancellationTokenSource liveCts = new();
        Guid liveId = RegisterImport(harness.Tracker, liveCts, liveIngest: true);
        await using (await LogFileLockTests.LockAsync(owner, LogFileLockKind.Ingest, liveId).WaitAsync(Wait))
        {
        }
        owner.EndLogReset();

        await stepContext.RunNextAsync();
        Assert.False(nextStep.IsCompleted, "another job's step took the turn the waiting import was owed");
        await importContext.RunNextAsync();
        await using (await import.WaitAsync(Wait))
        {
        }
        await stepContext.RunNextAsync();
        await using LogFileLock nextStepLock = await nextStep.WaitAsync(Wait);
    }

    private static Guid RegisterImport(UnifiedOperationTracker tracker, CancellationTokenSource source, bool liveIngest) =>
        tracker.RegisterOperation(OperationType.LogProcessing, "Log Processing", source, liveIngest: liveIngest);
}
