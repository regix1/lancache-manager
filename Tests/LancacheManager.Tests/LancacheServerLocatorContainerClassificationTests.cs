using Docker.DotNet.Models;
using LancacheManager.Core.Services.StatusCheck;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that <see cref="LancacheServerLocator.ClassifyContainerCandidates"/> extracts the cache
/// container candidate, DNS bridge IP, and no fallback peers from container list entries covering a
/// cache container, a DNS container, a host-network container, and a shared-network container.
/// </summary>
public sealed class LancacheServerLocatorContainerClassificationTests
{
    [Fact]
    public void ClassifyContainerCandidates_ExtractsCacheAndDnsAndSkipsHostAndEmptyNetworks()
    {
        var containers = new List<ContainerListResponse>
        {
            new()
            {
                ID = "cache1",
                Names = new List<string> { "/lancache-monolithic" },
                Image = "lancachenet/monolithic:latest",
                NetworkSettings = new SummaryNetworkSettings
                {
                    Networks = new Dictionary<string, EndpointSettings>
                    {
                        ["lancache"] = new() { IPAddress = "172.20.0.10" }
                    }
                }
            },
            new()
            {
                ID = "dns1",
                Names = new List<string> { "/lancache-dns" },
                Image = "lancachenet/lancache-dns:latest",
                NetworkSettings = new SummaryNetworkSettings
                {
                    Networks = new Dictionary<string, EndpointSettings>
                    {
                        ["lancache"] = new() { IPAddress = "172.20.0.11" }
                    }
                }
            },
            new()
            {
                ID = "host1",
                Names = new List<string> { "/plex" },
                Image = "lscr.io/linuxserver/plex:latest",
                NetworkSettings = new SummaryNetworkSettings
                {
                    Networks = new Dictionary<string, EndpointSettings>
                    {
                        ["host"] = new() { IPAddress = "" }
                    }
                }
            },
            new()
            {
                ID = "sidecar1",
                Names = new List<string> { "/vpn-sidecar" },
                Image = "alpine:latest",
                NetworkSettings = new SummaryNetworkSettings
                {
                    Networks = new Dictionary<string, EndpointSettings>()
                }
            }
        };

        (string? dnsBridgeIp, List<(string Ip, string Source)> containerCacheCandidates, List<(string Ip, string Source)> fallbackPeerCandidates) =
            LancacheServerLocator.ClassifyContainerCandidates(containers);

        Assert.Equal("172.20.0.11", dnsBridgeIp);
        (string Ip, string Source) cacheCandidate = Assert.Single(containerCacheCandidates);
        Assert.Equal("172.20.0.10", cacheCandidate.Ip);
        Assert.Equal("container /lancache-monolithic (image lancachenet/monolithic:latest)", cacheCandidate.Source);
        Assert.Empty(fallbackPeerCandidates);
    }
}
