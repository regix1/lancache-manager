using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The live import runs by itself while clients download, and no page shows it or can stop it. "Reset position"
/// therefore waits for its pass and is done, whichever of the two comes first.
/// </summary>
public sealed class LogResetDuringLiveImportTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(0L, 0L, true, false)]
    [InlineData(0L, 0L, true, true)]
    [InlineData(0L, 0L, false, false)]
    [InlineData(0L, 0L, false, true)]
    [InlineData(1L, 9L, true, false)]
    [InlineData(1L, 9L, true, true)]
    [InlineData(1L, 9L, false, false)]
    [InlineData(1L, 9L, false, true)]
    public async Task AResetGoesThroughWhileOnlyTheLiveImportReadsTheLogsAsync(
        long requested, long stored, bool oneDatasource, bool passEndsFirst)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetLogPosition("alpha", 7);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(9, 1, new Dictionary<string, long> { ["access.log"] = 9 }));
        using CancellationTokenSource passCts = new();
        Guid passId = fixture.Tracker.RegisterOperation(
            OperationType.LogProcessing, "Log Processing", passCts, liveIngest: true);
        LogsControllerRustFileOperationsTests.SetRunFlag(fixture.Processor, true);
        LogFileLock pass = await LogFileLockTests.LockAsync(fixture.RepairOwner, LogFileLockKind.Ingest, passId);
        // A pass saves the position it reached before it gives the logs back.
        async Task EndPassAsync()
        {
            fixture.State.SetLogPosition("alpha", 8);
            await pass.DisposeAsync();
            LogsControllerRustFileOperationsTests.SetRunFlag(fixture.Processor, false);
        }

        if (passEndsFirst)
        {
            await EndPassAsync();
        }
        var request = new UpdateLogPositionRequest { Position = requested };
        Task<IActionResult> reset = oneDatasource
            ? fixture.Controller.ResetDatasourceLogPositionAsync("alpha", request)
            : fixture.Controller.ResetLogPositionAsync(request);
        if (!passEndsFirst)
        {
            Assert.Equal(7, fixture.State.GetLogPosition("alpha"));
            Assert.Empty(fixture.RustHelper.CountRequests);
            await EndPassAsync();
        }

        IActionResult answer = await reset.WaitAsync(_wait);
        string? refusal = ((answer as ConflictObjectResult)?.Value as ErrorResponse)?.StageKey;
        Assert.True(refusal is null, $"the reset was refused with {refusal} because of an import no page shows");
        Assert.IsType<OkObjectResult>(answer);
        Assert.Equal(stored, fixture.State.GetLogPosition("alpha"));
        Assert.False(passCts.IsCancellationRequested, "the reset stopped the live import");
        Assert.False(fixture.RepairOwner.IsLogResetRunning);
    }
}
