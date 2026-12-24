using System.Net;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public partial class XboxScheduledRefreshProgressTests
{
    /// <summary>
    /// An account whose three games were mapped before is read again, and Microsoft's catalog or package host
    /// refuses the requests of one game or of every game. The run says that a step failed, and a read that got no
    /// game at all does not replace the stored count with 0.
    /// </summary>
    [Fact]
    public async Task AnXboxReadWhoseGamesAreRefusedEndsWithAStepWarningAndKeepsTheStoredCountAsync()
    {
        var wrong = new List<string>();
        foreach (bool signIn in new[] { true, false })
        {
            foreach (string host in new[] { XboxAuthConstants.DisplayCatalogBaseUrl, XboxAuthConstants.PackageServiceBaseUrl })
            {
                foreach (string[] refusedTitles in new[] { ThreeOwnedTitles[..1], ThreeOwnedTitles })
                {
                    using var answers = new HttpMessageInvoker(new StubDeviceCodeHandler
                    {
                        TokenBody = ApprovedTokenBody,
                        CompleteHarvest = true,
                        OwnedProductIds = ThreeOwnedTitles
                    });
                    var refusing = false;
                    var refused = 0;
                    using var auth = new StubHttpMessageHandler((request, cancellationToken) =>
                    {
                        string url = request.RequestUri!.ToString();
                        if (refusing && url.StartsWith(host, StringComparison.Ordinal)
                            && refusedTitles.Any(id => url.Contains(id, StringComparison.Ordinal)))
                        {
                            Interlocked.Increment(ref refused);
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                        }
                        return answers.SendAsync(request, cancellationToken);
                    });
                    using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
                    using var harness = new Harness(catalog, auth);
                    var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
                    await harness.Service.StartLoginAsync(null, caller: owner);
                    await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
                    Assert.Equal(3, harness.AuthStorage.GetAuthData().GamesDiscovered);
                    Assert.Empty(Assert.Single(harness.Tracker.GetRuns().Runs).Warnings);

                    refusing = true;
                    if (signIn) await harness.Service.StartLoginAsync(null, caller: owner);
                    else await harness.Service.RefreshNowAsync();
                    await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete).Count == 2);

                    string step = $"{(signIn ? "sign-in" : "refresh")}, {refusedTitles.Length} of 3 games refused by {new Uri(host).Host}";
                    Assert.True(refused > 0, $"{step}: no request was refused, so this case proves nothing");
                    ScheduledRunCompleteEvent complete = harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete)
                        .OfType<ScheduledRunCompleteEvent>().Last();
                    OperationRun run = Assert.Single(harness.Tracker.GetRuns().Runs, entry => entry.OperationId == complete.OperationId);
                    if (!run.Warnings.Any(warning => warning.StageKey == "common.notifications.warnings.xboxStepsFailed"
                        && Convert.ToInt32(warning.Context["count"], System.Globalization.CultureInfo.InvariantCulture) == 1))
                    {
                        wrong.Add($"{step}: ended {run.Status} with warnings [{string.Join(", ", run.Warnings.Select(warning => warning.StageKey))}] and no word of the failed step");
                    }
                    if (refusedTitles.Length < ThreeOwnedTitles.Length) continue;
                    if (signIn && ContextNumber(complete.Context, "count") == 0)
                    {
                        wrong.Add($"{step}: the card ended on {complete.StageKey} with 0 games");
                    }
                    int stored = harness.AuthStorage.GetAuthData().GamesDiscovered;
                    if (stored != 3 || harness.Service.GamesDiscovered != 3)
                    {
                        wrong.Add($"{step}: the stored game count went from 3 to {stored} and the shown one to {harness.Service.GamesDiscovered}");
                    }
                }
            }
        }
        Assert.True(wrong.Count == 0,
            "an Xbox read whose games were refused ended as if every game had been read:\n" + string.Join("\n", wrong));
    }
}
