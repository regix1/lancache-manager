using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A Microsoft sign-in saves the account first and runs the naming pass after it. The banner save inside that
/// pass is best-effort: when it fails the renames are already stored and the account stays saved, so the
/// sign-in ends completed, never failed with the credentials thrown away.
/// </summary>
public partial class XboxScheduledRefreshProgressTests
{
    [Fact]
    public async Task ASignInWhoseNamingPassCannotSaveBannerArtStillSavesTheAccountAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true
        };
        using var harness = await NewNamingPassHarnessAsync(database, auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);

        await harness.Service.StartLoginAsync(null, caller: owner);
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        var (renamedTo, _) = await ReadNamingResultAsync(database);
        Assert.True(renamedTo == "Halo Infinite", $"the naming pass did not save the rename (GameName '{renamedTo}'), so this case proves nothing");

        var ending = Assert.IsType<SignalRNotifications.XboxMappingAuthStateChanged>(
            harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Last());
        var wrong = new List<string>();
        if (ending.Status != OperationStatus.Completed)
        {
            wrong.Add($"the sign-in dialog ended {ending.Status} ('{ending.StageKey}') although Microsoft approved it and "
                + "only the naming pass's banner save failed");
        }

        if (!harness.Service.IsAuthenticated)
        {
            wrong.Add("Xbox reads as signed out after the approved sign-in");
        }

        if (harness.AuthStorage.GetAuthData().RefreshToken != "new-refresh")
        {
            wrong.Add("the approved sign-in's credentials were not stored, so the next start has no Xbox account");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
