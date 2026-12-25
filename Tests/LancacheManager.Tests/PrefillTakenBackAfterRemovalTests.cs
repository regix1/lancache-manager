using System.Text.Json.Nodes;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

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
    private const string SecondAppId = "20";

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
            Restart(fixture, run);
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
        await ReadAsync(fixture);

        DaemonRun listed = Assert.IsType<DaemonRun>(fixture.Daemon.GetRun(fixture.Session.Id, run.PrefillRunId));
        Assert.Equal(origin == RunOrigin.StartedHere, ReferenceEquals(run, listed));
        Assert.Equal("completed", Assert.Single(listed.Items.Values).Result);
        await using AppDbContext saved = new AppDbContext(fixture.Options);
        Assert.Equal(savedAsCached, await saved.PrefillCachedApps.AnyAsync(app => app.AppId == AppId));
    }

    /// <summary>
    /// A run whose options hold no generation: nothing was removed, or the only removal ended before the run started,
    /// so its finished game has its files.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGameOfARunWithoutAGenerationIsSavedWhenNothingWasRemovedSinceItsStartAsync(bool removalBeforeTheRun)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        StateService state = await RemovedOnceAsync(keepTime: removalBeforeTheRun);
        // The daemon's state holds no generation while the run starts, so the run's options hold none.
        DaemonRun run = await fixture.StartAsync(AppId);
        Assert.Null(run.Options.CacheGeneration);
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);
        Restart(fixture, run);

        ShowGames(fixture.Client, run.PrefillRunId, (AppId, true));
        await ReadAsync(fixture);

        Assert.Equal([AppId], await SavedGamesAsync(fixture));
    }

    /// <summary>
    /// The first game finished before the clear, so its files are gone. A read after the clear still showed the second
    /// one waiting, so it downloaded into the cleared cache.
    /// </summary>
    [Fact]
    public async Task OnlyTheGameStillWaitingAfterAClearIsSavedAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        StateService state = await RemovedOnceAsync();
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);
        DaemonRun run = await fixture.StartAsync([AppId, SecondAppId]);
        Restart(fixture, run);
        ShowGames(fixture.Client, run.PrefillRunId, (AppId, true), (SecondAppId, false));
        await state.BumpCacheGenerationAsync();
        await ReadAsync(fixture);
        Assert.Empty(await SavedGamesAsync(fixture));

        ShowGames(fixture.Client, run.PrefillRunId, (AppId, true), (SecondAppId, true));
        await ReadAsync(fixture);

        Assert.Equal([SecondAppId], await SavedGamesAsync(fixture));
    }

    /// <summary>Nobody can tell whether a game last seen waiting before the clear finished before it or after it.</summary>
    [Fact]
    public async Task AGameLastReadAsWaitingBeforeTheClearIsNotSavedAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        StateService state = await RemovedOnceAsync();
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);
        DaemonRun run = await fixture.StartAsync(AppId);
        Restart(fixture, run);
        await ReadAsync(fixture);
        await state.BumpCacheGenerationAsync();

        ShowGames(fixture.Client, run.PrefillRunId, (AppId, true));
        await ReadAsync(fixture);

        Assert.Empty(await SavedGamesAsync(fixture));
    }

    /// <summary>The removal may still delete the files of a game that downloads while it runs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGameThatBeginsAndFinishesDuringARemovalIsNotSavedAsync(bool readAsWaitingDuringTheRemoval)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        StateService state = await RemovedOnceAsync();
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);
        DaemonRun run = await fixture.StartAsync(AppId);
        Restart(fixture, run);
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        PrefillRunTests.SetField(fixture.Daemon, "_operationTracker", tracker);
        using var clearStop = new CancellationTokenSource();
        Guid clearId = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clearing", clearStop);
        await state.BumpCacheGenerationAsync();
        if (readAsWaitingDuringTheRemoval) await ReadAsync(fixture);

        ShowGames(fixture.Client, run.PrefillRunId, (AppId, true));
        await ReadAsync(fixture);
        Assert.Empty(await SavedGamesAsync(fixture));

        tracker.CompleteOperation(clearId, success: true);
        await state.BumpCacheGenerationAsync();
        await ReadAsync(fixture);
        Assert.Empty(await SavedGamesAsync(fixture));
    }

    /// <summary>
    /// The state file of an older version holds a changed generation without its time, so only the game a later read
    /// still showed waiting is known to have its files.
    /// </summary>
    [Fact]
    public async Task WithoutTheTimeOfAChangeOnlyAGameReadAsWaitingAfterItIsSavedAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        StateService state = await RemovedOnceAsync();
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);
        DaemonRun run = await fixture.StartAsync([AppId, SecondAppId]);
        Assert.NotNull(run.Options.CacheGeneration);
        Restart(fixture, run);
        ShowGames(fixture.Client, run.PrefillRunId, (AppId, true), (SecondAppId, false));
        StateService changed = await RemovedOnceAsync(keepTime: false);
        Assert.NotEqual(run.Options.CacheGeneration, changed.GetCacheGeneration());
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", changed);
        await ReadAsync(fixture);
        Assert.Empty(await SavedGamesAsync(fixture));

        ShowGames(fixture.Client, run.PrefillRunId, (AppId, true), (SecondAppId, true));
        await ReadAsync(fixture);

        Assert.Equal([SecondAppId], await SavedGamesAsync(fixture));
    }

    /// <summary>
    /// A state whose generation a removal changed just now; without its time it is the file an older version wrote.
    /// </summary>
    private async Task<StateService> RemovedOnceAsync(bool keepTime = true)
    {
        Directory.CreateDirectory(_root);
        await StateTestMethods.CreateStateService(_root).BumpCacheGenerationAsync();
        if (!keepTime)
        {
            string path = Path.Combine(_root, nameof(IPathResolver.GetStateDirectory), "state.json");
            JsonObject stored = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            stored.Remove("CacheGenerationChangedAtUtc");
            await File.WriteAllTextAsync(path, stored.ToJsonString());
        }

        return StateTestMethods.CreateStateService(_root);
    }

    // A restart keeps only the saved row, so the next read takes the run back.
    private static void Restart(RunFixture fixture, DaemonRun run)
        => Assert.True(fixture.Session.Runs.TryRemove(run.PrefillRunId, out _));

    // The first read lists a run that is not listed yet, the second reads its games.
    private static async Task ReadAsync(RunFixture fixture)
    {
        await fixture.RefreshAsync();
        await fixture.RefreshAsync();
    }

    /// <summary>What the daemon answers from now on: each game finished, or still waiting.</summary>
    internal static void ShowGames(RunClient client, Guid runId, params (string AppId, bool Finished)[] games)
    {
        DaemonOperationPage page = client.Pages[runId];
        long sequence = page.Operation.Sequence + 1;
        client.Pages[runId] = page with
        {
            Operation = page.Operation with { Sequence = sequence, UpdatedAt = DateTimeOffset.UtcNow },
            Items = games.Select(game => game.Finished
                ? new DaemonRunItem
                {
                    AppId = game.AppId,
                    State = "completed",
                    Result = "completed",
                    TotalBytes = 100,
                    Sequence = sequence,
                    Depots = [new DepotManifestProgressInfo { DepotId = long.Parse(game.AppId) + 1, ManifestId = 12, TotalBytes = 100 }]
                }
                : new DaemonRunItem { AppId = game.AppId, Sequence = sequence }).ToArray()
        };
    }

    internal static async Task<List<string>> SavedGamesAsync(RunFixture fixture)
    {
        await using AppDbContext saved = new AppDbContext(fixture.Options);
        return await saved.PrefillCachedApps.OrderBy(app => app.AppId).Select(app => app.AppId).ToListAsync();
    }
}
