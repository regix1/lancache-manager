using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using static LancacheManager.Tests.PersistentLoginSessionPinningTests;

namespace LancacheManager.Tests;

public sealed class XboxSavedLoginSettledStateTests
{
    [Fact]
    public async Task UnconfirmedCancelBeforeSavedLoginKeepsLoginSettledAsync()
    {
        using XboxSavedLoginTests.Harness harness = await XboxSavedLoginTests.Harness.CreateAsync("SavedPlayer");
        harness.Session.LoginSettled = true;
        harness.Client.CancelAnswers.Enqueue(false);

        ConflictException refusal = await Assert.ThrowsAsync<ConflictException>(
            () => harness.StartAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal("errors.prefill.loginInProgress", refusal.StageKey);
        Assert.True(
            harness.Session.LoginSettled,
            "Unconfirmed cancel-login before a saved sign-in refused the request without opening a prompt, but left LoginSettled=false.");
    }

    [Fact]
    public async Task OpenPromptBeforeSavedLoginKeepsLoginSettledClearedAsync()
    {
        using XboxSavedLoginTests.Harness harness = await XboxSavedLoginTests.Harness.CreateAsync("SavedPlayer");
        harness.Session.AuthState = DaemonAuthState.PasswordRequired;
        harness.Session.PendingLoginChallenge = NewChallenge("chal-open", "password");
        harness.Session.LoginSettled = false;

        ConflictException refusal = await Assert.ThrowsAsync<ConflictException>(
            () => harness.StartAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal("errors.prefill.loginInProgress", refusal.StageKey);
        Assert.Empty(harness.Client.Calls);
        Assert.False(harness.Session.LoginSettled);
    }
}
