using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// A log row's datasource column holds 100 characters, and the settings accept a longer name. A removal in such a
/// datasource still ends well, takes the removed target's own log lines and rows, and keeps the log lines another
/// download holds, for downloads stored now and for those an earlier version stored under the whole name.
/// </summary>
public sealed class LongDatasourceNameRemovalTests
{
    /// <summary>The width of the log rows' datasource column.</summary>
    private const int StoredNameLength = 100;

    private const string Own = "/files/own";
    private const string Shared = "/files/shared";
    private const string RequestedLater = "/files/later";

    /// <summary>One removal route, the key of the game it removes and the key of another game of the same service.</summary>
    private sealed record Removal(
        string Name,
        string Service,
        Action<Download> SetRemovedKey,
        Action<Download>? SetOtherKey,
        Func<CountRunHarness, Task> RunAsync);

    private static readonly Removal[] Removals =
    [
        new("Steam game", "steam",
            download => download.SteamAppId = 570,
            download => download.SteamAppId = 440,
            harness => RemovalRepairHarness.RemoveSteamGameTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, 570)),
        new("Epic game", "epicgames",
            download => download.EpicAppId = "fn-app",
            download => download.EpicAppId = "rl-app",
            harness => RemovalRepairHarness.RemoveEpicGameTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "Fortnite", "fn-app")),
        new("World of Warcraft version", "blizzard",
            download => download.BattleNetAppId = "wow_classic",
            download => download.BattleNetAppId = "wow",
            harness => RemovalRepairHarness.RemoveNamedGameTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "blizzard", "WoW Classic", "wow_classic")),
        // A whole service has no other game whose files it could keep.
        new("service", "wsus",
            _ => { },
            SetOtherKey: null,
            harness => RemovalRepairHarness.RemoveServiceTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "wsus"))
    ];

    [Theory]
    [InlineData(5, false)]
    [InlineData(StoredNameLength, false)]
    [InlineData(StoredNameLength + 20, false)]
    [InlineData(StoredNameLength + 20, true)]
    public async Task ARemovalTakesItsOwnHistoryAndKeepsWhatOtherDownloadsHoldAsync(int nameLength, bool storedEarlier)
    {
        var configured = new string('D', nameLength);
        var wrong = new List<string>();
        foreach (Removal removal in Removals)
        {
            await using CountRunHarness harness = await CountRunHarness.CreateAsync(false, configured);
            string datasource = Assert.Single(harness.Datasources.GetDatasources()).Name;
            await SeedAsync(harness.Contexts, datasource, storedEarlier ? configured : datasource, (seed, storedName) =>
            {
                AddDownload(seed, storedName, removal.Service, isEvicted: false, removal.SetRemovedKey,
                    removal.SetOtherKey is null ? [Own, RequestedLater] : [Own, Shared, RequestedLater]);
                if (removal.SetOtherKey is { } setOtherKey)
                {
                    AddDownload(seed, storedName, removal.Service, isEvicted: false, setOtherKey, [Shared]);
                }
            });
            var purged = new List<string>();
            harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
            {
                if (launch.FileName == harness.Paths.GetRustLogPurgePath())
                {
                    purged.AddRange(await PurgeAsync(launch, cancellationToken));
                    return new ProcessExecutionResult { ExitCode = 0 };
                }
                // The live import stores a request for one of the files while the cache step runs, and has no download
                // for it yet.
                await using AppDbContext live = harness.Contexts.CreateDbContext();
                live.LogEntries.Add(NewLogEntry(datasource, removal.Service, RequestedLater));
                await live.SaveChangesAsync(cancellationToken);
                WriteRemovalOutput(launch, 1);
                return new ProcessExecutionResult { ExitCode = 0 };
            };

            Exception? failure = await Record.ExceptionAsync(() => removal.RunAsync(harness));

            if (failure is not null)
            {
                wrong.Add($"{removal.Name}: the removal failed: {failure.Message}");
                continue;
            }
            if (!purged.SequenceEqual([Own]))
            {
                wrong.Add($"{removal.Name}: the log lines of [{string.Join(", ", purged)}] were removed, not only {Own}");
            }
            await using AppDbContext check = harness.Contexts.CreateDbContext();
            List<string> rowsLeft = await check.LogEntries.Select(entry => entry.Url).Order().ToListAsync();
            string[] expectedRows = removal.SetOtherKey is null ? [RequestedLater] : [RequestedLater, Shared];
            if (!rowsLeft.SequenceEqual(expectedRows))
            {
                wrong.Add($"{removal.Name}: the log rows left are [{string.Join(", ", rowsLeft)}], "
                    + $"expected [{string.Join(", ", expectedRows)}]");
            }
            int downloadsLeft = await check.Downloads.CountAsync();
            int expectedDownloads = removal.SetOtherKey is null ? 0 : 1;
            if (downloadsLeft != expectedDownloads)
            {
                wrong.Add($"{removal.Name}: {downloadsLeft} downloads are left, expected {expectedDownloads}");
            }
        }

        Assert.True(wrong.Count == 0,
            $"with a datasource name of {nameLength} characters: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// Removing evicted records rewrites the logs by the same rule: a line another game's cached download holds stays,
    /// whether one game's records or all of them are removed.
    /// </summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(StoredNameLength, false)]
    [InlineData(StoredNameLength + 20, false)]
    [InlineData(StoredNameLength + 20, true)]
    public async Task RemovingEvictedRecordsKeepsTheLogLinesAnotherGameHoldsAsync(int nameLength, bool storedEarlier)
    {
        var configured = new string('D', nameLength);
        var wrong = new List<string>();
        foreach (bool everyGame in new[] { false, true })
        {
            await using CacheScanDetectionPhaseTests.RepairRun run =
                await CacheScanDetectionPhaseTests.RepairRun.CreateAsync((configured, ["access.log"], false));
            string datasource = Assert.Single(run.Datasources.GetDatasources()).Name;
            await SeedAsync(run.Database.Factory, datasource, storedEarlier ? configured : datasource, (seed, storedName) =>
            {
                AddDownload(seed, storedName, "steam", isEvicted: true, download => download.SteamAppId = 570, [Own, Shared]);
                AddDownload(seed, storedName, "steam", isEvicted: false, download => download.SteamAppId = 440, [Shared]);
            });

            Guid removalId = everyGame
                ? await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
                : await run.Scan.StartScopedEvictionRemovalAsync(
                    EvictionScope.Steam, "570", null, null, CancellationToken.None);
            OperationInfo ended = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId);

            string removed = everyGame ? "all evicted records" : "one game's evicted records";
            List<string> purged = run.Rust.PurgedFrom(configured);
            if (ended.Status != OperationStatus.Completed || !purged.SequenceEqual([Own]))
            {
                wrong.Add($"{removed}: the removal ended {ended.Status} and removed the log lines of "
                    + $"[{string.Join(", ", purged)}], not only {Own}");
            }
        }

        Assert.True(wrong.Count == 0,
            $"with a datasource name of {nameLength} characters: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// Stores downloads under <paramref name="storedName"/>, then brings the stored names in line with the name the app
    /// read from its settings, as the app does at every start. Rows an earlier version stored carry the whole name.
    /// </summary>
    private static async Task SeedAsync(
        TestDbContextFactory contexts, string datasource, string storedName, Action<AppDbContext, string> addDownloads)
    {
        await using AppDbContext seed = contexts.CreateDbContext();
        addDownloads(seed, storedName);
        await seed.SaveChangesAsync();
        await DownloadCleanupService.NormalizeDatasourceMappingsCoreAsync(
            seed, [datasource], datasource, NullLogger.Instance, CancellationToken.None);
    }

    /// <summary>Adds a download with the given datasource name and a log row for each of <paramref name="urls"/>.</summary>
    internal static void AddDownload(
        AppDbContext context, string datasource, string service, bool isEvicted, Action<Download> setKey, string[] urls)
    {
        Download download = CacheScanDetectionPhaseTests.ClearedDownload(
            "10.0.0.5", datasource, DateTime.UtcNow.AddHours(-2), service: service, isEvicted: isEvicted);
        setKey(download);
        context.Downloads.Add(download);
        foreach (string url in urls)
        {
            LogEntryRecord entry = NewLogEntry(datasource, service, url);
            entry.Download = download;
            context.LogEntries.Add(entry);
        }
    }

    /// <summary>A log row as the import stores it, with the datasource's name cut to its column.</summary>
    private static LogEntryRecord NewLogEntry(string datasource, string service, string url) => new()
    {
        Timestamp = DateTime.UtcNow,
        ClientIp = "10.0.0.5",
        Service = service,
        Method = "GET",
        Url = url,
        StatusCode = 200,
        Datasource = datasource[..Math.Min(datasource.Length, StoredNameLength)]
    };

    /// <summary>Answers a log purge that rewrote no log, and returns the addresses whose lines it was told to remove.</summary>
    private static async Task<List<string>> PurgeAsync(ProcessStartInfo launch, CancellationToken cancellationToken)
    {
        string[] paths = Regex.Matches(launch.Arguments, "\"([^\"]*)\"").Select(match => match.Groups[1].Value).ToArray();
        using JsonDocument input = JsonDocument.Parse(await File.ReadAllTextAsync(paths[1], cancellationToken));
        await LogRemovalProgressTests.WriteUnchangedLogResultAsync(launch, cancellationToken);
        await File.WriteAllTextAsync(paths[2], """{"success":true,"lines_removed":0}""", cancellationToken);
        return input.RootElement.GetProperty("urls").EnumerateArray().Select(url => url.GetString()!).ToList();
    }
}
