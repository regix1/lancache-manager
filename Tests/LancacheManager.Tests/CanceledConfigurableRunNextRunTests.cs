using LancacheManager.Infrastructure.Services.Base;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled run of a runtime-configurable schedule (the Xbox catalog mapping, the Steam and Epic mappings, the
/// scheduled prefill) that a person cancels ends by throwing the cancel. Its run-END broadcast is what the Schedules
/// page reads the next run from, so it must carry the next run ahead, not the time that just passed, or the row
/// reads "Soon" for a whole interval.
/// </summary>
public sealed class CanceledConfigurableRunNextRunTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task AScheduledRunCanceledByAPersonEndsWithItsNextRunAheadAsync()
    {
        using var service = new ConfigurableScheduledServiceManualRunTests.GatedConfigurableProbeService(Interval)
        {
            CancelFirstRun = true
        };
        var runEnd = new TaskCompletionSource<(DateTime? NextRun, DateTime EndedAt)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sawRunStart = false;
        void OnStateChanged(string _)
        {
            if (service.IsCurrentlyExecuting)
            {
                sawRunStart = true;
            }
            else if (sawRunStart)
            {
                runEnd.TrySetResult((service.NextRunUtc, DateTime.UtcNow));
            }
        }

        ConfigurableScheduledService.ServiceExecutionStateChanged += OnStateChanged;
        (DateTime? NextRun, DateTime EndedAt) end;
        try
        {
            await service.StartAsync(CancellationToken.None);
            try
            {
                end = await runEnd.Task.WaitAsync(Timeout);
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            ConfigurableScheduledService.ServiceExecutionStateChanged -= OnStateChanged;
        }

        Assert.Equal(1, service.RunCount);
        // The next run is one interval after the run, so it lies well past the end; the time the run was due for
        // lies at or around it, a few milliseconds either way of the end.
        Assert.True(
            end.NextRun is { } nextRun && nextRun - end.EndedAt > Interval / 2,
            "a scheduled run canceled by a person ended with its next run at "
            + (end.NextRun is { } shown ? shown.ToString("O") : "none")
            + $", the time it was due for, not about one interval after the end at {end.EndedAt:O}, so the "
            + "Schedules row reads Soon until the next interval");
    }
}
