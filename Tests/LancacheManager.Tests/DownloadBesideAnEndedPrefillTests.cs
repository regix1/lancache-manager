using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A person's download can share its address and service with a hidden prefill, for example on the cache's own
/// machine. A download that began before the prefill ended and still goes on a minute later is not the prefill's:
/// it shows in the active downloads and counts in the live speed.
/// </summary>
public sealed class DownloadBesideAnEndedPrefillTests
{
    private const string SharedAddress = "172.22.0.1";
    private const long OwnDepot = 200;
    private static readonly DateTime EndedAtUtc = new(2026, 12, 1, 12, 20, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ADownloadThatOutlivesAHiddenPrefillShowsAfterItsEndAsync()
    {
        var wrong = new List<string>();
        foreach ((string began, TimeSpan beforeTheEnd) in new[]
                 {
                     ("before the prefill started", TimeSpan.FromMinutes(20)),
                     ("while the prefill ran", TimeSpan.FromMinutes(1))
                 })
        {
            foreach (PrefillState ending in new[] { PrefillState.Completed, PrefillState.Canceled })
            {
                foreach (TimeSpan afterTheEnd in new[] { TimeSpan.FromMinutes(1), TimeSpan.FromHours(1) })
                {
                    DownloadSpeedSnapshot shown = await ShownAsync(ending, beforeTheEnd, afterTheEnd);
                    if (!shown.GameSpeeds.Select(game => game.DepotId).SequenceEqual([OwnDepot]) || shown.TotalBytesPerSecond != 100)
                    {
                        wrong.Add($"a person's download that began {began} and still goes on {afterTheEnd.TotalMinutes:0} minute(s) "
                            + $"after the prefill ended as {ending}: {shown.GameSpeeds.Count} active downloads and "
                            + $"{shown.TotalBytesPerSecond:0} bytes per second instead of 1 and 100");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>What the pages show while the download still sends requests.</summary>
    private static async Task<DownloadSpeedSnapshot> ShownAsync(
        PrefillState ending, TimeSpan beforeTheEnd, TimeSpan afterTheEnd)
    {
        DaemonSession session = SpeedSnapshotVisibilityTests.WithActiveRun(
            new DaemonSession { Id = "steam-ended", Platform = "Steam" }, [SharedAddress]);
        DaemonRun run = session.Runs.Values.Single();
        run.CompletedAtUtc = EndedAtUtc;
        run.PrefillState = ending;
        run.TerminalCompletedFlag = 2;
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton(SpeedSnapshotVisibilityTests.DaemonWith<SteamDaemonService>(session))
            .BuildServiceProvider();
        DateTime lastRequestUtc = EndedAtUtc + afterTheEnd;
        RustSpeedTrackerService tracker = SpeedSnapshotVisibilityTests.TrackerWithPrefillRules(
            new DownloadSpeedSnapshot
            {
                StreamId = "beside-ended-prefill",
                IsAvailable = true,
                GameSpeeds =
                [
                    new GameSpeedInfo
                    {
                        ClientIp = SharedAddress,
                        Service = "steam",
                        DepotId = OwnDepot,
                        BytesPerSecond = 100,
                        FirstSeenUtc = EndedAtUtc - beforeTheEnd,
                        LastSeenUtc = lastRequestUtc
                    }
                ]
            },
            services,
            [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)],
            new TestClock(lastRequestUtc.AddSeconds(1)));

        return tracker.GetCurrentSnapshot();
    }
}
