using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The live log monitor lists each datasource's log files at its start and on every run of its schedule. On a
/// stalled log mount each run must end, so the monitor does not show running for as long as the mount stays
/// stalled.
/// </summary>
public sealed class StalledLogMountLiveMonitorTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private static readonly (string What, Func<MonitorRuns, Task> Run)[] Runs =
    [
        ("the monitor's start", monitor => monitor.RunStartupAsync()),
        ("a run of the monitor's schedule", monitor => monitor.RunAsync())
    ];

    [Fact]
    public async Task EveryMonitorRunOnAStalledLogMountEndsAsync()
    {
        var problems = new List<string>();
        foreach (var (what, send) in Runs)
        {
            using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
            fixture.State.SetSetupCompleted(true);
            var monitor = new MonitorRuns(fixture);
            using var mountAnswers = new ManualResetEventSlim();
            var stalledListing = StalledLogMountRouteTests.HoldRefreshLock(
                fixture.Datasources.GetDatasource("alpha")!,
                mountAnswers);
            var run = Task.Run(() => send(monitor));
            try
            {
                if (await Task.WhenAny(run, Task.Delay(AnswerWindow)) != run)
                {
                    problems.Add($"{what} was still waiting on the stalled log mount 15 s after it began, so the monitor"
                        + " shows running for as long as the mount stays stalled");
                }
            }
            finally
            {
                mountAnswers.Set();
                stalledListing.Join();
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>Runs the monitor's start and one tick of its schedule, the way the host does.</summary>
    internal sealed class MonitorRuns(
        LogsControllerRustFileOperationsTests.ControllerFixture fixture,
        StateService state,
        ILogger<LiveLogMonitorService> logger)
        : LiveLogMonitorService(
            logger,
            new ConfigurationBuilder().Build(),
            fixture.Processor,
            state,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            (ISignalRNotificationService)(object)fixture.Notifications)
    {
        public MonitorRuns(LogsControllerRustFileOperationsTests.ControllerFixture fixture)
            : this(fixture, fixture.State, NullLogger<LiveLogMonitorService>.Instance)
        {
        }
        public Task RunAsync() => ExecuteWorkAsync(CancellationToken.None);

        public Task RunStartupAsync() => OnStartupAsync(CancellationToken.None);
    }
}
