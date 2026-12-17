using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.NginxLogRotationServiceTests;

namespace LancacheManager.Tests;

/// <summary>
/// The config page's nginx advisory forwards the request token, so a browser that goes away stops the
/// log mount read and the wait for the writer check instead of holding the request open.
/// </summary>
public sealed class NginxLogRotationServiceCancelTests
{
    [Fact]
    public async Task ACanceledAdvisoryReadStartsNoLogMountReadAsync()
    {
        TestNginxLogRotationService service = CreateService();
        service.OnCommand = _ => new ProcessCommandResult { ExitCode = 3 };
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetNginxReopenAvailabilityAsync(MissingDatasource("cancel-before-read"), canceled.Token));
    }

    // The writer check is held open, so the advisory waits on it. Canceling the request while it waits
    // must end it at once; a wait that ignores the token runs out its own limit and answers anyway.
    [Fact]
    public async Task ACanceledAdvisoryStopsWaitingForTheWriterCheckAsync()
    {
        TestNginxLogRotationService service = CreateService();
        TaskCompletionSource checkStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ProcessCommandResult> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnCommandAsync = (_, _) =>
        {
            checkStarted.TrySetResult();
            return release.Task;
        };
        using CancellationTokenSource request = new();
        try
        {
            Task<NginxReopenAvailability> advisory =
                service.GetNginxReopenAvailabilityAsync(MissingDatasource("cancel-while-waiting"), request.Token);
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await request.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => advisory);
        }
        finally
        {
            release.TrySetResult(new ProcessCommandResult { ExitCode = 3 });
        }
    }

    private static TestNginxLogRotationService CreateService() => new(
        NullLogger<NginxLogRotationService>.Instance,
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "auto"
            })
            .Build(),
        new ProcessManager(NullLogger<ProcessManager>.Instance),
        new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = false },
        TimeProvider.System);

    private static ResolvedDatasource MissingDatasource(string name)
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), $"nginx-cancel-{Guid.NewGuid():N}");
        return CreateDatasource(name, missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));
    }
}
