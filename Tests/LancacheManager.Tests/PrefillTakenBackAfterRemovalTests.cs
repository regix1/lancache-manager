using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// Which finished games of a Steam prefill run are saved as cached when cache files were removed since the run started.
/// A run listed from its saved row or from the daemon may have gone on beside the removal, so its games are not saved.
/// A run this app started is one every removal of its service waits for, so its games are.
/// PrefillContainerOrchestrationTests.TakenBackDuringServiceRemoval.cs plays a whole service removal.
/// </summary>
public sealed class PrefillTakenBackAfterRemovalTests : IDisposable
{
    private const string AppId = "10";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "lm-prefill-taken-back-" + Guid.NewGuid().ToString("N"));

    public enum RunOrigin
    {
        StartedHere,
        SavedRow,
        DaemonOnly
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(RunOrigin.StartedHere, false, true)]
    [InlineData(RunOrigin.StartedHere, true, true)]
    [InlineData(RunOrigin.SavedRow, false, true)]
    [InlineData(RunOrigin.SavedRow, true, false)]
    [InlineData(RunOrigin.DaemonOnly, false, true)]
    [InlineData(RunOrigin.DaemonOnly, true, false)]
    public async Task AFinishedGameIsSavedAsCachedUnlessFilesWereRemovedBeforeItsRunWasTakenBackAsync(
        RunOrigin origin, bool filesRemoved, bool savedAsCached)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        Directory.CreateDirectory(_root);
        StateService state = StateTestMethods.CreateStateService(_root);
        await state.BumpCacheGenerationAsync();
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);

        DaemonRun run = await fixture.StartAsync(AppId);
        if (filesRemoved) await state.BumpCacheGenerationAsync();
        if (origin != RunOrigin.StartedHere)
        {
            // A restart keeps only the saved row.
            Assert.True(fixture.Session.Runs.TryRemove(run.PrefillRunId, out _));
        }
        if (origin == RunOrigin.DaemonOnly)
        {
            // The row is gone too, and the daemon answers with the options the run started with.
            DaemonOperationPage started = fixture.Client.Pages[run.PrefillRunId];
            fixture.Client.Pages[run.PrefillRunId] = started with { Options = run.Options };
            await using AppDbContext context = new AppDbContext(fixture.Options);
            context.PrefillRuns.Remove(await context.PrefillRuns.SingleAsync(row => row.Id == run.PrefillRunId));
            await context.SaveChangesAsync();
        }

        fixture.Client.Set(run, "downloading", 100, "completed");
        DaemonOperationPage page = fixture.Client.Pages[run.PrefillRunId];
        fixture.Client.Pages[run.PrefillRunId] = page with
        {
            Items =
            [
                page.Items[0] with
                {
                    Depots = [new DepotManifestProgressInfo { DepotId = 11, ManifestId = 12, TotalBytes = 100 }]
                }
            ]
        };
        // The first read lists a run that is not listed yet, the second reads its games.
        await fixture.RefreshAsync();
        await fixture.RefreshAsync();

        DaemonRun listed = Assert.IsType<DaemonRun>(fixture.Daemon.GetRun(fixture.Session.Id, run.PrefillRunId));
        Assert.Equal(origin == RunOrigin.StartedHere, ReferenceEquals(run, listed));
        Assert.Equal("completed", Assert.Single(listed.Items.Values).Result);
        await using AppDbContext saved = new AppDbContext(fixture.Options);
        Assert.Equal(savedAsCached, await saved.PrefillCachedApps.AnyAsync(app => app.AppId == AppId));
    }
}
