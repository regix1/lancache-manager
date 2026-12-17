using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled run stopped by the person's Cancel, by the runtime limit or as stalled, while the database refuses
/// the save of its cancel record, still tells the daemon to stop. Otherwise the run is reported failed while the
/// daemon keeps downloading.
/// </summary>
public sealed class ScheduledPrefillCancelRecordFailureTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("cancel")]
    [InlineData("runtime-limit")]
    [InlineData("stall")]
    public async Task AStopWhoseCancelRecordCannotBeSavedStillReachesTheDaemonAsync(string trigger)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(persistent: true);
        ScriptedRunClient client = PrefillRunTests.Script(fixture);
        var cancelSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.AfterCancel = _ =>
        {
            cancelSent.TrySetResult();
            return Task.CompletedTask;
        };
        Guid scheduleId = Guid.NewGuid();
        DaemonRun daemonRun = await fixture.StartAsync("10", scheduleId);

        var refusal = new CancelRecordRefused();
        PrefillRunTests.SetField(fixture.Daemon, "_sessionService", new PrefillSessionService(
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(fixture.Options).AddInterceptors(refusal).Options),
            NullLogger<PrefillSessionService>.Instance));

        ScheduledPrefillConfigDto defaults = ScheduledPrefillConfigFactory.CreateDefault();
        var config = new ScheduledPrefillConfigDto
        {
            Version = defaults.Version,
            MaxServiceRuntime = trigger == "runtime-limit" ? TimeSpan.FromTicks(1) : defaults.MaxServiceRuntime,
            StallTimeout = defaults.StallTimeout,
            Steam = defaults.Steam,
            Epic = defaults.Epic,
            Xbox = defaults.Xbox,
            BattleNet = defaults.BattleNet,
            Riot = defaults.Riot,
            PersistenceMode = defaults.PersistenceMode
        };
        if (trigger == "stall")
        {
            daemonRun.LastProgressTicksUtc = (DateTime.UtcNow - defaults.StallTimeout - defaults.StallTimeout).Ticks;
        }

        using var personCancel = new CancellationTokenSource();
        if (trigger == "cancel")
        {
            await personCancel.CancelAsync();
        }

        ScheduledPrefillServiceRun serviceRun = ScheduledPrefillRecoveryTests.MakeRun("10", scheduleId) with
        {
            OperationId = daemonRun.PrefillRunId,
            OperationIdString = daemonRun.PrefillRunId.ToString(),
            Token = personCancel.Token
        };
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using ScheduledPrefillService scheduler = ScheduledPrefillRecoveryTests.CreateScheduler(services);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();

        var watch = (Task<ScheduledPrefillServiceRunResult>)typeof(ScheduledPrefillService)
            .GetMethod("WatchRunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(scheduler, [fixture.Daemon, fixture.Session, daemonRun, serviceRun, notifications, config])!;
        await Task.WhenAny(watch, cancelSent.Task).WaitAsync(Bound);

        Assert.True(refusal.Refused, $"{trigger}: the cancel record save was never refused, so this case proves nothing");
        Assert.True(
            cancelSent.Task.IsCompleted,
            $"{trigger}: the database refused the cancel record and the daemon was never told to stop, so the "
            + "schedule reports the run failed while the daemon keeps downloading");

        await fixture.RefreshAsync();
        await Record.ExceptionAsync(() => watch.WaitAsync(Bound));
    }

    /// <summary>
    /// Refuses the first save that marks a prefill run as canceled, as a dropped database connection does, and lets
    /// every other save through.
    /// </summary>
    private sealed class CancelRecordRefused : SaveChangesInterceptor
    {
        private int _refused;

        public bool Refused => Volatile.Read(ref _refused) == 1;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData saving,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (saving.Context is { } context
                && context.ChangeTracker.Entries<PrefillRun>().Any(entry =>
                    entry.Entity.CancelRequested && entry.Property(run => run.CancelRequested).IsModified)
                && Interlocked.Exchange(ref _refused, 1) == 0)
            {
                throw new DbUpdateException("simulated lost database connection");
            }

            return base.SavingChangesAsync(saving, result, cancellationToken);
        }
    }
}
