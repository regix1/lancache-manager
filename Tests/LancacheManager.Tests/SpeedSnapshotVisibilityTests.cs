using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Locks the shared client-visible speed snapshot semantics: hidden clients are absent from
/// BOTH transports (the SignalR broadcast and the REST endpoint use the same builder), totals
/// are recomputed from the retained entries, and the raw tracker snapshot is never mutated.
/// </summary>
public sealed class SpeedSnapshotVisibilityTests
{
    private static readonly List<string> HiddenClients = ["10.0.0.9"];

    private static DownloadSpeedSnapshot BuildRawSnapshot() => new()
    {
        TimestampUtc = new DateTime(2026, 7, 22, 12, 0, 0, DateTimeKind.Utc),
        StreamId = "visibility-stream",
        Revision = 9,
        IsAvailable = true,
        WindowSeconds = 4,
        // Raw totals are deliberately wrong so a test failure proves recomputation.
        TotalBytesPerSecond = 999_999,
        EntriesInWindow = 999,
        ClientSpeeds =
        [
            new ClientSpeedInfo { ClientIp = "10.0.0.1", BytesPerSecond = 100 },
            new ClientSpeedInfo { ClientIp = "10.0.0.9", BytesPerSecond = 50 }
        ],
        GameSpeeds =
        [
            new GameSpeedInfo { ClientIp = "10.0.0.1", Service = "steam", RequestCount = 3, BytesPerSecond = 100 },
            new GameSpeedInfo { ClientIp = "10.0.0.9", Service = "steam", RequestCount = 5 },
            new GameSpeedInfo { ClientIp = "", Service = "wsus", RequestCount = 2 },
            new GameSpeedInfo { ClientIp = "10.0.0.1", Service = "epic", RequestCount = 4, IsEvicted = true }
        ]
    };

    [Fact]
    public void HiddenClientsAreRemovedAndTotalsRecomputed()
    {
        var visible = RustSpeedTrackerService.BuildClientVisibleSnapshot(
            BuildRawSnapshot(), HiddenClients, EvictedDataMode.Show.ToWireString(), []);

        Assert.DoesNotContain(visible.ClientSpeeds, c => c.ClientIp == "10.0.0.9");
        Assert.DoesNotContain(visible.GameSpeeds, g => g.ClientIp == "10.0.0.9");

        // Totals reflect only the retained entries, never the raw tracker totals.
        Assert.Equal(100, visible.TotalBytesPerSecond);
        Assert.Equal(3 + 2 + 4, visible.EntriesInWindow);
    }

    [Fact]
    public void GameEntriesWithoutClientIpAreRetained()
    {
        var visible = RustSpeedTrackerService.BuildClientVisibleSnapshot(
            BuildRawSnapshot(), HiddenClients, EvictedDataMode.Show.ToWireString(), []);

        Assert.Contains(visible.GameSpeeds, g => g.Service == "wsus" && g.ClientIp == "");
    }

    [Theory]
    [InlineData(EvictedDataMode.Hide)]
    [InlineData(EvictedDataMode.Remove)]
    public void EvictedEntriesAreExcludedInHideAndRemoveModes(EvictedDataMode mode)
    {
        var visible = RustSpeedTrackerService.BuildClientVisibleSnapshot(
            BuildRawSnapshot(), HiddenClients, mode.ToWireString(), []);

        Assert.DoesNotContain(visible.GameSpeeds, g => g.IsEvicted);
        Assert.DoesNotContain(visible.GameSpeeds, g => g.Service == "epic");
        Assert.Equal(3 + 2, visible.EntriesInWindow);
    }

    [Fact]
    public void ShowCleanClearsTheEvictedFlagWithoutMutatingTheRawSnapshot()
    {
        var raw = BuildRawSnapshot();

        var visible = RustSpeedTrackerService.BuildClientVisibleSnapshot(
            raw, HiddenClients, EvictedDataMode.ShowClean.ToWireString(), []);

        Assert.All(visible.GameSpeeds, g => Assert.False(g.IsEvicted));
        Assert.True(raw.GameSpeeds.Single(g => g.Service == "epic").IsEvicted,
            "the raw tracker snapshot must never be mutated by a display rewrite");
    }

    [Fact]
    public void RawSnapshotListsAndTotalsAreUntouched()
    {
        var raw = BuildRawSnapshot();

        RustSpeedTrackerService.BuildClientVisibleSnapshot(
            raw, HiddenClients, EvictedDataMode.Hide.ToWireString(), []);

        Assert.Equal(2, raw.ClientSpeeds.Count);
        Assert.Equal(4, raw.GameSpeeds.Count);
        Assert.Equal(999_999, raw.TotalBytesPerSecond);
        Assert.Equal(999, raw.EntriesInWindow);
    }

    [Fact]
    public void RestAndPublishedProjectionUseTheSameSnapshot()
    {
        var raw = BuildRawSnapshot();
        var tracker = CacheScanGateHarness.TrackerWith(raw, HiddenClients);
        var rest = tracker.GetCurrentSnapshot();
        var published = RustSpeedTrackerService.BuildClientVisibleSnapshot(
            raw, HiddenClients, EvictedDataMode.Show.ToWireString(), []);

        Assert.Equal(published.StreamId, rest.StreamId);
        Assert.Equal(published.Revision, rest.Revision);
        Assert.Equal(published.IsAvailable, rest.IsAvailable);
        Assert.Equal(published.TotalBytesPerSecond, rest.TotalBytesPerSecond);
        Assert.Equal(
            published.GameSpeeds.Select(game => (game.Service, game.ClientIp, game.RequestCount)),
            rest.GameSpeeds.Select(game => (game.Service, game.ClientIp, game.RequestCount)));
        Assert.DoesNotContain(rest.GameSpeeds, game => game.ClientIp == "10.0.0.9");
    }

    [Fact]
    public void LiveSpeedsLeaveOutAPrefillSessionOnlyWhenAHidePrefillRuleMatchesItsPlatformAndAddress()
    {
        var raw = new DownloadSpeedSnapshot
        {
            StreamId = "prefill-rules",
            IsAvailable = true,
            GameSpeeds =
            [
                new GameSpeedInfo { ClientIp = "172.17.0.2", Service = "steam", BytesPerSecond = 100 },
                new GameSpeedInfo { ClientIp = "172.17.0.3", Service = "steam", BytesPerSecond = 40 },
                new GameSpeedInfo { ClientIp = "172.17.0.4", Service = "epicgames", BytesPerSecond = 20 }
            ]
        };
        var services = new ServiceCollection()
            .AddSingleton(DaemonWith<SteamDaemonService>(
                WithActiveRun(new DaemonSession { Id = "steam-a", Platform = "Steam", PrefillAddresses = ["172.17.0.2"] }, ["172.17.0.2"]),
                WithActiveRun(new DaemonSession { Id = "steam-b", Platform = "Steam", PrefillAddresses = ["172.17.0.3"] }, ["172.17.0.3"])))
            .AddSingleton(DaemonWith<EpicPrefillDaemonService>(
                WithActiveRun(new DaemonSession { Id = "epic-a", Platform = "Epic", PrefillAddresses = ["172.17.0.4"] }, ["172.17.0.4"])))
            .BuildServiceProvider();
        var tracker = TrackerWithPrefillRules(raw, services,
        [
            new() { Ip = "172.17.0.2", Mode = ClientExclusionModes.Hide, Traffic = ClientExclusionTraffic.Prefill },
            new() { Ip = "", Mode = ClientExclusionModes.Hide, Traffic = ClientExclusionTraffic.Prefill, Services = [PrefillPlatform.Epic] }
        ]);

        var visible = tracker.GetCurrentSnapshot();

        Assert.Equal(["172.17.0.3"], visible.GameSpeeds.Select(game => game.ClientIp));
    }

    // Host mode: an idle Xbox persistent container and a Steam run both log under the LANCACHE_IP alias.
    // Bridge mode: the idle container's gateway is also one of the running container's addresses.
    // Either way only the running service's traffic is prefill traffic.
    [Theory]
    [InlineData("172.16.2.104", new[] { "172.16.2.104" })]
    [InlineData("172.18.0.1", new[] { "172.18.0.5", "172.18.0.1" })]
    public void LiveSpeedsHidePrefillTrafficOnlyFromRunsThatAreGoing(string idleAddress, string[] runAddresses)
    {
        var raw = new DownloadSpeedSnapshot
        {
            StreamId = "prefill-runs",
            IsAvailable = true,
            GameSpeeds =
            [
                .. runAddresses.Select(address => new GameSpeedInfo { ClientIp = address, Service = "steam", BytesPerSecond = 100 }),
                new GameSpeedInfo { ClientIp = idleAddress, Service = "xboxlive", BytesPerSecond = 30 }
            ]
        };
        var services = new ServiceCollection()
            .AddSingleton(DaemonWith<SteamDaemonService>(
                WithActiveRun(new DaemonSession { Id = "steam-run", Platform = "Steam", PrefillAddresses = runAddresses }, runAddresses)))
            .AddSingleton(DaemonWith<XboxPrefillDaemonService>(
                new DaemonSession { Id = "xbox-persistent", Platform = "Xbox", PrefillAddresses = [idleAddress] }))
            .BuildServiceProvider();
        var tracker = TrackerWithPrefillRules(raw, services,
            [new() { Ip = "", Mode = ClientExclusionModes.Hide, Traffic = ClientExclusionTraffic.Prefill }]);

        var visible = tracker.GetCurrentSnapshot();

        var game = Assert.Single(visible.GameSpeeds);
        Assert.Equal(("xboxlive", idleAddress), (game.Service, game.ClientIp));
    }

    // A daemon that probes its address starts the run with none; the address the cache logged for the
    // tagged request is hidden from the moment it is recorded, for that run's service only.
    // Bridge mode with the cache on another network logs the gateway; host mode logs the LANCACHE_IP alias.
    [Theory]
    [InlineData("172.22.0.1")]
    [InlineData("172.16.2.104")]
    public void LiveSpeedsHideAMeasuredRunFromTheMomentItsAddressIsRecorded(string measuredAddress)
    {
        var raw = new DownloadSpeedSnapshot
        {
            StreamId = "prefill-measured",
            IsAvailable = true,
            GameSpeeds =
            [
                new GameSpeedInfo { ClientIp = measuredAddress, Service = "steam", BytesPerSecond = 100 },
                new GameSpeedInfo { ClientIp = measuredAddress, Service = "epicgames", BytesPerSecond = 20 }
            ]
        };
        var session = WithActiveRun(new DaemonSession { Id = "steam-probing", Platform = "Steam" }, []);
        var services = new ServiceCollection()
            .AddSingleton(DaemonWith<SteamDaemonService>(session))
            .BuildServiceProvider();
        var tracker = TrackerWithPrefillRules(raw, services,
            [new() { Ip = "", Mode = ClientExclusionModes.Hide, Traffic = ClientExclusionTraffic.Prefill }]);

        Assert.Equal(["steam", "epicgames"], tracker.GetCurrentSnapshot().GameSpeeds.Select(game => game.Service));

        PrefillDaemonServiceBase.ApplyMeasuredAddresses(services,
            new Dictionary<Guid, string> { [session.Runs.Keys.Single()] = measuredAddress });

        Assert.Equal(["epicgames"], tracker.GetCurrentSnapshot().GameSpeeds.Select(game => game.Service));
    }

    private static RustSpeedTrackerService TrackerWithPrefillRules(
        DownloadSpeedSnapshot raw, IServiceProvider services, List<ClientExclusionRule> hiddenPrefillRules)
    {
        var tracker = CacheScanGateHarness.TrackerWith(raw, []);
        CacheScanGateHarness.SetField(tracker, "_services", services);
        CacheScanGateHarness.SetField(tracker, "_stateService", CacheScanGateHarness.CreateProxy<IStateService>(
            (method, _) => method.Name switch
            {
                nameof(IStateService.GetHiddenClientIps) => new List<string>(),
                "GetEvictedDataMode" => EvictedDataMode.Show.ToWireString(),
                nameof(IStateService.GetHiddenPrefillRules) => hiddenPrefillRules,
                _ => throw new NotSupportedException(method.Name)
            }));
        return tracker;
    }

    private static DaemonSession WithActiveRun(DaemonSession session, IReadOnlyList<string> runAddresses)
    {
        var runId = Guid.NewGuid();
        session.Runs[runId] = new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = session.Id,
            DaemonInstanceId = "instance",
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot { OperationId = runId.ToString(), DaemonInstanceId = "instance" },
            PrefillAddresses = runAddresses
        };
        return session;
    }

    private static T DaemonWith<T>(params DaemonSession[] sessions) where T : PrefillDaemonServiceBase
    {
        var daemon = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        CacheScanGateHarness.SetField(daemon, "_sessions",
            new ConcurrentDictionary<string, DaemonSession>(sessions.Select(session => KeyValuePair.Create(session.Id, session))));
        CacheScanGateHarness.SetField(daemon, "_terminationSync", new object());
        CacheScanGateHarness.SetField(daemon, "_terminations", new Dictionary<string, SessionTermination>());
        return daemon;
    }
}
