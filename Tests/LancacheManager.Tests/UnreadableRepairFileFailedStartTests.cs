using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LancacheManager.Tests;

// An unreadable repair file gives every datasource a full cache repair. A start that fails while it builds those
// repairs, because the log mount does not answer or the app is stopping, must leave them owed to the next start.
public sealed class UnreadableRepairFileFailedStartTests : IDisposable
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private readonly string _root;

    public UnreadableRepairFileFailedStartTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-unreadable-failed-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("log-mount-stalled")]
    [InlineData("app-stops-before-recovery")]
    [InlineData("app-stops-before-capability-read")]
    public async Task TheNextStartStillOwesEveryDatasourceAFullRepairAsync(string failure)
    {
        using var stop = new CancellationTokenSource();
        await using OperationRepairTests.DispatchHarness harness = await OperationRepairTests.DispatchHarness.CreateAsync(
            Path.Combine(_root, failure),
            start: false,
            registrations: services =>
            {
                if (failure == "app-stops-before-capability-read")
                {
                    // Recovery resolves the capability reader only once it is building the replacement repairs.
                    services.AddSingleton(container =>
                    {
                        stop.Cancel();
                        return new DatasourceCapabilityService(container.GetRequiredService<DatasourceService>());
                    });
                }
            });
        string path = OperationRepairTests.RepairFilePath(Path.Combine(harness.Root, "state"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not-json");
        string alphaLogs = harness.Datasources.GetDatasource("alpha")!.LogPath;

        TaskCompletionSource<bool>? mount = null;
        if (failure == "log-mount-stalled")
        {
            mount = await StalledCacheMountReasonTests.StallAsync(alphaLogs);
        }
        else if (failure == "app-stops-before-recovery")
        {
            await stop.CancelAsync();
        }

        await Record.ExceptionAsync(() => harness.Owner.StartAsync(stop.Token));

        if (mount is not null)
        {
            mount.TrySetResult(true);
            await StalledLogMountBackgroundReadsTests.MountScene.UnansweredReadsEndAsync(alphaLogs).WaitAsync(AnswerWindow);
        }

        await using OperationRepairTests.RepairHarness restarted = await OperationRepairTests.RepairHarness.CreateAsync(
            Path.Combine(harness.Root, "state"),
            start: false,
            registrations: services =>
            {
                services.AddScoped(_ => harness.CreateContext());
                services.AddSingleton(harness.Datasources);
                services.AddSingleton(harness.Capabilities);
            });
        // Recovery waits for setup, so what the start loaded is still pending when the test looks.
        restarted.StateService.SetSetupCompleted(false);
        using IHost host = restarted.CreateHost();
        await host.StartAsync(CancellationToken.None);

        IReadOnlyList<OperationRepair> pending = restarted.Owner.GetPendingRepairs();
        Assert.True(
            pending.Any(repair => repair.CacheClearing is { FullRepair: true }
                && repair.Sources.Any(source => source.Datasource == "alpha")),
            $"After a start that failed while it built the full repairs ({failure}), the next start owes alpha no full"
            + $" cache repair: {pending.Count} pending repairs, so the repair the unreadable file promised is lost.");
    }
}
