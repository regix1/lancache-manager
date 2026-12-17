using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A startup run whose work throws a cancel that nobody asked for (neither the app stopping nor the run's own
/// cancel) did not finish its work. Its end must read as failed, and the schedule's loop must keep running: a
/// background service whose loop ends on a stray cancel stops the whole app under the host's default
/// <c>BackgroundServiceExceptionBehavior.StopHost</c>.
/// </summary>
// The startup run asks the process-wide schedule gate and download answer, which the tests in this collection set.
[Collection(nameof(DownloadsEndedEventCollection))]
public sealed class StrayStartupCancelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task AStartupRunEndedByAStrayCancelEndsFailedAndTheLoopRunsOnAsync()
    {
        using var service = new StrayCancelStartupService();
        var ended = new TaskCompletionSource<(string? Error, bool Canceled)>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RunCompleted = (notice, _, error, _, canceled, _) =>
        {
            if (notice.Trigger == RunTrigger.Startup)
                ended.TrySetResult((error, canceled));
        };

        await service.StartAsync(CancellationToken.None);
        try
        {
            var end = await ended.Task.WaitAsync(Timeout);
            // A Run Now after the startup run is taken only by a loop that is still running.
            await service.TryTriggerImmediateRunAsync(new RunNotice(NotificationMode.Silent, RunTrigger.Manual));
            await Task.WhenAny(service.ExecuteTask!, service.WorkRan).WaitAsync(Timeout);

            var broken = new List<string>();
            if (end.Error is null || end.Canceled)
                broken.Add("the startup run whose work threw a stray cancel did not end as failed: it ended as a run that completed its work or as a canceled run");
            if (service.ExecuteTask!.IsCompleted)
                broken.Add($"the schedule's loop ended ({service.ExecuteTask.Status}) after the stray cancel, which stops the app under StopHost");
            Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    // Runs on startup; its startup work throws a cancel tied to no token. Its scheduled work records that it ran.
    private sealed class StrayCancelStartupService : ScheduledBackgroundService
    {
        private readonly TaskCompletionSource _workRan = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StrayCancelStartupService()
            : base(NullLogger<StrayCancelStartupService>.Instance, new ConfigurationBuilder().Build())
        {
        }

        public Task WorkRan => _workRan.Task;

        protected override string ServiceName => "StrayCancelStartup";
        protected override TimeSpan Interval => TimeSpan.FromHours(1);
        protected override TimeSpan StartupDelay => TimeSpan.Zero;
        public override bool DefaultRunOnStartup => true;

        protected override Task OnStartupAsync(CancellationToken cancellationToken)
            => throw new TaskCanceledException();

        protected override Task ExecuteWorkAsync(CancellationToken cancellationToken)
        {
            _workRan.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
