using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// A cache-file count and a removal check the cache folder while holding the cache lock. A cache
/// mount that has stopped answering must end them with the mount's 503 at once, as a stalled log
/// mount does, instead of reading the folder with no limit and holding every later count and removal.
/// </summary>
public sealed class StalledCacheMountRemovalTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task CountAndRemoval_EndOnACacheFolderThatStoppedAnsweringAsync()
    {
        var steps = new (string Name, Func<CountRunHarness, Task> Run)[]
        {
            (
                "cache-file count",
                harness => harness.Service.CountNamedGameCacheFilesAsync(
                    "riot", "Valorant", "valorant", Guid.NewGuid(), (_, _) => Task.CompletedTask, CancellationToken.None)
            ),
            (
                "removal",
                harness => RemovalRepairHarness.RemoveNamedGameTrackedAsync(
                    harness.Service, harness.Tracker, harness.Notifications, "riot", "Valorant", "valorant")
            )
        };
        Assert.NotEmpty(steps);

        foreach (var step in steps)
        {
            await using CountRunHarness harness = await CountRunHarness.CreateAsync();
            await using (var db = await harness.Contexts.CreateDbContextAsync())
            {
                db.LogEntries.Add(new LogEntryRecord
                {
                    Service = "riot",
                    Url = "/channels/public/riot.bundle",
                    ClientIp = "10.0.0.1",
                    Timestamp = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
            harness.Rust.OnLaunch = (launch, _, _) =>
            {
                if (launch.ArgumentList.Contains("--count-only"))
                {
                    WriteCountOutput(launch, 2);
                }
                else
                {
                    WriteRemovalOutput(launch, 2);
                }
                return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
            };
            string cachePath = Assert.Single(harness.Datasources.GetDatasources()).CachePath;

            // An earlier read of the cache folder that never answered marks its mount as stalled.
            var mount = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var priorRequest = new CancellationTokenSource();
            Task<bool> stalledAsk = LogMount.AwaitAsync(() =>
            {
                blocked.TrySetResult();
                return mount.Task;
            }, cachePath, priorRequest.Token);
            await blocked.Task.WaitAsync(AnswerWindow);
            await priorRequest.CancelAsync();
            await Record.ExceptionAsync(() => stalledAsk.WaitAsync(AnswerWindow));

            try
            {
                Exception? error = await Record.ExceptionAsync(() => step.Run(harness).WaitAsync(AnswerWindow));

                Assert.True(
                    error is not null,
                    $"The {step.Name} went ahead and finished over the cache folder {cachePath} after its mount stopped answering, instead of ending with the mount's 503");
                Assert.IsType<ServiceUnavailableException>(error);
            }
            finally
            {
                mount.TrySetResult(true);
            }
        }
    }
}
