using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A naming pass whose banner save fails is a failed step, not a failed run: the sign-in or refresh it belongs to
/// names the step in its warning, and a signed-in refresh still reports the backfill step that follows it.
/// </summary>
public partial class XboxScheduledRefreshProgressTests
{
    private const string StepsFailedWarning = "common.notifications.warnings.xboxStepsFailed";

    [Fact]
    public async Task ASignInWhoseNamingPassCannotSaveBannerArtEndsWithAStepWarningAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true
        };
        using var harness = await NewNamingPassHarnessAsync(database, auth);

        await harness.Service.StartLoginAsync(null, caller: new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true));
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

        var (renamedTo, _) = await ReadNamingResultAsync(database);
        Assert.True(renamedTo == "Halo Infinite", $"the naming pass did not save the rename (GameName '{renamedTo}'), so this case proves nothing");

        var terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        var warnings = harness.Tracker.GetOperation(terminal.OperationId)!.Warnings;
        var stepWarning = warnings.SingleOrDefault(warning => warning.StageKey == StepsFailedWarning);
        var wrong = new List<string>();
        if (terminal.Status != OperationStatus.Completed)
        {
            wrong.Add($"the sign-in ended {terminal.Status} ('{terminal.StageKey}') although only its naming pass's banner save failed");
        }

        if (stepWarning is null)
        {
            wrong.Add("the sign-in's run carries no xboxStepsFailed warning, so its card reads as a clean sign-in");
        }
        else if (!Equals(stepWarning.Context["count"], 1))
        {
            wrong.Add($"the sign-in's xboxStepsFailed warning counts {stepWarning.Context["count"]} failed steps, not the 1 naming step");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASignInWhoseTitlesHaveNoPackageEndsWithoutAWarningAndCountsNoneAsync()
    {
        using var answers = new HttpMessageInvoker(new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true,
            OwnedProductIds = ThreeOwnedTitles
        });
        using var auth = new StubHttpMessageHandler((request, cancellationToken) =>
            request.RequestUri!.ToString().StartsWith(XboxAuthConstants.PackageServiceBaseUrl, StringComparison.Ordinal)
                ? Task.FromResult(StubHttpMessageHandler.JsonResponse("""{"PackageFound":false}"""))
                : answers.SendAsync(request, cancellationToken));
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);

        await harness.Service.StartLoginAsync(null, caller: new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true));
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));

        OperationRun run = Assert.Single(harness.Tracker.GetRuns().Runs);
        Assert.Equal("completed", run.Status);
        Assert.Empty(run.Warnings);
        Assert.Equal(0, harness.AuthStorage.GetAuthData().GamesDiscovered);
    }

    [Fact]
    public async Task ASignedInRefreshWhoseNamingPassCannotSaveBannerArtStillReportsTheBackfillStepAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true
        };
        using var harness = await NewNamingPassHarnessAsync(database, auth);

        // The sign-in runs a naming pass and a banner backfill of its own. Hiding the seeded download (an active row is
        // never named) and giving its title a banner leaves both with nothing to save, so the harness's one failing save
        // is still there for the refresh.
        await using (var hold = new AppDbContext(database.Options))
        {
            await hold.Downloads.ExecuteUpdateAsync(setters => setters.SetProperty(d => d.IsActive, true));
            await hold.XboxGameMappings.ExecuteUpdateAsync(setters => setters.SetProperty(m => m.ImageUrl, "//store-images.example.test/held.jpg"));
        }

        await harness.Service.StartLoginAsync(null, caller: new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true));
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        Assert.True(harness.Service.IsAuthenticated, "the sign-in did not complete, so the refresh below would run signed out and send no progress");

        await using (var release = new AppDbContext(database.Options))
        {
            await release.Downloads.ExecuteUpdateAsync(setters => setters.SetProperty(d => d.IsActive, false));
            await release.XboxGameMappings.ExecuteUpdateAsync(setters => setters.SetProperty(m => m.ImageUrl, (string?)null));
        }

        var signInEvents = harness.Notifications.XboxLifecycleEvents().Count;
        await Record.ExceptionAsync(() => harness.Service.RefreshNowAsync());
        await WaitForAsync(() => harness.Notifications.XboxLifecycleEvents().Skip(signInEvents).Any(e => e.IsTerminal));

        var (renamedTo, _) = await ReadNamingResultAsync(database);
        Assert.True(renamedTo == "Halo Infinite", $"the refresh's naming pass did not save the rename (GameName '{renamedTo}'), so this case proves nothing");

        var refresh = harness.Notifications.XboxLifecycleEvents().Skip(signInEvents).ToList();
        Assert.True(
            refresh.Any(e => !e.IsTerminal && e.StageKey == "signalr.xboxMapping.backfilling" && e.PercentComplete == 90),
            "the signed-in refresh sent no 90% backfilling progress after its naming pass failed, so the open card jumps "
            + $"from naming to the end (sent: {string.Join(", ", refresh.Select(e => $"{e.PercentComplete}% {e.StageKey}"))})");
    }
}
