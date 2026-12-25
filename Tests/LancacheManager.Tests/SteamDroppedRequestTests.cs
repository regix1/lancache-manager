using System.Diagnostics;
using System.Reflection;
using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using SteamKit2;
using SteamKit2.Internal;

namespace LancacheManager.Tests;

/// <summary>
/// Steam can drop one request of a depot scan while the connection stays up. SteamKit2 then ends only that request's
/// own task and queues no callback. The scan must ask again and finish, whichever of its requests was dropped, and a
/// scan that gives up must not store a change number for apps it never read.
/// </summary>
public sealed class SteamDroppedRequestTests
{
    private const string AtOnce = "at once";
    private const string AfterPartOfTheAnswer = "after part of its answer";
    private const string AfterSteamKitsOwnLimit = "after more than SteamKit2's own 10 seconds";

    // A scan whose requests are all answered ends in about 2 seconds; the waits this bounds run for 5 to 10 minutes.
    private static readonly TimeSpan _scanLimit = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(AtOnce, 1)]
    [InlineData(AfterPartOfTheAnswer, 1)]
    [InlineData(AfterSteamKitsOwnLimit, 1)]
    [InlineData(AtOnce, 3)]
    public async Task AScanWhoseRequestSteamDrops_AsksAgainOrKeepsItsChangeNumberAsync(string dropped, int dropsInARow)
    {
        List<EMsg> requests = (await ScanAsync(dropped, firstDrop: 0, drops: 0)).Requests;
        Assert.NotEmpty(requests);

        int scansWithADrop = 0;
        for (int request = 1; request <= requests.Count; request++)
        {
            EMsg type = requests[request - 1];
            // Only an app answer comes in parts.
            if (dropped == AfterPartOfTheAnswer && type != EMsg.ClientPICSProductInfoRequest) continue;

            ScanEnd scan = await ScanAsync(dropped, request, dropsInARow);
            scansWithADrop++;
            string trigger = $"Steam dropped request {request} of the depot scan ({type}) {dropped}, {dropsInARow} time(s) in a row, while the connection stayed up";

            Assert.True(scan.Ended,
                $"{trigger}; the scan stood still for {_scanLimit.TotalSeconds:0} seconds instead of asking again");
            if (dropsInARow == 1)
            {
                Assert.True(scan.ChangedAppRead && scan.ChangeNumberMoved,
                    $"{trigger}; the scan ended without the changed app's new depot (read: {scan.ChangedAppRead}, change number stored: {scan.ChangeNumberMoved})");
            }
            else
            {
                Assert.True(scan.ChangedAppRead || !scan.ChangeNumberMoved,
                    $"{trigger}; the scan never read the changed app and still stored the new change number, so no later scan asks for it");
            }
        }

        Assert.True(scansWithADrop > 0, $"The scan sent no request that Steam can drop {dropped}");
    }

    private static async Task<ScanEnd> ScanAsync(string dropped, int firstDrop, int drops)
    {
        await using SteamKit2AppListRefusalTests.Harness harness = await SteamKit2AppListRefusalTests.Harness.CreateAsync();
        var steam = new DroppingSteam(harness, dropped, firstDrop, drops);
        harness.Client.DebugNetworkListener = steam;
        uint? changeNumberBefore = harness.State.GetState().LastPicsChangeNumber;

        using var stop = new CancellationTokenSource();
        Task scan = harness.Service.RunScheduledTickAsync(stop.Token);
        bool ended = await Task.WhenAny(scan, Task.Delay(_scanLimit, CancellationToken.None)) == scan;
        // Ends a scan that stands still, so the harness is not taken down under it.
        await stop.CancelAsync();
        await Task.WhenAny(scan, Task.Delay(_scanLimit, CancellationToken.None));

        await using AppDbContext db = harness.Database.Factory.CreateDbContext();
        bool changedAppRead = await db.SteamDepotMappings.AnyAsync(row => row.DepotId == 11, CancellationToken.None);
        return new ScanEnd(
            steam.Requests, ended, changedAppRead, harness.State.GetState().LastPicsChangeNumber != changeNumberBefore);
    }

    /// <summary>Calls a method of SteamKit2's own list of open requests.</summary>
    internal static object? InvokeJobs(object jobs, string method, params object?[] args) =>
        jobs.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(jobs, args);

    private sealed record ScanEnd(List<EMsg> Requests, bool Ended, bool ChangedAppRead, bool ChangeNumberMoved);

    /// <summary>Posted for a request that will be dropped; the scan's own wait hands it out once it waits for that request.</summary>
    private sealed class RequestAwaited(JobID request) : CallbackMsg
    {
        public JobID Request { get; } = request;
    }

    /// <summary>Lets the harness's Steam answer every request except the ones the test drops.</summary>
    private sealed class DroppingSteam : IDebugNetworkListener
    {
        private readonly SteamKit2AppListRefusalTests.Harness _harness;
        private readonly string _dropped;
        private readonly int _firstDrop;
        private readonly int _drops;

        public DroppingSteam(SteamKit2AppListRefusalTests.Harness harness, string dropped, int firstDrop, int drops)
        {
            _harness = harness;
            _dropped = dropped;
            _firstDrop = firstDrop;
            _drops = drops;
            var callbacks = (CallbackManager)CacheScanGateHarness.GetField(harness.Service, "_manager")!;
            callbacks.Subscribe<RequestAwaited>(awaited => Drop(awaited.Request));
        }

        public List<EMsg> Requests { get; } = [];

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] bytes)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] bytes)
        {
            if (msgType is EMsg.ClientPICSChangesSinceRequest or EMsg.ClientPICSAccessTokenRequest or EMsg.ClientPICSProductInfoRequest)
            {
                Requests.Add(msgType);
                if (Requests.Count >= _firstDrop && Requests.Count < _firstDrop + _drops)
                {
                    _harness.Client.PostCallback(new RequestAwaited(new PacketClientMsgProtobuf(msgType, bytes).SourceJobID));
                    return;
                }
            }

            _harness.Steam.OnOutgoingNetworkMessage(msgType, bytes);
        }

        private void Drop(JobID request)
        {
            object jobs = CacheScanGateHarness.GetField(_harness.Client, "jobManager")!;
            if (_dropped == AfterPartOfTheAnswer)
            {
                _harness.Steam.Answer(EMsg.ClientPICSProductInfoResponse, request,
                    new CMsgClientPICSProductInfoResponse { response_pending = true });
            }
            else if (_dropped == AfterSteamKitsOwnLimit)
            {
                // Moves the request's start back instead of waiting, then runs SteamKit2's own check for late requests.
                object job = InvokeJobs(jobs, "GetJob", request, false)!;
                object started = CacheScanGateHarness.GetField(job, "jobStart")!;
                FieldInfo ticks = started.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                    .Single(field => field.FieldType == typeof(long));
                ticks.SetValue(started, Stopwatch.GetTimestamp() - 11 * Stopwatch.Frequency);
                CacheScanGateHarness.SetField(job, "jobStart", started);
                InvokeJobs(jobs, "CancelTimedoutJobs");
            }

            // The retry finds a session that has already moved to another Steam server, so it opens no connection.
            long version = (long)CacheScanGateHarness.GetField(_harness.Service, "_sessionVersion")!;
            CacheScanGateHarness.SetField(_harness.Service, "_sessionVersion", version + 1);
            InvokeJobs(jobs, "FailJob", request);
        }
    }
}
