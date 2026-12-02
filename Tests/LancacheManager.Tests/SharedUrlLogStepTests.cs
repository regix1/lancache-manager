using System.Text.Json;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Two games of one service can request the same URL (World of Warcraft products share their index files). Removing
/// one of them keeps the cache file the other still holds, so its log step must also keep that URL's access.log
/// lines: the purge it sends names only URLs no download of the service with another key requested. Otherwise the
/// other game loses those lines from its history the next time the log is read from its first line.
/// </summary>
public sealed class SharedUrlLogStepTests
{
    private const string Service = "xbox";
    private const string GameName = "Shared Index Game";
    private const string GameKey = "9NREMOVED";
    private const string OtherGameName = "Shared Index Other";
    private const string OtherGameKey = "9NKEPT";
    private const string SharedUrl = "/shared/index";

    [LinuxFact]
    public async Task RemovingOneGameKeepsTheLogLinesOfAUrlAnotherGameOfTheServiceAlsoRequestedAsync()
    {
        await using var harness = await RemovalRepairHarness.CreateProducerAsync(
            Path.Combine(Path.GetTempPath(), "lm-shared-url-log-step-" + Guid.NewGuid().ToString("N")),
            OperationType.GameRemoval);
        var rust = harness.Rust;
        rust.NamedGame = (Service, GameName, GameKey);
        rust.BetaSucceeds = true;
        await using (var seed = rust.Contexts.CreateDbContext())
        {
            foreach (var datasource in new[] { "alpha", "beta" })
            {
                NamedGameRemovalArgumentTests.AddRow(seed, datasource, GameName, GameKey, "/target/" + datasource);
                NamedGameRemovalArgumentTests.AddRow(seed, datasource, GameName, GameKey, SharedUrl);
                NamedGameRemovalArgumentTests.AddRow(seed, datasource, OtherGameName, OtherGameKey, SharedUrl);
            }
            await seed.SaveChangesAsync();
        }

        var metrics = new RemovalMetrics { EntityKey = GameName, EntityName = GameName, EntityKind = "named", Service = Service };
        var config = harness.CreateConfig(OperationType.GameRemoval, metrics, async (operationId, cancellationToken, report) =>
        {
            var removal = await harness.Manager.RemoveNamedGameFromCacheAsync(
                Service,
                GameName,
                GameKey,
                cancellationToken,
                (percent, stage, context, files, bytes) => report(new RemovalProgressUpdate(percent, stage, context, files, bytes)),
                operationId);
            return (removal.CacheFilesDeleted, checked((long)removal.TotalBytesFreed));
        });
        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            harness.Tracker,
            harness.NotificationService,
            config);
        var terminal = await harness.WaitForTerminalAsync(operationId);
        await harness.WaitForCompletedRepairAsync(operationId);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var purged = rust.Launches
            .Where(launch => launch.Purge)
            .SelectMany(launch => launch.PurgeInput!.Value.GetProperty("urls").EnumerateArray())
            .Select(url => url.GetString())
            .ToList();
        Assert.Contains("/target/alpha", purged);
        Assert.True(
            !purged.Contains(SharedUrl),
            $"the removal purged {SharedUrl}, which {OtherGameName} also requested: {JsonSerializer.Serialize(purged)}");
    }
}
