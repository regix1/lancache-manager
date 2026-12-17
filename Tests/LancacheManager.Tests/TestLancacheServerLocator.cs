using LancacheManager.Core.Interfaces;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// No-op <see cref="ILancacheServerLocator"/> for the daemon-service unit tests, which construct a
/// real <c>PrefillDaemonServiceBase</c> subclass but never drive the Docker container-creation inject
/// path. Locate returns the explicit "no cache IP known" state (empty CacheIps, Source "none") and the
/// DNS/heartbeat probes return the not-found result, so no test accidentally depends on live detection.
/// </summary>
internal sealed class TestLancacheServerLocator : ILancacheServerLocator
{
    private readonly IReadOnlyList<string> _lanResolverIps;

    /// <summary>Counts the Docker-backed lookups, so a test can prove one was never made.</summary>
    private readonly Action? _onDetect;

    /// <summary>What both Locate overloads answer; a test passes one to model a configured address that did not resolve.</summary>
    private readonly LancacheServerLocation _location;

    /// <summary>Optional override for <see cref="DetectLanResolverIpsAsync"/> so a test can model a hung Docker lookup.</summary>
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>>? _detectLanResolverIps;

    /// <summary>Optional override for <see cref="DetectHostDockerInternalIpsAsync"/> so a test can model the host lookup.</summary>
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>>? _detectHostDockerInternalIps;

    public TestLancacheServerLocator(IReadOnlyList<string>? lanResolverIps = null, Action? onDetect = null,
        LancacheServerLocation? location = null,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? detectLanResolverIps = null,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? detectHostDockerInternalIps = null)
    {
        _lanResolverIps = lanResolverIps ?? Array.Empty<string>();
        _onDetect = onDetect;
        _location = location ?? new LancacheServerLocation();
        _detectLanResolverIps = detectLanResolverIps;
        _detectHostDockerInternalIps = detectHostDockerInternalIps;
    }

    public Task<LancacheServerLocation> LocateAsync(CancellationToken cancellationToken)
        => Task.FromResult(_location);

    public Task<LancacheServerLocation> LocateAsync(bool includeHostSideCandidates, CancellationToken cancellationToken)
        => Task.FromResult(_location);

    public Task<string?> DetectDnsServerIpAsync(string mode, IReadOnlyList<string>? knownCacheIps, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);

    public Task<string?> DetectDnsContainerBridgeIpAsync(CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);

    public Task<IReadOnlyList<string>> DetectLanResolverIpsAsync(CancellationToken cancellationToken)
    {
        _onDetect?.Invoke();
        return _detectLanResolverIps != null
            ? _detectLanResolverIps(cancellationToken)
            : Task.FromResult(_lanResolverIps);
    }

    public Task<IReadOnlyList<string>> DetectHostDockerInternalIpsAsync(CancellationToken cancellationToken)
    {
        _onDetect?.Invoke();
        return _detectHostDockerInternalIps != null
            ? _detectHostDockerInternalIps(cancellationToken)
            : Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }

    public Task<HeartbeatResult> ProbeHeartbeatAsync(string ip, CancellationToken cancellationToken)
        => Task.FromResult(new HeartbeatResult { Reachable = false, CacheIp = ip, Error = "test locator" });
}
