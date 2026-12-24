using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public partial class XboxScheduledRefreshProgressTests
{
    /// <summary>
    /// The signed-in prefill daemon answers a refresh with the games it could read and the number it could not. A
    /// number above 0 is a failed step the run names; an older daemon sends none, and its run ends without a warning.
    /// </summary>
    [Fact]
    public async Task ARefreshWhoseDaemonCouldNotReadEveryGameEndsWithAStepWarningAsync()
    {
        const string OneGame = """
            "apps":[{"appId":"9NBLGGH4R311","name":"Halo Infinite","cdnHost":"assets1.xboxlive.com","chunkBaseUrl":"",
            "filePathFragments":["/filestreamingservice/files/11111111-2222-3333-4444-555555555555"]}]
            """;
        var wrong = new List<string>();
        foreach ((string sent, string answer, string expected) in new[]
        {
            ("one game and failedApps 1", $$"""{{{OneGame}},"failedApps":1}""", $"completed [{StepsFailedWarning}]"),
            ("no game and failedApps 2", """{"apps":[],"failedApps":2}""", $"completed [{StepsFailedWarning}]"),
            ("one game and failedApps 0", $$"""{{{OneGame}},"failedApps":0}""", "completed []"),
            ("one game and no failedApps", $$"""{{{OneGame}}}""", "completed []")
        })
        {
            using var daemon = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(_ =>
                new DaemonClientConnectionLifecycleTests.Reply(true, Result: JsonSerializer.Deserialize<JsonElement>(answer)));
            var session = new DaemonSession
            {
                Id = "xbox-catalog",
                UserId = Guid.NewGuid(),
                Status = DaemonSessionStatus.Active,
                AuthState = DaemonAuthState.Authenticated,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1),
                Client = daemon.Client
            };
            using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
            using var harness = new Harness(catalog,
                createDaemon: mapping => PersistentLoginSessionPinningTests.CreateXboxDaemon(session, mapping));

            await harness.Service.RefreshNowAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete).Count == 1);

            Assert.True(daemon.Commands.Contains("get-cdn-info"), $"{sent}: the refresh never asked the daemon, so this case proves nothing");
            OperationRun run = Assert.Single(harness.Tracker.GetRuns().Runs);
            string ended = $"{run.Status} [{string.Join(", ", run.Warnings.Select(warning => warning.StageKey))}]";
            if (ended != expected) wrong.Add($"the daemon sent {sent}: the run ended {ended}, not {expected}");
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}
