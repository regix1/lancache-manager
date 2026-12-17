using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log removal that matched nothing ends amber with the nothingMatched warning. One that removed lines
/// ends as a success without it.
/// </summary>
public sealed class LogRemovalNothingMatchedTests
{
    private const string NothingMatchedStageKey = "signalr.logRemoval.nothingMatched";

    [Fact]
    public async Task ARemovalThatMatchedNothingEndsWithTheNothingMatchedWarningAsync()
    {
        var (ended, warnings) = await RunAsync(new LogRemovalProgress
        {
            PercentComplete = 100,
            Status = "completed",
            StageKey = NothingMatchedStageKey,
            FilesProcessed = 1,
            LinesProcessed = 1,
            LinesRemoved = 0
        });

        // The run ends on the warning's key and as a success, so a failed ending that kept the warning cannot pass.
        Assert.True(ended.Success);
        Assert.Equal(NothingMatchedStageKey, ended.StageKey);
        var warning = Assert.Single(warnings, warning => warning.StageKey == NothingMatchedStageKey);
        Assert.Equal("steam", warning.Context["service"]);
    }

    [Fact]
    public async Task ARemovalThatRemovedLinesEndsAsASuccessWithoutTheNothingMatchedWarningAsync()
    {
        var (ended, warnings) = await RunAsync(new LogRemovalProgress
        {
            PercentComplete = 100,
            Status = "completed",
            StageKey = "signalr.logRemoval.complete",
            FilesProcessed = 1,
            LinesProcessed = 3,
            LinesRemoved = 2
        });

        // Both asserts together mean a failed nginx reopen cannot pass this test.
        Assert.True(ended.Success);
        Assert.DoesNotContain(warnings, warning => warning.StageKey == NothingMatchedStageKey);
    }

    [Fact]
    public async Task ARemovalCanceledAfterItsChildRewroteTheLogEndsAsASuccessAsync()
    {
        // The Cancel lands after the child rewrote the log and before it exits 0, so the lines are already gone.
        var (ended, _) = await RunAsync(new LogRemovalProgress
        {
            PercentComplete = 100,
            Status = "completed",
            StageKey = "signalr.logRemoval.complete",
            FilesProcessed = 1,
            LinesProcessed = 3,
            LinesRemoved = 2
        }, cancelBeforeExit: true);

        Assert.True(ended.Success);
        Assert.False(ended.Canceled);
    }

    private static async Task<(SignalRNotifications.LogRemovalComplete Ended, IReadOnlyList<RunWarning> Warnings)> RunAsync(
        LogRemovalProgress ending,
        bool cancelBeforeExit = false)
    {
        await using var harness = await LogRemovalProgressTests.LogStepHarness.CreateAsync();
        typeof(RustLogRemovalService)
            .GetField("_rustProcessHelper", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(harness.Removal, new EndsWithProgress(harness.Rust, ending, cancelBeforeExit ? harness.Tracker : null));

        Assert.True(await harness.RunRemovalAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        var ended = await harness.WaitForCompletionEventAsync().WaitAsync(TimeSpan.FromSeconds(15));

        var removalRun = Assert.Single(
            harness.Tracker.GetRuns().Runs,
            listed => listed.OperationType == OperationType.LogRemoval.ToWireString());
        return (ended, removalRun.Warnings);
    }

    /// <summary>
    /// The removal's child as the harness runs it, except that it writes <paramref name="ending"/> and exits. It never
    /// hands off to the harness child, which would overwrite the progress file the service reads once after exit.
    /// With <paramref name="cancelThrough"/> set, a Cancel lands on the run just before the child exits.
    /// </summary>
    private sealed class EndsWithProgress(
        RustProcessHelper step,
        LogRemovalProgress ending,
        IUnifiedOperationTracker? cancelThrough = null) : RustProcessHelper(
        NullLogger<RustProcessHelper>.Instance,
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        (IPathResolver)LogRemovalQuietStretchTests.QuietAfterReports.Field(step, "_pathResolver"),
        (IUnifiedOperationTracker)LogRemovalQuietStretchTests.QuietAfterReports.Field(step, "_operationTracker"))
    {
        public override async Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo start,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
        {
            // The progress file is the last value, after the command, the log directory and the service.
            var progressPath = start.ArgumentList[^1];
            Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
            if (ending.LinesRemoved > 0)
            {
                // The service reopens nginx after a removal that changed lines, and the reopen reads this result.
                var check = JsonSerializer.Deserialize<NginxPublicationCheckFile>(
                    await File.ReadAllTextAsync(start.Environment["LANCACHE_LOG_CHECK"]!, cancellationToken),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                await File.WriteAllTextAsync(
                    start.Environment["LANCACHE_LOG_RESULT"]!,
                    JsonSerializer.Serialize(
                        new NginxPublicationResult(
                            true,
                            check.Files.Select(file => new NginxPublicationRecord(
                                file.TargetPath,
                                file.OriginalIdentity,
                                null,
                                file.OriginalIdentity,
                                Changed: false,
                                Deleted: false)).ToList()),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    cancellationToken);
            }

            await File.WriteAllTextAsync(progressPath, JsonSerializer.Serialize(ending), cancellationToken);
            cancelThrough?.CancelOperation(operationId!.Value);
            return new ProcessExecutionResult { ExitCode = 0 };
        }
    }
}
