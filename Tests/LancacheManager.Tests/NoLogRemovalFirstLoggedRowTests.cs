using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Tests.UnmappedFileRemovalTests;

namespace LancacheManager.Tests;

/// <summary>
/// A scoped no-log removal keeps the service listed when the service's first logged download is
/// imported while the removal runs, whether it lands during the pass or after the finish checked for
/// logged rows and before the detection row is deleted. An import that waits there on the removal's
/// lock on the logged rows commits after the removal, as a download logged after it would.
/// </summary>
public sealed class NoLogRemovalFirstLoggedRowTests
{
    [Fact]
    public async Task AServiceLoggedWhileItsNoLogRemovalFinishes_StaysListedAsync()
    {
        var wrong = new List<string>();
        foreach (var importedWhen in new[]
                 {
                     "while the unmapped pass runs",
                     "after the finish checked for logged rows and before the detection row is deleted"
                 })
        {
            await using var fixture = await NoLogServiceRemovalTests.ScopedRunFixture.CreateAsync();
            fixture.Repairs.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
            await NoLogServiceRemovalTests.SeedServiceDetectionAndPrefillAsync(fixture.Contexts, "origin");
            var duringPass = importedWhen == "while the unmapped pass runs";
            fixture.Rust.OnRun = async (process, _, _, onProgressEvent) =>
            {
                if (duringPass)
                {
                    await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(fixture.Contexts, "origin");
                }

                await NoLogServiceRemovalTests.EmitDeleteStartAndReportAsync(process, onProgressEvent,
                    Run.RemoveReport(removedFiles: 3, removedBytes: 3000));
                return new ProcessExecutionResult { ExitCode = 0 };
            };
            Task? import = null;
            var importedBeforeRemovalCommit = duringPass;
            if (!duringPass)
            {
                string connectionString;
                await using (var connectionContext = await fixture.Contexts.CreateDbContextAsync())
                {
                    connectionString = connectionContext.Database.GetConnectionString()!;
                }

                // The importer sends the service's first logged row as the detection row delete is saved, from its
                // own connection. It either commits there, or waits on a lock the removal holds on the logged rows
                // and so commits after the removal does.
                fixture.RefreshTracker.BeforeDetectionDelete = async () =>
                {
                    import = RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(fixture.Contexts, "origin");
                    await Task.WhenAny(
                        import,
                        DownloadHistoryUpgradeTests.WaitForWaitingLockAsync(connectionString, "LogEntries"));
                    importedBeforeRemovalCommit = import.IsCompletedSuccessfully;
                };
            }

            await fixture.Service.RemovalPaths.RequirePathAsync("origin", ServiceRemovalPath.NoLog);
            var operationId = (await fixture.Service.StartUnmappedFileRemovalAsync(
                new UnmappedFilesLimits(10, 1_000_000), "origin"))!.Value;
            await fixture.Notifications.WhenEventAsync(SignalREvents.UnmappedFileRemovalComplete)
                .WaitAsync(TimeSpan.FromSeconds(10));
            if (import is not null)
            {
                await import.WaitAsync(TimeSpan.FromSeconds(10));
            }

            await using var db = await fixture.Contexts.CreateDbContextAsync();
            var logged = await db.LogEntries.AnyAsync(row => row.Service == "origin");
            var listed = await db.CachedServiceDetections.AnyAsync(row => row.ServiceName == "origin");
            var ended = fixture.Repairs.Tracker.GetOperation(operationId)!;
            if (!duringPass && import is null)
                wrong.Add($"{importedWhen}: the removal never saved a detection row delete, so this case proves nothing");
            else if (!logged)
                wrong.Add($"{importedWhen}: the logged row was never imported, so this case proves nothing");
            else if (importedBeforeRemovalCommit && !listed)
                wrong.Add($"{importedWhen}: the removal ended {ended.Status} and the service left the service list " +
                          "though it now has a logged download whose file is still on disk");
        }

        Assert.True(wrong.Count == 0,
            "A no-log removal deleted the service row of a service logged while it ran: " + string.Join("; ", wrong));
    }
}
