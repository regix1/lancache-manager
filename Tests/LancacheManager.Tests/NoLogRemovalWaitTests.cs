using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Tests.UnmappedFileRemovalTests;

namespace LancacheManager.Tests;

/// <summary>
/// A whole-service removal the request sent down the no-log path, whose service gains logged downloads while the
/// removal waits to start, does not end Completed while the service is still listed.
/// </summary>
public sealed class NoLogRemovalWaitTests
{
    [Fact]
    public async Task NoLogRemoval_ServiceLoggedWhileWaiting_DoesNotEndCompletedWithTheServiceStillListedAsync()
    {
        var wrong = new List<string>();
        foreach (var importedWhileLockHeld in new[] { false, true })
        {
            var label = importedWhileLockHeld
                ? "a client download is imported while the removal waits for the cache lock"
                : "a client download is imported while the removal waits in the queue behind another job";
            await using var fixture = await NoLogServiceRemovalTests.ScopedRunFixture.CreateAsync();
            fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            await NoLogServiceRemovalTests.SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                await NoLogServiceRemovalTests.EmitDeleteStartAndReportAsync(process, onProgressEvent,
                    Run.RemoveReport(removedFiles: 3, removedBytes: 3000));
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            // The request finds no logged address for the service, so it takes the no-log path.
            await fixture.Service.RemovalPaths.RequirePathAsync("origin", ServiceRemovalPath.NoLog);

            Guid operationId;
            if (importedWhileLockHeld)
            {
                await fixture.CacheLock.WaitAsync();
                operationId = (await fixture.Service.StartUnmappedFileRemovalAsync(
                    new UnmappedFilesLimits(10, 1_000_000), "origin"))!.Value;
                await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(fixture.Contexts, "origin");
                fixture.CacheLock.Release();
            }
            else
            {
                await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(fixture.Contexts, "origin");
                operationId = (await fixture.Service.StartUnmappedFileRemovalAsync(
                    new UnmappedFilesLimits(10, 1_000_000), "origin"))!.Value;
            }

            await fixture.Notifications.WhenEventAsync(SignalREvents.UnmappedFileRemovalComplete)
                .WaitAsync(TimeSpan.FromSeconds(10));
            var ended = fixture.Repairs.Tracker.GetOperation(operationId)!;
            await using var db = await fixture.Contexts.CreateDbContextAsync();
            var listed = await db.CachedServiceDetections.AnyAsync(row => row.ServiceName == "origin");
            if (ended.Status == OperationStatus.Completed && listed)
                wrong.Add($"{label}: the card ended Completed while the service is still listed");
        }

        Assert.True(wrong.Count == 0,
            "A no-log removal whose service was logged while it waited reports a clean finish: "
            + string.Join("; ", wrong));
    }
}
