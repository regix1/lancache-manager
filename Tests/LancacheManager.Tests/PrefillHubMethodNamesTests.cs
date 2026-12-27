using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A page calls a hub method by the name it sends over the live connection, which no compiler compares with the
/// method. A page left open over an update goes on using the name it was built with.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class PrefillHubMethodNamesTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task EveryPrefillHubAnswersTheListOfOwnPrefillsByThePagesNameAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using IServiceScope scope = host.Application.Services.CreateScope();
        string cookie = (await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin)).Cookie;

        foreach (string hub in BannedGuestStaysBannedInTheBrowserTests.PrefillHubs(host))
        {
            using SignedInHubSocket socket = await BannedGuestStaysBannedInTheBrowserTests.ConnectAsync(host, hub, cookie);
            await socket.SendFrameAsync(
                "{\"type\":1,\"invocationId\":\"own\",\"target\":\"GetMySessions\",\"arguments\":[]}\u001e", _wait);

            string? answer = await socket.ReadFrameContainingAsync("\"invocationId\":\"own\"", _wait);

            Assert.True(answer?.Contains("\"result\":[]", StringComparison.Ordinal) == true, $"{hub} answered {answer ?? "nothing"}");
        }
    }
}
