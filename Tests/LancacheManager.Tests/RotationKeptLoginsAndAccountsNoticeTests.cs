using System.Text.Json;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A key rotation can keep the saved Steam, Epic or Xbox logins it was meant to wipe, and it can keep the
/// other accounts it was meant to delete. When both happen, the rotated-key dialog must say both: the answer
/// differs from the answer of a rotation that kept only the accounts and from one that kept only the logins.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RotationKeptLoginsAndAccountsNoticeTests
{
    [Fact]
    public async Task ARotationThatKeepsTheLoginsAndTheAccounts_SaysBothAsync()
    {
        await using var installation = await SignInModeScene.SignedInInstallationAsync();
        var memberId = installation.Logins.Other.AccountId!.Value;
        var owner = SignInModeScene.Account(installation.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner, SignInModeScene.Account(memberId, "member", SessionType.User, mainAdmin: false));
        var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var credentials = installation.Logins.Storage.GetCredentialsFilePath();

        // No saved Steam login is active, and the member's saved login cannot be deleted: only the accounts are kept.
        Assert.False(File.Exists(credentials), "a Steam login was already saved, so the first rotation proves nothing");
        // A folder in place of the member's login file refuses the delete, while the delete of the missing active login succeeds.
        Directory.CreateDirectory(installation.Logins.SavedPath(memberId));
        IActionResult accountsKept = await installation.Rotation(ownerSession).RegenerateApiKeyAsync();
        Assert.True(await MemberExistsAsync(installation, memberId), "the first rotation deleted the member, so it kept no accounts");
        var accountsKeptMessage = Assert.IsType<ApiKeyRegenerateResponse>(Assert.IsType<OkObjectResult>(accountsKept).Value).Message;
        Assert.Contains("Steam", accountsKeptMessage, StringComparison.Ordinal);
        Assert.Contains("Epic", accountsKeptMessage, StringComparison.Ordinal);
        Assert.Contains("Xbox", accountsKeptMessage, StringComparison.Ordinal);

        // The owner's Steam login is saved and cannot be wiped, and no other account is left: only the logins are kept.
        installation.Logins.Seed();
        await using (var remove = await installation.Database.Factory.CreateDbContextAsync())
        {
            await remove.UserAccounts.Where(account => account.Id == memberId).ExecuteDeleteAsync();
        }
        var loginsKept = await RotateWithFailingDeletesAsync(installation, ownerSession);
        Assert.True(File.Exists(credentials), "the second rotation wiped the Steam login, so it kept no logins");

        // Both at once: the Steam login stays saved and the member comes back.
        await installation.SeedAsync(SignInModeScene.Account(memberId, "member", SessionType.User, mainAdmin: false));
        var bothKept = await RotateWithFailingDeletesAsync(installation, ownerSession);
        Assert.True(File.Exists(credentials) && await MemberExistsAsync(installation, memberId), "the third rotation did not keep both, so it proves nothing");

        var accountsOnly = Notice(accountsKept);
        var loginsOnly = Notice(loginsKept);
        var both = Notice(bothKept);
        Assert.True(accountsOnly != loginsOnly, $"the two single notices read alike ({accountsOnly}), so the test proves nothing");
        Assert.True(
            both != accountsOnly && both != loginsOnly,
            "a rotation that kept both the saved game logins and the other accounts answers with the translated keys "
            + both + ", the same as a rotation that kept only "
            + (both == accountsOnly ? "the accounts, so the dialog never says the Steam, Epic or Xbox logins are still stored"
                : "the logins, so the dialog never says the other accounts can still sign in"));
    }

    /// <summary>
    /// With no saved login there is no file to see, so only the delete that throws can tell that the folder refuses
    /// every access and may hold a login.
    /// </summary>
    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARotationWithNoSavedLogin_NamesKeptLoginsOnlyWhenTheFolderRefusesAsync(bool folderRefused)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(installation.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        (_, UserSession ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        string folder = installation.Logins.Epic.GetAuthDirectory();
        Assert.Empty(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
        if (folderRefused)
        {
            // The tests run as root, which no folder mode refuses. A link to itself refuses every path below it.
            Directory.Delete(folder, recursive: true);
            Directory.CreateSymbolicLink(folder, folder);
        }

        try
        {
            OkObjectResult answer = Assert.IsType<OkObjectResult>(await installation.Rotation(ownerSession).RegenerateApiKeyAsync());
            Assert.Equal(
                folderRefused ? "management.auth.rotatedModal.loginsKept" : null,
                Assert.IsType<ApiKeyRegenerateResponse>(answer.Value).StageKey);
        }
        finally
        {
            if (folderRefused)
            {
                File.Delete(folder);
            }
        }
    }

    private static async Task<IActionResult> RotateWithFailingDeletesAsync(SignInModeScene installation, UserSession caller)
    {
        installation.Logins.Storage.FailDelete = true;
        try
        {
            return await installation.Rotation(caller).RegenerateApiKeyAsync();
        }
        finally
        {
            installation.Logins.Storage.FailDelete = false;
        }
    }

    private static async Task<bool> MemberExistsAsync(SignInModeScene installation, Guid memberId)
    {
        await using var read = await installation.Database.Factory.CreateDbContextAsync();
        return await read.UserAccounts.AnyAsync(account => account.Id == memberId);
    }

    /// <summary>The translated keys the dialog receives, in order.</summary>
    private static string Notice(IActionResult answer)
        => JsonSerializer.Serialize(
            RotationKeptAccountsNoticeTests.TranslatedKeysIn(Assert.IsType<OkObjectResult>(answer).Value).Order(StringComparer.Ordinal).ToList());
}
