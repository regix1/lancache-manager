using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// When a second Auto run starts, the share pass tells the first run's daemon its new request count. A daemon that
/// accepts the connection but never answers that change must not hold the first run: a Cancel of that run is
/// answered without waiting for the change the daemon never answers.
/// </summary>
public sealed class StalledConcurrencyChangeCancelTests
{
    [Fact]
    public async Task ACancelIsNotHeldBehindAConcurrencyChangeTheDaemonNeverAnswersAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var client = (ScriptedRunClient)(object)DispatchProxy.Create<IDaemonClient, ScriptedRunClient>();
        client.InstanceId = fixture.Client.InstanceId;
        client.MaxConcurrentRequests = DaemonStatus.RequestCeiling;
        client.ExtraFeatures = ["changeConcurrency"];
        var unanswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConcurrencyHold = unanswered;
        fixture.Session.Client = (IDaemonClient)(object)client;
        fixture.Session.Capabilities = client.Advertised();

        bool answered;
        // The held change keeps the process-wide rebalance gate, so every exit lets it go.
        try
        {
            var first = await fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent");
            // The second Auto run halves the first one's share, so the share pass asks the daemon to change the first run.
            await fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["20"], notificationMode: "silent");
            await client.ChangeReached.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var cancel = fixture.Daemon.CancelPrefillRunAsync(fixture.Session.Id, first.RunId!.Value, false);
            answered = await Task.WhenAny(cancel, Task.Delay(TimeSpan.FromSeconds(15))) == cancel;
            if (answered) await cancel;
        }
        finally { unanswered.TrySetResult(); }

        Assert.True(answered,
            "the Cancel was still waiting after 15 seconds for a concurrency change the daemon never answered");
    }
}
