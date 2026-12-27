using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Tests.CacheScanDetectionPhaseTests;

namespace LancacheManager.Tests;

/// <summary>
/// A redo of a removal whose purge stopped runs without the read position, so it sends the latest EndTimeUtc of the
/// evicted downloads in that datasource and keeps matching lines from a download written after them.
/// </summary>
public sealed class EvictionRedoPurgeTimeLimitTests
{
    private const string EarlierClient = "evicted";
    private const string ReturningClient = "again";
    private const long RequestBytes = 1024;
    private static readonly DateTime LogStartUtc = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ARedoneEvictionPurgeLimitsRemovalToTheEvictedDownloadsEndTimeAsync()
    {
        await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false));
        DateTime evictedEndUtc = LogStartUtc.AddSeconds(2);
        string log = Path.Combine(run.Datasources.GetDatasource("alpha")!.LogPath, "access.log");
        run.OnImport = async datasource =>
        {
            await ImportAsync(run, Path.Combine(datasource.LogPath, "access.log"));
            return true;
        };

        Download evicted = ClearedDownload(EarlierClient, "alpha", evictedEndUtc, steamAppId: 123, service: "steam", bytes: RequestBytes, isEvicted: true);
        await SeedDownloadAsync(run.Database, evicted, "/first");
        await using (AppDbContext seed = new(run.Database.Options))
        {
            LogEntryRecord first = await seed.LogEntries.SingleAsync();
            first.Timestamp = LogStartUtc.AddSeconds(1);
            seed.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = evictedEndUtc,
                ClientIp = EarlierClient,
                Service = "steam",
                Method = "GET",
                Url = "/second",
                StatusCode = 200,
                Datasource = "alpha",
                DownloadId = first.DownloadId
            });
            await seed.SaveChangesAsync();
        }

        await File.WriteAllLinesAsync(log,
        [
            $"{1} steam {EarlierClient} /first",
            $"{2} steam {EarlierClient} /second"
        ]);
        run.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 2 });
        run.State.SetLogTotalLines("alpha", 2);

        List<DateTime?> sentLimits = [];
        run.Rust.OnRun = (index, _) =>
        {
            using JsonDocument input = JsonDocument.Parse(run.Rust.Input);
            DateTime? limit = input.RootElement.TryGetProperty("max_timestamp_utc", out JsonElement element)
                ? element.GetDateTime().ToUniversalTime()
                : null;
            sentLimits.Add(limit);
            if (index == 1)
            {
                // Written after the pre-purge import and before the redo purge runs.
                File.AppendAllLines(log, [$"{10} steam {ReturningClient} /first"]);
                throw new IOException("the child stopped before it wrote the log");
            }
            return RewriteLogAsync(run, log, limit);
        };

        Guid removalId = await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None);
        OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
        await run.WaitForCompletedRepairAsync(removalId);
        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal(2, run.Rust.Runs.Count);
        Assert.Null(sentLimits[0]);
        Assert.Equal(evictedEndUtc, sentLimits[1]);

        await ImportAsync(run, log);

        string[] remaining = await File.ReadAllLinesAsync(log);
        Assert.Single(remaining);
        Assert.Equal($"10 steam {ReturningClient} /first", remaining[0]);
        await using AppDbContext verify = new(run.Database.Options);
        Dictionary<string, long> counted = await verify.Downloads
            .GroupBy(download => download.ClientIp)
            .ToDictionaryAsync(client => client.Key, client => client.Sum(download => download.CacheMissBytes));
        Assert.False(counted.ContainsKey(EarlierClient));
        Assert.Equal(RequestBytes, counted.GetValueOrDefault(ReturningClient));
    }

    [Theory]
    [InlineData(SharedUrlPurgePerDatasourceTests.EvictionRemoval.EveryEvictedDownload)]
    [InlineData(SharedUrlPurgePerDatasourceTests.EvictionRemoval.OneService)]
    public async Task ARedoneEvictionPurgeCleansADatasourceWithoutEvictedDownloadsUpToTheOtherDatasourcesEndAsync(
        SharedUrlPurgePerDatasourceTests.EvictionRemoval removal)
    {
        DateTime nowUtc = WholeSecondUtcNow();
        DateTime originUtc = nowUtc.AddMinutes(-30);
        DateTime alphaEndUtc = nowUtc.AddMinutes(-10);
        DateTime afterStartUtc = nowUtc.AddMinutes(5);
        string oldLine = LogLine(originUtc, alphaEndUtc.AddSeconds(-10), EarlierClient, "/shared");
        string afterStartLine = LogLine(originUtc, afterStartUtc, ReturningClient, "/shared");

        (DateTime? limit, string[] remaining, _) = await RunTwoDatasourceRedoAsync(
            removal,
            alphaEndUtc,
            betaEndUtc: null,
            originUtc,
            [oldLine],
            async (_, betaLog) => await File.AppendAllLinesAsync(betaLog, [afterStartLine]));

        Assert.Equal(alphaEndUtc, limit);
        Assert.Equal([afterStartLine], remaining);
    }

    [Theory]
    [InlineData(SharedUrlPurgePerDatasourceTests.EvictionRemoval.EveryEvictedDownload)]
    [InlineData(SharedUrlPurgePerDatasourceTests.EvictionRemoval.OneService)]
    public async Task ARedoneEvictionPurgeExtendsAnOlderDatasourcesLimitToTheOtherDatasourcesEndAsync(
        SharedUrlPurgePerDatasourceTests.EvictionRemoval removal)
    {
        DateTime nowUtc = WholeSecondUtcNow();
        DateTime originUtc = nowUtc.AddMinutes(-30);
        DateTime betaEndUtc = nowUtc.AddMinutes(-20);
        DateTime alphaEndUtc = nowUtc.AddMinutes(-10);
        DateTime afterStartUtc = nowUtc.AddMinutes(5);
        string betaOldLine = LogLine(originUtc, betaEndUtc, EarlierClient, "/shared");
        string alphaEndLine = LogLine(originUtc, alphaEndUtc, EarlierClient, "/shared");
        string afterStartLine = LogLine(originUtc, afterStartUtc, ReturningClient, "/shared");

        (DateTime? limit, string[] remaining, _) = await RunTwoDatasourceRedoAsync(
            removal,
            alphaEndUtc,
            betaEndUtc,
            originUtc,
            [betaOldLine, alphaEndLine],
            async (_, betaLog) => await File.AppendAllLinesAsync(betaLog, [afterStartLine]));

        Assert.Equal(alphaEndUtc, limit);
        Assert.Equal([afterStartLine], remaining);
    }

    [Theory]
    [InlineData(SharedUrlPurgePerDatasourceTests.EvictionRemoval.EveryEvictedDownload)]
    [InlineData(SharedUrlPurgePerDatasourceTests.EvictionRemoval.OneService)]
    public async Task ARedoneEvictionPurgeCapsAnotherDatasourcesLaterEndAtTheRemovalsStartAsync(
        SharedUrlPurgePerDatasourceTests.EvictionRemoval removal)
    {
        DateTime nowUtc = WholeSecondUtcNow();
        DateTime originUtc = nowUtc.AddMinutes(-30);
        DateTime alphaEndUtc = nowUtc.AddMinutes(-10);
        DateTime betweenUtc = nowUtc.AddMinutes(5);
        DateTime lateAlphaEndUtc = nowUtc.AddMinutes(10);
        string oldLine = LogLine(originUtc, alphaEndUtc.AddSeconds(-10), EarlierClient, "/shared");
        string betweenLine = LogLine(originUtc, betweenUtc, ReturningClient, "/shared");

        (DateTime? limit, string[] remaining, DateTime removalStartedAtUtc) = await RunTwoDatasourceRedoAsync(
            removal,
            alphaEndUtc,
            betaEndUtc: null,
            originUtc,
            [oldLine],
            async (run, betaLog) =>
            {
                Download lateAlpha = ClearedDownload("alpha-late", "alpha", lateAlphaEndUtc, service: "steam", bytes: RequestBytes, isEvicted: true);
                await SeedDownloadAsync(run.Database, lateAlpha, "/shared");
                await File.AppendAllLinesAsync(betaLog, [betweenLine]);
            });

        Assert.Equal(removalStartedAtUtc, limit);
        Assert.Equal([betweenLine], remaining);
    }

    private static DateTime WholeSecondUtcNow()
    {
        DateTime now = DateTime.UtcNow;
        return new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, DateTimeKind.Utc);
    }

    private static string LogLine(DateTime originUtc, DateTime timestampUtc, string client, string url)
    {
        int offsetSeconds = checked((int)(timestampUtc - originUtc).TotalSeconds);
        return $"{offsetSeconds} steam {client} {url}";
    }

    private static async Task<(DateTime? BetaRedoLimit, string[] BetaRemainingLines, DateTime RemovalStartedAtUtc)>
        RunTwoDatasourceRedoAsync(
            SharedUrlPurgePerDatasourceTests.EvictionRemoval removal,
            DateTime alphaEndUtc,
            DateTime? betaEndUtc,
            DateTime originUtc,
            string[] betaLines,
            Func<RepairRun, string, Task> onBetaFirstStop)
    {
        await using RepairRun run = await RepairRun.CreateAsync(
            ("alpha", ["access.log"], false),
            ("beta", ["access.log"], false));
        run.OnImport = _ => Task.FromResult(true);

        Download alphaEvicted = ClearedDownload("alpha-evicted", "alpha", alphaEndUtc, service: "steam", bytes: RequestBytes, isEvicted: true);
        await SeedDownloadAsync(run.Database, alphaEvicted, "/shared");
        if (betaEndUtc is { } ownEndUtc)
        {
            Download betaEvicted = ClearedDownload("beta-evicted", "beta", ownEndUtc, service: "steam", bytes: RequestBytes, isEvicted: true);
            await SeedDownloadAsync(run.Database, betaEvicted, "/shared");
        }

        string alphaLog = Path.Combine(run.Datasources.GetDatasource("alpha")!.LogPath, "access.log");
        string betaLog = Path.Combine(run.Datasources.GetDatasource("beta")!.LogPath, "access.log");
        await File.WriteAllLinesAsync(alphaLog, [LogLine(originUtc, alphaEndUtc, EarlierClient, "/shared")]);
        await File.WriteAllLinesAsync(betaLog, betaLines);
        run.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 1 });
        run.State.SetLogTotalLines("alpha", 1);
        run.State.SetLogSourcePositions("beta", new Dictionary<string, long> { ["access.log"] = betaLines.Length });
        run.State.SetLogTotalLines("beta", betaLines.Length);

        bool betaFailed = false;
        List<DateTime?> betaRedoLimits = [];
        run.Rust.OnRun = async (_, _) =>
        {
            string datasource = Path.GetFileName(Path.TrimEndingDirectorySeparator(run.Rust.Runs[^1].Logs));
            if (datasource != "beta")
            {
                return;
            }
            if (!betaFailed)
            {
                betaFailed = true;
                await onBetaFirstStop(run, betaLog);
                throw new IOException("the child stopped before it wrote the log");
            }
            using JsonDocument input = JsonDocument.Parse(run.Rust.Input);
            DateTime? limit = input.RootElement.TryGetProperty("max_timestamp_utc", out JsonElement element)
                ? element.GetDateTime().ToUniversalTime()
                : null;
            betaRedoLimits.Add(limit);
            await RewriteLogAsync(run, betaLog, limit, originUtc);
        };

        Guid removalId = removal == SharedUrlPurgePerDatasourceTests.EvictionRemoval.EveryEvictedDownload
            ? await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
            : await run.Scan.StartScopedEvictionRemovalAsync(EvictionScope.Service, "steam", null, null, CancellationToken.None);
        OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
        OperationRepair repair = await run.WaitForCompletedRepairAsync(removalId);
        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.True(betaFailed);
        DateTime? betaRedoLimit = Assert.Single(betaRedoLimits);
        string[] remaining = await File.ReadAllLinesAsync(betaLog);
        return (betaRedoLimit, remaining, DateTime.SpecifyKind(repair.StartedAt, DateTimeKind.Utc));
    }

    private static async Task ImportAsync(RepairRun run, string log)
    {
        await using LogFileLock pass = await run.Repairs
            .LockLogFilesAsync(null, OperationType.LogProcessing, LogFileLockKind.Ingest, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        string[] lines = await File.ReadAllLinesAsync(log);
        long position = run.State.GetLogSourcePositions("alpha")["access.log"];
        await using AppDbContext context = new(run.Database.Options);
        foreach (string line in lines.Skip((int)position))
        {
            string[] parts = line.Split(' ');
            DateTime loggedAt = LogStartUtc.AddSeconds(int.Parse(parts[0], CultureInfo.InvariantCulture));
            string client = parts[2];
            if (await context.LogEntries.AnyAsync(entry => entry.ClientIp == client && entry.Timestamp == loggedAt))
            {
                continue;
            }
            Download? download = await context.Downloads
                .SingleOrDefaultAsync(row => row.ClientIp == client && !row.IsEvicted);
            if (download is null)
            {
                download = ClearedDownload(client, "alpha", loggedAt, service: parts[1], bytes: 0);
                context.Downloads.Add(download);
            }
            download.CacheMissBytes += RequestBytes;
            context.LogEntries.Add(new LogEntryRecord
            {
                Timestamp = loggedAt,
                ClientIp = client,
                Service = parts[1],
                Method = "GET",
                Url = parts[3],
                StatusCode = 200,
                BytesServed = RequestBytes,
                Datasource = "alpha",
                Download = download
            });
            await context.SaveChangesAsync();
        }
        run.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = lines.Length });
    }

    private static async Task RewriteLogAsync(RepairRun run, string log, DateTime? maxTimestampUtc, DateTime? logStartUtc = null)
    {
        DateTime lineOriginUtc = logStartUtc ?? LogStartUtc;
        string positionsPath = Regex.Match(run.Rust.Arguments, "--stem-positions \"([^\"]+)\"").Groups[1].Value;
        Dictionary<string, long> positions =
            JsonSerializer.Deserialize<Dictionary<string, long>>(await File.ReadAllTextAsync(positionsPath))!;
        bool keepsUnreadLines = run.Rust.Arguments.Contains("--keep-unread-lines", StringComparison.Ordinal);
        using JsonDocument input = JsonDocument.Parse(run.Rust.Input);
        HashSet<string?> urls = input.RootElement.GetProperty("urls").EnumerateArray().Select(url => url.GetString()).ToHashSet();
        List<string> kept = [];
        int removed = 0;
        int removedReadLines = 0;
        foreach ((int index, string line) in (await File.ReadAllLinesAsync(log)).Index())
        {
            string[] parts = line.Split(' ');
            DateTime lineTime = lineOriginUtc.AddSeconds(int.Parse(parts[0], CultureInfo.InvariantCulture));
            bool read = index < positions["access.log"];
            bool withinLimit = maxTimestampUtc is null || lineTime <= maxTimestampUtc.Value;
            if (!urls.Contains(parts[3]) || (keepsUnreadLines && !read) || !withinLimit)
            {
                kept.Add(line);
                continue;
            }
            removed++;
            removedReadLines += read ? 1 : 0;
        }
        await File.WriteAllLinesAsync(log, kept);
        await File.WriteAllTextAsync(
            run.Rust.OutputPath,
            $$$"""
            {"success":true,"lines_removed":{{{removed}}},"log_lines_removed_by_source":{"access.log":{{{removed}}}},"log_lines_removed_before_position_by_source":{"access.log":{{{removedReadLines}}}},"permission_errors":0,"error":null}
            """);
    }
}
