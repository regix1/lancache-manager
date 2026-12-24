using System.Reflection;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;

namespace LancacheManager.Tests;

/// <summary>
/// Two datasources: alpha loses write access to its cache while beta's log mount stops answering. The stall is beta's
/// alone, so every check that reads the folders of all datasources must still store and act on alpha's answer: a
/// clear of alpha shows alpha's own refusal instead of beta's mount reason, and the permission monitor still tells the
/// pages that alpha's cache is no longer writable.
/// </summary>
public sealed partial class StalledMountRefusesOnlyItsDatasourceTests
{
    private const string LogMountNotAnswering = "errors.logs.mountNotAnswering";

    /// <summary>One mount answer limit for beta's stalled check, with room for the run around it.</summary>
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(15);

    /// <summary>
    /// Files that refresh every datasource's folders but whose result is the same with or without the rule: a removal
    /// of a game or service runs on every datasource and refuses unless each one passes its preflight
    /// (CacheManagementService.Removal.cs, "Every enabled datasource must pass root and permission preflight").
    /// </summary>
    private static readonly string[] _needEveryMount = ["CacheManagementService.Removal"];

    [Fact]
    public async Task AStalledLogMountOfOneDatasourceRefusesNoWorkOfAnotherAsync()
    {
        var members = new (string Site, string Name, Func<Task<string?>> Run)[]
        {
            ("DatasourceService", "the permission refresh", RefreshAsync),
            ("CacheController", "DELETE /api/cache/datasources/alpha", ClearRouteAsync),
            ("CacheClearingService", "the background clear of alpha", BackgroundClearAsync),
            ("DirectoryPermissionMonitorService", "the permission monitor's run check", () => MonitorRunAsync(stalledRead: 1))
        };
        Assert.NotEmpty(members);

        List<string> found = PushOrderSenderCoverageTests.ApiFilesMatching(RefreshCall())
            .Where(site => site != "DatasourceService")
            .ToList();
        Assert.NotEmpty(found);
        string[] notDriven = found
            .Except(members.Select(member => member.Site), StringComparer.Ordinal)
            .Except(_needEveryMount, StringComparer.Ordinal)
            .ToArray();
        Assert.True(
            notDriven.Length == 0,
            $"these files refresh every datasource's folders with no member here to stall them: {string.Join(", ", notDriven)}");

        // Each member has its own folders and starts on its own thread, so the stalls cost one limit together.
        Task<string?>[] runs = members
            .Select(member => Task.Factory.StartNew(
                member.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())
            .ToArray();
        await Task.WhenAny(Task.WhenAll(runs), Task.Delay(AnswerWindow + AnswerWindow));

        var problems = new List<string>();
        for (int index = 0; index < members.Length; index++)
        {
            string? problem = runs[index].IsCompletedSuccessfully
                ? await runs[index]
                : runs[index].IsCompleted
                    ? $"failed with {runs[index].Exception!.InnerException!.GetType().Name}"
                    : "had not ended";
            if (problem is not null)
            {
                problems.Add($"{members[index].Name} ({members[index].Site}) {problem}");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>Null when the refresh stored alpha's lost cache write access, else what it did instead.</summary>
    private static async Task<string?> RefreshAsync()
    {
        using var scene = new MountScene("alpha", "beta");
        scene.LoseCacheWriteAccess("alpha");
        scene.StallLogsWriteCheck("beta", 1, andEveryLater: true);
        Task refresh = Task.Run(() => scene.Datasources.RefreshPermissionsAsync());
        await Task.WhenAny(refresh, Task.Delay(AnswerWindow));

        return !scene.Datasources.IsCacheWritable("alpha")
            ? null
            : $"{Ending(refresh)} and kept alpha's cache writable, so a clear or removal of alpha is let through"
                + " on a cache it can no longer write";
    }

    /// <summary>Null when the clear route answered alpha's own refusal, else what it answered instead.</summary>
    private static async Task<string?> ClearRouteAsync()
    {
        using var scene = new MountScene("alpha", "beta");
        var controller = new CacheController(
            cacheService: null!,
            cacheClearingService: null!,
            corruptionDetectionService: null!,
            logger: NullLogger<CacheController>.Instance,
            pathResolver: scene.Paths,
            notifications: null!,
            rustProcessHelper: null!,
            nginxLogRotationService: null!,
            operationTracker: null!,
            datasourceService: scene.Datasources,
            dbContextFactory: null!,
            reconciliationService: null!,
            conflictChecker: null!,
            operationQueue: null!,
            capabilityService: new DatasourceCapabilityService(scene.Datasources),
            cacheScanGate: CacheScanGateHarness.Idle(),
            cacheSizeScan: null!,
            operationStateService: null!,
            stateService: null!,
            services: null!)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(InstallSettingPushOrderTests.Admin(), services: null)
        };
        scene.LoseCacheWriteAccess("alpha");
        scene.StallLogsWriteCheck("beta", 1, andEveryLater: true);
        Task<IActionResult> clear = Task.Run(() => controller.ClearDatasourceCacheAsync("alpha"));
        await Task.WhenAny(clear, Task.Delay(AnswerWindow));

        if (!clear.IsCompletedSuccessfully)
        {
            return $"{Ending(clear)} instead of refusing alpha's clear for alpha's own cache folder"
                + $" ({scene.Datasource("beta").LogPath} is beta's log folder)";
        }

        IActionResult answer = await clear;
        return answer is BadRequestObjectResult
            ? null
            : $"answered {answer.GetType().Name} instead of refusing alpha's clear for alpha's own cache folder";
    }

    /// <summary>Null when the clear of alpha ended without beta's mount reason, else how it ended.</summary>
    private static async Task<string?> BackgroundClearAsync()
    {
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        using var scene = new MountScene("alpha", "beta");
        CacheClearingService clearing = host.Create<CacheClearingService>(scene.Paths, scene.Datasources);
        scene.LoseCacheWriteAccess("alpha");
        scene.StallLogsWriteCheck("beta", 1, andEveryLater: true);

        Guid operationId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync("alpha"));
        OperationInfo? operation = await StalledCacheMountReasonTests.EndedAsync(host.Tracker, operationId, AnswerWindow);
        if (operation?.Status.IsTerminal() != true)
        {
            return $"was still running {AnswerWindow.TotalSeconds:0} s after it started";
        }

        string betaLogs = scene.Datasource("beta").LogPath;
        bool namesBeta = operation.FailureReason?.StageKey == LogMountNotAnswering
            || (operation.FailureReason?.Context.Values.OfType<string>()
                .Any(value => value.Contains(betaLogs, StringComparison.Ordinal)) ?? false);
        return namesBeta
            ? $"ended {operation.Status} with beta's log mount reason {operation.FailureReason?.StageKey}, so the card"
                + " of alpha's clear blames another datasource's mount"
            : null;
    }

    /// <summary>
    /// Null when a monitor run during beta's stall sent the permission change and stored alpha's lost cache write
    /// access, else what it did instead. <paramref name="stalledRead"/> is the write check of beta's log folder, counted
    /// from the run's start, that stops answering.
    /// </summary>
    private static async Task<string?> MonitorRunAsync(int stalledRead)
    {
        using var scene = new MountScene("alpha", "beta");
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        RecordingNotifications recorded = (RecordingNotifications)(object)notifications;
        var monitor = new MonitorRuns(scene, notifications);
        // The first run learns both datasources.
        await monitor.RunAsync();
        int sentBefore = recorded.Events.Count;

        scene.LoseCacheWriteAccess("alpha");
        scene.StallLogsWriteCheck("beta", stalledRead, andEveryLater: true);
        Task run = Task.Run(monitor.RunAsync);
        await Task.WhenAny(run, Task.Delay(AnswerWindow));

        int sent = recorded.Events
            .Skip(sentBefore)
            .Count(sentEvent => sentEvent.EventName == SignalREvents.DirectoryPermissionsChanged);
        bool stored = !scene.Datasources.IsCacheWritable("alpha");
        return sent >= 1 && stored
            ? null
            : $"{Ending(run)}, sent {sent} permission changes and stored alpha's lost cache write access: {stored},"
                + " so the pages keep showing alpha's cache as writable for as long as beta's mount stays stalled";
    }

    private static string Ending(Task task) => task.Status switch
    {
        TaskStatus.RanToCompletion => "answered",
        TaskStatus.Faulted => task.Exception!.InnerException switch
        {
            ApiException keyed => $"ended with {keyed.GetType().Name} {keyed.StageKey}",
            var other => $"ended with {other!.GetType().Name}"
        },
        TaskStatus.Canceled => "was canceled",
        _ => $"was still waiting {AnswerWindow.TotalSeconds:0} s later"
    };

    [GeneratedRegex(@"\.(RefreshPermissionsAsync|ProbeDatasourceAccessAsync|CheckCacheWriteAccessAsync)\(")]
    private static partial Regex RefreshCall();
}
