using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The app stores a picture for every game of the connected Epic accounts. The picture address is open to everybody, so
/// for a game that nobody downloaded here it answers as for a game it has no picture of, and nobody learns by asking
/// which games an account holds.
/// </summary>
// The host boots the app on the suite's shared database and shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class EpicPictureNamesNoOwnedGameTests
{
    [Fact]
    public async Task AGameNobodyDownloadedAnswersAsAGameWithoutAPictureAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient visitor = host.Application.CreateClient();
        await host.AssertIsolationAsync(visitor);
        string mark = Guid.NewGuid().ToString("N");
        string owned = $"owned-{mark}";
        string unknown = $"unknown-{mark}";
        string downloaded = $"downloaded-{mark}";
        string detected = $"detected-{mark}";
        // Stored with the picture in small letters and with the download in capital ones.
        string otherCase = $"other-case-{mark}";
        DateTime now = DateTime.UtcNow;
        await using (AppDbContext seed = await UsernameCaseTests.NewContextAsync(host))
        {
            seed.GameImages.AddRange(new[] { owned, downloaded, detected, otherCase }
                .Select(id => new GameImage { AppId = id, Service = "epicgames", ImageData = [1, 2, 3], FetchedAtUtc = now }));
            foreach (string game in new[] { downloaded, otherCase.ToUpperInvariant() })
            {
                Download download = HiddenPagesAnswerNoUserTests.NewDownload("10.231.78.11", now);
                download.EpicAppId = game;
                seed.Downloads.Add(download);
            }
            seed.CachedGameDetections.Add(new CachedGameDetection { GameName = detected, Service = "epicgames", EpicAppId = detected });
            await seed.SaveChangesAsync();
        }
        using HttpClient guest = await host.CreateGuestClientAsync();
        using HttpClient user = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.User);
        using HttpClient administrator = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.Admin);

        var wrong = new List<string>();
        foreach ((string person, HttpClient client) in new[]
        {
            ("a visitor without a sign-in", visitor), ("a guest", guest),
            ("an account with the role \"user\"", user), ("an administrator", administrator)
        })
        {
            // The page asks with the version of the picture behind the address, and without one.
            foreach (string version in new[] { string.Empty, "/1" })
            {
                string asked = await AnswerAsync(client, owned, version);
                string without = await AnswerAsync(client, unknown, version);
                Assert.StartsWith("404", without, StringComparison.Ordinal);
                if (asked != without)
                    wrong.Add($"{person} is answered \"{asked}\" for a game nobody downloaded and \"{without}\" for a game without a picture");
                foreach (string seen in new[] { downloaded, detected, otherCase })
                {
                    using HttpResponseMessage picture = await client.GetAsync(Address(seen, version));
                    if (!picture.IsSuccessStatusCode || !(await picture.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[] { 1, 2, 3 }))
                        wrong.Add($"{person} no longer gets the picture of {seen} ({(int)picture.StatusCode})");
                }
            }
        }

        Assert.True(wrong.Count == 0, "GET /api/game-images/epic/{game}/header: " + string.Join("; ", wrong));
    }

    /// <summary>The status, the headers and the body of the answer, with the asked game's id taken out.</summary>
    private static async Task<string> AnswerAsync(HttpClient client, string game, string version)
    {
        using HttpResponseMessage answer = await client.GetAsync(Address(game, version));
        IEnumerable<string> headers = answer.Headers.Concat(answer.Content.Headers)
            // The two ids differ in length, and so do the answers that name them. The long policy is on every answer.
            .Where(header => header.Key is not ("Set-Cookie" or "Content-Length" or "Content-Security-Policy-Report-Only"))
            .Select(header => $"{header.Key}={string.Join(',', header.Value)}")
            .Order(StringComparer.Ordinal);
        return $"{(int)answer.StatusCode} {string.Join(' ', headers)} {await answer.Content.ReadAsStringAsync()}"
            .Replace(game, "{game}", StringComparison.Ordinal);
    }

    private static string Address(string game, string version) => $"/api/game-images/epic/{game}/header{version}";
}
