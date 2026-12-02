using System.Security.Cryptography;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using static LancacheManager.Tests.AppleSignInHarness;

namespace LancacheManager.Tests;

/// <summary>
/// Apple returns the person with a cross-site form post, and a browser sends no SameSite=Lax cookie with
/// a cross-site post, so that post does not say which session the browser holds. A session another tab
/// of the browser made while the person was on Apple's page is the one the Apple sign-in replaces, and
/// it has to end, the same as for GitHub and OIDC.
///
/// The whole app runs here, with the real Apple OpenID Connect handler. Only Apple's side is faked: its
/// signing key and token endpoint answer on the handler's backchannel. The browser is a cookie jar that
/// sends only SameSite=None cookies on Apple's cross-site post, and follows every redirect the app
/// answers with that stays on this site and inside /api, sending its SameSite=Lax cookies too, since
/// a browser sends those on a top-level GET.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AppleSignInOverNewerSessionTests
{

    // Every session the browser held when the Apple sign-in started (an account, a guest, or none),
    // every session another tab makes, and both orders of that other sign-in and the start of this one.
    public static TheoryData<SessionType?, SessionType, bool> SignInsMadeWhileAtApple()
    {
        var cases = new TheoryData<SessionType?, SessionType, bool>();
        foreach (var heldAtStart in new SessionType?[] { SessionType.Admin, SessionType.Guest, null })
            foreach (var madeMeanwhile in new[] { SessionType.Admin, SessionType.User, SessionType.Guest })
                foreach (var whileAtApple in new[] { true, false })
                    cases.Add(heldAtStart, madeMeanwhile, whileAtApple);
        return cases;
    }

    // One tab starts an Apple sign-in. Before Apple sends the person back, another tab of the same browser
    // signs in, which ends the session the browser held and sets a new cookie. The Apple sign-in then
    // replaces that newer cookie, so no browser holds the newer session any more and the sign-in has to end
    // it. whileAtApple false is the other tab signing in before the Apple sign-in started.
    [Theory]
    [MemberData(nameof(SignInsMadeWhileAtApple))]
    public async Task AppleSignIn_AfterAnotherTabSignedIn_EndsTheSessionTheBrowserHeldWhenAppleSentItBack(
        SessionType? heldAtStart, SessionType madeMeanwhile, bool whileAtApple)
    {
        using var appleKey = RSA.Create(2048);
        var apple = new AppleTokenAnswer(new RsaSecurityKey(appleKey) { KeyId = "apple-test-key" });

        using var host = new EndpointAuthorizationHost();
        using var application = host.Application.WithWebHostBuilder(webHost => webHost.ConfigureTestServices(
            services => apple.Configure(services, AccessService.AppleScheme)));
        using var scope = application.Services.CreateScope();
        var app = scope.ServiceProvider;
        var sessions = app.GetRequiredService<SessionService>();
        var contexts = app.GetRequiredService<IDbContextFactory<AppDbContext>>();

        using var appleSigningKeyPem = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var access = app.GetRequiredService<AccessService>();
        StageApple(access, appleSigningKeyPem);
        var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings("apple", setup: true));
        Assert.True(access.PromotePendingLogin("apple", pending.Revision, AppleIssuer, OwnerSubject));
        app.GetRequiredService<StateService>().UpdateState(state =>
            state.Access.SetupVersion = AccessSettings.RequiredSetupVersion);

        UserAccount NewAccount(string name, SessionType role) => new()
        {
            Id = Guid.NewGuid(),
            Username = $"{name}-{Guid.NewGuid():N}",
            Role = role,
            CreatedAtUtc = DateTime.UtcNow,
            PasswordHash = "not-used-here"
        };
        var deputy = NewAccount("deputy", SessionType.Admin);
        var colleague = NewAccount("colleague", SessionType.Admin);
        var member = NewAccount("member", SessionType.User);
        await using (var context = await contexts.CreateDbContextAsync())
        {
            context.UserAccounts.AddRange(deputy, colleague, member);
            await context.SaveChangesAsync();
        }

        // An account session for the account given, or a guest session when there is none.
        async Task<string> NewSessionAsync(UserAccount? account) => account is null
            ? Assert.NotNull(await sessions.CreateGuestSessionAsync(new DefaultHttpContext())).RawToken
            : (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).RawToken;

        var browser = new BrowserCookies(TimeProvider.System);
        UserSession? held = null;
        if (heldAtStart is { } startKind)
        {
            var token = await NewSessionAsync(startKind == SessionType.Guest ? null : deputy);
            held = Assert.IsType<UserSession>(await sessions.ValidateSessionAsync(token));
            Assert.Equal(startKind, held.SessionType);
            browser.Set(SessionCookieName, token, SameSiteMode.Lax);
        }

        // The other tab signs in: it gets a new session and its cookie, and the session the browser held
        // ends, as the password sign-in and the guest start do.
        UserSession? meanwhile = null;
        async Task OtherTabSignsInAsync()
        {
            var token = await NewSessionAsync(madeMeanwhile switch
            {
                SessionType.Admin => colleague,
                SessionType.User => member,
                _ => null
            });
            meanwhile = Assert.IsType<UserSession>(await sessions.ValidateSessionAsync(token));
            Assert.Equal(madeMeanwhile, meanwhile.SessionType);
            if (held is { SessionType: SessionType.Guest })
                await sessions.EndGuestSessionAsync(held.Id, app);
            else
                await sessions.EndReplacedSessionAsync(held, app);
            browser.Set(SessionCookieName, token, SameSiteMode.Lax);
            held = meanwhile;
        }

        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = Site
        });

        if (!whileAtApple)
            await OtherTabSignsInAsync();

        var state = await ChallengeAsync(client, browser, apple, new LoginStartRequest { LoginId = "apple" });

        // The person is on Apple's page now.
        if (whileAtApple)
            await OtherTabSignsInAsync();
        var replaced = Assert.IsType<UserSession>(meanwhile);

        var (landing, failure) = await AppleSendsThePersonBackAsync(
            client,
            browser,
            AccessService.GetCallbackPath(LoginKind.Apple, setup: false),
            state);

        Assert.True(
            landing == "/",
            $"the Apple sign-in did not land on the app: {failure}");
        var signedIn = await sessions.ValidateSessionAsync(Assert.IsType<string>(browser.Value(SessionCookieName)));
        Assert.True(
            signedIn is not null && signedIn.Id != replaced.Id,
            "after the Apple sign-in the browser does not hold a live session of its own");

        var when = whileAtApple ? "while the person was on Apple's page" : "before the Apple sign-in started";
        var startHeld = heldAtStart switch
        {
            SessionType.Admin => "an Admin account session",
            SessionType.Guest => "a guest session",
            _ => "no session"
        };
        var made = madeMeanwhile == SessionType.Guest ? "guest" : $"{madeMeanwhile} account";
        Assert.True(
            (await sessions.GetSessionByIdAsync(replaced.Id))!.IsRevoked,
            $"the {made} session another tab made {when} (the browser held {startHeld} at the start) is still live after the Apple sign-in replaced the cookie that named it, so no browser holds it and nothing ends it");
    }
}
