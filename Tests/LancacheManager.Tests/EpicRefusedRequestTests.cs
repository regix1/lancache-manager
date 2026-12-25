using System.Net;
using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// What a person is told, and what stays stored, when Epic refuses a request of the catalog mapping or of the
/// banner link refresh, and what a cancel of the refresh does after a sign-in ran out.
/// </summary>
public sealed class EpicRefusedRequestTests
{
    private const string AssetList = "/launcher/api/public/assets/Windows";
    private const string SingleGame = "/launcher/api/public/assets/v2/";

    /// <summary>
    /// The library is read once for the games and once for their CDN paths. When Epic refuses the second list, or
    /// the path of a single game, that step failed and the run says so. A 404 for a game means that Epic has no
    /// path for it, which is no failure.
    /// </summary>
    [Fact]
    public async Task ACdnStepThatEpicRefusesEndsTheMappingWithAStepWarningAsync()
    {
        (string Path, HttpStatusCode Status, int FailedSteps)[] answers =
        [
            (AssetList, HttpStatusCode.TooManyRequests, 1),
            (AssetList, HttpStatusCode.ServiceUnavailable, 1),
            (SingleGame, HttpStatusCode.TooManyRequests, 1),
            (SingleGame, HttpStatusCode.ServiceUnavailable, 1),
            (SingleGame, HttpStatusCode.NotFound, 0)
        ];
        var wrong = new List<string>();
        foreach (bool signIn in new[] { false, true })
        {
            foreach ((string path, HttpStatusCode status, int failedSteps) in answers)
            {
                using var rig = new EpicSignInMappingTests.Rig();
                if (!signIn)
                {
                    await rig.SignInAsync();
                    await rig.MappingEndsAsync();
                }
                var assetLists = 0;
                var refused = 0;
                rig.Handler.Answer = (request, _) =>
                {
                    string requested = request.RequestUri!.AbsolutePath;
                    if (requested.EndsWith("/freeGamesPromotions", StringComparison.Ordinal))
                    {
                        return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse(EpicCatalogRefreshWarningTests.NoFreeGames));
                    }
                    bool list = requested.EndsWith(AssetList, StringComparison.Ordinal);
                    if (list) assetLists++;
                    if (path == AssetList ? !list || assetLists != 2 : !requested.StartsWith(SingleGame, StringComparison.Ordinal))
                    {
                        return Task.FromResult<HttpResponseMessage?>(null);
                    }
                    refused++;
                    return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(status) { Content = new StringContent("{}") });
                };

                if (signIn)
                {
                    await rig.SignInAsync();
                    await rig.MappingEndsAsync();
                }
                else
                {
                    Assert.True(rig.Service.TryStartRefresh());
                    await RefreshTask(rig.Service).WaitAsync(TimeSpan.FromSeconds(20));
                }

                string step = $"{(signIn ? "sign-in mapping" : "catalog refresh")}, {path} answered {(int)status}";
                Assert.True(refused > 0, $"{step}: the request never went out, so this case proves nothing");
                OperationRun run = LastRun(rig.Tracker);
                string[] expected = failedSteps == 0 ? [] : [$"common.notifications.warnings.epicStepsFailed {failedSteps}"];
                string[] shown = [.. run.Warnings.Select(warning => $"{warning.StageKey} {warning.Context.GetValueOrDefault("count")}")];
                if (run.Status != "completed" || !expected.SequenceEqual(shown))
                {
                    wrong.Add($"{step}: ended {run.Status} with warnings [{string.Join(", ", shown)}], not completed with [{string.Join(", ", expected)}]");
                }
            }
        }
        Assert.True(wrong.Count == 0,
            "an Epic mapping whose CDN step was refused does not say so:\n" + string.Join("\n", wrong));
    }

    /// <summary>
    /// A game whose title Epic refuses is stored without its name, so the refresh that read it says that a step failed.
    /// </summary>
    [Fact]
    public async Task ARefreshWhoseTitleRequestForOneGameIsRefusedEndsWithAStepWarningAsync()
    {
        using var rig = new EpicSignInMappingTests.Rig();
        await rig.SignInAsync();
        await rig.MappingEndsAsync();
        rig.Handler.Assets =
            """[{"appName":"A","buildVersion":"1","catalogItemId":"ca","namespace":"na"},{"appName":"B","buildVersion":"1","catalogItemId":"cb","namespace":"nb"}]""";
        var refused = 0;
        rig.Handler.Answer = (request, _) =>
        {
            string requested = request.RequestUri!.AbsolutePath;
            if (requested.EndsWith("/freeGamesPromotions", StringComparison.Ordinal))
            {
                return Task.FromResult<HttpResponseMessage?>(StubHttpMessageHandler.JsonResponse(EpicCatalogRefreshWarningTests.NoFreeGames));
            }
            if (!requested.StartsWith("/catalog/api/shared/namespace/nb/", StringComparison.Ordinal))
            {
                return Task.FromResult<HttpResponseMessage?>(null);
            }
            refused++;
            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") });
        };

        Assert.True(rig.Service.TryStartRefresh());
        await RefreshTask(rig.Service).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(refused > 0, "no title request was refused, so this case proves nothing");
        OperationRun run = LastRun(rig.Tracker);
        Assert.Equal("completed", run.Status);
        Assert.True(run.Warnings.Any(warning => warning.StageKey == "common.notifications.warnings.epicStepsFailed"),
            "Epic refused the title of one game, and the catalog refresh ended completed without the warning that a step "
            + $"failed; its warnings are [{string.Join(", ", run.Warnings.Select(warning => warning.StageKey))}]");
    }

    /// <summary>
    /// The banner link refresh sends the refresh token it holds and Epic refuses it. A login stored before, during
    /// or after that call is newer than the refused token, so it stays, and the service stays signed in.
    /// </summary>
    [Fact]
    public async Task ARefusedBannerLinkRefreshKeepsANewerEpicLoginAsync()
    {
        // A prefill renews the stored token, so it cannot come after a refusal that cleared that token. One that asks during
        // the refused call waits for its end, which is after the refusal.
        (string Login, string Order)[] cases =
        [
            ("same account", "before"), ("same account", "during"), ("same account", "after"),
            ("other account", "before"), ("other account", "during"), ("other account", "after"),
            ("prefill", "before")
        ];
        var lost = new List<string>();
        foreach ((string login, string order) in cases)
        {
            using var rig = new EpicSignInMappingTests.Rig();
            await rig.SignInAsync();
            await rig.MappingEndsAsync();
            ExpireAccessToken(rig);
            var tokenCallReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refusalReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bannerCallNext = false;
            rig.Handler.Answer = async (request, cancellationToken) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/exchange", StringComparison.Ordinal))
                {
                    return StubHttpMessageHandler.JsonResponse("""{"code":"exchange"}""");
                }
                if (request.Method != HttpMethod.Post) return null;
                if (bannerCallNext && await IsTokenRenewalAsync(request, cancellationToken))
                {
                    bannerCallNext = false;
                    tokenCallReached.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    await refusalReleased.Task.WaitAsync(cancellationToken);
                    return RefusedToken();
                }
                return StubHttpMessageHandler.JsonResponse(
                    $$"""{"access_token":"newer-access","refresh_token":"newer","expires_at":"{{DateTime.UtcNow.AddHours(1):O}}","refresh_expires":28800,"expires_in":3600,"displayName":"owner","account_id":"{{(login == "other account" ? "other" : "epic")}}"}""");
            };
            async Task StoreNewerLoginAsync()
            {
                if (login == "prefill")
                {
                    await rig.Service.CreatePrefillRefreshTokenAsync(rig.Fixture.Owner.AccountId);
                    return;
                }
                await rig.SignInAsync();
                await rig.MappingEndsAsync();
            }

            if (order == "before") await StoreNewerLoginAsync();
            bannerCallNext = true;
            // The refresh may answer a refusal with an exception, which its caller turns into a warning.
            Task<Exception?> banners = Record.ExceptionAsync(() => rig.Service.RefreshImagesAsync());
            if (order != "before") await tokenCallReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // A sign-in that begins during the call waits for its answer, so it is not waited for here.
            Task newer = order == "during" ? StoreNewerLoginAsync() : Task.CompletedTask;
            refusalReleased.TrySetResult();
            await banners.WaitAsync(TimeSpan.FromSeconds(20));
            await newer.WaitAsync(TimeSpan.FromSeconds(20));
            if (order == "after")
            {
                Assert.True(string.IsNullOrEmpty(rig.Fixture.Epic.GetAuthData().RefreshToken) && !rig.Service.IsAuthenticated,
                    $"{login}: a refused login with no newer one is still stored, so Epic still reads as signed in");
                bannerCallNext = false;
                await StoreNewerLoginAsync();
            }

            string? stored = rig.Fixture.Epic.GetAuthData().RefreshToken;
            if (stored != "newer" || !rig.Service.IsAuthenticated)
            {
                lost.Add($"{login}, stored {order} the refused call: stored refresh token [{stored}], signed in {rig.Service.IsAuthenticated}");
            }
        }
        Assert.True(lost.Count == 0,
            "refreshing game banners with an older token removed a newer Epic login:\n" + string.Join("\n", lost));
    }

    [Fact]
    public async Task ABannerPassWhoseEpicLoginIsRefusedEndsWithTheLinkWarningAsync()
    {
        using var rig = new EpicSignInMappingTests.Rig();
        await rig.SignInAsync();
        await rig.MappingEndsAsync();
        ExpireAccessToken(rig);
        rig.Handler.Answer = async (request, cancellationToken) =>
            request.Method == HttpMethod.Post && await IsTokenRenewalAsync(request, cancellationToken) ? RefusedToken() : null;

        OperationRun run = await GameImageFetchBannerNotificationTests.RunPassWithEpicLinkRefreshAsync(rig.Service);

        Assert.False(rig.Service.IsAuthenticated, "Epic is still signed in, so its login was not refused and this case proves nothing");
        Assert.Equal("completed", run.Status);
        Assert.True(run.Warnings.Any(warning => warning.StageKey == "common.notifications.warnings.epicImageLinksNotRefreshed"),
            "Epic refused the saved login during the banner pass, and the run ended without the warning that the Epic image "
            + $"links could not be refreshed; its warnings are [{string.Join(", ", run.Warnings.Select(warning => warning.StageKey))}]");
    }

    [Fact]
    public async Task ACancelWithNoAttemptIdAfterASignInRanOutCancelsTheRunningRefreshAsync()
    {
        var wrong = new List<string>();
        foreach (bool openedBeforeTheRefresh in new[] { true, false })
        {
            using var rig = new EpicSignInMappingTests.Rig();
            await rig.SignInAsync();
            await rig.MappingEndsAsync();
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Handler.Before = (request, cancellationToken) =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith(AssetList, StringComparison.Ordinal)) return Task.CompletedTask;
                reached.TrySetResult();
                return Task.Delay(Timeout.Infinite, cancellationToken);
            };

            if (openedBeforeTheRefresh) await OpenSignInThatRanOutAsync(rig);
            Assert.True(rig.Service.TryStartRefresh());
            Task refresh = RefreshTask(rig.Service);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (!openedBeforeTheRefresh) await OpenSignInThatRanOutAsync(rig);

            bool? canceled = null;
            Exception? refusal = await Record.ExceptionAsync(async () => canceled = await rig.Service.CancelRefreshAsync(rig.Fixture.Owner));

            string order = openedBeforeTheRefresh ? "sign-in opened before the refresh" : "sign-in opened during the refresh";
            if (canceled != true)
            {
                wrong.Add($"{order}: the cancel answered [{(refusal is null ? canceled : refusal.Message)}] and the refresh kept running");
                rig.Service.Dispose();
                continue;
            }
            await refresh.WaitAsync(TimeSpan.FromSeconds(10));
            string status = LastRun(rig.Tracker).Status;
            if (status != "canceled") wrong.Add($"{order}: the canceled refresh ended {status}");
        }
        Assert.True(wrong.Count == 0,
            "a cancel without an attempt id does not stop the running Epic refresh after a sign-in ran out:\n" + string.Join("\n", wrong));
    }

    // A sign-in that was opened and never sent its code, with its window over.
    private static async Task OpenSignInThatRanOutAsync(EpicSignInMappingTests.Rig rig)
    {
        EpicLoginUrlResponse start = await rig.BeginAsync();
        IntegrationLogin open = rig.Fixture.Epic.ContinueIntegrationLogin(rig.Fixture.Owner, start.AttemptId);
        IntegrationLogin over = rig.Fixture.Epic.SetIntegrationLoginExpiry(open, DateTime.UtcNow.AddSeconds(-1));
        // The service keeps its own copy of the attempt, whose window ends at the same time.
        typeof(EpicMappingService)
            .GetField("_loginAttempt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(rig.Service, over);
    }

    private static void ExpireAccessToken(EpicSignInMappingTests.Rig rig)
    {
        var tokens = (EpicOAuthTokens)typeof(EpicMappingService)
            .GetField("_currentTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rig.Service)!;
        tokens.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
    }

    internal static Task RefreshTask(EpicMappingService service) =>
        (Task)typeof(EpicMappingService)
            .GetField("_currentRefreshTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service)!;

    internal static OperationRun LastRun(UnifiedOperationTracker tracker) =>
        tracker.GetRuns().Runs.OrderBy(run => run.StartedAt).Last();

    private static async Task<bool> IsTokenRenewalAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        (await request.Content!.ReadAsStringAsync(cancellationToken)).Contains("grant_type=refresh_token", StringComparison.Ordinal);

    private static HttpResponseMessage RefusedToken() =>
        new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
}
