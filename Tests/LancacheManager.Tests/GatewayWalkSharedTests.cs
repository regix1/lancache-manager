namespace LancacheManager.Tests;

/// <summary>
/// The host's IPv4 gateways are read by one interface walk in <c>ClientHostnameService</c>; the
/// LANCache server locator takes its default gateway from that walk instead of a copy of it.
/// </summary>
public sealed class GatewayWalkSharedTests
{
    [Fact]
    public void LocatorTakesTheDefaultGatewayFromTheSharedWalk()
    {
        var services = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager", "Core", "Services");
        var locator = File.ReadAllText(Path.Combine(services, "StatusCheck", "LancacheServerLocator.cs"));
        var hostnames = File.ReadAllText(Path.Combine(services, "Clients", "ClientHostnameService.cs"));

        Assert.Contains("ClientHostnameService.ReadLocalGatewayIps().FirstOrDefault()", locator, StringComparison.Ordinal);
        Assert.DoesNotContain("GetAllNetworkInterfaces", locator, StringComparison.Ordinal);
        Assert.Contains("internal static List<string> ReadLocalGatewayIps()", hostnames, StringComparison.Ordinal);
    }
}
