using System.Collections;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using SteamKit2;

namespace LancacheManager.Tests;

/// <summary>What the operation cards say when Steam drops a request while the connection stays up.</summary>
public sealed class SteamDroppedRequestCardTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ACrawlWhoseRequestSteamKeepsDropping_EndsWithTheConnectionReasonAsync()
    {
        await using SteamKit2AppListRefusalTests.Harness harness = await SteamKit2AppListRefusalTests.Harness.CreateAsync();
        // Nobody answers, so every request waits until it is dropped below.
        harness.Client.DebugNetworkListener = null;
        ISignalRNotificationService sent = DispatchProxy.Create<ISignalRNotificationService, DepotImportTests.RecordingNotifications>();
        CacheScanGateHarness.SetField(harness.Service, "_notifications", sent);
        object jobs = CacheScanGateHarness.GetField(harness.Client, "jobManager")!;
        IDictionary waiting = (IDictionary)CacheScanGateHarness.GetField(jobs, "asyncJobs")!;
        MethodInfo failJob = jobs.GetType().GetMethod("FailJob", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        using var stop = new CancellationTokenSource();
        Assert.True(harness.Service.TryStartRebuild(incrementalOnly: true, cancellationToken: stop.Token));
        Task crawl = (Task)CacheScanGateHarness.GetField(harness.Service, "_currentBuildTask")!;
        DateTime deadline = DateTime.UtcNow + _limit;
        while (!crawl.IsCompleted && DateTime.UtcNow < deadline)
        {
            foreach (AsyncJob job in waiting.Values.Cast<AsyncJob>().ToList())
            {
                // The retry finds a session that has already moved to another Steam server, so it opens no connection.
                long version = (long)CacheScanGateHarness.GetField(harness.Service, "_sessionVersion")!;
                CacheScanGateHarness.SetField(harness.Service, "_sessionVersion", version + 1);
                failJob.Invoke(jobs, [job.JobID]);
            }

            await Task.Delay(10, CancellationToken.None);
        }

        bool ended = crawl.IsCompleted;
        await stop.CancelAsync();
        // TryStartRebuild's task takes no other token; WaitAsync bounds the wait.
        await crawl.WaitAsync(_limit, CancellationToken.None);

        Assert.True(ended, $"Steam dropped every request of the crawl, yet the crawl still ran after {_limit.TotalSeconds:0} seconds");
        string card = Assert.Single(((DepotImportTests.RecordingNotifications)(object)sent).Snapshots,
            snapshot => snapshot.Event == SignalREvents.DepotMappingComplete).Content.GetRawText();
        Assert.Contains("errors.steam.connectionFailed", card, StringComparison.Ordinal);
        Assert.DoesNotContain("Steam dropped the PICS request", card, StringComparison.Ordinal);
    }

    /// <summary>
    /// A status check can run beside a depot import. When Steam drops its request, only a crawl's card may say
    /// "reconnecting", because an import does not use the connection.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADroppedRequest_SaysReconnectingOnlyOnACrawlsCardAsync(bool crawl)
    {
        await using SteamKit2AppListRefusalTests.Harness harness = await SteamKit2AppListRefusalTests.Harness.CreateAsync();
        SteamKit2Service service = harness.Service;
        using var run = new CancellationTokenSource();
        await using MappingOperationReporter card = (MappingOperationReporter)typeof(SteamKit2Service)
            .GetMethod("CreateTrackedRebuildReporter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [run, new RunNotice(NotificationMode.All, RunTrigger.Manual)])!;
        await card.StartAsync();
        CacheScanGateHarness.SetField(service, "_rebuildActive", 1);
        CacheScanGateHarness.SetField(service, "_picsCrawlRunning", crawl);
        SemaphoreSlim gate = (SemaphoreSlim)CacheScanGateHarness.GetField(service, "_sessionGate")!;
        using var stop = new CancellationTokenSource();

        // Holding the gate stops the retry before it would connect to Steam.
        Task<int> request = SteamSessionPolicyTests.RunPicsAsync(service, async () =>
        {
            await gate.WaitAsync(CancellationToken.None);
            throw new AsyncJobFailedException();
        }, stop.Token);
        Assert.False(request.IsCompleted);
        await stop.CancelAsync();
        // RunPicsWithRecoveryAsync already has its token; WaitAsync bounds the wait.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(_limit, CancellationToken.None));
        gate.Release();

        bool reconnecting = harness.Sent.Events.Any(item => item.EventName == SignalREvents.DepotMappingProgress
            && JsonSerializer.Serialize(item.Payload, item.Payload!.GetType()).Contains("signalr.depotMapping.reconnecting", StringComparison.Ordinal));
        Assert.Equal(crawl, reconnecting);
    }
}
