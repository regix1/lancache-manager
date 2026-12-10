using System.Text.Json;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A key rotation saves the new key before it ends the sessions opened against the old one. When the
/// database refuses that session delete, the key is already changed, so the owner must still get it in the
/// answer, and the answer must say, by a key both shipped languages translate, that the sessions were not
/// ended: a clean rotation carries no such key.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RotationSessionWipeRefusedTests
{
    [Fact]
    public async Task ARotationWhoseSessionDeleteIsRefused_HandsOverTheNewKeyAndSaysTheSessionsStayAsync()
    {
        await using var installation = await SignInModeScene.SignedInInstallationAsync();
        var owner = SignInModeScene.Account(installation.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var keyBefore = installation.ApiKey.GetApiKey();

        // From here the database serves every read and refuses to delete a session row.
        await TestDatabase.RefuseDeletesAsync(installation.Database.Factory, "UserSessions");

        IActionResult? refusedAnswer = null;
        var thrown = await Record.ExceptionAsync(async () => refusedAnswer = await installation.Rotation(ownerSession).RegenerateApiKeyAsync());
        var savedKey = installation.ApiKey.GetApiKey();
        Assert.True(savedKey != keyBefore, "the rotation saved no new key, so the test proves nothing");
        await using (var read = await installation.Database.Factory.CreateDbContextAsync())
            Assert.True(await read.UserSessions.AnyAsync(session => session.Id == ownerSession.Id), "the owner's session was deleted, so the delete was not refused");
        Assert.True(
            thrown is null,
            "with the session delete refused, the rotation threw " + thrown?.GetType().Name + " (" + thrown?.Message
            + "), which the app answers with 500: the new key was already saved and is printed only to the server log, so the owner never sees it, and every old session stays signed in");
        var refused = Assert.IsType<ApiKeyRegenerateResponse>(Assert.IsType<OkObjectResult>(refusedAnswer).Value);
        Assert.True(refused.ApiKey == savedKey, "the answer carries a key other than the one now saved, so the owner cannot sign back in with it");

        // The delete goes through again, and the same owner rotates cleanly.
        await using (var context = await installation.Database.Factory.CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlRawAsync("""DROP TRIGGER refuse_row_delete ON "UserSessions";""");
        }
        var cleared = await installation.Rotation(ownerSession).RegenerateApiKeyAsync();
        await using (var read = await installation.Database.Factory.CreateDbContextAsync())
            Assert.False(await read.UserSessions.AnyAsync(), "the clean rotation left a session, so it is no clean rotation to compare with");

        var clearedKeys = RotationKeptAccountsNoticeTests.TranslatedKeysIn(Assert.IsType<OkObjectResult>(cleared).Value).ToHashSet(StringComparer.Ordinal);
        var notice = RotationKeptAccountsNoticeTests.TranslatedKeysIn(refused).Where(key => !clearedKeys.Contains(key)).ToList();
        Assert.True(
            notice.Count > 0,
            "a rotation that could not end the sessions answers the owner "
            + JsonSerializer.Serialize(refused, JsonSerializerOptions.Web)
            + ", which carries no translated key a clean rotation lacks, so the dialog says every session was ended while every old session is still signed in");
    }
}
