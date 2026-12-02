using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A cache file scan whose start is refused because every datasource is disabled never ran. The schedule
/// reports that run's end with the refusal's reason key, on a Run Now and on a scheduled or startup run, so
/// no run that scanned nothing reads as a finished scan.
/// </summary>
// The registry wires the schedule's run-completed hook and the process-wide schedule gate is reset
// here, so this class shares the collection of the other tests that touch those.
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class RefusedCacheScanRunEndTests
{
    private const string NoActiveDatasources = "management.datasources.noActiveDatasources";

    [Theory]
    [InlineData(RunTrigger.Manual)]
    [InlineData(RunTrigger.Scheduled)]
    [InlineData(RunTrigger.Startup)]
    public async Task AScanRefusedForNoEnabledDatasourceEndsWithTheRefusalAsync(RunTrigger trigger)
    {
        await using var setup = await RefusedCacheScanLoopRunEndTests.RefusedScanSetup.CreateAsync();
        var schedule = setup.Schedule;
        (string? Error, RunWarning? Reason)? ended = null;
        var scheduleHook = schedule.RunCompleted;
        schedule.RunCompleted = (notice, serviceKey, error, reason, canceled, kept) =>
        {
            ended = (error, reason);
            scheduleHook?.Invoke(notice, serviceKey, error, reason, canceled, kept);
        };

        await schedule.RunAsync(new RunNotice(NotificationMode.All, trigger));

        Assert.True(
            ended is { Reason.StageKey: NoActiveDatasources },
            $"a {trigger} cache file scan refused because every datasource is disabled "
            + (ended is { } end
                ? $"ended with error {end.Error ?? "none"} and reason {end.Reason?.StageKey ?? "none"}, so it reads as a finished scan"
                : "reported no end at all")
            + $", where its end names {NoActiveDatasources}");
    }
}
