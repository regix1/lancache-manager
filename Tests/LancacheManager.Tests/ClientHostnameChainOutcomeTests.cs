using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// What a caller of the client hostname lookup sees when the Docker resolver search finds nothing
/// or a request ends around the host.docker.internal lookup: a network that answers "no name" is
/// reported as having no records, and a canceled request never leaves behind a chain that is
/// missing the Docker host for the chain's full lifetime.
/// </summary>
public sealed class ClientHostnameChainOutcomeTests
{
    private const string DockerHostIp = "172.17.0.1";

    [Fact]
    public async Task EveryResolverAnsweringNoNameWithoutADockerResolverReportsNoRecordsAsync()
    {
        // Docker lookup is on (the default) and no container publishes DNS, so the chain is the
        // short-lived one. Every resolver in it answers at once that it has no name.
        ClientHostnameService service = ClientHostnameServiceTests.CreateQueryService(
            enabled: true,
            nameservers: () => new[] { "172.16.2.98" },
            queryOnResolver: (_, _, _) => Task.FromResult<string?>(null),
            locator: new TestLancacheServerLocator(lanResolverIps: Array.Empty<string>()));

        ClientHostnameLookupOutcome outcome = await service.ResolveAsync(new[] { "10.0.0.9" }, CancellationToken.None);

        Assert.Empty(outcome.Hostnames);
        Assert.True(
            outcome.Reason == ClientHostnamesReason.NoRecords,
            $"Every resolver answered that it has no name, but the reason was {outcome.Reason} instead of NoRecords");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestCanceledAroundTheHostLookupNeverStoresAChainWithoutTheDockerHostAsync(
        bool cancelBeforeTheHostLookup)
    {
        LancacheServerLocator hostLookup = new(
            NullLogger<LancacheServerLocator>.Instance,
            CacheScanGateHarness.CreateProxy<IOptionsMonitor<PrefillNetworkOptions>>((method, _) =>
                method.Name == "get_CurrentValue" ? new PrefillNetworkOptions() : null),
            CacheScanGateHarness.CreateProxy<ILancacheEnvironmentSource>((_, _) => null),
            CacheScanGateHarness.CreateProxy<IStateService>((_, _) => null));
        using CancellationTokenSource request = new();
        bool firstBuild = true;

        // A container publishing DNS keeps the chain at its full ten-minute lifetime. The first chain
        // asks the real host.docker.internal lookup; every later chain is told the Docker host, so a
        // rebuilt chain can be told apart from the one the first request stored.
        TestLancacheServerLocator locator = new(
            lanResolverIps: new[] { "172.16.1.222" },
            detectHostDockerInternalIps: cancellationToken =>
            {
                if (!firstBuild)
                {
                    return Task.FromResult<IReadOnlyList<string>>(new[] { DockerHostIp });
                }

                if (cancelBeforeTheHostLookup)
                {
                    request.Cancel();
                }

                return hostLookup.DetectHostDockerInternalIpsAsync(cancellationToken);
            });
        ClientHostnameService service = ClientHostnameServiceTests.CreateQueryService(
            enabled: true,
            nameservers: () =>
            {
                // Read while the chain is built, after the host lookup has answered.
                if (firstBuild && !cancelBeforeTheHostLookup)
                {
                    request.Cancel();
                }

                return new[] { "172.16.2.98" };
            },
            queryOnResolver: (_, _, _) => Task.FromResult<string?>(null),
            locator: locator);

        string[]? firstChain = null;
        try
        {
            CachedResolver first = await service.GetLookupClientsAsync(null, request.Token);
            firstChain = first.Resolvers.Select(resolver => resolver.Address).ToArray();
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // A request canceled before the host lookup answered may end in its cancellation.
        }

        firstBuild = false;
        CachedResolver next = await service.GetLookupClientsAsync(null, CancellationToken.None);
        string[] nextChain = next.Resolvers.Select(resolver => resolver.Address).ToArray();

        if (cancelBeforeTheHostLookup)
        {
            Assert.True(
                nextChain.Contains(DockerHostIp),
                "A request canceled before the host.docker.internal lookup started left a stored chain without the " +
                $"Docker host, so the next lookup asks only {string.Join(", ", nextChain)}");
        }
        else
        {
            // The host lookup answered before the cancel, so the chain it built is the one to reuse.
            Assert.NotNull(firstChain);
            Assert.Equal(firstChain, nextChain);
        }
    }
}
