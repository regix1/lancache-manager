using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LancacheManager.Tests;

public sealed class OperationStateServiceRepairsCancelTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "lancache-op-repair-cancel-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task RecordOutcomeAsync_DoesNotStartRetryLoopWhenApplicationIsStoppingAsync()
    {
        using CancellationTokenSource testCts = new();
        OperationRepairTests.FailingStateService state = OperationRepairTests.CreateFailingStateService(_root);
        TaskCompletionSource retryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using OperationRepairTests.RepairHarness harness = await OperationRepairTests.RepairHarness.CreateAsync(
            _root,
            stateService: state,
            waitUntil: (_, cancellationToken) =>
            {
                retryEntered.TrySetResult();
                return Task.FromCanceled(cancellationToken);
            });

        OperationRepair repair = new()
        {
            Id = Guid.NewGuid(),
            Type = OperationType.GameRemoval,
            Name = "Cache removal",
            StartedAt = DateTime.UtcNow,
            Sources =
            [
                new OperationRepairSource
                {
                    Datasource = "alpha",
                    LogRoot = "logs/alpha",
                    CacheRoot = "cache/alpha",
                    KeyScheme = "steam",
                    RefreshDownloads = true
                }
            ],
            Target = new CacheRepairTarget { SteamAppId = 480 },
            Removal = new RemovalRepair
            {
                EntityKey = "selected",
                EntityName = "Selected cache",
                EntityKind = "game"
            }
        };

        await harness.Owner.PrepareRepairAsync(repair, testCts.Token);
        await harness.Owner.StartWorkAsync(repair.Id, "alpha", testCts.Token);

        state.OnRepairWrite = _ =>
        {
            harness.Lifetime.StopApplication();
            throw new IOException("Injected repair outcome write failure during shutdown.");
        };

        await harness.Owner.FinishRepairAsync(repair.Id, success: false, canceled: false, error: "native failure");

        Task finished = await Task.WhenAny(
            retryEntered.Task,
            Task.Delay(TimeSpan.FromMilliseconds(300), testCts.Token));
        Assert.NotSame(retryEntered.Task, finished);
    }

    [Fact]
    public async Task StartAsync_HasLoadedTheSavedOperationsWhenItReturnsAsync()
    {
        Guid saved = Guid.NewGuid();
        StateService state = StateTestMethods.CreateStateService(_root);
        state.UpdateOperationStates(states => states.Add(new()
        {
            Id = saved,
            Type = OperationType.CorruptionDetection
        }));
        ProcessManager processes = new(NullLogger<ProcessManager>.Instance);
        OperationRepairTests.HostLifetime lifetime = new();
        using OperationStateService owner = new(
            NullLogger<OperationStateService>.Instance,
            new ConfigurationBuilder().Build(),
            state,
            scopes: null!,
            lifetime,
            processes,
            new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance));

        await owner.StartAsync(CancellationToken.None);
        try
        {
            Assert.Contains(owner.GetAllStates(), operation => operation.Key == saved.ToString());
        }
        finally
        {
            lifetime.StopApplication();
            await owner.StopAsync(CancellationToken.None);
        }
    }
}
