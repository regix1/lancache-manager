using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A client list asks for more names than the lookup runs at once, so the rest wait for a free slot. A hostname
/// settings save that leaves no DNS server to ask can land before the list is asked for, while its last address
/// still waits for a slot, or after the list is answered. In every order the clients refresh must get its answer:
/// an address that finds no server to ask is a name the network did not give, never a failed request.
/// </summary>
public sealed class HostnameSettingsSaveDuringLookupTests
{
    private enum Order
    {
        SavedBeforeTheList,
        SavedWhileAnAddressWaitsForASlot,
        SavedAfterTheList
    }

    /// <summary>How many addresses the lookup asks about at once, mirroring the service's own limit.</summary>
    private const int LookupSlots = 8;

    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ASaveThatLeavesNoServerToAskNeverFailsAClientsRefreshAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<Order>())
        {
            var asking = 0;
            var slotsFull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // With no named server and no host nameserver, the only servers asked are the subnet's router guesses.
            var service = ClientHostnameServiceTests.CreateQueryService(
                enabled: true,
                nameservers: Array.Empty<string>,
                queryOnResolver: async (_, address, _) =>
                {
                    if (Interlocked.Increment(ref asking) == LookupSlots)
                    {
                        slotsFull.TrySetResult();
                    }

                    await answer.Task;
                    return $"pc-{address.GetAddressBytes()[3]}.lan.";
                });
            var clients = ClientHostnameServiceTests.PrivateAddresses(LookupSlots + 1);

            if (order == Order.SavedBeforeTheList)
            {
                SaveWithNoServer(service);
            }
            if (order != Order.SavedWhileAnAddressWaitsForASlot)
            {
                answer.TrySetResult();
            }

            var refresh = service.ResolveAsync(clients, CancellationToken.None);
            if (order == Order.SavedWhileAnAddressWaitsForASlot)
            {
                await slotsFull.Task.WaitAsync(AnswerWindow);
                SaveWithNoServer(service);
                answer.TrySetResult();
            }

            var failed = await Record.ExceptionAsync(() => refresh.WaitAsync(AnswerWindow));
            if (order == Order.SavedAfterTheList)
            {
                SaveWithNoServer(service);
            }

            if (failed is not null)
            {
                wrong.Add($"{order}: the clients refresh failed with {failed.GetType().Name} ({failed.Message}) instead of answering");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "a hostname settings save that leaves no DNS server to ask turned a clients refresh into a failed request (the route answers 500):\n"
            + string.Join("\n", wrong));
    }

    internal static void SaveWithNoServer(ClientHostnameService service) =>
        Assert.True(service.SetSettings(new ClientHostnameSettings
        {
            Resolver = null,
            GuestAccess = false,
            RouterLookup = false,
            DockerLookup = false
        }));
}
