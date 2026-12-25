using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using LancacheManager.Infrastructure.Services;

namespace LancacheManager.Tests;

/// <summary>
/// Locks the committed-boundary DownloadsRefresh contract: the original run fires only when a
/// valid terminal checkpoint proves committed rows, it precedes every post-pass, and every
/// emission awaits NotifyAllAsync so cache invalidation precedes the hub send.
/// OperationStateService owns the abnormal recovery refresh.
/// </summary>
public sealed class RustLogProcessorRefreshContractTests
{
    private static LogProcessingProgress TerminalCheckpoint(
        string terminalStatus, long entriesSaved) => new()
    {
        SchemaVersion = 1,
        TerminalStatus = terminalStatus,
        EntriesSaved = entriesSaved
    };

    [Theory]
    [InlineData("completed")]
    [InlineData("completed_with_warnings")]
    [InlineData("partial")]
    [InlineData("canceled")]
    [InlineData("failed")]
    public void HasCommittedDownloads_TrueForEveryTerminalStatusWithSavedEntries(string status)
    {
        Assert.True(RustLogProcessorService.HasCommittedDownloads(TerminalCheckpoint(status, 1)));
    }

    [Fact]
    public void HasCommittedDownloads_FalseWhenNoEntriesWereSaved()
    {
        Assert.False(RustLogProcessorService.HasCommittedDownloads(TerminalCheckpoint("completed", 0)));
    }

    [Fact]
    public void HasCommittedDownloads_FalseWithoutValidTerminalCheckpoint()
    {
        Assert.False(RustLogProcessorService.HasCommittedDownloads(null));

        // A pre-contract writer (schema 0) or a non-terminal/unknown status must never be
        // trusted, even when it claims saved entries.
        Assert.False(RustLogProcessorService.HasCommittedDownloads(new LogProcessingProgress
        {
            SchemaVersion = 0,
            TerminalStatus = "completed",
            EntriesSaved = 10
        }));
        Assert.False(RustLogProcessorService.HasCommittedDownloads(TerminalCheckpoint("", 10)));
        Assert.False(RustLogProcessorService.HasCommittedDownloads(TerminalCheckpoint("done", 10)));
    }

    [Theory]
    [InlineData("completed", true)]
    [InlineData("completed_with_warnings", true)]
    [InlineData("partial", false)]
    [InlineData("failed", false)]
    [InlineData("canceled", false)]
    public void ZeroEntryCheckpointSatisfiesRefreshOnlyForSuccessfulCompletion(
        string status,
        bool expected)
    {
        Assert.Equal(
            expected,
            RustLogProcessorService.SatisfiesDownloadsRefresh(TerminalCheckpoint(status, 0)));
        Assert.False(
            RustLogProcessorService.SatisfiesDownloadsRefresh(TerminalCheckpoint(status, 1)));
    }

    [Fact]
    public void RefreshTransportFailureIsHandledBeforeAcceptedCountsAreSaved()
    {
        var source = ReadSource("Infrastructure", "Services", "Rust", "RustLogProcessorService.cs");
        var boundary = source.IndexOf(
            "var refreshSatisfied = SatisfiesDownloadsRefresh(finalProgress);",
            StringComparison.Ordinal);
        var notify = source.IndexOf("await NotifyCommittedDownloadsAsync(finalProgress);", boundary, StringComparison.Ordinal);
        var transportLog = source.IndexOf(
            "Downloads refresh failed after an accepted log-processing checkpoint",
            notify,
            StringComparison.Ordinal);
        var save = source.IndexOf("await SaveProcessingSourceAsync(", transportLog, StringComparison.Ordinal);

        Assert.True(boundary >= 0, "the refresh-satisfaction boundary is missing");
        Assert.True(notify > boundary, "the committed refresh must follow predicate evaluation");
        Assert.True(transportLog > notify, "refresh transport failure must be logged");
        Assert.True(save > transportLog, "accepted checkpoint counts must be saved after transport failure");
    }

    [Fact]
    public void EveryTerminalBranchUsesTheConfirmedRepairMetrics()
    {
        var source = ReadSource("Infrastructure", "Services", "Rust", "RustLogProcessorService.cs");
        var finishCalls = CountOccurrences(source, "await FinishProcessingRepairAsync(");
        var capturedCalls = Regex.Count(
            source,
            @"(?:terminalMetrics =|var confirmed =|finalMetrics =) await FinishProcessingRepairAsync\(");

        Assert.Equal(finishCalls, capturedCalls);

        var finishStart = source.IndexOf(
            "private async Task<LogProcessingTerminalMetrics> FinishProcessingRepairAsync(",
            StringComparison.Ordinal);
        var finishEnd = source.IndexOf("private void ReleaseProcessingState", finishStart, StringComparison.Ordinal);
        var finishBody = source[finishStart..finishEnd];
        Assert.Contains("repairOwner.FinishRepairAsync(", finishBody, StringComparison.Ordinal);
        Assert.DoesNotContain("repairOwner.SaveRepairAsync(", finishBody, StringComparison.Ordinal);
        Assert.Contains("retained.EntriesProcessed", finishBody, StringComparison.Ordinal);
        Assert.Contains("retained.LinesProcessed", finishBody, StringComparison.Ordinal);
    }

    [Fact]
    public void CommittedRefreshPrecedesEveryPostPass()
    {
        var source = ReadSource("Infrastructure", "Services", "Rust", "RustLogProcessorService.cs");

        var committedEmit = source.IndexOf("await NotifyCommittedDownloadsAsync(finalProgress);", StringComparison.Ordinal);
        var epicResolve = source.IndexOf("epicMappingService.ResolveDownloadsAsync()", StringComparison.Ordinal);
        var blizzardResolve = source.IndexOf("battleNetMappingService.ResolveDownloadsAsync(", StringComparison.Ordinal);
        var xboxResolve = source.IndexOf("xboxMappingService.ResolveDownloadsAsync()", StringComparison.Ordinal);

        Assert.True(committedEmit >= 0, "committed-boundary emit call site is missing");
        Assert.True(epicResolve > committedEmit, "Epic resolve must run after the committed-boundary refresh");
        Assert.True(blizzardResolve > epicResolve, "Blizzard resolve must run after Epic");
        Assert.True(xboxResolve > blizzardResolve, "Xbox resolve must run after Blizzard");

        // Both endings that run the post-passes call them after the committed refresh.
        var partialPostPasses = source.IndexOf("await RunPostPassesAsync(finalProgress.EntriesSaved, liveIngest);", StringComparison.Ordinal);
        var completedPostPasses = source.IndexOf("await RunPostPassesAsync(finalProgress!.EntriesSaved, liveIngest);", StringComparison.Ordinal);
        Assert.True(partialPostPasses > committedEmit, "the partial ending's post-passes must follow the committed-boundary refresh");
        Assert.True(completedPostPasses > committedEmit, "the completed ending's post-passes must follow the committed-boundary refresh");
    }

    [Fact]
    public void ProcessorEmitsDownloadsRefreshOnlyViaAwaitedNotifyAllAsync()
    {
        var source = ReadSource("Infrastructure", "Services", "Rust", "RustLogProcessorService.cs");

        // Fire-and-forget skips the dashboard cache-generation bump that must precede the
        // hub send, so it can serve a refetch a stale batch. It must never appear here.
        Assert.DoesNotContain("NotifyAllFireAndForget", source, StringComparison.Ordinal);

        Assert.Equal(1, CountOccurrences(source, "NotifyAllAsync(SignalREvents.DownloadsRefresh"));
    }

    [Fact]
    public void IngestionScopesDuplicatesAndActiveDownloadsToDatasource()
    {
        var source = ReadRepositorySource(["rust-processor", "src", "log_processor.rs"]);

        Assert.Contains("WHERE \"Datasource\" = $6", source, StringComparison.Ordinal);
        Assert.Contains("WHERE \\\"Id\\\" = $10 AND \\\"Datasource\\\" = $11", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\\\"Datasource\\\" IS NULL", source, StringComparison.Ordinal);

        var activeStatements = source.Split('\n')
            .Where(line =>
                line.Contains("\\\"Downloads\\\"", StringComparison.Ordinal) &&
                (line.Contains("SELECT", StringComparison.Ordinal) || line.Contains("UPDATE", StringComparison.Ordinal)))
            .ToArray();

        Assert.Equal(11, activeStatements.Length);
        Assert.All(activeStatements, statement =>
            Assert.Contains("\\\"Datasource\\\" = $", statement, StringComparison.Ordinal));
        Assert.DoesNotContain("SET \\\"IsActive\\\" = false", source, StringComparison.Ordinal);
        Assert.Equal(11, CountOccurrences(source, "\\\"IsEvicted\\\" = false"));

        var update = Assert.Single(activeStatements, line =>
            line.Contains("UPDATE \\\"Downloads\\\"", StringComparison.Ordinal));
        Assert.Contains("GREATEST(\\\"EndTimeUtc\\\", $1)", update, StringComparison.Ordinal);
        Assert.Contains("LEAST(\\\"StartTimeUtc\\\", $12)", update, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(source, "LOCK TABLE \\\"Downloads\\\" IN ROW EXCLUSIVE MODE"));
        Assert.DoesNotContain(activeStatements.Where(line => line.Contains("SELECT", StringComparison.Ordinal)),
            line => line.Contains("\\\"IsActive\\\" = true", StringComparison.Ordinal));
        Assert.Equal(2, CountOccurrences(update, "$1 > \\\"EndTimeUtc\\\""));
        Assert.DoesNotContain("$1 >= \\\"EndTimeUtc\\\"", update, StringComparison.Ordinal);
        Assert.Contains("\\\"Service\\\" = CASE WHEN \\\"GameName\\\" IS NULL THEN $13 ELSE \\\"Service\\\" END", update, StringComparison.Ordinal);

        var adoption = Assert.Single(activeStatements, line =>
            line.Contains("strpos(lower(", StringComparison.Ordinal));
        Assert.Contains("\\\"LogEntries\\\"", adoption, StringComparison.Ordinal);
    }

    [Fact]
    public void NotifyAllAsyncInvalidatesLiveCacheBeforeTheHubSend()
    {
        var source = ReadSource("Infrastructure", "Services", "SignalRNotificationService.cs");

        var invalidate = source.IndexOf("InvalidateLiveCache()", StringComparison.Ordinal);
        var hubSend = source.IndexOf("ClientsFor(eventName).SendAsync(eventName, data)", StringComparison.Ordinal);
        Assert.True(invalidate >= 0, "NotifyAllAsync must invalidate the live dashboard cache");
        Assert.True(hubSend > invalidate, "cache invalidation must precede the hub send");
    }

    [Fact]
    public void AnInteractiveRunCompletesTheMomentTheProcessorFinishes()
    {
        var source = ReadSource("Infrastructure", "Services", "Rust", "RustLogProcessorService.cs");

        // The busy flag still clears before the operation completes, so polling sees the run end,
        // and nothing waits in between.
        var finalize = source.IndexOf("if (!liveIngest && shouldFinalizeOperation)", StringComparison.Ordinal);
        Assert.True(finalize >= 0, "the interactive finalize branch is missing");
        int finished = source.IndexOf("await FinishProcessingRepairAsync(", finalize, StringComparison.Ordinal);
        var completed = source.IndexOf("_operationTracker.CompleteOperation(ownerOperationId.Value, true", finalize, StringComparison.Ordinal);
        Assert.True(finished > finalize, "the interactive finalize branch must finish its repair, which clears IsProcessing");
        Assert.True(completed > finished, "IsProcessing must clear before the operation completes");
        Assert.DoesNotContain("Task.Delay(", source[finalize..completed], StringComparison.Ordinal);

        int finish = source.IndexOf(
            "private async Task<LogProcessingTerminalMetrics> FinishProcessingRepairAsync(", StringComparison.Ordinal);
        int cleared = source.IndexOf("ReleaseProcessingState(operationId);", finish, StringComparison.Ordinal);
        int saved = source.IndexOf("await repairOwner.FinishRepairAsync(", finish, StringComparison.Ordinal);
        Assert.True(cleared > finish, "finishing the repair must clear IsProcessing");
        Assert.True(saved > cleared, "IsProcessing must clear before the repair waits for its refresh");
    }

    // A log position reset takes the logs as soon as the import gives them back. Positions stored after that would
    // undo the reset.
    [Fact]
    public void EveryEndingThatStoresPositionsStoresThemBeforeItGivesTheLogsBack()
    {
        string source = ReadSource("Infrastructure", "Services", "Rust", "RustLogProcessorService.cs");
        const string merge = "var mergedPositions = MergedSourcePositions(";
        int endings = 0;
        for (int start = source.IndexOf(merge, StringComparison.Ordinal); start >= 0;
            start = source.IndexOf(merge, start + merge.Length, StringComparison.Ordinal))
        {
            int recorded = source.IndexOf("_stateService.RecordLogIngestPass(", start, StringComparison.Ordinal);
            int givenBack = source.IndexOf("await logLock.DisposeAsync();", start, StringComparison.Ordinal);
            Assert.True(recorded > start, "an ending merges its positions and records no pass");
            Assert.True(givenBack > recorded, "an ending gives the logs back before it records its pass");
            endings++;
        }

        Assert.Equal(2, endings);
    }

    [Fact]
    public void MappingRunsInsideLogProcessingKeepTheirNotices()
    {
        // The Rust processor is not built for tests, so these call sites are read, not run.
        var processor = Regex.Replace(
            ReadSource("Infrastructure", "Services", "Rust", "RustLogProcessorService.cs"), @"\s+", "");
        var startup = Regex.Replace(
            ReadSource("Infrastructure", "Services", "Mapping", "BattleNetMappingStartupResolveService.cs"), @"\s+", "");

        // Riot: a full card during an interactive run; nothing unless it fails during live ingest.
        Assert.Contains(
            "newRiotMappingRunReporter(_notifications,_operationTracker,_logger,liveIngest?newRunNotice(NotificationMode.Hidden,RunTrigger.Scheduled):newRunNotice(NotificationMode.All,RunTrigger.Manual),cancelOwner:()=>{if(ownerOperationId.HasValue){_operationTracker.CancelOperation(ownerOperationId.Value);}},processingToken);",
            processor, StringComparison.Ordinal);
        // Battle.net: a background row during an interactive run; nothing unless it fails otherwise.
        Assert.Contains(
            "battleNetMappingService.ResolveDownloadsAsync(liveIngest?newRunNotice(NotificationMode.Hidden,RunTrigger.Scheduled):newRunNotice(NotificationMode.Silent,RunTrigger.Manual))",
            processor, StringComparison.Ordinal);
        Assert.Contains(
            "_mappingService.ResolveDownloadsAsync(newRunNotice(NotificationMode.Hidden,RunTrigger.Startup),stoppingToken)",
            startup, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Core", "Services", "EpicMapping", "EpicMappingService.Mapping.cs")]
    [InlineData("Core", "Services", "BattleNet", "BattleNetMappingService.cs")]
    [InlineData("Core", "Services", "Xbox", "XboxMappingService.cs")]
    public void MappingPassesStillEmitTheirOwnRefresh(params string[] pathSegments)
    {
        var source = ReadSource(pathSegments);
        Assert.Contains("NotifyAllAsync(SignalREvents.DownloadsRefresh", source, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string source, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }

    private static string ReadSource(params string[] pathSegments)
    {
        return ReadRepositorySource(["Api", "LancacheManager", .. pathSegments]);
    }

    private static string ReadRepositorySource(
        string[] pathSegments,
        [CallerFilePath] string sourcePath = "")
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(sourcePath)!);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "lancache-manager.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new DirectoryNotFoundException("Repository root not found");
        }

        var path = Path.Combine([directory.FullName, .. pathSegments]);
        return File.ReadAllText(path);
    }
}
