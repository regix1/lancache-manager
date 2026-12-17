using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.LogsControllerRustFileOperationsTests;

namespace LancacheManager.Tests;

/// <summary>
/// While a job holds the log rows, a Datasources positions read cannot take the logs and answers the row's line total
/// as Unknown. The page reads again only on ServiceCountsChanged, LogProcessingComplete or a reconnect, so every job
/// that holds the log rows sends ServiceCountsChanged once when it ends; without it the row keeps Unknown until a
/// reload.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class LogRowsHolderEndRefreshesCountsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task EveryJobThatHoldsTheLogRowsTellsTheCountPagesWhenItEndsAsync()
    {
        (string Name, Func<Task<IReadOnlyList<string>>> Run)[] holders =
        [
            ("the first-start seed count", SeedCountAsync),
            ("a log position reset to the beginning", () => PositionResetAsync(0)),
            ("a log position reset to the end", () => PositionResetAsync(null)),
            ("a database reset of the downloads", DownloadsResetAsync),
            ("a download history upgrade", HistoryUpgradeAsync)
        ];
        Assert.NotEmpty(holders);

        List<string> silent = [];
        foreach ((string name, Func<Task<IReadOnlyList<string>>> run) in holders)
        {
            IReadOnlyList<string> sent = await run();
            if (!sent.Contains(SignalREvents.ServiceCountsChanged))
            {
                silent.Add($"{name} ended and sent [{string.Join(", ", sent)}]");
            }
        }

        Assert.True(
            silent.Count == 0,
            "A job that held the log rows ended without sending ServiceCountsChanged, so a Datasources row that answered "
            + "Unknown while it ran keeps Unknown until a reload: " + string.Join("; ", silent));
    }

    private static async Task<IReadOnlyList<string>> SeedCountAsync()
    {
        using ControllerFixture fixture = new();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n");
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(8, 1, new Dictionary<string, long> { ["access.log"] = 8 }));
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ILogger<LiveLogMonitorService>>(NullLogger<LiveLogMonitorService>.Instance)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton(fixture.Processor)
            .AddSingleton(fixture.State)
            .AddSingleton(fixture.Datasources)
            .AddSingleton<IOperationConflictChecker>(fixture.Checker)
            .AddSingleton<RustProcessHelper>(fixture.RustHelper)
            .AddSingleton(fixture.RepairOwner)
            .AddSingleton((ISignalRNotificationService)(object)fixture.Notifications)
            .AddSingleton(fixture.CacheManagement)
            .BuildServiceProvider();
        LiveLogMonitorService monitor = ActivatorUtilities.CreateInstance<LiveLogMonitorService>(services);

        await ((Task)typeof(LiveLogMonitorService)
            .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(monitor, [CancellationToken.None])!).WaitAsync(Wait);

        Assert.True(
            fixture.State.GetLogTotalLines("alpha") == 8,
            "the first start did not store the seeded line total, so the seed never held the log rows");
        return SentEvents(fixture.Notifications);
    }

    private static async Task<IReadOnlyList<string>> PositionResetAsync(long? position)
    {
        using ControllerFixture fixture = new();
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(8, 1, new Dictionary<string, long> { ["access.log"] = 8 }));

        IActionResult result = await fixture.Controller
            .ResetLogPositionAsync(new UpdateLogPositionRequest { Position = position })
            .WaitAsync(Wait);

        Assert.IsType<OkObjectResult>(result);
        return SentEvents(fixture.Notifications);
    }

    private static async Task<IReadOnlyList<string>> DownloadsResetAsync()
    {
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        await using DatabaseResetCommitEndingTests.ResetScene scene =
            await DatabaseResetCommitEndingTests.ResetScene.CreateAsync(notifications);

        await DatabaseResetSessionsClearedTests.RunResetAsync(
            scene.Service, scene.OperationId, ["Downloads"], CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(OperationStatus.Completed, scene.Tracker.GetOperation(scene.OperationId)!.Status);
        return SentEvents((RecordingNotificationProxy)(object)notifications);
    }

    private static async Task<IReadOnlyList<string>> HistoryUpgradeAsync()
    {
        await using DownloadHistoryUpgradeTests.UpgradeHarness harness =
            await DownloadHistoryUpgradeTests.UpgradeHarness.CreateAsync();
        await DownloadHistoryUpgradeTests.SeedIslandAsync(harness, rows: 5, logsPerRow: 2);
        Guid operationId = harness.RegisterUpgrade();

        int batches = await harness.Service.RunAsync(
            operationId,
            DownloadHistoryUpgradeSql.BatchSize,
            replan: false,
            CancellationToken.None).WaitAsync(Wait);
        harness.Tracker.CompleteOperation(operationId, success: true);

        Assert.True(batches > 0, "the history upgrade merged no batch, so it never held the log rows");
        return SentEvents(harness.NotificationRecorder);
    }

    private static List<string> SentEvents(RecordingNotificationProxy notifications) => notifications.Invocations
        .Select(call => call.Args.FirstOrDefault())
        .OfType<string>()
        .ToList();
}
