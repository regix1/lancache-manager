using System.Net;
using System.Net.Sockets;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// A caller that cancels a LANCache server lookup gets the cancel back. The lookup never turns the cancel into an
/// answer (an unreachable heartbeat, or "none" detected), which prefill diagnostics would store as a finished detection.
/// </summary>
public sealed class LancacheServerLocatorCallerCancelTests
{
    [Fact]
    public async Task ACanceledHeartbeatProbeThrowsInsteadOfAnsweringUnreachableAsync()
    {
        List<string> wrongAnswers = [];
        foreach (bool cancelBeforeTheCall in new[] { true, false })
        {
            using TcpListener cacheServer = new(IPAddress.Loopback, 0);
            cacheServer.Start();
            int port = ((IPEndPoint)cacheServer.LocalEndpoint).Port;
            using CancellationTokenSource caller = new();
            if (cancelBeforeTheCall)
            {
                caller.Cancel();
            }

            LancacheServerLocator locator = CreateLocator(new PrefillNetworkOptions(), lancacheIpRead: null);
            Task<HeartbeatResult> probe = locator.ProbeHeartbeatAsync($"127.0.0.1:{port}", caller.Token);
            if (!cancelBeforeTheCall)
            {
                // The cache server has taken the connection and not answered yet when the caller cancels.
                Task<TcpClient> accepted = cacheServer.AcceptTcpClientAsync();
                Task first = await Task.WhenAny(accepted, probe);
                Assert.True(first == accepted, "The heartbeat probe ended before it reached the test cache server");
                using TcpClient connection = await accepted;
                caller.Cancel();
            }

            Exception? thrown = await Record.ExceptionAsync(() => probe);
            if (thrown is not OperationCanceledException)
            {
                string order = cancelBeforeTheCall ? "before the call" : "while the request was open";
                string outcome = $"threw {thrown?.GetType().Name}";
                if (thrown is null)
                {
                    HeartbeatResult answer = await probe;
                    outcome = $"answered Reachable={answer.Reachable} Error=\"{answer.Error}\"";
                }

                wrongAnswers.Add($"canceled {order}: {outcome}");
            }
        }

        Assert.True(
            wrongAnswers.Count == 0,
            "A heartbeat probe canceled by its caller did not throw the cancel: " + string.Join("; ", wrongAnswers));
    }

    [Fact]
    public async Task ACanceledCacheDetectionThrowsInsteadOfAnsweringNoneAsync()
    {
        List<string> wrongAnswers = [];
        foreach (bool cancelBeforeTheCall in new[] { true, false })
        {
            using CancellationTokenSource caller = new();
            if (cancelBeforeTheCall)
            {
                caller.Cancel();
            }

            // A configured DNS IP gives the detection step one cache candidate to heartbeat.
            PrefillNetworkOptions options = new() { LancacheDnsIp = "10.255.255.1" };
            // The caller cancels while the LANCACHE_IP read is ending; the read found no value.
            LancacheServerLocator locator = CreateLocator(options, lancacheIpRead: caller.Cancel);

            Exception? thrown = null;
            LancacheServerLocation? location = null;
            try
            {
                location = await locator.LocateAsync(includeHostSideCandidates: false, caller.Token);
            }
            catch (Exception error)
            {
                thrown = error;
            }

            if (thrown is not OperationCanceledException)
            {
                string order = cancelBeforeTheCall ? "before the call" : "during the LANCACHE_IP read";
                string outcome = thrown is null
                    ? $"answered Source=\"{location!.Source}\" with {location.CacheIps.Count} cache IPs"
                    : $"threw {thrown.GetType().Name}";
                wrongAnswers.Add($"canceled {order}: {outcome}");
            }
        }

        Assert.True(
            wrongAnswers.Count == 0,
            "A cache detection canceled by its caller did not throw the cancel: " + string.Join("; ", wrongAnswers));
    }

    private static LancacheServerLocator CreateLocator(PrefillNetworkOptions options, Action? lancacheIpRead)
    {
        IOptionsMonitor<PrefillNetworkOptions> networkOptions =
            CacheScanGateHarness.CreateProxy<IOptionsMonitor<PrefillNetworkOptions>>((method, _) =>
                method.Name == "get_CurrentValue" ? options : null);
        ILancacheEnvironmentSource environmentSource =
            CacheScanGateHarness.CreateProxy<ILancacheEnvironmentSource>((method, _) =>
            {
                if (method.Name != nameof(ILancacheEnvironmentSource.GetValueAsync))
                {
                    return null;
                }

                lancacheIpRead?.Invoke();
                return Task.FromResult(new EnvValueResult { Value = null, Source = EnvValueSource.EnvFile });
            });
        // Bridge mode with no Docker socket leaves the DNS-answer tier no candidate to query.
        IStateService stateService =
            CacheScanGateHarness.CreateProxy<IStateService>((method, _) =>
                method.Name == nameof(IStateService.GetStatusCheckResolverMode)
                    ? StatusCheckResolverModes.Bridge
                    : null);

        return new LancacheServerLocator(
            NullLogger<LancacheServerLocator>.Instance,
            networkOptions,
            environmentSource,
            stateService);
    }
}
