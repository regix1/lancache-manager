using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The cache finishes a request after its client has left and logs it then, so the requests of a canceled
/// prefill are logged after the run ended. The row they belong to began during the run and stays hidden.
/// </summary>
public sealed class CanceledPrefillLiveSpeedTests
{
    private const string PrefillAddress = "172.22.0.1";
    internal static readonly DateTime EndedAtUtc = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ACanceledPrefillStaysHiddenWhenItsRequestIsLoggedAfterTheEndAsync()
    {
        DownloadSpeedSnapshot shown = await ShownAsync(
            PrefillState.Canceled,
            EndedAtUtc.AddSeconds(3),
            [
                Row(100, EndedAtUtc.AddSeconds(-5), EndedAtUtc.AddSeconds(2)),
                // Another device behind the same address, first seen after the run ended.
                Row(200, EndedAtUtc.AddSeconds(2), EndedAtUtc.AddSeconds(2))
            ]);

        Assert.Equal([200L], shown.GameSpeeds.Select(game => game.DepotId));
    }

    [Fact]
    public async Task ADownloadThatGoesOnAfterAHiddenPrefillEndedShowsAsync()
    {
        DownloadSpeedSnapshot shown = await ShownAsync(
            PrefillState.Canceled,
            EndedAtUtc.AddSeconds(41),
            [
                // The latest last request a row of the run can have and still stay hidden.
                Row(100, EndedAtUtc.AddSeconds(-5), EndedAtUtc.AddSeconds(30)),
                // Another device behind the same address, already downloading before the run ended.
                Row(300, EndedAtUtc.AddSeconds(-60), EndedAtUtc.AddSeconds(40))
            ]);

        Assert.Equal([300L], shown.GameSpeeds.Select(game => game.DepotId));
    }

    /// <summary>What the pages show at the given time, beside a hidden prefill that ended as given.</summary>
    internal static async Task<DownloadSpeedSnapshot> ShownAsync(PrefillState ending, DateTime nowUtc, List<GameSpeedInfo> rows)
    {
        DaemonSession session = SpeedSnapshotVisibilityTests.WithActiveRun(
            new DaemonSession { Id = "steam-ended", Platform = "Steam" }, [PrefillAddress]);
        DaemonRun run = session.Runs.Values.Single();
        run.CompletedAtUtc = EndedAtUtc;
        run.PrefillState = ending;
        run.TerminalCompletedFlag = 2;
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton(SpeedSnapshotVisibilityTests.DaemonWith<SteamDaemonService>(session))
            .BuildServiceProvider();
        RustSpeedTrackerService tracker = SpeedSnapshotVisibilityTests.TrackerWithPrefillRules(
            new DownloadSpeedSnapshot { StreamId = "ended-prefill", IsAvailable = true, GameSpeeds = rows },
            services,
            [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)],
            new TestClock(nowUtc));

        return tracker.GetCurrentSnapshot();
    }

    internal static GameSpeedInfo Row(long depotId, DateTime firstSeenUtc, DateTime lastSeenUtc) => new()
    {
        ClientIp = PrefillAddress,
        Service = "steam",
        DepotId = depotId,
        BytesPerSecond = 100,
        FirstSeenUtc = firstSeenUtc,
        LastSeenUtc = lastSeenUtc
    };
}
