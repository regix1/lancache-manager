using System.Data.Common;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LancacheManager.Tests;

/// <summary>
/// The database refuses the "cached" record of a finished game. The files are in the cache, so the pass that runs every
/// minute writes the record again, with the time of the first try. It does not when a removal or an admin's clear took
/// the record's reason away meanwhile.
/// </summary>
public sealed class PrefillCacheRecordRetryTests : IDisposable
{
    private const string AppId = "10";
    private const string SecondAppId = "20";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "lm-prefill-record-retry-" + Guid.NewGuid().ToString("N"));

    public enum Afterwards
    {
        RunGoesOn,
        RunEnded,
        SessionClosed
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    /// <summary>The other game of the same pass is saved at once, and the refused one by the next pass.</summary>
    [Theory]
    [InlineData(Afterwards.RunGoesOn)]
    [InlineData(Afterwards.RunEnded)]
    [InlineData(Afterwards.SessionClosed)]
    public async Task ARefusedRecordIsWrittenByTheNextPassAsync(Afterwards afterwards)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        var saves = new RecordSaves { Refused = { AppId } };
        UseRecords(fixture, saves);
        // A session of its own, because the fixture still needs the one it made when the test ends.
        (DaemonSession session, RunClient client) = await AddSessionAsync(fixture, fixture.Daemon);
        await FinishGamesAsync(fixture.Daemon, session, client, terminal: afterwards == Afterwards.RunEnded, AppId, SecondAppId);
        Assert.Equal([SecondAppId], await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Single(fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged));
        if (afterwards == Afterwards.SessionClosed)
        {
            await fixture.Daemon.TerminateSessionAsync(session.Id).WaitAsync(Bound);
            Assert.Null(fixture.Daemon.GetSession(session.Id));
        }

        saves.Refused.Clear();
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);

        Assert.Equal([AppId, SecondAppId], await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Equal(2, fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged).Count);

        // A written record is not kept, so the pass after it writes and sends nothing.
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);
        Assert.Equal(2, fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged).Count);
    }

    /// <summary>The record was stored and only its answer was lost, so no page has read it yet.</summary>
    [Fact]
    public async Task ARecordWhoseAnswerWasLostIsAnnouncedByTheNextPassAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        var saves = new RecordSaves { LosesNextAnswer = true };
        UseRecords(fixture, saves);
        await FinishGamesAsync(fixture.Daemon, fixture.Session, fixture.Client, terminal: false, AppId);
        Assert.Equal([AppId], await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Empty(fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged));

        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);

        Assert.Equal([AppId], await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Single(fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged));
    }

    /// <summary>A record the database refuses again waits for a later pass and holds back no other game's update.</summary>
    [Fact]
    public async Task ARecordRefusedAgainDoesNotHoldBackTheOthersAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        var saves = new RecordSaves { Refused = { AppId, SecondAppId } };
        UseRecords(fixture, saves);
        await FinishGamesAsync(fixture.Daemon, fixture.Session, fixture.Client, terminal: true, AppId, SecondAppId);
        Assert.Empty(await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));

        saves.Refused.Remove(SecondAppId);
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);
        Assert.Equal([SecondAppId], await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Single(fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged));

        saves.Refused.Clear();
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);
        Assert.Equal([AppId, SecondAppId], await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Equal(2, fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged).Count);
    }

    /// <summary>Two runs of one game were refused; whichever failed last, the later run read the newer files.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfTwoRefusedRecordsOfOneGameTheLaterRunsIsWrittenAsync(bool laterRunFailedLast)
    {
        PrefillCacheService records = DepotOwnerLockTests.NewService(new DbContextOptionsBuilder<AppDbContext>().Options);
        DateTime start = DateTime.UtcNow.AddHours(-1);
        PrefillCacheService.UnwrittenRecord earlier = new(PrefillPlatform.Epic, "game", "Game", 1, null, "build-1", null,
            start, start.AddMinutes(30), null);
        PrefillCacheService.UnwrittenRecord later = earlier with { CacheRevision = "build-2", RunStartedAtUtc = start.AddMinutes(1) };
        records.KeepUnwritten(laterRunFailedLast ? earlier : later);
        records.KeepUnwritten(laterRunFailedLast ? later : earlier);
        var written = new List<PrefillCacheService.UnwrittenRecord>();

        await records.WriteKeptRecordsAsync(PrefillPlatform.Epic, () => null, record =>
        {
            written.Add(record);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal([later], written);
    }

    /// <summary>
    /// The files were evicted more than a minute after the first try. A record with the time of the later write would
    /// look newer than that eviction and show the game as cached.
    /// </summary>
    [Theory]
    [InlineData(PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Epic)]
    public async Task AGameEvictedBetweenTheTwoWritesReadsAsNotCachedAsync(PrefillPlatform platform)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(relational: true);
        PrefillDaemonServiceBase daemon = platform == PrefillPlatform.Steam
            ? fixture.Daemon
            : PrefillRunTests.NewDaemon(fixture, platform, services: null);
        (DaemonSession session, RunClient client) = await AddSessionAsync(fixture, daemon);
        bool refused = false;
        Task RefuseFirstInsertAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (refused || !IsRecordInsert(command.CommandText)) return Task.CompletedTask;
            refused = true;
            throw new IOException("The database refused the record.");
        }
        PrefillCacheService records = UseRecords(fixture,
            new CleanupCommandGate { NonQueryStarting = RefuseFirstInsertAsync, ReaderStarting = RefuseFirstInsertAsync }, daemon);
        await FinishGamesAsync(daemon, session, client, terminal: true, AppId);
        DateTime firstTryEnded = DateTime.UtcNow;
        Assert.True(refused);
        Assert.Empty(await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        await using (AppDbContext evicted = new AppDbContext(fixture.Options))
        {
            evicted.Downloads.Add(new Download
            {
                Service = platform.ToService(),
                ClientIp = "172.16.2.104",
                SteamAppId = platform == PrefillPlatform.Steam ? long.Parse(AppId) : null,
                EpicAppId = platform == PrefillPlatform.Epic ? AppId : null,
                StartTimeUtc = firstTryEnded.AddHours(-1),
                EndTimeUtc = firstTryEnded,
                CacheMissBytes = 100,
                IsEvicted = true,
                EvictedAtUtc = firstTryEnded.AddMinutes(1).AddMilliseconds(1)
            });
            await evicted.SaveChangesAsync();
        }
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        await daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);

        Assert.Equal([AppId], await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Empty(await records.GetCachedAppsAsync(platform));
        Assert.Empty(await records.GetAllCachedDepotsAsync());
    }

    [Fact]
    public async Task ARemovalBetweenTheTwoWritesLeavesTheGameUnmarkedAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        Directory.CreateDirectory(_root);
        StateService state = StateTestMethods.CreateStateService(_root);
        await state.BumpCacheGenerationAsync();
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);
        var saves = new RecordSaves { Refused = { AppId } };
        UseRecords(fixture, saves);
        await FinishGamesAsync(fixture.Daemon, fixture.Session, fixture.Client, terminal: true, AppId);

        saves.Refused.Clear();
        await state.BumpCacheGenerationAsync();
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);

        Assert.Empty(await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Empty(fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAdminsClearBetweenTheTwoWritesLeavesTheGameUnmarkedAsync(bool everyGame)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(relational: true);
        bool refused = false;
        PrefillCacheService records = UseRecords(fixture, new CleanupCommandGate
        {
            NonQueryStarting = (command, _) =>
            {
                if (refused || !IsRecordInsert(command.CommandText)) return Task.CompletedTask;
                refused = true;
                throw new IOException("The database refused the record.");
            }
        });
        await FinishGamesAsync(fixture.Daemon, fixture.Session, fixture.Client, terminal: true, AppId);
        Assert.True(refused);

        await ClearAsync(records, everyGame);
        await fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);

        Assert.Empty(await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        Assert.Empty(fixture.Recorder.Sent(SignalREvents.PrefillCacheChanged));
    }

    /// <summary>
    /// The clear arrives while the later write is on its way to the database. It must not end before that write does, or
    /// the write puts the game back into the list the admin emptied.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAdminsClearDuringTheLaterWriteLeavesTheGameUnmarkedAsync(bool everyGame)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(relational: true);
        int inserts = 0;
        var laterWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PrefillCacheService records = UseRecords(fixture, new CleanupCommandGate
        {
            NonQueryStarting = async (command, _) =>
            {
                if (!IsRecordInsert(command.CommandText)) return;
                if (++inserts == 1) throw new IOException("The database refused the record.");
                laterWrite.TrySetResult();
                await release.Task;
            }
        });
        await FinishGamesAsync(fixture.Daemon, fixture.Session, fixture.Client, terminal: true, AppId);
        Assert.Equal(1, inserts);

        Task pass = fixture.Daemon.ProcessSessionExpiryAsync(DateTime.UtcNow);
        await laterWrite.Task.WaitAsync(Bound);
        Task clear = ClearAsync(records, everyGame);
        // A clear that does not wait for the write ends within this time.
        await Task.WhenAny(clear, Task.Delay(TimeSpan.FromSeconds(1)));
        release.TrySetResult();
        await Task.WhenAll(pass, clear).WaitAsync(Bound);

        Assert.Empty(await PrefillTakenBackAfterRemovalTests.SavedGamesAsync(fixture));
        await using AppDbContext read = new AppDbContext(fixture.Options);
        Assert.Empty(await read.PrefillCachedDepots.ToListAsync());
    }

    private static Task<(int RemovedApps, int RemovedDepots)> ClearAsync(PrefillCacheService records, bool everyGame) => everyGame
        ? records.ClearAllCacheAsync(PrefillPlatform.Steam)
        : records.ClearAppCacheAsync(PrefillPlatform.Steam, AppId);

    private static bool IsRecordInsert(string command)
        => command.Contains("INSERT INTO \"PrefillCachedApps\"", StringComparison.Ordinal);

    internal static async Task<(DaemonSession Session, RunClient Client)> AddSessionAsync(
        RunFixture fixture, PrefillDaemonServiceBase daemon)
    {
        (DaemonSession Session, RunClient Client) added = PrefillRunTests.AddSession<RunClient>(daemon, []);
        await using AppDbContext seed = new AppDbContext(fixture.Options);
        seed.PrefillSessions.Add(new PrefillSession
        {
            SessionId = added.Session.Id,
            CreatedBySessionId = added.Session.UserId,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        });
        await seed.SaveChangesAsync();
        return added;
    }

    // Only the cached records go through the interceptor; the run history and the test read the database directly.
    internal static PrefillCacheService UseRecords(RunFixture fixture, IInterceptor interceptor,
        PrefillDaemonServiceBase? daemon = null)
    {
        PrefillCacheService records = DepotOwnerLockTests.NewService(
            new DbContextOptionsBuilder<AppDbContext>(fixture.Options).AddInterceptors(interceptor).Options);
        PrefillRunTests.SetField(daemon ?? fixture.Daemon, "_cacheService", records);
        return records;
    }

    /// <summary>Starts a run of the games and reads it with each of them finished; the run itself ends when terminal.</summary>
    private static async Task FinishGamesAsync(PrefillDaemonServiceBase daemon, DaemonSession session, RunClient client,
        bool terminal, params string[] appIds)
    {
        PrefillResult started = await daemon.PrefillAsync(session.Id, appIds: [.. appIds], notificationMode: "silent");
        await PrefillRunTests.RefreshAsync(daemon, session);
        Guid runId = started.RunId!.Value;
        PrefillTakenBackAfterRemovalTests.ShowGames(client, runId, [.. appIds.Select(appId => (appId, true))]);
        if (terminal)
        {
            DaemonOperationPage page = client.Pages[runId];
            client.Pages[runId] = page with
            {
                Operation = page.Operation with { State = "completed", CompletedApps = appIds.Length }
            };
        }
        await PrefillRunTests.RefreshAsync(daemon, session);
    }

    /// <summary>Refuses the records of chosen games before they are stored, or loses the answer of a stored one.</summary>
    private sealed class RecordSaves : SaveChangesInterceptor
    {
        public HashSet<string> Refused { get; } = new(StringComparer.Ordinal);

        public bool LosesNextAnswer { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saveEvent, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Records(saveEvent).Any(Refused.Contains)) throw new IOException("The database refused the record.");
            return base.SavingChangesAsync(saveEvent, result, cancellationToken);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData saveEvent, int result, CancellationToken cancellationToken = default)
        {
            if (LosesNextAnswer && Records(saveEvent).Any())
            {
                LosesNextAnswer = false;
                throw new IOException("The answer of the save was lost.");
            }
            return base.SavedChangesAsync(saveEvent, result, cancellationToken);
        }

        private static IEnumerable<string> Records(DbContextEventData saveEvent)
            => saveEvent.Context!.ChangeTracker.Entries<PrefillCachedApp>().Select(entry => entry.Entity.AppId);
    }
}
