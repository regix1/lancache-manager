namespace LancacheManager.Tests;

/// <summary>
/// The prefill admin controller reaches every platform's daemon through
/// <c>PrefillDaemonServiceBase.ResolveAllDaemons</c>, so a platform added to <c>PrefillPlatform</c> is listed
/// there without a second hand-written daemon list.
/// </summary>
public sealed class PrefillAdminDaemonListTests
{
    [Fact]
    public void TheAdminControllerListsDaemonsThroughResolveAllDaemons()
    {
        var source = File.ReadAllText(Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(),
            "Api", "LancacheManager", "Controllers", "Prefill", "PrefillAdminController.cs"));

        Assert.Contains("PrefillDaemonServiceBase.ResolveAllDaemons(HttpContext.RequestServices)", source, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "[_steamDaemonService, _epicDaemonService, _battleNetDaemonService, _riotDaemonService, _xboxDaemonService]",
            source,
            StringComparison.Ordinal);
    }
}
