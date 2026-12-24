using System.Collections.Concurrent;
using System.Threading.Channels;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The row of a download stays active for seconds after its last request. With prefill traffic hidden, the rows
/// a prefill run left behind have to stay hidden for those seconds too, although the run is over, while another
/// device behind the same address shows as soon as it downloads.
/// </summary>
public sealed class EndedPrefillLiveSpeedTests
{
    private const string PrefillAddress = "172.22.0.1";
    private const string OtherClient = "10.0.0.9";
    private static readonly DateTime LastRequestUtc = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task AHiddenPrefillStaysOutOfTheActiveDownloadsAfterItsRunEndedAsync()
    {
        var wrong = new List<string>();
        foreach (var rowArrivesAfterTheEnd in new[] { false, true })
        {
            foreach (var sessionGone in new[] { false, true })
            {
                foreach (var reader in new[] { "a page load", "the message sent when the row's measured time ends", "the message another client's download sends" })
                {
                    string order = (rowArrivesAfterTheEnd ? "the last row arrives after the run ended" : "the last row arrives before the run ended")
                        + (sessionGone ? ", the session is gone" : ", the session stays")
                        + $", read by {reader}";
                    foreach (string problem in await ProblemsAsync(rowArrivesAfterTheEnd, sessionGone, reader))
                    {
                        wrong.Add($"{order}: {problem}");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static async Task<List<string>> ProblemsAsync(bool rowArrivesAfterTheEnd, bool sessionGone, string reader)
    {
        var problems = new List<string>();
        var clock = new TestClock(LastRequestUtc);
        DatasourceService datasources = SpeedActivityTests.PrimaryDatasources();
        DaemonSession session = SpeedSnapshotVisibilityTests.WithActiveRun(
            new DaemonSession { Id = "steam-run", Platform = "Steam", PrefillAddresses = [PrefillAddress] },
            [PrefillAddress]);
        SteamDaemonService daemon = SpeedSnapshotVisibilityTests.DaemonWith<SteamDaemonService>(session);
        await using ServiceProvider services = new ServiceCollection().AddSingleton(daemon).BuildServiceProvider();
        RustSpeedTrackerService tracker = SpeedSnapshotVisibilityTests.TrackerWithPrefillRules(
            new DownloadSpeedSnapshot { StreamId = "ended-prefill", TimestampUtc = LastRequestUtc },
            services,
            [CacheScanGateHarness.PrefillRule("", ClientExclusionModes.Hide)],
            clock,
            datasources);
        Guid child = CacheScanGateHarness.StartRun(tracker, datasources);
        GameSpeedInfo otherRow = Row(OtherClient, 300, LastRequestUtc);
        GameSpeedInfo prefillRow = Row(PrefillAddress, 100, LastRequestUtc);

        // While the run goes, the tracker reports and a page reads the list, both without the prefill.
        await ReportAsync(1, rowArrivesAfterTheEnd ? [otherRow] : [otherRow, prefillRow]);
        clock.UtcNow = LastRequestUtc.AddSeconds(0.5);
        AddProblem("while the run went, the list", tracker.GetCurrentSnapshot(), [300]);

        clock.UtcNow = LastRequestUtc.AddSeconds(1);
        DaemonRun run = session.Runs.Values.Single();
        run.TerminalCompletedFlag = 2;
        run.PrefillState = PrefillState.Completed;
        run.CompletedAtUtc = clock.UtcNow.UtcDateTime;
        if (sessionGone)
        {
            ((ConcurrentDictionary<string, DaemonSession>)CacheScanGateHarness.GetField(daemon, "_sessions")!).Clear();
        }

        if (rowArrivesAfterTheEnd)
        {
            clock.UtcNow = LastRequestUtc.AddSeconds(1.5);
            await ReportAsync(2, [otherRow, prefillRow]);
            AddProblem("the message that brought the last row", LastMessage(), [300]);
        }

        clock.UtcNow = LastRequestUtc.AddSeconds(3);
        switch (reader)
        {
            case "a page load":
                AddProblem("the list", tracker.GetCurrentSnapshot(), [300]);
                break;
            case "the message sent when the row's measured time ends":
                await tracker.AgeCurrentSnapshotAsync(CancellationToken.None);
                AddProblem("the list", LastMessage(), [300]);
                break;
            default:
                await ReportAsync(3, [Row(OtherClient, 300, clock.UtcNow.UtcDateTime), prefillRow]);
                AddProblem("the list", LastMessage(), [300]);
                break;
        }

        // Another device behind the prefill's address asks for a depot of its own.
        clock.UtcNow = LastRequestUtc.AddSeconds(5);
        await ReportAsync(4, [otherRow, prefillRow, Row(PrefillAddress, 200, clock.UtcNow.UtcDateTime)]);
        AddProblem("once another device behind the address downloads, the list", tracker.GetCurrentSnapshot(), [200, 300]);
        return problems;

        Task ReportAsync(long revision, List<GameSpeedInfo> rows)
        {
            DateTime nowUtc = clock.UtcNow.UtcDateTime;
            DownloadSpeedSnapshot frame = SpeedActivityTests.LiveFrame(
                "primary", nowUtc, revision, nowUtc.AddSeconds(2), nowUtc.AddSeconds(15));
            frame.GameSpeeds = rows;
            return tracker.AcceptNativeSnapshotAsync(frame, child, CancellationToken.None);
        }

        // The newest snapshot the tracker queued for the open pages, or null when it sent none.
        DownloadSpeedSnapshot? LastMessage()
        {
            var publication = (Channel<DownloadSpeedSnapshot>)CacheScanGateHarness.GetField(tracker, "_publication")!;
            return publication.Reader.TryRead(out DownloadSpeedSnapshot? sent) ? sent : null;
        }

        void AddProblem(string what, DownloadSpeedSnapshot? shown, long[] expectedDepots)
        {
            if (shown is null)
            {
                problems.Add($"{what} was never sent, so this case proves nothing");
                return;
            }

            List<long> depots = shown.GameSpeeds.Select(game => game.DepotId).Order().ToList();
            if (!depots.SequenceEqual(expectedDepots))
            {
                problems.Add($"{what} shows the depots [{string.Join(", ", depots)}] instead of [{string.Join(", ", expectedDepots)}]");
            }
        }
    }

    private static GameSpeedInfo Row(string clientIp, long depotId, DateTime requestUtc)
    {
        GameSpeedInfo row = SpeedActivityTests.LiveFrame(
            "primary", requestUtc, 1, requestUtc.AddSeconds(2), requestUtc.AddSeconds(15)).GameSpeeds[0];
        row.ClientIp = clientIp;
        row.DepotId = depotId;
        row.Sources[0].DepotIds = [depotId];
        return row;
    }
}
