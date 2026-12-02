namespace LancacheManager.Tests;

/// <summary>
/// Both cache-domains reads from GitHub (the commit history and the branch archive) use the named
/// client that carries the GitHub proxy setting, as the depot-map download does.
/// </summary>
public sealed class CacheDomainsGitHubClientTests
{
    [Fact]
    public void EveryGitHubFetchUsesTheProxyAwareClient()
    {
        var source = File.ReadAllText(Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(),
            "Api", "LancacheManager", "Core", "Services", "StatusCheck", "CacheDomainsService.cs"));

        Assert.DoesNotContain("_httpClientFactory.CreateClient()", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("_httpClientFactory.CreateClient(GitHubMappingHttpClient.ClientName)").Length - 1);
    }
}
