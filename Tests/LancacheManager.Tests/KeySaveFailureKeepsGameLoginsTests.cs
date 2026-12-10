using LancacheManager.Controllers;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// What a key rotation answers must match what it did. A rotation whose new key cannot be written answers 503
/// <c>management.auth.errors.keySaveFailed</c>, which tells the owner "the old key still works and no one was signed
/// out", so the Steam, Epic and Xbox logins and the Steam Web API key saved before the click must still be saved. A
/// rotation whose key was saved but whose stored logins could not be wiped has changed the key, so it answers success
/// with the new key and a notice a clean rotation does not carry.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class KeySaveFailureKeepsGameLoginsTests
{
    [Fact]
    public async Task RotationRefusedForAnUnsavedKey_StillHoldsTheSteamEpicAndXboxLoginsAsync()
    {
        await using var installation = await SignInModeScene.SignedInInstallationAsync();
        var (_, ownerSession) = await OwnerSessionAsync(installation);

        installation.Logins.Seed();
        installation.Logins.Xbox.SaveAuthData(new XboxAuthData
        {
            RefreshToken = "xbox-refresh",
            DeviceKeyPkcs8 = "xbox-device-key",
            DisplayName = "xbox-user"
        });
        installation.Logins.Epic.SaveAuthData(new EpicAuthData
        {
            RefreshToken = "epic-refresh",
            DisplayName = "epic-user"
        });

        // The first read writes the key file the rotation then replaces.
        installation.ApiKey.GetApiKey();
        var keyPath = Path.Combine(installation.Root, "api-key.txt");
        var tempBlocker = keyPath + ".tmp";
        var savedBytes = await File.ReadAllBytesAsync(keyPath);
        // A directory at the key path and at its staging path makes the key write fail every time,
        // with no open handle and no permission change.
        File.Delete(keyPath);
        Directory.CreateDirectory(keyPath);
        Directory.CreateDirectory(tempBlocker);

        var controller = installation.Rotation(ownerSession);
        Exception? thrown;
        try
        {
            thrown = await Record.ExceptionAsync(async () => await controller.RegenerateApiKeyAsync());
        }
        finally
        {
            Directory.Delete(tempBlocker, recursive: true);
            Directory.Delete(keyPath, recursive: true);
            await File.WriteAllBytesAsync(keyPath, savedBytes);
        }

        // Only the answer that says nothing changed is held to that promise.
        if (thrown is not ServiceUnavailableException { StageKey: "management.auth.errors.keySaveFailed" })
        {
            return;
        }

        var steam = installation.Logins.FreshStorage().GetAuthData();
        var lost = new List<string>();
        if (steam.RefreshToken != "token")
        {
            lost.Add("Steam login");
        }
        if (steam.SteamApiKey != "key")
        {
            lost.Add("Steam Web API key");
        }
        if (!installation.Logins.Epic.HasSavedCredentials())
        {
            lost.Add("Epic login");
        }
        if (!installation.Logins.Xbox.HasSavedCredentials())
        {
            lost.Add("Xbox login");
        }

        Assert.True(lost.Count == 0,
            "the rotation answered keySaveFailed (\"no one was signed out\") but wiped: " + string.Join(", ", lost));
    }

    [Fact]
    public async Task RotationWhoseLoginWipeFailsAfterTheKeySave_HandsBackTheNewKeyWithANoticeAsync()
    {
        await using var installation = await SignInModeScene.SignedInInstallationAsync();
        var (_, ownerSession) = await OwnerSessionAsync(installation);
        installation.Logins.Seed();
        var oldKey = installation.ApiKey.GetApiKey();

        // The stored Steam login cannot be deleted, as when its file is locked or read-only.
        installation.Logins.Storage.FailDelete = true;
        Exception? thrown;
        IActionResult? failedWipe = null;
        try
        {
            thrown = await Record.ExceptionAsync(async () =>
                failedWipe = await installation.Rotation(ownerSession).RegenerateApiKeyAsync());
        }
        finally
        {
            installation.Logins.Storage.FailDelete = false;
        }
        var keyAfter = installation.ApiKey.GetApiKey();

        // The same owner rotates again, and this time every wipe finishes.
        var clean = await installation.Rotation(ownerSession).RegenerateApiKeyAsync();

        Assert.True(thrown is null,
            $"a rotation whose login wipe failed answered with {thrown?.GetType().Name} ({(thrown as ApiException)?.StageKey}): "
            + $"the key {(keyAfter == oldKey ? "was not changed" : "was changed")}, and the caller never received the key it needs");
        var answer = Assert.IsType<ApiKeyRegenerateResponse>(Assert.IsType<OkObjectResult>(failedWipe).Value);
        Assert.True(answer.ApiKey == keyAfter && keyAfter != oldKey,
            "the rotation answered success without handing back the key the server now holds");
        var cleanKeys = RotationKeptAccountsNoticeTests.TranslatedKeysIn(Assert.IsType<OkObjectResult>(clean).Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(RotationKeptAccountsNoticeTests.TranslatedKeysIn(answer).Any(key => !cleanKeys.Contains(key)),
            "the rotation whose login wipe failed answered like a clean rotation, with no notice that the stored logins were not cleared");
    }

    internal static async Task<(UserAccount Owner, UserSession Session)> OwnerSessionAsync(SignInModeScene installation)
    {
        var owner = SignInModeScene.Account(
            installation.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        var (_, session) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        return (owner, session);
    }
}
