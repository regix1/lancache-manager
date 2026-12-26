using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The log holds one request per line: its second, its service, its client and its address. The purge child and the
/// importer are stand-ins that treat these lines as the two programs do.
/// </summary>
public sealed partial class CacheScanDetectionPhaseTests
{
    private const string EarlierClient = "evicted";
    private const string ReturningClient = "again";
    private const long RequestBytes = 1024;
    private static readonly DateTime LogStartUtc = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// A client downloads a game again while its evicted record is removed. The requests the import has not read by then
    /// stay in the log and are counted once, whenever they were logged, and the removed record does not come back.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ADownloadThatStartedAgainIsCountedOnceWhenItsEvictedRecordIsRemovedAsync(
        bool loggedBeforeTheRemoval,
        bool loggedDuringTheRemoval)
    {
        EvictionScope?[] removals = [null, .. Enum.GetValues<EvictionScope>()];
        List<string> wrong = [];
        foreach (EvictionScope? scope in removals)
        {
            // After "Start from Beginning" the lines of the evicted download count as unread too.
            foreach (bool readFromTheStart in new[] { false, true })
            {
                await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false));
                string service = await SeedEvictedRequestsAsync(run, scope ?? EvictionScope.Steam, readFromTheStart);
                string log = Path.Combine(run.Datasources.GetDatasource("alpha")!.LogPath, "access.log");
                run.Rust.OnRun = (_, _) => RewriteLogAsync(run, log);
                long expected = 0;
                if (loggedBeforeTheRemoval)
                {
                    await File.AppendAllLinesAsync(log, [Request(10, service, "/first"), Request(11, service, "/first")]);
                    expected += 2 * RequestBytes;
                }
                if (loggedDuringTheRemoval)
                {
                    expected += RequestBytes;
                    // The step has read what to purge and looks for the log's writer before it starts the child.
                    run.Nginx.DuringWriterSearch = () =>
                    {
                        run.Nginx.DuringWriterSearch = null;
                        File.AppendAllLines(log, [Request(20, service, "/second")]);
                    };
                }

                Guid removalId = scope is { } target
                    ? await StartTargetRemovalAsync(run.Scan, target)
                    : await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None);
                OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
                await run.WaitForCompletedRepairAsync(removalId);
                Assert.True(ended.Status == OperationStatus.Completed, ended.Message);
                Assert.Null(run.Nginx.DuringWriterSearch);
                // The live import goes on after the removal, and its second pass finds nothing new.
                await ImportAsync(run, log);
                await ImportAsync(run, log);

                await using var verify = new AppDbContext(run.Database.Options);
                Dictionary<string, long> counted = await verify.Downloads
                    .GroupBy(download => download.ClientIp)
                    .ToDictionaryAsync(client => client.Key, client => client.Sum(download => download.CacheMissBytes));
                long again = counted.GetValueOrDefault(ReturningClient);
                if (again != expected || counted.ContainsKey(EarlierClient))
                {
                    wrong.Add($"removal of {(scope is null ? "everything evicted" : $"one {scope} entry")}, "
                        + $"import position {(readFromTheStart ? "at the start" : "after the evicted download")}: "
                        + $"{again} of {expected} bytes of the new download are counted, "
                        + $"the removed download is back = {counted.ContainsKey(EarlierClient)}");
                }
            }
        }

        Assert.True(wrong.Count == 0,
            "the removal changed what the logs say about a download that started again:\n" + string.Join("\n", wrong));
    }

    /// <summary>
    /// The repair of a removal that stopped at its log step runs with the import position back at the start, where
    /// every line counts as unread. It still takes the lines of the removed download, or the next import brings it back.
    /// </summary>
    [Fact]
    public async Task ARemovalRedoneFromTheStartOfTheLogsStillTakesTheLinesOfTheEvictedDownloadAsync()
    {
        await using RepairRun run = await RepairRun.CreateAsync(("alpha", ["access.log"], false));
        await SeedEvictedRequestsAsync(run, EvictionScope.Steam, readFromTheStart: false);
        string log = Path.Combine(run.Datasources.GetDatasource("alpha")!.LogPath, "access.log");
        run.Rust.OnRun = (index, _) =>
            index == 1 ? throw new IOException("the child stopped before it wrote the log") : RewriteLogAsync(run, log);

        Guid removalId = await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None);
        OperationInfo ended = await WaitForTerminalAsync(run.Tracker, removalId);
        await run.WaitForCompletedRepairAsync(removalId);
        Assert.Equal(OperationStatus.Failed, ended.Status);
        Assert.Equal(2, run.Rust.Runs.Count);
        await ImportAsync(run, log);

        Assert.Empty(await File.ReadAllLinesAsync(log));
        await using var verify = new AppDbContext(run.Database.Options);
        Assert.False(await verify.Downloads.AnyAsync(), "the removed download came back with the next import");
    }

    private static string Request(int second, string service, string url, string client = ReturningClient) =>
        $"{second} {service} {client} {url}";

    /// <summary>
    /// Stores the evicted game or service with its two requests, writes the same two lines to the log and sets the
    /// import position after them or back at the start. Returns the service of its requests.
    /// </summary>
    private static async Task<string> SeedEvictedRequestsAsync(RepairRun run, EvictionScope scope, bool readFromTheStart)
    {
        run.OnImport = async datasource =>
        {
            await ImportAsync(run, Path.Combine(datasource.LogPath, "access.log"));
            return true;
        };
        await SeedEvictedTargetAsync(run.Database, scope, cachedDownloadLeft: false);
        await using var seed = new AppDbContext(run.Database.Options);
        LogEntryRecord first = await seed.LogEntries.SingleAsync();
        first.Timestamp = LogStartUtc.AddSeconds(1);
        first.Url = "/first";
        seed.LogEntries.Add(new LogEntryRecord
        {
            Timestamp = LogStartUtc.AddSeconds(2),
            ClientIp = first.ClientIp,
            Service = first.Service,
            Method = first.Method,
            Url = "/second",
            StatusCode = first.StatusCode,
            Datasource = first.Datasource,
            DownloadId = first.DownloadId
        });
        await seed.SaveChangesAsync();
        Assert.Equal(EarlierClient, first.ClientIp);
        await File.WriteAllLinesAsync(
            Path.Combine(run.Datasources.GetDatasource("alpha")!.LogPath, "access.log"),
            [Request(1, first.Service, "/first", EarlierClient), Request(2, first.Service, "/second", EarlierClient)]);
        run.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = readFromTheStart ? 0 : 2 });
        run.State.SetLogTotalLines("alpha", 2);
        return first.Service;
    }

    /// <summary>
    /// One pass of the importer. It waits for its turn on the logs as the program's host does, so a removal that asks
    /// for a pass while it holds the logs itself fails here.
    /// </summary>
    private static async Task ImportAsync(RepairRun run, string log)
    {
        await using LogFileLock pass = await run.Repairs
            .LockLogFilesAsync(null, OperationType.LogProcessing, LogFileLockKind.Ingest, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        string[] lines = await File.ReadAllLinesAsync(log);
        long position = run.State.GetLogSourcePositions("alpha")["access.log"];
        await using var context = new AppDbContext(run.Database.Options);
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

    /// <summary>
    /// What cache_purge_log_entries does to the log and reports: every line of the given addresses goes, except the lines
    /// past the import position when the host asks to keep the unread ones.
    /// </summary>
    private static async Task RewriteLogAsync(RepairRun run, string log)
    {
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
            bool read = index < positions["access.log"];
            if (!urls.Contains(line.Split(' ')[3]) || (keepsUnreadLines && !read))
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
