using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A step stopped by its own caller (the app shutting down, a person canceling a reset) did not fail, so it is not
/// logged as a failed step.
/// </summary>
public sealed class CanceledStepNotLoggedAsFailureTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-canceled-step-" + Guid.NewGuid().ToString("N"));

    public CanceledStepNotLoggedAsFailureTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // A removal repair restored at startup fails its attempt as the app stops, so the save of its retry time
    // meets the stopping app.
    [Fact]
    public async Task AShutdownDuringTheRetryTimeSaveIsNotLoggedAsAFailedSaveAsync()
    {
        var state = OperationRepairTests.CreateFailingStateService(_root);
        var removal = OperationRepairTests.NewRemovalRepair(OperationType.GameRemoval, new CacheRepairTarget { SteamAppId = 480 });
        removal.Phase = OperationRepairPhase.Running;
        state.SaveOperationRepairs([removal]);
        var log = new CapturingLogger<OperationStateService>();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationRepairTests.RepairHarness? stopping = null;
        await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            start: false,
            stateService: state,
            apply: (_, _) =>
            {
                stopping!.Lifetime.StopApplication();
                attempted.TrySetResult();
                throw new IOException("the cache folder stopped answering as the app stopped");
            },
            logger: log);
        stopping = harness;

        await harness.Owner.StartAsync(CancellationToken.None);
        await attempted.Task.WaitAsync(Wait);
        await OperationRepairTests.WaitForRepairTasksAsync(harness.Owner);

        LogEntry[] failedSaves = log.Entries
            .Where(entry => entry.Level >= LogLevel.Warning
                && entry.Message.Contains("retry time", StringComparison.Ordinal))
            .ToArray();
        Assert.True(failedSaves.Length == 0,
            "the app stopping during the save of a repair's retry time was logged as a failed save: "
            + string.Join(" | ", failedSaves.Select(entry => $"{entry.Level}: {entry.Message}")));
    }

    // A person cancels a database reset while it counts the rows it will clear.
    [Fact]
    public async Task ACancelDuringTheResetRowCountIsNotLoggedAsAFailedCountAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var reset = new CancellationTokenSource();
        var gate = new CleanupCommandGate
        {
            ReaderStarting = (command, _) =>
            {
                if (command.CommandText.Contains("COUNT(", StringComparison.OrdinalIgnoreCase))
                {
                    reset.Cancel();
                    reset.Token.ThrowIfCancellationRequested();
                }
                return Task.CompletedTask;
            }
        };
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(gate)
            .Options;
        var log = new CapturingLogger<DatabaseService>();
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        await using var serviceContext = new AppDbContext(options);
        await using var noDaemons = new ServiceCollection().BuildServiceProvider();
        var service = new DatabaseService(
            serviceContext,
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>(),
            log,
            pathResolver: null!,
            dbContextFactory: new TestDbContextFactory(options),
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: noDaemons,
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        using CancellationTokenSource operationCancel = new();
        var operationId = tracker.RegisterOperation(OperationType.DatabaseReset, "Database reset", operationCancel);
        MethodInfo doReset = typeof(DatabaseService).GetMethod("DoResetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await Record.ExceptionAsync(() => ((Task)doReset.Invoke(
            service,
            [operationId, new List<string> { "PrefillSessions" }, false, reset.Token])!).WaitAsync(Wait));

        Assert.True(reset.IsCancellationRequested, "the reset never reached its row count");
        LogEntry[] failedCounts = log.Entries
            .Where(entry => entry.Level >= LogLevel.Warning
                && entry.Message.Contains("consistent counts", StringComparison.Ordinal))
            .ToArray();
        Assert.True(failedCounts.Length == 0,
            "a person's cancel during the reset's row count was logged as a failed count: "
            + string.Join(" | ", failedCounts.Select(entry => $"{entry.Level}: {entry.Message}")));
    }
}
