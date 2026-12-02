using System.Security.Cryptography;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using static LancacheManager.Tests.AppleSignInHarness;

namespace LancacheManager.Tests;

/// <summary>
/// Two more Apple sign-in paths through the whole app and the real Apple OpenID Connect handler, with
/// only Apple's side faked (its signing key and token endpoint on the handler's backchannel), and the
/// same browser model as <see cref="AppleSignInOverNewerSessionTests"/>: Apple's cross-site form post
/// carries only SameSite=None cookies, and every redirect the app answers with that stays on this site
/// and inside /api is followed with a GET that carries the rest.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AppleSignInHandoffTests
{

    // The person stays on Apple's page longer than five minutes before Apple posts them back. With or
    // without another tab of the browser signing in meanwhile, the sign-in completes and ends the
    // session the browser holds when Apple sends the person back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppleSignIn_PostedBackAfterMoreThanFiveMinutes_CompletesAndEndsTheSessionTheBrowserHolds(
        bool otherTabSignsInMeanwhile)
    {
        var clock = new MovableClock();
        using var appleKey = RSA.Create(2048);
        var apple = new AppleTokenAnswer(new RsaSecurityKey(appleKey) { KeyId = "apple-test-key" });

        using var host = new EndpointAuthorizationHost();
        using var application = host.Application.WithWebHostBuilder(webHost => webHost.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            apple.Configure(services, AccessService.AppleScheme);
        }));
        // The clock moved below is the one the app's handlers, the Apple cookie included, read.
        Assert.Same(clock, application.Services.GetRequiredService<TimeProvider>());
        Assert.Same(
            clock,
            application.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(AccessService.AppleCookieScheme).TimeProvider);

        using var scope = application.Services.CreateScope();
        var app = scope.ServiceProvider;
        var sessions = app.GetRequiredService<SessionService>();
        var contexts = app.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var access = app.GetRequiredService<AccessService>();
        using var applePrivateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        StageApple(access, applePrivateKey);
        var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings("apple", setup: true));
        Assert.True(access.PromotePendingLogin("apple", pending.Revision, AppleIssuer, OwnerSubject));
        app.GetRequiredService<LancacheManager.Infrastructure.Services.StateService>().UpdateState(state =>
            state.Access.SetupVersion = AccessSettings.RequiredSetupVersion);

        UserAccount NewAccount(string name) => new()
        {
            Id = Guid.NewGuid(),
            Username = $"{name}-{Guid.NewGuid():N}",
            Role = SessionType.Admin,
            CreatedAtUtc = DateTime.UtcNow,
            PasswordHash = "not-used-here"
        };
        var deputy = NewAccount("deputy");
        var colleague = NewAccount("colleague");
        await using (var context = await contexts.CreateDbContextAsync())
        {
            context.UserAccounts.AddRange(deputy, colleague);
            await context.SaveChangesAsync();
        }

        var browser = new BrowserCookies(clock);
        var heldToken = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), deputy)).RawToken;
        var held = Assert.IsType<UserSession>(await sessions.ValidateSessionAsync(heldToken));
        browser.Set(SessionCookieName, heldToken, SameSiteMode.Lax);

        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = Site
        });
        var state = await ChallengeAsync(client, browser, apple, new LoginStartRequest { LoginId = "apple" });

        // The person is on Apple's page. Another tab may sign in, and more than five minutes pass.
        if (otherTabSignsInMeanwhile)
        {
            var newerToken = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), colleague)).RawToken;
            var newer = Assert.IsType<UserSession>(await sessions.ValidateSessionAsync(newerToken));
            await sessions.EndReplacedSessionAsync(held, app);
            browser.Set(SessionCookieName, newerToken, SameSiteMode.Lax);
            held = newer;
        }
        clock.Ahead = TimeSpan.FromMinutes(6);

        var (landing, failure) = await AppleSendsThePersonBackAsync(
            client,
            browser,
            AccessService.GetCallbackPath(LoginKind.Apple, setup: false),
            state);

        var meanwhile = otherTabSignsInMeanwhile ? "another tab signed in meanwhile" : "no other tab signed in";
        Assert.True(
            landing == "/",
            $"an Apple sign-in posted back six minutes after it started ({meanwhile}) did not complete: {failure}");
        var signedIn = await sessions.ValidateSessionAsync(Assert.IsType<string>(browser.Value(SessionCookieName)));
        Assert.True(
            signedIn is not null && signedIn.Id != held.Id,
            $"after an Apple sign-in posted back six minutes after it started ({meanwhile}) the browser does not hold a live session of its own");
        Assert.True(
            (await sessions.GetSessionByIdAsync(held.Id))!.IsRevoked,
            $"the session the browser held when Apple posted the person back six minutes after the start ({meanwhile}) is still live after the Apple sign-in replaced its cookie, so no browser holds it and nothing ends it");
    }

    // External-database setup: the account database does not exist yet, so the owner's Apple sign-in
    // waits for it. The browser used the app at this address before and still holds that session's
    // cookie, and the sign-in must finish setup without reading the database for it.
    [Fact]
    public async Task AppleOwnerSignIn_DuringDatabaseSetupWithAnOldSessionCookie_FinishesSetupWithoutTheDatabase()
    {
        using var appleKey = RSA.Create(2048);
        var apple = new AppleTokenAnswer(new RsaSecurityKey(appleKey) { KeyId = "apple-test-key" });

        using var host = new EndpointAuthorizationHost();
        using var application = host.Application.WithWebHostBuilder(webHost => webHost.ConfigureTestServices(services =>
        {
            // The database that does not exist: every read or write of it throws.
            services.AddSingleton<IDbContextFactory<AppDbContext>>(new ThrowingDbContextFactory());
            apple.Configure(services, AccessService.AppleSetupScheme);
        }));
        var app = application.Services;
        Assert.True(app.GetRequiredService<IConfiguration>().GetValue<bool>("Runtime:DatabaseSetupPending"));
        var access = app.GetRequiredService<AccessService>();
        using var applePrivateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        StageApple(access, applePrivateKey);
        var pending = Assert.IsType<OidcSettings>(access.GetLoginSettings("apple", setup: true));
        Assert.True(access.CanDeferOidcAccount("apple", pending.Revision));

        var browser = new BrowserCookies(TimeProvider.System);
        browser.Set(SessionCookieName, "session-from-before-the-database-move", SameSiteMode.Lax);
        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = Site
        });
        var state = await ChallengeAsync(client, browser, apple, new LoginStartRequest
        {
            LoginId = "apple",
            Setup = true,
            ApiKey = app.GetRequiredService<ApiKeyService>().GetApiKey()
        });

        var (landing, failure) = await AppleSendsThePersonBackAsync(
            client,
            browser,
            AccessService.GetCallbackPath(LoginKind.Apple, setup: true),
            state);

        Assert.True(
            landing == "/?accessSetup=1&loginTest=success&loginId=apple",
            $"the Apple owner sign-in during external-database setup from a browser with an old session cookie did not finish setup: {failure}");
        Assert.Null(access.GetLoginSettings("apple", setup: true));
    }

    /// <summary>The system clock moved forward by <see cref="Ahead"/>, for the app and the browser alike.</summary>
    private sealed class MovableClock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + Ahead;
    }
}
