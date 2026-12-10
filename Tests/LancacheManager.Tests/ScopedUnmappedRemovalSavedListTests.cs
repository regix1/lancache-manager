using System.Text.Json;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using static LancacheManager.Tests.NoLogServiceRemovalTests;
using static LancacheManager.Tests.UnmappedFileRemovalTests;

namespace LancacheManager.Tests;

/// <summary>
/// What a removal scoped to one service label leaves in the saved unmapped list: the labels the run
/// never touched after it stops over its limit or fails a delete, and nothing after it ends partway
/// through its deletes without a report.
/// </summary>
public sealed class ScopedUnmappedRemovalSavedListTests
{
    [Theory]
    [InlineData(true, 0, "errors.unmappedRemoval.moreThanConfirmed")]
    [InlineData(false, 1, "errors.unmappedRemoval.deleteFailed")]
    public async Task ARunThatStopsOverItsLimitOrFailsADelete_KeepsTheOtherLabelInTheSavedListAsync(
        bool overLimit,
        long removeFailures,
        string expectedMessage)
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
        fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
        {
            await EmitDeleteStartAndReportAsync(
                process,
                onProgressEvent,
                Run.RemoveReport(
                    overLimit: overLimit,
                    removedFiles: overLimit ? 0 : 2,
                    removeFailures: removeFailures,
                    remaining:
                    [
                        new UnmappedService { Service = "origin", FileCount = 2, TotalSizeBytes = 2048 },
                        new UnmappedService { Service = "other", FileCount = 2, TotalSizeBytes = 2048 }
                    ]));
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var ended = await fixture.RunScopedRemovalAsync("origin");

        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal(expectedMessage, ended.Message);
        var saved = JsonSerializer.Deserialize<List<UnmappedService>>((await fixture.StoredBucketAsync())!)!;
        var other = Assert.Single(saved, service => service.Service == "other");
        Assert.Equal(2L, other.FileCount);
        Assert.Equal(2048UL, other.TotalSizeBytes);
    }

    [Fact]
    public async Task AChildThatExitsAfterReachingItsDeleteStage_ClearsTheSavedListAsync()
    {
        await using var fixture = await ScopedRunFixture.CreateAsync();
        await SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
        Assert.NotNull(await fixture.StoredBucketAsync());
        fixture.Rust.OnRun = async (process, _, _, _) =>
        {
            // The child wrote its delete stage, then died before it sent the event or its report.
            await File.WriteAllTextAsync(
                Run.QuotedArgument(process, 2),
                """{"status":"running","stageKey":"signalr.unmappedRemove.running","percentComplete":92}""",
                CancellationToken.None);
            return new ProcessExecutionResult { ExitCode = 1, Error = "killed" };
        };

        var ended = await fixture.RunScopedRemovalAsync("origin");

        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal("errors.unmappedRemoval.failed", ended.Message);
        Assert.Null(await fixture.StoredBucketAsync());
    }
}
