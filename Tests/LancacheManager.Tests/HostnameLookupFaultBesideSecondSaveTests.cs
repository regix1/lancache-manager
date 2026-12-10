using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A hostname settings save that leaves no DNS server to ask lands while a clients refresh waits on its first
/// address, so its second address finds no server and fails. A second save that puts a server back can land
/// before that second address looks for a server, after that address failed but before the refresh reads its
/// outcome, or after the refresh answered. In every order the refresh must get its answer: the second save
/// changes nothing about the address that already found no server to ask.
/// </summary>
public sealed class HostnameLookupFaultBesideSecondSaveTests
{
    private enum SecondSave
    {
        BeforeTheAddressLooksForAServer,
        AfterTheAddressFailedBeforeTheRefreshReadsIt,
        AfterTheRefreshAnswered
    }

    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ASaveThatPutsAServerBackNeverFailsARefreshWhoseAddressFoundNoneAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<SecondSave>())
        {
            var clients = ClientHostnameServiceTests.PrivateAddresses(2);
            var firstAnswer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ClientHostnameService? service = null;
            // With no named server and no host nameserver, the only servers asked are the subnet's router guesses.
            service = ClientHostnameServiceTests.CreateQueryService(
                enabled: true,
                nameservers: Array.Empty<string>,
                queryOnResolver: (_, address, _) =>
                {
                    if (address.ToString() != clients[0])
                    {
                        return Task.FromResult<string?>($"pc-{address.GetAddressBytes()[3]}.lan.");
                    }

                    // The first address is being asked when the save lands, so the second address, which looks
                    // for a server right after, finds none.
                    HostnameSettingsSaveDuringLookupTests.SaveWithNoServer(service!);
                    if (order == SecondSave.BeforeTheAddressLooksForAServer)
                    {
                        SaveWithRouterLookup(service!);
                    }
                    return firstAnswer.Task;
                });

            var refresh = service.ResolveAsync(clients, CancellationToken.None);
            if (order == SecondSave.AfterTheAddressFailedBeforeTheRefreshReadsIt)
            {
                SaveWithRouterLookup(service);
            }
            firstAnswer.TrySetResult("pc-first.lan.");

            var failed = await Record.ExceptionAsync(() => refresh.WaitAsync(AnswerWindow));
            if (order == SecondSave.AfterTheRefreshAnswered)
            {
                SaveWithRouterLookup(service);
            }

            if (failed is not null)
            {
                wrong.Add($"{order}: the clients refresh failed with {failed.GetType().Name} ({failed.Message}) instead of answering");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a second hostname settings save beside an address that found no DNS server to ask turned a clients refresh "
            + "into a failed request (the route answers 500):\n" + string.Join("\n", wrong));
    }

    private static void SaveWithRouterLookup(ClientHostnameService service) =>
        Assert.True(service.SetSettings(new ClientHostnameSettings
        {
            Resolver = null,
            GuestAccess = false,
            RouterLookup = true,
            DockerLookup = false
        }));
}
