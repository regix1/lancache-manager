using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// A daemon image built before the run states were renamed answers an accepted start with run state "started", the
/// word current images send as "running". The client reads that reply, so each reader past it compares the current
/// word only.
/// </summary>
public sealed class DaemonRunStateWordTests
{
    [Fact]
    public async Task StartReplyFromAnOlderDaemonReadsStartedAsRunningAsync()
    {
        var runId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString();
        var statusJson = JsonSerializer.SerializeToElement(RunClient.Capabilities(instanceId), JsonSerializerOptions.Web);
        var startJson = JsonSerializer.SerializeToElement(new
        {
            success = true,
            runId,
            daemonInstanceId = instanceId,
            state = "started"
        });
        using var daemon = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(type => type switch
        {
            "status" => new DaemonClientConnectionLifecycleTests.Reply(true, Result: statusJson),
            "prefill" => new DaemonClientConnectionLifecycleTests.Reply(true, Result: startJson),
            _ => new DaemonClientConnectionLifecycleTests.Reply(false, ErrorCode: "unexpected")
        });
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        Assert.True((await daemon.Client.GetStatusAsync(timeout.Token))?.SupportsConcurrentPrefill);
        var start = await daemon.Client.PrefillAsync(runId, instanceId,
            new DaemonRunOptions { AppIds = ["10"], MaxConcurrency = 1 }, cancellationToken: timeout.Token);

        Assert.True(start.Success);
        Assert.True(start.State == "running",
            $"An older daemon's accepted start reached the caller with run state \"{start.State}\" instead of "
            + "\"running\", so the start reply carries a word outside the current run states.");
    }
}
