using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using static LancacheManager.Tests.CacheFileCountBackgroundTests;

namespace LancacheManager.Tests;

/// <summary>
/// Remove selected and Remove All with a service that has no logged downloads (decide-205 Part 3): the server
/// still refuses that service's removal without limits; the bulk dialog asks a read-only route which selected
/// services are no-log, runs one unmapped count, and sends each no-log service's removal with the counted
/// figures as limits, which the removal keeps to.
/// </summary>
public sealed class NoLogServiceWholeRemovalTests
{
    private const string NeedsCountKey = "signalr.serviceRemove.noLogNeedsCount";
    private const string NoLogRouteTemplate = "services/no-log";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ABulkRemovalLearnsWhichServicesAreNoLogAndRemovesThemWithinTheCountedFiguresAsync()
    {
        await using var harness = await CountRunHarness.CreateAsync(reportingTracker: true);
        // The unmapped count and removal refuse to start without the game detector binary on disk.
        var detectorBinary = harness.Paths.GetRustGameDetectorPath();
        Directory.CreateDirectory(Path.GetDirectoryName(detectorBinary)!);
        await File.WriteAllTextAsync(detectorBinary, string.Empty);
        harness.StateService.SetGameDetectionLastFullScan(DateTime.UtcNow);
        harness.StateService.SetCacheRemovalMode(CacheRemovalMode.Thorough);
        await RemovalBesideSteamPrefillRunTests.SeedLoggedServiceUrlAsync(harness.Contexts, "steam");

        // 1. Without limits the no-log removal is still refused: it ends on the count-needed key.
        Assert.IsType<AcceptedResult>(
            await harness.Controller.ClearServiceCacheAsync("epic", CancellationToken.None, CacheRemovalScope.CacheFiles));
        Assert.True(SpinWait.SpinUntil(() => !harness.Tracker.GetActiveOperations().Any(), Bound),
            "The unlimited epic removal did not end within 10 s");
        Assert.True(harness.Tracker.GetRuns().Runs.Any(run => run.FailureReason?.StageKey == NeedsCountKey || run.Message == NeedsCountKey),
            "A whole-service removal of no-log epic without limits was not refused with the count-needed key");

        // 2. One unscoped unmapped count, then epic's removal with that count's figures as its limits.
        harness.Rust.OnLaunch = async (launch, onProgressEvent, _) =>
        {
            var arguments = launch.ArgumentList.ToList();
            var mode = arguments[arguments.IndexOf("--unmapped-files") + 1];
            if (mode == "count")
            {
                var reportPath = UnmappedFileRemovalTests.Run.QuotedArgument(launch, 1);
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
                await File.WriteAllTextAsync(
                    reportPath,
                    """{"indexed_cache_files":2,"scanned_files":2,"scanned_bytes":2048,"unmapped_eligible":[{"service":"epic","file_count":2,"total_bytes":2048,"sample_urls":[]}]}""",
                    CancellationToken.None);
            }
            else
            {
                await NoLogServiceRemovalTests.EmitDeleteStartAndReportAsync(
                    launch,
                    onProgressEvent,
                    UnmappedFileRemovalTests.Run.RemoveReport(removedFiles: 2, removedBytes: 2048, remaining: []));
            }

            return new ProcessExecutionResult { ExitCode = 0 };
        };
        var countStart = await harness.Controller.StartUnmappedCacheFileCountAsync(CancellationToken.None);
        var countId = Assert.IsType<CacheOperationResponse>(Assert.IsType<AcceptedResult>(countStart).Value).OperationId!.Value;
        var countEnd = await harness.WaitForEndAsync(countId);
        var countStatus = CacheFileCountContractTests.Status(harness.Controller, countId);
        var counted = countStatus.UnmappedServices?.FirstOrDefault(group => group.Service == "epic");
        Assert.True(counted is not null,
            $"The unmapped count ended {countEnd.Status} ({countEnd.Message}) with no epic group, so this test proves nothing: " +
            JsonSerializer.Serialize(countStatus) + " launches: " +
            string.Join(" | ", harness.Rust.Launches.Select(launch => string.Join(" ", launch.ArgumentList))));

        var removalStart = await harness.Controller.ClearServiceCacheAsync(
            "epic", CancellationToken.None, CacheRemovalScope.CacheFiles, counted.FileCount, (long)counted.TotalSizeBytes);
        var removalId = Assert.IsType<AcceptedResult>(removalStart).Value switch
        {
            CacheOperationResponse accepted => accepted.OperationId!.Value,
            OperationStartResponse waiting => waiting.OperationId,
            var other => throw new Xunit.Sdk.XunitException($"The limited epic removal answered {other}")
        };
        var removal = await harness.WaitForEndAsync(removalId);
        var removed = Assert.IsType<RemovalMetrics>(removal.Metadata);
        Assert.True(removal.Status == OperationStatus.Completed
                    && removed.FilesDeleted <= counted.FileCount && removed.BytesFreed <= (long)counted.TotalSizeBytes,
            $"The epic removal limited to the counted {counted.FileCount} files / {counted.TotalSizeBytes} bytes ended " +
            $"{removal.Status} after deleting {removed.FilesDeleted} files / {removed.BytesFreed} bytes");
        var remover = harness.Rust.Launches.Last().ArgumentList.ToList();
        Assert.True(remover[remover.IndexOf("--max-files") + 1] == counted.FileCount.ToString()
                    && remover[remover.IndexOf("--max-bytes") + 1] == counted.TotalSizeBytes.ToString(),
            "The limited epic removal did not hand the counted figures to the remover as its limits: " + string.Join(" ", remover));

        // 3. The read-only route the bulk dialog asks first names the no-log services among those selected.
        var route = typeof(CacheController).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(method => method.GetCustomAttributes<HttpGetAttribute>()
                .Any(get => get.Template == NoLogRouteTemplate));
        Assert.True(route is not null,
            $"CacheController has no GET {NoLogRouteTemplate} route, so the bulk dialog cannot learn which selected " +
            "services need a count before Confirm and Remove All leaves no-log services on disk");
        var named = await AskNoLogRouteAsync(harness.Controller, route!, ["epic", "steam", "unknown"]);
        Assert.True(named.SequenceEqual(["epic"]),
            $"GET {NoLogRouteTemplate} for epic (no logs), steam (logged) and unknown (refused) answered " +
            $"[{string.Join(", ", named)}] instead of [epic]");
    }

    // Calls the route the way MVC would bind it: the names list and the request's token.
    private static async Task<IReadOnlyList<string>> AskNoLogRouteAsync(CacheController controller, MethodInfo route, string[] names)
    {
        var arguments = route.GetParameters()
            .Select(parameter => parameter.ParameterType == typeof(CancellationToken)
                ? (object)CancellationToken.None
                : parameter.ParameterType.IsAssignableFrom(typeof(string[]))
                    ? names
                    : parameter.ParameterType.IsAssignableFrom(typeof(List<string>))
                        ? names.ToList()
                        : throw new Xunit.Sdk.XunitException($"The route takes a {parameter.ParameterType} this test cannot fill"))
            .ToArray();
        var task = (Task)route.Invoke(controller, arguments)!;
        await task;
        var answer = task.GetType().GetProperty("Result")!.GetValue(task);
        var body = answer switch
        {
            ObjectResult result => result.Value,
            IConvertToActionResult convertible => (convertible.Convert() as ObjectResult)?.Value,
            _ => answer
        };
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return json.RootElement.GetProperty("services").EnumerateArray().Select(name => name.GetString()!).ToList();
    }
}
