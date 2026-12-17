using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Tests.NoLogServiceRemovalTests;
using static LancacheManager.Tests.UnmappedFileRemovalTests;

namespace LancacheManager.Tests;

/// <summary>
/// Every ending of a no-log removal of one service that is not a clean finish keeps the service in
/// the list (its detection row and its platform's prefill records) and leaves the saved Unmapped
/// files list as that ending says: unchanged when nothing was deleted, replaced with the run's
/// remaining list when the pass finished, cleared when a delete happened and the pass did not finish.
/// </summary>
public sealed class ScopedUnmappedRemovalEndingsTests
{
    private const string Service = "steam";

    // The list the pass reports as left over, apart from the list the fixture saved before the run.
    private static readonly UnmappedService[] Remaining =
    [
        new UnmappedService { Service = "other", FileCount = 1, TotalSizeBytes = 100 }
    ];

    [Theory]
    [InlineData("noFullScan", "errors.unmappedRemoval.noFullScan")]
    [InlineData("trackerStopped", "errors.unmappedRemoval.trackerStopped")]
    [InlineData("repairRunning", "errors.unmappedRemoval.repairRunning")]
    [InlineData("logsMissing", "errors.unmappedRemoval.logsMissing")]
    [InlineData("logsBehind", "errors.unmappedRemoval.logsBehind")]
    [InlineData("cacheEmpty", "errors.unmappedRemoval.cacheEmpty")]
    [InlineData("childExit", "errors.unmappedRemoval.failed")]
    [InlineData("canceled", null)]
    public async Task EndingBeforeAnyDelete_KeepsTheServiceAndLeavesTheSavedListUnchangedAsync(
        string ending,
        string? stageKey)
    {
        await using var fixture = await ScopedRunFixture.CreateAsync(fullScan: ending != "noFullScan");
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, Service, addPrefill: true);
        var seeded = await fixture.StoredBucketAsync();
        Assert.NotNull(seeded);

        switch (ending)
        {
            case "trackerStopped":
                CacheScanGateHarness.SetField(fixture.Tracker, "_unreportedSinceUtc", DateTime.UtcNow);
                break;
            case "repairRunning":
                var repairs = (ConcurrentDictionary<Guid, OperationRepair>)typeof(OperationStateService)
                    .GetField("_repairs", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(fixture.Repairs.Owner)!;
                var repairId = Guid.NewGuid();
                repairs[repairId] = new OperationRepair
                {
                    Id = repairId,
                    Type = OperationType.GameRemoval,
                    Name = "Cache removal",
                    StartedAt = DateTime.UtcNow,
                    Phase = OperationRepairPhase.Repairing
                };
                break;
            case "logsMissing":
                File.Delete(Path.Combine(fixture.Datasources.GetDatasources()[0].LogPath, "access.log"));
                fixture.Importer.OnRead = _ => Task.FromResult(false);
                break;
            case "logsBehind":
                fixture.Importer.OnRead = _ => Task.FromResult(false);
                break;
            case "cacheEmpty":
                fixture.Rust.Report = Run.EmptyIndexReport();
                break;
            case "childExit":
                fixture.Rust.OnRun = (_, _, _, _) =>
                    Task.FromResult(new ProcessExecutionResult { ExitCode = 1, Error = "boom" });
                break;
            case "canceled":
                fixture.Rust.OnRun = async (_, operationId, cancellationToken, _) =>
                {
                    fixture.Repairs.Tracker.CancelOperation(operationId!.Value);
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                    return new ProcessExecutionResult { ExitCode = 0 };
                };
                break;
        }

        var ended = await fixture.RunScopedRemovalAsync(Service);

        if (stageKey is null)
        {
            Assert.Equal(OperationStatus.Canceled, ended.Status);
        }
        else
        {
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal(stageKey, ended.Message);
        }
        await AssertServiceKeptAsync(fixture);
        Assert.Equal(seeded, await fixture.StoredBucketAsync());
    }

    [Theory]
    [InlineData("overLimit", "errors.unmappedRemoval.moreThanConfirmed")]
    [InlineData("deleteFailed", "errors.unmappedRemoval.deleteFailed")]
    [InlineData("rowDeleteThrows", null)]
    public async Task EndingAfterTheDeletePass_KeepsTheServiceAndReplacesTheSavedListAsync(
        string ending,
        string? stageKey)
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, Service, addPrefill: true);
        fixture.RefreshTracker.ThrowOnDetectionDelete = ending == "rowDeleteThrows";
        var report = Run.RemoveReport(
            overLimit: ending == "overLimit",
            removeFailures: ending == "deleteFailed" ? 1 : 0,
            remaining: Remaining);
        fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
        {
            await EmitDeleteStartAndReportAsync(process, onProgressEvent, report);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var ended = await fixture.RunScopedRemovalAsync(Service);

        if (stageKey is null)
        {
            // The files are gone once the pass ends, so a fault in the detection row delete after it
            // does not fail the removal; the row stays.
            Assert.Equal(OperationStatus.Completed, ended.Status);
        }
        else
        {
            Assert.Equal(OperationStatus.Failed, ended.Status);
            Assert.Equal(stageKey, ended.Message);
        }
        await AssertServiceKeptAsync(fixture);
        var stored = await fixture.StoredBucketAsync();
        Assert.NotNull(stored);
        var left = Assert.Single(JsonSerializer.Deserialize<List<UnmappedService>>(stored)!);
        Assert.Equal(("other", 1L, 100UL), (left.Service, left.FileCount, left.TotalSizeBytes));
    }

    [Fact]
    public async Task DownloadAfterTheDeleteStage_KeepsTheServiceAndClearsTheSavedListAsync()
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, Service, addPrefill: true);
        fixture.Rust.OnRun = async (process, _, cancellationToken, _) =>
        {
            await File.WriteAllTextAsync(
                Run.QuotedArgument(process, 2),
                """{"status":"running","stageKey":"signalr.unmappedRemove.running","percentComplete":92}""",
                cancellationToken);
            CacheScanGateHarness.MakeBusy(fixture.Snapshot);
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var ended = await fixture.RunScopedRemovalAsync(Service);

        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal("errors.unmappedRemoval.downloadInProgress", ended.Message);
        await AssertServiceKeptAsync(fixture);
        Assert.Null(await fixture.StoredBucketAsync());
    }

    private static async Task AssertServiceKeptAsync(ScopedRunFixture fixture)
    {
        await using var db = await fixture.Contexts.CreateDbContextAsync();
        Assert.True(await db.CachedServiceDetections.AnyAsync(s => s.ServiceName == Service));
        Assert.Equal(1, await db.PrefillCachedApps.CountAsync());
        Assert.Equal(1, await db.PrefillCachedDepots.CountAsync());
    }
}
