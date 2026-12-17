using System.Collections.Concurrent;
using System.Data.Common;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two runs of one non-Steam app in two containers can download two builds of it. The stored cached version is the
/// one from the run that started later, whichever run ends first and whichever save reaches the database first, so
/// the next status check does not call the newest build outdated.
/// </summary>
public sealed class PrefillCachedRevisionRunOrderTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // Names the run whose end is being recorded, so the gate holds only that run's cached-app write.
    private static readonly AsyncLocal<string?> Writer = new();

    [Fact]
    public async Task TheLaterStartedRunsRevisionStaysStoredInEveryOrderAsync()
    {
        await using var fixture = await RunFixture.CreateAsync(relational: true);
        var held = new ConcurrentDictionary<string, (TaskCompletionSource Reached, TaskCompletionSource Release)>();
        async Task HoldFirstWriteAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (Writer.Value is not { } writer || !held.TryRemove(writer, out var step)) return;
            step.Reached.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await step.Release.Task.WaitAsync(cancellationToken);
        }
        var gate = new CleanupCommandGate { ReaderFinished = HoldFirstWriteAsync, NonQueryStarting = HoldFirstWriteAsync };
        var cache = new PrefillCacheService(
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(fixture.Options).AddInterceptors(gate).Options),
            NullLogger<PrefillCacheService>.Instance);
        var epic = PrefillRunTests.NewDaemon(fixture, PrefillPlatform.Epic, services: null);
        PrefillRunTests.SetField(epic, "_cacheService", cache);
        var older = PrefillRunTests.AddSession<RunClient>(epic, []);
        var newer = PrefillRunTests.AddSession<RunClient>(epic, []);
        await using (var context = new AppDbContext(fixture.Options))
        {
            foreach (var session in new[] { older.Session, newer.Session })
                context.PrefillSessions.Add(new PrefillSession
                {
                    SessionId = session.Id,
                    CreatedBySessionId = session.UserId,
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
                });
            await context.SaveChangesAsync();
        }

        // A Start also reads its run once in the background. Until the test ends a run, every read outside the test's
        // own refresh sees the run still downloading, so only the test decides when and in which order runs end.
        var downloading = new ConcurrentDictionary<Guid, DaemonOperationPage>();
        foreach (var client in new[] { older.Client, newer.Client })
            client.ReadPage = (runId, _) => Writer.Value is null && downloading.TryGetValue(runId, out var page)
                ? page
                : client.Pages[runId];

        var failures = new List<string>();
        // Each order names the run that ends first; a race order also lets both writes find no row before either saves.
        foreach (var (order, appId, first, race) in new[]
                 {
                     ("older run ends first", "app-older-ends-first", "older", false),
                     ("newer run ends first", "app-newer-ends-first", "newer", false),
                     ("both find no row, older save lands first", "app-older-saves-first", "older", true),
                     ("both find no row, newer save lands first", "app-newer-saves-first", "newer", true)
                 })
        {
            var second = first == "older" ? "newer" : "older";
            var startedAt = DateTimeOffset.UtcNow;
            var olderRun = await PrefillRunTests.StartRunAsync(epic, older.Session, appId);
            Stamp(older.Client, olderRun, startedAt.AddMinutes(-2));
            var newerRun = await PrefillRunTests.StartRunAsync(epic, newer.Session, appId);
            Stamp(newer.Client, newerRun, startedAt.AddMinutes(-1));
            downloading[olderRun.PrefillRunId] = older.Client.Pages[olderRun.PrefillRunId];
            downloading[newerRun.PrefillRunId] = newer.Client.Pages[newerRun.PrefillRunId];
            older.Client.Set(olderRun, "completed", 100, "completed", "build-1");
            newer.Client.Set(newerRun, "completed", 100, "completed", "build-2");

            var runs = new Dictionary<string, (DaemonSession Session, DaemonRun Run)>
            {
                ["older"] = (older.Session, olderRun),
                ["newer"] = (newer.Session, newerRun)
            };
            if (!race)
            {
                await EndRunAsync(first, epic, runs[first].Session, runs[first].Run);
                await EndRunAsync(second, epic, runs[second].Session, runs[second].Run);
            }
            else
            {
                foreach (var writer in runs.Keys)
                    held[writer] = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                var steps = held.ToDictionary(entry => entry.Key, entry => entry.Value);
                var ends = runs.ToDictionary(entry => entry.Key,
                    entry => EndRunAsync(entry.Key, epic, entry.Value.Session, entry.Value.Run));
                await Task.WhenAll(steps.Values.Select(step => step.Reached.Task)).WaitAsync(Bound);
                steps[first].Release.SetResult();
                await ends[first].WaitAsync(Bound);
                steps[second].Release.SetResult();
                await ends[second].WaitAsync(Bound);
            }

            var stored = (await cache.GetCachedAppsAsync(PrefillPlatform.Epic)).SingleOrDefault(app => app.AppId == appId);
            if (stored?.CacheRevision != "build-2")
                failures.Add($"{order}: stored version is {stored?.CacheRevision ?? "missing"}, not build-2 from the run that started later");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // The run's start time as the daemon reports it on every page of the run.
    private static void Stamp(RunClient client, DaemonRun run, DateTimeOffset startedAt)
    {
        var page = client.Pages[run.PrefillRunId];
        client.Pages[run.PrefillRunId] = page with { Operation = page.Operation with { StartedAt = startedAt } };
    }

    // Reads the run's end as the named writer. A refresh that finds the run's work busy leaves the read to the work's
    // holder, so the run is read again once the work is free, until its end is recorded.
    private static async Task EndRunAsync(string writer, PrefillDaemonServiceBase daemon, DaemonSession session, DaemonRun run)
    {
        Writer.Value = writer;
        for (var attempt = 0; run.TerminalCompletedFlag != 2 && attempt < 10; attempt++)
        {
            await run.PrefillWork.WaitAsync();
            run.PrefillWork.Release();
            await PrefillRunTests.RefreshAsync(daemon, session);
        }
    }
}
