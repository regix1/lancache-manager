using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

public sealed class SharedUrlPurgeFilterTests
{
    private const string Datasource = "alpha";
    private const string SharedUrl = "/Builds/Org/shared.chunk";
    private const string OwnUrl = "/Builds/Org/own.chunk";

    [Fact]
    public async Task EpicRemovalLeavesOutUrlAnotherDownloadHoldsUnderAnotherServiceAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync(false, Datasource);
        await using (AppDbContext seed = harness.Contexts.CreateDbContext())
        {
            LongDatasourceNameRemovalTests.AddDownload(
                seed, Datasource, "epic", isEvicted: false,
                download => download.EpicAppId = "A1", [SharedUrl]);
            LongDatasourceNameRemovalTests.AddDownload(
                seed, Datasource, "epicgames", isEvicted: false,
                download => download.EpicAppId = "A1", [OwnUrl]);
            LongDatasourceNameRemovalTests.AddDownload(
                seed, Datasource, "epicgames", isEvicted: false,
                download => download.EpicAppId = "A2", [SharedUrl]);
            await seed.SaveChangesAsync();
        }
        (List<string> purged, string? service) = await RunRemovalAndCapturePurgeAsync(
            harness,
            () => RemovalRepairHarness.RemoveEpicGameTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "Fortnite", "A1"));

        Assert.Null(service);
        Assert.DoesNotContain(SharedUrl, purged);
        Assert.Contains(OwnUrl, purged);
    }

    [Fact]
    public async Task ServiceRemovalStillPurgesUrlSharedOnlyWithAnotherServiceAsync()
    {
        await using CountRunHarness harness = await CountRunHarness.CreateAsync(false, Datasource);
        await using (AppDbContext seed = harness.Contexts.CreateDbContext())
        {
            LongDatasourceNameRemovalTests.AddDownload(
                seed, Datasource, "epic", isEvicted: false,
                _ => { }, [SharedUrl]);
            LongDatasourceNameRemovalTests.AddDownload(
                seed, Datasource, "epicgames", isEvicted: false,
                _ => { }, [SharedUrl]);
            await seed.SaveChangesAsync();
        }
        (List<string> purged, string? service) = await RunRemovalAndCapturePurgeAsync(
            harness,
            () => RemovalRepairHarness.RemoveServiceTrackedAsync(
                harness.Service, harness.Tracker, harness.Notifications, "epic"));

        Assert.Equal("epic", service);
        Assert.Contains(SharedUrl, purged);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvictedRemovalLeavesOutUrlHeldUnderAnotherServiceAsync(bool bulk)
    {
        await using CacheScanDetectionPhaseTests.RepairRun run =
            await CacheScanDetectionPhaseTests.RepairRun.CreateAsync((Datasource, ["access.log"], false));
        await using (AppDbContext seed = run.Database.Factory.CreateDbContext())
        {
            LongDatasourceNameRemovalTests.AddDownload(
                seed, Datasource, "epic", isEvicted: true,
                download => download.EpicAppId = "A1", [SharedUrl, OwnUrl]);
            LongDatasourceNameRemovalTests.AddDownload(
                seed, Datasource, "epicgames", isEvicted: false,
                download => download.EpicAppId = "A2", [SharedUrl]);
            await seed.SaveChangesAsync();
        }

        Guid removalId = bulk
            ? await run.Scan.StartBulkEvictionRemovalAsync(CancellationToken.None)
            : await run.Scan.StartScopedEvictionRemovalAsync(
                EvictionScope.Epic, "A1", null, null, CancellationToken.None);
        OperationInfo ended = await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, removalId);

        Assert.Equal(OperationStatus.Completed, ended.Status);
        List<string> purged = run.Rust.PurgedFrom(Datasource);
        Assert.DoesNotContain(SharedUrl, purged);
        Assert.Contains(OwnUrl, purged);
    }

    private static async Task<(List<string> Urls, string? Service)> RunRemovalAndCapturePurgeAsync(
        CountRunHarness harness,
        Func<Task> runAsync)
    {
        List<string> purged = [];
        string? service = null;
        harness.Rust.OnLaunch = async (launch, _, cancellationToken) =>
        {
            if (launch.FileName == harness.Paths.GetRustLogPurgePath())
            {
                string[] paths = Regex.Matches(launch.Arguments, "\"([^\"]*)\"")
                    .Select(match => match.Groups[1].Value)
                    .ToArray();
                using JsonDocument input = JsonDocument.Parse(
                    await File.ReadAllTextAsync(paths[1], cancellationToken));
                purged.AddRange(input.RootElement.GetProperty("urls")
                    .EnumerateArray()
                    .Select(url => url.GetString()!));
                if (input.RootElement.TryGetProperty("service", out JsonElement serviceElement)
                    && serviceElement.ValueKind == JsonValueKind.String)
                {
                    service = serviceElement.GetString();
                }
                await LogRemovalProgressTests.WriteUnchangedLogResultAsync(launch, cancellationToken);
                await File.WriteAllTextAsync(paths[2], """{"success":true,"lines_removed":0}""", cancellationToken);
                return new ProcessExecutionResult { ExitCode = 0 };
            }
            WriteRemovalOutput(launch, 1);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        await runAsync();
        return (purged, service);
    }
}
