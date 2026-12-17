using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two prefill runs record the same app. The prefill picker learns a new cached revision only from a record that
/// answers "changed", so whatever order the two runs read and write the row in, the revision the last "changed"
/// answer named must be the revision the row ends on.
/// </summary>
public sealed class PrefillCachedRevisionOverlapTests
{
    private const string StoredRevision = "revision-0";

    [Fact]
    public async Task RecordCachedApp_TwoRunsInEveryOrder_LastChangedAnswerNamesTheStoredRevisionAsync()
    {
        var start = DateTime.UtcNow.AddHours(-1);
        // The earlier-started run brings a new revision; the later-started one brings the stored revision back.
        var earlier = new Run("earlier run", "revision-1", start.AddMinutes(1));
        var later = new Run("later run", StoredRevision, start.AddMinutes(2));
        var broken = new List<string>();
        foreach (var order in Interleavings(earlier, later))
        {
            await using var database = await TestDatabase.CreateAsync();
            await using (var seed = new AppDbContext(database.Options))
            {
                seed.PrefillCachedApps.Add(new PrefillCachedApp
                {
                    Platform = PrefillPlatform.Steam,
                    AppId = "10",
                    AppName = "Game",
                    CachedAtUtc = start,
                    TotalBytes = 1,
                    CacheRevision = StoredRevision,
                    RunStartedAtUtc = start
                });
                await seed.SaveChangesAsync();
            }

            var calls = new Dictionary<Run, HeldCall>
            {
                [earlier] = new(database),
                [later] = new(database)
            };
            var lastChanged = StoredRevision;
            foreach (var (run, step) in order)
            {
                var call = calls[run];
                if (step == Step.Read)
                {
                    call.Record = call.Service.RecordCachedAppAsync(
                        PrefillPlatform.Steam, "10", "Game", 1, null, run.Revision, run.StartedAtUtc);
                    await Task.WhenAny(call.ReadDone.Task, call.Record).WaitAsync(TimeSpan.FromSeconds(30));
                    continue;
                }

                call.MayWrite.TrySetResult();
                if (await call.Record!.WaitAsync(TimeSpan.FromSeconds(30)))
                    lastChanged = run.Revision;
            }

            await using var read = new AppDbContext(database.Options);
            var stored = await read.PrefillCachedApps
                .Where(app => app.Platform == PrefillPlatform.Steam && app.AppId == "10")
                .Select(app => app.CacheRevision)
                .SingleAsync();
            if (stored != lastChanged)
            {
                broken.Add($"{string.Join(", ", order.Select(item => $"{item.Run.Name} {item.Step}"))}: the row ends on "
                    + $"{stored}, but the last changed answer named {lastChanged}, so the picker shows {lastChanged} until a reload");
            }
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    /// <summary>Every order of the two runs' read and write steps that keeps each run's read before its write.</summary>
    private static IEnumerable<List<(Run Run, Step Step)>> Interleavings(Run first, Run second)
    {
        var steps = new[] { Step.Read, Step.Write };
        for (var mask = 0; mask < 16; mask++)
        {
            if (int.PopCount(mask) != 2)
                continue;
            var order = new List<(Run Run, Step Step)>();
            var (firstNext, secondNext) = (0, 0);
            for (var slot = 0; slot < 4; slot++)
            {
                order.Add((mask & (1 << slot)) != 0 ? (first, steps[firstNext++]) : (second, steps[secondNext++]));
            }
            yield return order;
        }
    }

    private enum Step
    {
        Read,
        Write
    }

    private sealed record Run(string Name, string Revision, DateTime StartedAtUtc);

    /// <summary>
    /// One run's record call, held after its read of the app row until the test lets it write.
    /// </summary>
    private sealed class HeldCall
    {
        private int _held;

        public HeldCall(TestDatabase database)
        {
            var gate = new CleanupCommandGate
            {
                ReaderFinished = async (command, cancellationToken) =>
                {
                    if (command.CommandText.Contains("FROM \"PrefillCachedApps\"", StringComparison.Ordinal)
                        && Interlocked.Exchange(ref _held, 1) == 0)
                    {
                        ReadDone.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await MayWrite.Task.WaitAsync(cancellationToken);
                    }
                }
            };
            Service = new PrefillCacheService(
                new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(gate).Options),
                NullLogger<PrefillCacheService>.Instance);
        }

        public PrefillCacheService Service { get; }

        public TaskCompletionSource ReadDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource MayWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool>? Record { get; set; }
    }
}
