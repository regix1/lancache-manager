using System.Collections.Concurrent;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// Orders of the steps around a cache-file count: a removal's deletes against its log steps, a
/// writer's end against a reopened dialog, the count's end against "Count in background", and a
/// kept count against the dialog's close.
/// </summary>
public sealed class CacheFileCountOrderTests
{
    /// <summary>
    /// On a cache with two datasources, the log step of the first datasource stops the speed
    /// tracker's child, which fires the count's download watch. Every datasource's delete must run
    /// before that, so each one reuses the count's sweep instead of walking the whole cache again.
    /// </summary>
    [Fact]
    public async Task TwoDatasourceRemoval_EveryDatasourceDeleteReusesTheCountSweepAsync()
    {
        var removals = new (
            string Name,
            Func<CountRunHarness, Task> Count,
            Func<CountRunHarness, Func<double, string, Dictionary<string, object?>?, int, long, Task>, Task> Remove)[]
        {
            (
                "named game removal",
                harness => harness.Service.CountNamedGameCacheFilesAsync(
                    "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None),
                (harness, progress) => harness.Service.RemoveNamedGameFromCacheAsync(
                    "riot", "Valorant", "valorant", CancellationToken.None, progress)
            ),
            (
                "service removal",
                harness => harness.Service.CountServiceCacheFilesAsync(
                    "riot", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None),
                (harness, progress) => harness.Service.RemoveServiceFromCacheAsync(
                    "riot", CancellationToken.None, progress)
            )
        };
        Assert.NotEmpty(removals);

        foreach (var removal in removals)
        {
            await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true, "alpha", "beta");
            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
                if (launch.ArgumentList.Contains("--count-only"))
                {
                    if (sweepIndex >= 0)
                    {
                        File.WriteAllText(launch.ArgumentList[sweepIndex + 1], "{\"files\":[]}");
                    }
                    WriteCountOutput(launch, 2);
                }
                else
                {
                    WriteRemovalOutput(launch, 2);
                }
                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };

            await removal.Count(harness);
            Assert.Equal(2, harness.Rust.Launches.Count);
            Assert.All(harness.Rust.Launches, launch => Assert.Contains("--sweep-file", launch.ArgumentList));
            harness.Rust.Launches.Clear();

            // A datasource's completion tick comes after its log step, which is where the log step
            // stops the speed tracker's child.
            var childStopped = false;
            await removal.Remove(harness, (_, stageKey, _, _, _) =>
            {
                if (stageKey.Length == 0 && !childStopped)
                {
                    childStopped = true;
                    CacheScanGateHarness.SetField(harness.SpeedTracker, "_childStoppedForStep", true);
                    CacheScanGateHarness.SetField(harness.SpeedTracker, "_childStops", 1L);
                }
                return Task.CompletedTask;
            });

            Assert.True(childStopped, $"{removal.Name}: no datasource reported that it finished");
            Assert.Equal(2, harness.Rust.Launches.Count);
            for (var index = 0; index < harness.Rust.Launches.Count; index++)
            {
                Assert.True(
                    harness.Rust.Launches[index].ArgumentList.Contains("--sweep-file"),
                    $"{removal.Name}: the delete on datasource {index + 1} of 2 ran after an earlier datasource's log step "
                    + "stopped the tracker child, so it swept the whole cache again instead of reusing the count's sweep");
            }
        }
    }

    /// <summary>
    /// A same-service removal ends while a finished number waits in the background. A dialog
    /// reopened at any point after that removal ends must count again, never show the number
    /// counted before the removal deleted those files.
    /// </summary>
    [Fact]
    public async Task WriterEnd_ReopenAtAnyPointAfterTheWriterEndsNeverJoinsTheOldNumberAsync()
    {
        foreach (var reopenBeforeEndHandlers in new[] { true, false })
        {
            await using var harness = await CountRunHarness.CreateAsync();
            var writerId = Guid.Empty;
            using var releaseEndHandlers = new ManualResetEventSlim();
            var endHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void HoldWriterEnd(OperationInfo ended)
            {
                if (ended.Id == writerId)
                {
                    releaseEndHandlers.Wait(TimeSpan.FromSeconds(10));
                }
            }
            void MarkWriterEndHandled(OperationInfo ended)
            {
                if (ended.Id == writerId)
                {
                    endHandled.TrySetResult();
                }
            }

            // End handlers run in subscription order on one worker, so the service built after the
            // hold handles the writer's end only once the test releases it.
            harness.Tracker.OperationTerminal += HoldWriterEnd;
            var service = harness.CreateFreshServiceInstance();
            harness.Tracker.OperationTerminal += MarkWriterEndHandled;
            try
            {
                var countId = harness.Tracker.RegisterOperation(
                    OperationType.CacheFileCount,
                    "Cache file count: Valorant",
                    new CancellationTokenSource(),
                    new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
                    notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
                    target: "Valorant");
                service.KeepCountInBackground(countId, countId, "named", "riot:valorant");
                service.PublishCount(new CacheManagementService.CacheFileCountState(countId, null, 7, 7 * 1024, null));
                harness.Tracker.CompleteOperation(countId, success: true);
                Assert.Equal(countId, await service.FindBackgroundCountAsync("named", "riot:valorant"));

                writerId = harness.Tracker.RegisterOperation(
                    OperationType.GameRemoval,
                    "Game Removal (League)",
                    new CancellationTokenSource(),
                    new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });
                harness.Tracker.CompleteOperation(writerId, success: true);
                if (!reopenBeforeEndHandlers)
                {
                    releaseEndHandlers.Set();
                    await endHandled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                var when = reopenBeforeEndHandlers
                    ? "after the Riot removal ended but before its end handlers ran"
                    : "after the Riot removal's end handlers ran";
                var joined = await service.FindBackgroundCountAsync("named", "riot:valorant");
                Assert.True(
                    joined == null,
                    $"Reopening Remove {when} joined the count finished before that removal, so the dialog shows its 7 files");
                Assert.True(
                    service.GetCacheFileCount(countId) == null,
                    $"Reopening Remove {when} still finds the 7 files counted before that removal");
            }
            finally
            {
                releaseEndHandlers.Set();
                harness.Tracker.OperationTerminal -= HoldWriterEnd;
                harness.Tracker.OperationTerminal -= MarkWriterEndHandled;
            }
        }
    }

    /// <summary>
    /// "Count in background" closes the dialog on 204, so a 204 is right only when a card for the
    /// count shows. The count can end before the request, while the request runs, or after it.
    /// </summary>
    [Fact]
    public async Task KeepInBackground_AnswersNoContentOnlyWhenACardShowsTheCountAsync()
    {
        foreach (var countEnds in new[] { "before the request", "while the request runs", "after the request" })
        {
            await using var harness = await CountRunHarness.CreateAsync();
            var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Rust.OnLaunch = async (launch, _, token) =>
            {
                countEntered.TrySetResult();
                await releaseCount.Task.WaitAsync(token);
                WriteCountOutput(launch, 4);
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
                "riot", "Valorant", CancellationToken.None, "valorant");
            var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
            await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            using var countEnded = new ManualResetEventSlim();
            void OnCountEnded(OperationInfo ended)
            {
                if (ended.Id == countId)
                {
                    countEnded.Set();
                }
            }
            harness.Tracker.OperationTerminal += OnCountEnded;
            try
            {
                if (countEnds == "before the request")
                {
                    releaseCount.TrySetResult();
                    await harness.WaitForEndAsync(countId);
                }
                else if (countEnds == "while the request runs")
                {
                    // The route stops the count's unpolled-cancel watch after it has read the count
                    // as running; the count ends at that moment.
                    var watchStops = (ConcurrentDictionary<Guid, CancellationTokenSource>)
                        CacheScanGateHarness.GetField(harness.Service, "_countWatchStops")!;
                    Assert.True(watchStops.TryGetValue(countId, out var watchStop));
                    watchStop!.Token.Register(() =>
                    {
                        releaseCount.TrySetResult();
                        countEnded.Wait(TimeSpan.FromSeconds(10));
                    });
                }

                IActionResult? answer = null;
                ConflictException? refusal = null;
                try
                {
                    answer = harness.Controller.KeepCacheFileCountInBackground(countId);
                }
                catch (ConflictException conflict)
                {
                    refusal = conflict;
                }

                releaseCount.TrySetResult();
                await harness.WaitForEndAsync(countId);

                if (answer is NoContentResult)
                {
                    var row = harness.Tracker.GetRuns().Runs.SingleOrDefault(run => run.OperationId == countId);
                    Assert.True(
                        row is { Visibility: RunVisibility.Card, Closed: false },
                        $"Count in background answered 204 for a count that ended {countEnds}, so the dialog closed, "
                        + $"but no card shows the count (row visibility {row?.Visibility.ToString() ?? "none"})");
                }
                else
                {
                    Assert.True(refusal != null, $"Count in background answered {answer} for a count that ended {countEnds}");
                    Assert.Equal("errors.cache.countNotRunning", refusal!.StageKey);

                    // The dialog answers that refusal with one status poll, which shows the number.
                    Assert.Equal(4, CacheFileCountContractTests.Status(harness.Controller, countId).CacheFilesFound);
                }
            }
            finally
            {
                releaseCount.TrySetResult();
                harness.Tracker.OperationTerminal -= OnCountEnded;
            }
        }
    }

    /// <summary>
    /// Both "Count in background" requests reach the server and both replies are lost, so the dialog
    /// does not know the count was kept. Closing it must leave that kept count running, while a count
    /// nobody kept still stops when its dialog closes.
    /// </summary>
    [Fact]
    public async Task CountStopRoute_LeavesAKeptCountRunningAndStopsACountNobodyKeptAsync()
    {
        var stopRoute = typeof(CacheController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(method => method.GetCustomAttributes<HttpPostAttribute>()
                .Any(post => post.Template == "count/{operationId:guid}/stop"));
        Assert.True(
            stopRoute != null,
            "No POST count/{operationId}/stop route: closing a count's dialog can only send the shared cancel route, "
            + "which cancels a count the server kept in the background");

        foreach (var kept in new[] { true, false })
        {
            await using var harness = await CountRunHarness.CreateAsync();
            var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Rust.OnLaunch = async (launch, _, token) =>
            {
                countEntered.TrySetResult();
                await releaseCount.Task.WaitAsync(token);
                WriteCountOutput(launch, 6);
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
                "riot", "Valorant", CancellationToken.None, "valorant");
            var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
            await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                if (kept)
                {
                    Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
                }

                var arguments = stopRoute!.GetParameters()
                    .Select(parameter => parameter.ParameterType == typeof(Guid) ? (object)countId : CancellationToken.None)
                    .ToArray();
                var answer = stopRoute.Invoke(harness.Controller, arguments);
                if (answer is Task pending)
                {
                    await pending;
                    answer = pending.GetType().GetProperty("Result")?.GetValue(pending);
                }
                Assert.IsType<NoContentResult>(answer);

                if (kept)
                {
                    var running = harness.Tracker.GetOperation(countId);
                    Assert.True(
                        running is { CompletedAt: null, Canceled: false } && running.Status != OperationStatus.Canceling,
                        "Closing the dialog after both Count in background replies were lost stopped the count the server kept");
                }

                releaseCount.TrySetResult();
                var ended = await harness.WaitForEndAsync(countId);
                Assert.Equal(kept ? OperationStatus.Completed : OperationStatus.Canceled, ended.Status);
            }
            finally
            {
                releaseCount.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task FindBackgroundCount_WriterCompletingDuringDatabaseAwait_ReturnsNullWithoutJoiningAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countId = harness.Tracker.RegisterOperation(
            OperationType.CacheFileCount,
            "Cache file count: Valorant",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:valorant", EntityName = "Valorant" },
            notice: new RunNotice(NotificationMode.Hidden, RunTrigger.Manual),
            target: "Valorant");
        harness.Service.KeepCountInBackground(countId, countId, "named", "riot:valorant");
        harness.Service.PublishCount(new CacheManagementService.CacheFileCountState(
            countId, null, 7, 7 * 1024, null, LogBoundary: 100));
        harness.Tracker.CompleteOperation(countId, success: true);

        var blockingContexts = new BlockingDbContexts(harness.Contexts);
        CacheScanGateHarness.SetField(
            harness.Service,
            "_dbContextFactory",
            blockingContexts);

        var findTask = harness.Service.FindBackgroundCountAsync("named", "riot:valorant");
        await blockingContexts.FirstCreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var writerId = harness.Tracker.RegisterOperation(
            OperationType.GameRemoval,
            "Game Removal (League)",
            new CancellationTokenSource(),
            new RemovalMetrics { EntityKind = "named", EntityKey = "riot:league", EntityName = "League", Service = "riot" });
        harness.Tracker.CompleteOperation(writerId, success: true);

        blockingContexts.ReleaseFirstCreate.TrySetResult(true);

        var joined = await findTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(joined);

        var joinedMap = (ConcurrentDictionary<Guid, byte>)
            CacheScanGateHarness.GetField(harness.Service, "_joinedBackgroundCounts")!;
        Assert.False(joinedMap.ContainsKey(countId));
    }

    [Fact]
    public async Task CanceledCacheFileCount_DeletesProgressAndOutputJsonFilesImmediatelyAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? progressPath = null;
        string? outputPath = null;

        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            outputPath = launch.ArgumentList[^2];
            progressPath = launch.ArgumentList[^1];
            Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
            await File.WriteAllTextAsync(progressPath, "{\"percent_complete\":40}", CancellationToken.None);
            await File.WriteAllTextAsync(outputPath, "{\"cache_files_found\":2,\"bytes_found\":2048}", CancellationToken.None);
            countEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(progressPath);
        Assert.NotNull(outputPath);
        Assert.True(File.Exists(progressPath));
        Assert.True(File.Exists(outputPath));

        Assert.IsType<NoContentResult>(harness.Controller.StopCacheFileCount(countId));
        var ended = await harness.WaitForEndAsync(countId);
        Assert.Equal(OperationStatus.Canceled, ended.Status);

        Assert.False(File.Exists(progressPath), $"Progress JSON file was left behind: {progressPath}");
        Assert.False(File.Exists(outputPath), $"Output JSON file was left behind: {outputPath}");
    }

    [Theory]
    [InlineData(OperationType.CorruptionRemoval)]
    [InlineData(OperationType.EvictionRemoval)]
    public async Task MatchingWriterCompletingDuringWalkingCount_DisarmsSweepRecountsAndPreservesFreshBackgroundAnswerAsync(
        OperationType writerType)
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        var firstWalkEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWalk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;

        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            var attempt = Interlocked.Increment(ref launches);
            if (attempt == 1)
            {
                var sweepIndex = launch.ArgumentList.IndexOf("--sweep-file");
                if (sweepIndex >= 0)
                {
                    await File.WriteAllTextAsync(launch.ArgumentList[sweepIndex + 1], "{\"files\":[\"stale\"]}", CancellationToken.None);
                }

                firstWalkEntered.TrySetResult();
                await releaseFirstWalk.Task.WaitAsync(token);
                WriteCountOutput(launch, 10);
                return new ProcessExecutionResult { ExitCode = 0 };
            }

            WriteCountOutput(launch, 4);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await firstWalkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
            Assert.True(harness.HasArmedSweep("named:riot:valorant"));

            // Write a Riot LogEntry and complete a matching writer while the first walk is in flight.
            await using (var db = await harness.Contexts.CreateDbContextAsync())
            {
                db.LogEntries.Add(new LogEntryRecord
                {
                    Timestamp = DateTime.UtcNow,
                    ClientIp = "10.0.0.5",
                    Service = "riot",
                    Method = "GET",
                    Url = "/channels/public/bundles/recount",
                    StatusCode = 200,
                    BytesServed = 4096,
                    CacheStatus = "MISS",
                    Datasource = "alpha"
                });
                await db.SaveChangesAsync();
            }

            object writerScope = writerType == OperationType.EvictionRemoval
                ? new EvictionRemovalMetadata { Scope = "service", Key = "riot" }
                : new RemovalMetrics { EntityKind = "service", EntityKey = "riot", EntityName = "riot", Service = "riot" };

            var writerId = harness.Tracker.RegisterOperation(
                writerType,
                $"{writerType} (riot)",
                new CancellationTokenSource(),
                writerScope);
            harness.Tracker.CompleteOperation(writerId, success: true);

            Assert.False(harness.HasArmedSweep("named:riot:valorant"));

            releaseFirstWalk.TrySetResult();
            var ended = await harness.WaitForEndAsync(countId);
            Assert.Equal(OperationStatus.Completed, ended.Status);
            Assert.Equal(2, harness.Rust.Launches.Count);
            Assert.DoesNotContain("--sweep-file", harness.Rust.Launches[1].ArgumentList);
            Assert.False(harness.HasArmedSweep("named:riot:valorant"));

            // Because the recount read a fresh post-writer LogBoundary, reopening Remove joins it
            // and receives the post-writer count (4) rather than the pre-writer count (10).
            Assert.Equal(countId, await harness.Service.FindBackgroundCountAsync("named", "riot:valorant"));
            Assert.Equal(4, CacheFileCountContractTests.Status(harness.Controller, countId).CacheFilesFound);
        }
        finally
        {
            releaseFirstWalk.TrySetResult();
        }
    }

    [Fact]
    public async Task RepeatedMatchingWritersDuringEveryWalkAttempt_FailCountCleanlyAfterBoundedRetriesAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        var launches = 0;

        harness.Rust.OnLaunch = (launch, _, _) =>
        {
            Interlocked.Increment(ref launches);
            var writerId = harness.Tracker.RegisterOperation(
                OperationType.CorruptionRemoval,
                "Corruption Removal (riot)",
                new CancellationTokenSource(),
                new RemovalMetrics { EntityKind = "service", EntityKey = "riot", EntityName = "riot", Service = "riot" });
            harness.Tracker.CompleteOperation(writerId, success: true);
            WriteCountOutput(launch, 5);
            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        };

        var started = await harness.Controller.StartNamedGameCacheFileCountAsync(
            "riot", "Valorant", CancellationToken.None, "valorant");
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;

        var ended = await harness.WaitForEndAsync(countId);
        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal("errors.cache.countFailed", ended.Message);
        Assert.Equal(3, Volatile.Read(ref launches));

        var status = CacheFileCountContractTests.Status(harness.Controller, countId);
        Assert.False(status.IsProcessing);
        Assert.Null(status.CacheFilesFound);
        Assert.Equal("errors.cache.countFailed", status.StageKey);
    }

    [Fact]
    public async Task BackgroundedUnmappedCount_ReopenAfterNewLogEntry_ReturnsNullInsteadOfJoiningStaleCountAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        await AddLogEntryAsync(harness, "/depot/12345/chunk/before");
        var countId = await StartAndCompleteBackgroundedUnmappedCountAsync(harness);
        await AddLogEntryAsync(harness, "/depot/12345/chunk/after");

        var joined = await harness.Service.FindBackgroundCountAsync("bulk", string.Empty);
        Assert.Null(joined);
        Assert.Null(harness.Service.GetCacheFileCount(countId));
    }

    [Fact]
    public async Task BackgroundedUnmappedCount_ReopenWithoutNewLogEntry_JoinsExistingCountAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync();
        await AddLogEntryAsync(harness, "/depot/12345/chunk/before");
        var countId = await StartAndCompleteBackgroundedUnmappedCountAsync(harness);

        var joined = await harness.Service.FindBackgroundCountAsync("bulk", string.Empty);
        Assert.Equal(countId, joined);

        var state = harness.Service.GetCacheFileCount(countId);
        Assert.NotNull(state);
        Assert.Equal(3, state.CacheFilesFound);
        Assert.Equal(3072L, state.BytesFound);
    }

    private static async Task<Guid> StartAndCompleteBackgroundedUnmappedCountAsync(CountRunHarness harness)
    {
        var detectorBinary = harness.Paths.GetRustGameDetectorPath();
        Directory.CreateDirectory(Path.GetDirectoryName(detectorBinary)!);
        File.WriteAllText(detectorBinary, string.Empty);

        var countEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Rust.OnLaunch = async (launch, _, token) =>
        {
            countEntered.TrySetResult();
            await releaseCount.Task.WaitAsync(token);
            var quotedTokens = launch.Arguments.Split('"');
            var outputJsonPath = quotedTokens[3];
            Directory.CreateDirectory(Path.GetDirectoryName(outputJsonPath)!);
            await File.WriteAllTextAsync(
                outputJsonPath,
                """{"indexed_cache_files":5,"scanned_files":5,"scanned_bytes":5120,"unmapped_eligible":[{"service":"steam","file_count":3,"total_bytes":3072,"sample_urls":[]}]}""",
                CancellationToken.None);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        var started = await harness.Controller.StartUnmappedCacheFileCountAsync(CancellationToken.None);
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(started).Value).OperationId!.Value;
        await countEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            Assert.IsType<NoContentResult>(harness.Controller.KeepCacheFileCountInBackground(countId));
        }
        finally
        {
            releaseCount.TrySetResult();
        }

        var ended = await harness.WaitForEndAsync(countId);
        Assert.Equal(OperationStatus.Completed, ended.Status);
        return countId;
    }

    private static async Task AddLogEntryAsync(CountRunHarness harness, string url)
    {
        await using var db = await harness.Contexts.CreateDbContextAsync();
        db.LogEntries.Add(new LogEntryRecord
        {
            Timestamp = DateTime.UtcNow,
            ClientIp = "10.0.0.5",
            Service = "steam",
            Method = "GET",
            Url = url,
            StatusCode = 200,
            BytesServed = 4096,
            CacheStatus = "MISS",
            Datasource = "alpha"
        });
        await db.SaveChangesAsync();
    }
}
