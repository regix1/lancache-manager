using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// Deleting every account also ends every session, guests included. When the database refuses that session
/// delete, the accounts are already gone, but a guest who signed in before the delete is still signed in. The
/// owner must be told so by a key both shipped languages translate: a delete that ended every session carries
/// no such key. Each way a person deletes every account is run: the delete-every-account action and the switch to
/// unauthenticated mode.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountWipeSessionsKeptNoticeTests
{
    [Fact]
    public async Task DeletingEveryAccountWhileTheSessionDeleteIsRefused_TellsTheOwnerTheGuestsStaySignedInAsync()
    {
        await using var installation = await SignInModeScene.SignedInInstallationAsync();
        var owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var guest = await installation.Sessions.CreateGuestSessionAsync(new DefaultHttpContext());
        Assert.True(guest is not null, "guest access is off in this installation, so no guest can stay signed in");
        var guestToken = guest.GetValueOrDefault().RawToken;

        // From here the database serves every read and refuses to delete a session row.
        await TestDatabase.RefuseDeletesAsync(installation.Database.Factory, "UserSessions");
        ActionResult<MessageResponse>? refusedAnswer = null;
        Exception? thrown;
        bool guestSignedIn;
        try
        {
            thrown = await Record.ExceptionAsync(async () =>
                refusedAnswer = await installation.Controller<AccountsController>(ownerSession).WipeAccountsAsync());
            guestSignedIn = await installation.Sessions.ValidateSessionAsync(guestToken) is not null;
        }
        finally
        {
            await using var context = await installation.Database.Factory.CreateDbContextAsync();
            await context.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER IF EXISTS refuse_row_delete ON "UserSessions";
                DROP FUNCTION IF EXISTS refuse_row_delete();
                """);
        }

        Assert.True(thrown is null, "with the session delete refused, deleting every account threw " + thrown?.GetType().Name);
        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.True(guestSignedIn, "the guest was signed out by the delete, so the test proves nothing");

        // The delete goes through again, and a new owner deletes every account cleanly.
        var nextOwner = SignInModeScene.Account(Guid.NewGuid(), "next-owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(nextOwner);
        var (_, nextOwnerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), nextOwner);
        var cleanAnswer = await installation.Controller<AccountsController>(nextOwnerSession).WipeAccountsAsync();
        await using (var read = await installation.Database.Factory.CreateDbContextAsync())
            Assert.False(await read.UserSessions.AnyAsync(), "the clean delete left a session, so it is no clean delete to compare with");

        // The stage key as the browser reads it off the wire.
        var refusedBody = Assert.IsAssignableFrom<ObjectResult>(refusedAnswer!.Result).Value;
        var refusedKey = StageKeyOnTheWire(refusedBody);
        var cleanKey = StageKeyOnTheWire(Assert.IsAssignableFrom<ObjectResult>(cleanAnswer.Result).Value);
        Assert.True(
            refusedKey is not null && refusedKey != cleanKey && LocaleKeys.TranslatedInBothLocales(refusedKey),
            "deleting every account while the session delete was refused answers the owner "
            + JsonSerializer.Serialize(refusedBody, JsonSerializerOptions.Web)
            + ", whose stageKey is no translated key a clean delete lacks, so the owner is told every account and session is gone while the guest is still signed in");
    }

    [Fact]
    public async Task TurningSignInOffWhileTheSessionDeleteIsRefused_TellsTheOwnerTheSessionsStayAsync()
    {
        // A clean switch on an installation of its own, to compare the answers with.
        string? cleanKey;
        await using (var clean = await SignInModeScene.SignedInInstallationAsync())
        {
            var cleanAnswer = await SwitchSignInOffAsync(clean);
            await using var read = await clean.Database.Factory.CreateDbContextAsync();
            Assert.False(await read.UserSessions.AnyAsync(), "the clean switch left a session, so it is no clean switch to compare with");
            cleanKey = StageKeyOnTheWire(Assert.IsAssignableFrom<ObjectResult>(cleanAnswer.Result).Value);
        }

        await using var installation = await SignInModeScene.SignedInInstallationAsync();
        Assert.True(
            await installation.Sessions.CreateGuestSessionAsync(new DefaultHttpContext()) is not null,
            "guest access is off in this installation, so no guest session can stay");

        ActionResult<AccessSetupResponse>? refusedAnswer = null;
        Exception? thrown;
        int sessionsLeft;
        try
        {
            // Once the owner is signed in, the database serves every read and refuses to delete a session row.
            thrown = await Record.ExceptionAsync(async () => refusedAnswer = await SwitchSignInOffAsync(
                installation, () => TestDatabase.RefuseDeletesAsync(installation.Database.Factory, "UserSessions")));
            await using var read = await installation.Database.Factory.CreateDbContextAsync();
            sessionsLeft = await read.UserSessions.CountAsync();
        }
        finally
        {
            await using var context = await installation.Database.Factory.CreateDbContextAsync();
            await context.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER IF EXISTS refuse_row_delete ON "UserSessions";
                DROP FUNCTION IF EXISTS refuse_row_delete();
                """);
        }

        Assert.True(thrown is null, "with the session delete refused, turning sign-in off threw " + thrown?.GetType().Name);
        Assert.False(installation.Access.IsAuthenticationEnabled(), "the switch left sign-in on, so the test proves nothing");
        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.True(sessionsLeft > 0, "every session was deleted, so the delete was not refused");

        var refusedBody = Assert.IsAssignableFrom<ObjectResult>(refusedAnswer!.Result).Value;
        var refusedKey = StageKeyOnTheWire(refusedBody);
        Assert.True(
            refusedKey is not null && refusedKey != cleanKey && LocaleKeys.TranslatedInBothLocales(refusedKey),
            "turning sign-in off while the session delete was refused answers the owner "
            + JsonSerializer.Serialize(refusedBody, JsonSerializerOptions.Web)
            + ", whose stageKey is no translated key a clean switch lacks, so the owner is told every account and session is gone while "
            + sessionsLeft + " session(s) remain");
    }

    /// <summary>
    /// The owner signs in, <paramref name="beforeSwitch"/> runs, and the owner confirms the switch to unauthenticated
    /// mode on the one account.
    /// </summary>
    private static async Task<ActionResult<AccessSetupResponse>> SwitchSignInOffAsync(
        SignInModeScene installation, Func<Task>? beforeSwitch = null)
    {
        var owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        if (beforeSwitch is not null)
            await beforeSwitch();
        return await installation.Controller<AccessController>(ownerSession).SetUpAsync(installation.UnauthenticatedSwitchRequest(1));
    }

    private static string? StageKeyOnTheWire(object? answer)
        => JsonSerializer.SerializeToElement(answer, JsonSerializerOptions.Web).TryGetProperty("stageKey", out var key)
            && key.ValueKind == JsonValueKind.String
                ? key.GetString()
                : null;
}
