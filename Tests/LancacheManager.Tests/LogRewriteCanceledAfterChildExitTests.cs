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
/// A log removal whose child exited 0 has already rewritten the log and published its result, so a Cancel that lands
/// while the host is still draining the child's stdout EOF must not turn the completed rewrite into Canceled. A Cancel
/// that lands while the child is still running kills the child and ends the removal Canceled.
/// </summary>
public sealed class LogRewriteCanceledAfterChildExitTests
{
    [Fact]
    public async Task ALogRemovalCanceledAfterItsChildExitsZeroCompletesAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var wrong = new List<string>();
        var cases = 0;

        foreach (var afterChildExit in new[] { false, true })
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
                JsonSerializer.Serialize(afterChildExit
                    ? new LogRemovalProgress
                    {
                        PercentComplete = 100,
                        Status = "completed",
                        StageKey = "signalr.logRemoval.complete",
                        FilesProcessed = 1,
                        LinesProcessed = 1,
                        LinesRemoved = 1,
                        LinesRemovedByStem = new Dictionary<string, long> { ["access.log"] = 1 },
                        LinesRemovedBeforePositionByStem = new Dictionary<string, long> { ["access.log"] = 1 }
                    }
                    : new LogRemovalProgress
                    {
                        PercentComplete = 25,
                        Status = "running",
                        StageKey = "signalr.logRemoval.processing",
                        FilesProcessed = 0,
                        LinesProcessed = 1,
                        LinesRemoved = 0
                    }));

            var binaryPath = host.Services.GetRequiredService<IPathResolver>().GetRustLogManagerPath();
            Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
            var script = afterChildExit
                ? string.Join('\n',
                    "#!/bin/sh",
                    "eval \"progress_path=\\${$#}\"",
                    $"rm -f \"{accessLog}\"",
                    $"if [ -n \"$LANCACHE_LOG_RESULT\" ]; then cp \"{publicationPath}\" \"$LANCACHE_LOG_RESULT\"; fi",
                    $"cp \"{progressTemplatePath}\" \"$progress_path\"",
                    "printf '%s\\n' '{\"event\":\"progress\",\"status\":\"completed\",\"stageKey\":\"signalr.logRemoval.complete\",\"percentComplete\":100}'",
                    "exit 0") + "\n"
                : string.Join('\n',
                    "#!/bin/sh",
                    "eval \"progress_path=\\${$#}\"",
                    $"cp \"{progressTemplatePath}\" \"$progress_path\"",
                    "printf '%s\\n' '{\"event\":\"progress\",\"status\":\"running\",\"stageKey\":\"signalr.logRemoval.processing\",\"percentComplete\":25}'",
                    "read _wait_for_stop",
                    "exit 1") + "\n";
            await File.WriteAllTextAsync(binaryPath, script);
            File.SetUnixFileMode(
                binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var nginx = host.Create<NginxLogRotationService>();
            var cache = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
            typeof(CacheManagementService)
                .GetField("_cacheLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cache, new SemaphoreSlim(1, 1));
            typeof(CacheManagementService)
                .GetField("_pathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cache, host.Services.GetRequiredService<IPathResolver>());
            typeof(CacheManagementService)
                .GetField("_notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cache, host.Services.GetRequiredService<ISignalRNotificationService>());

            var holdStage = afterChildExit ? "signalr.logRemoval.complete" : "signalr.logRemoval.processing";
            var childProgressEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseChildProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, CacheScanDetectionPhaseTests.RecordingNotifications>();
            ((CacheScanDetectionPhaseTests.RecordingNotifications)(object)notifications).OnSent = (eventName, value) =>
            {
                if (eventName == SignalREvents.LogRemovalProgress
                    && value?.GetType().GetProperty("StageKey")?.GetValue(value) as string == holdStage
                    && childProgressEntered.TrySetResult())
                {
                    releaseChildProgress.Task.GetAwaiter().GetResult();
                }
            };

            var removal = host.Create<RustLogRemovalService>(nginx, cache, notifications);

            var start = typeof(RustLogRemovalService).GetMethod(
                "StartRemovalForDatasourceAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var removalTask = (Task<bool>)start.Invoke(removal, ["steam", "alpha"])!;

            await childProgressEntered.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
            var operation = Assert.Single(host.Tracker.GetActiveOperations(OperationType.LogRemoval));
            var process = Assert.IsType<Process>(operation.AssociatedProcess);

            if (afterChildExit)
            {
                await process.WaitForExitAsync().WaitAsync(ForceStoppedOwnerHost.Timeout);
                Assert.Equal(0, process.ExitCode);
            }
            else
            {
                Assert.False(process.HasExited);
            }

            host.Tracker.CancelOperation(operation.Id);
            releaseChildProgress.TrySetResult();

            var succeeded = await removalTask.WaitAsync(ForceStoppedOwnerHost.Timeout);
            var ended = (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(host.Tracker, operation.Id)).Status;
            var state = host.Services.GetRequiredService<StateService>();
            var repair = state.LoadOperationRepairs().Single(item => item.Id == operation.Id);
            var logGone = !File.Exists(accessLog);

            if (afterChildExit)
            {
                if (!succeeded || ended != OperationStatus.Completed || repair.Outcome != OperationStatus.Completed || !logGone)
                {
                    wrong.Add($"cancel after child exited 0: succeeded={succeeded}, ended={ended}, repair={repair.Outcome}, logGone={logGone}");
                }
            }
            else if (succeeded || ended != OperationStatus.Canceled || repair.Outcome != OperationStatus.Canceled || logGone)
            {
                wrong.Add($"cancel while child still ran: succeeded={succeeded}, ended={ended}, repair={repair.Outcome}, logGone={logGone}");
            }

            cases++;
        }

        Assert.True(cases > 0);
        Assert.True(
            wrong.Count == 0,
            "a log removal whose child exited 0 was turned into Canceled when Cancel landed before EOF was read:\n"
            + string.Join("\n", wrong));
    }
}
