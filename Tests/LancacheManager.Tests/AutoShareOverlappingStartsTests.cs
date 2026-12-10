using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

// Auto shares read the process-wide count of Starts in progress, so a class that holds a Start open would change
// another class's exact shares.
[CollectionDefinition(nameof(AutoShareCollection), DisableParallelization = true)]
public sealed class AutoShareCollection { }

/// <summary>
/// Two Auto prefills started together on a daemon image that cannot change a run's request count after it
/// starts keep the share they started with. Whichever order the two Starts work out their shares in, the one that
/// works it out second must count the first, so the two runs do not both take the whole request budget.
/// </summary>
[Collection(nameof(AutoShareCollection))]
public sealed class AutoShareOverlappingStartsTests
{
    [Fact]
    public async Task TwoAutoStartsNeverBothTakeTheWholeBudgetAsync()
    {
        var wrong = new List<string>();
        foreach (var overlapping in new[] { false, true })
        {
            await using var fixture = await RunFixture.CreateAsync();
            fixture.Client.MaxConcurrentRequests = 128;
            fixture.Session.Capabilities = fixture.Client.Advertised();
            var daemons = new HeldDaemonLookup(fixture.Daemon) { Hold = overlapping };
            PrefillRunTests.SetField(fixture.Daemon, "_services", daemons);

            // The first Start works out its share and, when overlapping, is held partway through counting the runs.
            var first = Task.Run(() => fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent"));
            if (overlapping)
                await daemons.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
            else
                await first.WaitAsync(TimeSpan.FromSeconds(30));
            var second = await fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["20"], notificationMode: "silent")
                .WaitAsync(TimeSpan.FromSeconds(30));
            daemons.Release.Set();
            var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(30));

            var shares = new[] { firstResult.RunId!.Value, second.RunId!.Value }
                .Select(runId => Assert.IsType<DaemonRun>(fixture.Daemon.GetRun(fixture.Session.Id, runId)).Options.MaxConcurrency)
                .ToList();
            var budget = AutoRequestTuner.StartingTotal;
            if (shares.Min() > budget / 2)
                wrong.Add($"{(overlapping ? "shares worked out together" : "one Start after the other")}: "
                    + $"the two runs took {shares[0]} and {shares[1]} requests of a budget of {budget}");
        }
        Assert.Empty(wrong);
    }

    /// <summary>
    /// The service provider the daemon finds every prefill daemon through. When <see cref="Hold"/> is set, the first
    /// lookup of the Epic daemon waits until the test releases it. By then the Steam daemon's runs are counted and the
    /// Starts in progress are not yet read.
    /// </summary>
    internal sealed class HeldDaemonLookup(SteamDaemonService steam) : IServiceProvider
    {
        private int _lookups;

        public bool Hold { get; init; }
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(SteamDaemonService)) return steam;
            if (serviceType == typeof(EpicPrefillDaemonService) && Hold && Interlocked.Increment(ref _lookups) == 1)
            {
                Held.TrySetResult();
                Release.Wait(TimeSpan.FromSeconds(30));
            }
            return null;
        }
    }
}
