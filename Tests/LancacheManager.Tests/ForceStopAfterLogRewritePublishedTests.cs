using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A Force stop of a log removal whose child has not yet published its rewrite stops the child and ends the removal
/// Canceled with the log untouched. Once the child has published its rewrite the log is already rewritten, so a Force
/// stop that lands before the child exits lets it exit and ends the removal Completed, not Canceled for work that
/// happened. A child whose tail after publishing never ends (stalled on the log mount) is waited for a bounded time
/// only: the removal then ends Canceled and the child is stopped.
/// </summary>
public sealed class ForceStopAfterLogRewritePublishedTests
{
    private static readonly TimeSpan KillWindow = TimeSpan.FromSeconds(2);

    // The bounded wait for a published child's tail is one minute; this leaves a margin over it.
    private static readonly TimeSpan StalledTailBound = TimeSpan.FromSeconds(75);

    [Fact]
    public async Task AForceStopEndsALogRemovalByWhetherItsChildPublishedTheRewriteAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var wrong = new List<string>();
        foreach (var (published, tailStalls) in new[] { (false, false), (true, false), (true, true) })
        {
            await using var host = await ForceStoppedOwnerHost.CreateAsync();
            var accessLog = Path.Combine(host.Root, "logs", "alpha", "access.log");
            await File.WriteAllTextAsync(accessLog, "line\n");
            var identity = NginxWriterProbe.ReadIdentity(accessLog);
            var publicationPath = Path.Combine(host.Root, "publication.json");
            await File.WriteAllTextAsync(
                publicationPath,
                JsonSerializer.Serialize(
                    new NginxPublicationResult(
                        true,
                        [new NginxPublicationRecord(accessLog, identity, null, null, Changed: true, Deleted: true)]),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var progressTemplatePath = Path.Combine(host.Root, "progress-template.json");
            await File.WriteAllTextAsync(
                progressTemplatePath,
                JsonSerializer.Serialize(new LogRemovalProgress
                {
                    PercentComplete = 100,
                    Status = "completed",
                    StageKey = "signalr.logRemoval.complete",
                    FilesProcessed = 1,
                    LinesProcessed = 1,
                    LinesRemoved = 1,
                    LinesRemovedByStem = new Dictionary<string, long> { ["access.log"] = 1 },
                    LinesRemovedBeforePositionByStem = new Dictionary<string, long> { ["access.log"] = 1 }
                }));
            var runningTemplatePath = Path.Combine(host.Root, "running-template.json");
            await File.WriteAllTextAsync(
                runningTemplatePath,
                JsonSerializer.Serialize(new LogRemovalProgress
                {
                    PercentComplete = 25,
                    Status = "running",
                    StageKey = "signalr.logRemoval.processing",
                    FilesProcessed = 0,
                    LinesProcessed = 1,
                    LinesRemoved = 0
                }));

            // The child stops at the point under test, says so on stdout, and goes on only once the test lets it.
            var mayGoOn = Path.Combine(host.Root, "may-go-on");
            // The child names itself, since a fix may run it without linking it to the operation.
            var childIdPath = Path.Combine(host.Root, "child-id");
            var publish = new[]
            {
                $"rm -f \"{accessLog}\"",
                $"if [ -n \"$LANCACHE_LOG_RESULT\" ]; then cp \"{publicationPath}\" \"$LANCACHE_LOG_RESULT\"; fi",
                "cp \"" + progressTemplatePath + "\" \"$progress_path\""
            };
            var stop = new[]
            {
                published ? ":" : "cp \"" + runningTemplatePath + "\" \"$progress_path\"",
                published
                    ? "printf '%s\\n' '{\"event\":\"progress\",\"status\":\"completed\",\"stageKey\":\"signalr.logRemoval.complete\",\"percentComplete\":100}'"
                    : "printf '%s\\n' '{\"event\":\"progress\",\"status\":\"running\",\"stageKey\":\"signalr.logRemoval.processing\",\"percentComplete\":25}'",
                tailStalls
                    ? "while true; do sleep 0.05; done"
                    : $"while [ ! -f \"{mayGoOn}\" ]; do sleep 0.05; done"
            };
            var binaryPath = host.Services.GetRequiredService<IPathResolver>().GetRustLogManagerPath();
            Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
            await File.WriteAllTextAsync(binaryPath, string.Join('\n',
                new[] { "#!/bin/sh", "eval \"progress_path=\\${$#}\"", $"echo $$ > \"{childIdPath}\"" }
                    .Concat(published ? publish.Concat(stop) : stop.Concat(publish))
                    .Append("exit 0")) + "\n");
            File.SetUnixFileMode(binaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var cache = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
            foreach (var (field, value) in new (string, object)[]
                     {
                         ("_cacheLock", new SemaphoreSlim(1, 1)),
                         ("_pathResolver", host.Services.GetRequiredService<IPathResolver>()),
                         ("_notifications", host.Services.GetRequiredService<ISignalRNotificationService>())
                     })
            {
                typeof(CacheManagementService)
                    .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(cache, value);
            }

            var atStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopStage = published ? "signalr.logRemoval.complete" : "signalr.logRemoval.processing";
            var notifications = DispatchProxy.Create<ISignalRNotificationService, CacheScanDetectionPhaseTests.RecordingNotifications>();
            ((CacheScanDetectionPhaseTests.RecordingNotifications)(object)notifications).OnSent = (eventName, value) =>
            {
                if (eventName == SignalREvents.LogRemovalProgress
                    && value?.GetType().GetProperty("StageKey")?.GetValue(value) as string == stopStage)
                {
                    atStop.TrySetResult();
                }
            };
            var removal = host.Create<RustLogRemovalService>(host.Create<NginxLogRotationService>(), cache, notifications);

            var removalTask = (Task<bool>)typeof(RustLogRemovalService)
                .GetMethod("StartRemovalForDatasourceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(removal, ["steam", "alpha"])!;
            await atStop.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
            var operation = Assert.Single(host.Tracker.GetActiveOperations(OperationType.LogRemoval));
            using var process = Process.GetProcessById(int.Parse((await File.ReadAllTextAsync(childIdPath)).Trim()));
            Assert.False(process.HasExited, "the child exited before the Force stop, so the stop proves nothing");

            await host.ForceStopAsync(operation.Id);
            // A child the stop ends is gone within this window; only then may a child the stop left alone go on.
            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(KillWindow));
            await File.WriteAllTextAsync(mayGoOn, "");

            if (tailStalls)
            {
                // The removal must end on its own within the bounded wait; a child still running after it is stopped
                // here so the test ends instead of hanging.
                var endedInTime = await Task.WhenAny(removalTask, Task.Delay(StalledTailBound)) == removalTask;
                var childStopped = process.HasExited;
                if (!endedInTime)
                {
                    process.Kill(entireProcessTree: true);
                    await Record.ExceptionAsync(() => removalTask.WaitAsync(ForceStoppedOwnerHost.Timeout));
                }

                OperationStatus? stalledEnd = endedInTime
                    ? (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(host.Tracker, operation.Id)).Status
                    : null;
                if (!endedInTime || !childStopped || stalledEnd != OperationStatus.Canceled)
                {
                    wrong.Add($"Force stop after the child published, its tail stalled: ended within {StalledTailBound.TotalSeconds:0} s="
                        + $"{endedInTime}, child stopped={childStopped}, ended {stalledEnd} (expected Canceled)");
                }
                continue;
            }

            var succeeded = await removalTask.WaitAsync(ForceStoppedOwnerHost.Timeout);
            var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(host.Tracker, operation.Id)).Status;
            var logGone = !File.Exists(accessLog);
            var label = published ? "Force stop after the child published its rewrite" : "Force stop before the child published";
            var expected = published ? OperationStatus.Completed : OperationStatus.Canceled;
            if (ended != expected || succeeded != published || logGone != published)
            {
                wrong.Add($"{label}: ended {ended} (expected {expected}), succeeded={succeeded}, log rewritten={logGone}");
            }
        }

        Assert.True(wrong.Count == 0, "a Force stop of a log removal: " + string.Join("; ", wrong));
    }
}
