using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A removal's repair that failed three times offers Retry, and a cache scan may run before the person presses it. The
/// Retry takes the target's row off the games and services list, so it takes a row that was added before the removal
/// ended, also when a scan has refreshed it since, and an evicted one. A row a scan added since stays: its files are on
/// disk. The repairs are set up as RetriedRepairKeepsNewerCachedMarksTests.cs sets them up.
/// </summary>
public sealed class RetriedRepairKeepsNewerDetectionRowsTests
{
    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task ARetryKeepsOnlyACachedRowAddedAfterTheRemovalEndedAsync(
        bool addedAfterTheRemoval, bool isEvicted, bool stays)
    {
        // The names each removal's controller stores.
        var removals = new (string Name, CacheRepairTarget Target, RemovalRepair Names)[]
        {
            ("service removal", new() { Service = "xbox" },
                new() { EntityKey = "xbox", EntityName = "xbox", EntityKind = "service" }),
            ("Steam game removal", new() { SteamAppId = 570 },
                new() { EntityKey = "570", EntityName = "Dota 2", EntityKind = "steam" }),
            ("Epic game removal", new() { EpicGame = "Fortnite", GameKey = "fn-app" },
                new() { EntityKey = "fn-app", EntityName = "Fortnite", EntityKind = "epic", EpicAppId = "fn-app", Service = "epicgames" }),
            ("named game removal", new() { GameName = "Halo", Service = "xbox", GameKey = "9N1" },
                new() { EntityKey = "xbox:9N1", EntityName = "Halo", EntityKind = "named", Service = "xbox", GameKey = "9N1" })
        };
        var wrong = new List<string>();
        foreach ((string name, CacheRepairTarget target, RemovalRepair names) in removals)
        {
            await using RunFixture prefill = await RunFixture.CreateAsync();
            await using OperationRepairTests.DispatchHarness harness =
                await RemovalRepairBesideSteamPrefillRunTests.CreateHarnessAsync(
                    Path.Combine(Path.GetTempPath(), "lm-retried-repair-rows-" + Guid.NewGuid().ToString("N")), prefill);
            await harness.Owner.StartAsync(CancellationToken.None);
            // Every read of the log stops short, so the removal's repair never finishes its log step.
            harness.Importer.OnRead = _ => Task.FromResult(false);
            OperationType type = target.Service is not null && target.GameName is null
                ? OperationType.ServiceRemoval
                : OperationType.GameRemoval;
            OperationRepair removal = OperationRepairTests.NewRemovalRepair(type, target);
            removal.Sources = [harness.RemovalSource()];
            removal.Removal = names;
            Guid runId = await RemovalRepairBesideSteamPrefillRunTests.EndWithUnfinishedLogStepAsync(harness, type, removal);
            await OperationRepairTests.WaitForAsync(
                () => RemovalRepairBesideSteamPrefillRunTests.RepairError(harness, runId) is not null);

            // A scan sets LastDetectedUtc on every row, so only the time the row was added tells them apart.
            DateTime scannedAt = DateTime.UtcNow;
            DateTime addedAt = addedAfterTheRemoval ? scannedAt : scannedAt.AddHours(-1);
            await using (AppDbContext seed = harness.CreateContext())
            {
                if (type == OperationType.ServiceRemoval)
                {
                    seed.CachedServiceDetections.Add(new CachedServiceDetection
                    {
                        ServiceName = target.Service!,
                        CreatedAtUtc = addedAt,
                        LastDetectedUtc = scannedAt,
                        IsEvicted = isEvicted
                    });
                }
                else
                {
                    seed.CachedGameDetections.Add(new CachedGameDetection
                    {
                        SteamAppId = target.SteamAppId ?? 0,
                        EpicAppId = target.EpicGame is null ? null : target.GameKey,
                        XboxAppId = target.GameName is null ? null : target.GameKey,
                        Service = target.Service ?? (target.EpicGame is null ? "steam" : "epicgames"),
                        GameName = name,
                        CreatedAtUtc = addedAt,
                        LastDetectedUtc = scannedAt,
                        IsEvicted = isEvicted
                    });
                }
                await seed.SaveChangesAsync();
            }

            harness.Importer.OnRead = _ => Task.FromResult(true);
            Assert.True(await harness.Owner.RetryRepairAsync(runId).WaitAsync(_bound),
                $"{name}: the Retry found nothing to repair, so this case proves nothing");
            await RemovalRepairBesideSteamPrefillRunTests.WaitForRepairEndAsync(harness, runId);

            await using AppDbContext check = harness.CreateContext();
            int rows = await check.CachedGameDetections.CountAsync() + await check.CachedServiceDetections.CountAsync();
            if (rows != (stays ? 1 : 0))
            {
                wrong.Add(stays
                    ? $"{name}: the row a scan added after the removal ended is gone, so its files are no longer listed"
                    : $"{name}: the removed entry is still listed after its Retry finished");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
