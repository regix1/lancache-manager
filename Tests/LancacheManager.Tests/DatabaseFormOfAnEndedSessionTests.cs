using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The form for an external database decides which database the app opens at its next start. The main administrator
/// may send it with a session, and the database it names answers in its own time. Somebody who holds that session's
/// cookie and names a slow database must not get the form through once the owner has ended the session.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DatabaseFormOfAnEndedSessionTests
{
    public enum SessionEnd
    {
        StaysLive,
        Revoked,
        Deleted,
        Expired
    }

    /// <summary>With the API key the form needs no session, so what happens to one changes nothing.</summary>
    [Theory]
    [InlineData(SessionEnd.Revoked, false)]
    [InlineData(SessionEnd.Deleted, false)]
    [InlineData(SessionEnd.Expired, false)]
    [InlineData(SessionEnd.StaysLive, false)]
    [InlineData(SessionEnd.Revoked, true)]
    [InlineData(SessionEnd.Deleted, true)]
    public async Task TheFormIsSavedOnlyForAProofThatStillCountsAsync(SessionEnd end, bool withKey)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
        UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, owner);
        IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = scene.Root;
        IAntiforgery antiforgery = ExternalDatabaseSetupGateTests._antiforgery;
        SetupController form = scene.Controller<SetupController>(
            session,
            paths,
            new AuthenticationHelper(scene.ApiKey, NullLogger<AuthenticationHelper>.Instance),
            antiforgery);
        if (withKey)
        {
            form.Request.Headers["X-Api-Key"] = scene.ApiKey.GetApiKey();
        }
        else
        {
            var page = new DefaultHttpContext();
            AntiforgeryTokenSet tokens = antiforgery.GetAndStoreTokens(page);
            form.Request.Method = HttpMethods.Post;
            form.Request.Headers.Cookie = page.Response.Headers.SetCookie.ToString().Split(';')[0];
            form.Request.Headers[tokens.HeaderName!] = tokens.RequestToken;
        }

        (int? status, bool written) =
            await RecoveryWithAReplacedKeyTests.SaveDatabaseFormAsync(scene, paths, form, () => EndAsync(scene, session.Id, end));

        bool saved = withKey || end == SessionEnd.StaysLive;
        Assert.True(saved ? status == StatusCodes.Status200OK && written : status >= StatusCodes.Status400BadRequest && !written,
            $"{(withKey ? "API key" : "session")}, the session is {end} during the connection test: the form is answered {status}, "
            + $"and the file with the database settings is {(written ? "written" : "not written")}");
    }

    private static async Task EndAsync(SignInModeScene scene, Guid sessionId, SessionEnd end)
    {
        switch (end)
        {
            case SessionEnd.Revoked:
                Assert.True(await scene.Sessions.RevokeSessionAsync(sessionId));
                break;
            case SessionEnd.Deleted:
                Assert.True(await scene.Sessions.DeleteSessionAsync(sessionId));
                break;
            case SessionEnd.Expired:
                DateTime past = DateTime.UtcNow.AddMinutes(-1);
                await using (AppDbContext context = await scene.Database.Factory.CreateDbContextAsync())
                {
                    Assert.Equal(1, await context.UserSessions
                        .Where(session => session.Id == sessionId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.ExpiresAtUtc, past)));
                }
                break;
        }
    }
}
