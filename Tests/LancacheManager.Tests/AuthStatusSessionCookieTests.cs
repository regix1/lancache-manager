using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Covers who GET /api/auth/status hands a session cookie to. Once a session's renewal is due (at most
/// once an hour), it renews the token of the session it resolves and writes the new one back as a cookie,
/// which is what keeps a browser's cookie fresh. An X-Api-Key caller resolves the one session every key
/// caller shares (SessionService._apiKeySession) and holds no token to it, so the same renewal would hand
/// it a cookie for a session it shares with the others and invalidate the cookie an earlier key caller was
/// given.
/// </summary>
// Resolving the two shared sessions writes process-wide static fields while each test here reads a
// database of its own, so this runs in the collection that already serializes the classes touching them.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AuthStatusSessionCookieTests : IDisposable
{
    private const string CookieName = "LancacheManager.Session";

    /// <summary>
    /// The status endpoint also hands out the antiforgery token, which needs the framework's own
    /// antiforgery services rather than the null stand-in the unexercised dependencies get. Nothing
    /// here reads the token; it is the real one so the call under test runs the way it runs in the app.
    /// </summary>
    internal static readonly AntiforgeryToken _antiforgeryToken = new ServiceCollection()
        .AddLogging()
        .AddDataProtection().Services
        .AddAntiforgery()
        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
        .AddSingleton<AntiforgeryToken>()
        .BuildServiceProvider()
        .GetRequiredService<AntiforgeryToken>();

    private readonly string _root;
    private readonly ApiKeyService _apiKeyService;
    private readonly StateService _stateService;

    public AuthStatusSessionCookieTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lcm-auth-status-cookie-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);

        var pathResolver = new TempDirPathResolver(_root);
        var configuration = StateTestMethods.Configuration(_root, authenticationEnabled: true);
        _apiKeyService = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver);
        var encryption = new SecureStateEncryptionService(
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dp-keys"))),
            _apiKeyService,
            NullLogger<SecureStateEncryptionService>.Instance);
        _stateService = new StateService(
            NullLogger<StateService>.Instance,
            pathResolver,
            encryption,
            new SteamAuthStorageService(
                NullLogger<SteamAuthStorageService>.Instance, pathResolver, encryption));

        ResetSharedSessions();
    }

    /// <summary>
    /// The key caller's session is shared with every other key caller and nobody holds its token, so a
    /// cookie for it is both a credential handed to the wrong caller and one the next status call breaks.
    /// The key authenticates each request on its own, so nothing is lost by withholding it.
    /// </summary>
    [Fact]
    public async Task KeyCaller_IsHandedNoSessionCookieAndLeavesTheSharedTokenAlone()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var session = await service.GetOrCreateApiKeySessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(session);
        var storedToken = await StoredTokenHashAsync(database, session!.Id);

        var context = RequestFor(session);
        context.Request.Headers["X-Api-Key"] = _apiKeyService.GetApiKey();

        await MoveClockAsync(database, session!.Id, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await StatusAsync(service, database, context);

        Assert.Null(IssuedSessionCookie(context));
        Assert.Equal(storedToken, await StoredTokenHashAsync(database, session.Id));
    }

    /// <summary>
    /// Rotation is what keeps a browser's cookie moving, and the cookie carrying the new token is the
    /// whole point of it. This is the regression the key-caller rule above could cause.
    /// </summary>
    [Fact]
    public async Task AdminCookieCaller_IsHandedTheRotatedCookie()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);

        await AssertCookieCallerIsRotatedAsync(service, database, created!.Value.RawToken, created.Value.Session);
    }

    /// <summary>
    /// A guest browser holds the same kind of cookie and depends on the same rotation.
    /// </summary>
    [Fact]
    public async Task GuestCookieCaller_IsHandedTheRotatedCookie()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateGuestSessionAsync(new DefaultHttpContext());
        Assert.NotNull(created);

        await AssertCookieCallerIsRotatedAsync(service, database, created!.Value.RawToken, created.Value.Session);
    }

    /// <summary>
    /// A status request can authenticate a guest, wait behind other work in the action, and finish
    /// after that browser has signed in to an account and revoked the guest row. Its response must not
    /// put the dead guest credential back into the browser over the account cookie.
    /// </summary>
    [Fact]
    public async Task RevokedGuestStatus_IsNotReportedAsAuthenticated()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateGuestSessionAsync(new DefaultHttpContext());
        Assert.NotNull(created);

        // The authentication handler resolved this object while the guest was still live. Revocation
        // happens after that point, exactly as it can when an account sign-in overtakes this request.
        var context = RequestFor(created!.Value.Session);
        context.Request.Headers.Cookie = $"{CookieName}={created.Value.RawToken}";
        Assert.True(await service.RevokeSessionAsync(created.Value.Session.Id));

        var status = await StatusAsync(service, database, context);

        Assert.False(status.IsAuthenticated);
        Assert.Null(status.SessionType);
    }

    /// <summary>
    /// The same delayed response must not carry a Set-Cookie header for the revoked guest. Otherwise
    /// response arrival order lets it replace the account cookie that the sign-in already returned.
    /// </summary>
    [Fact]
    public async Task RevokedGuestStatus_IsNotReissued()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateGuestSessionAsync(new DefaultHttpContext());
        Assert.NotNull(created);

        var context = RequestFor(created!.Value.Session);
        context.Request.Headers.Cookie = $"{CookieName}={created.Value.RawToken}";
        Assert.True(await service.RevokeSessionAsync(created.Value.Session.Id));
        await MoveClockAsync(database, created.Value.Session.Id, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        await StatusAsync(service, database, context);

        Assert.Null(IssuedSessionCookie(context));
    }

    /// <summary>
    /// A request carrying both a cookie and the key runs as its cookie session, because the request handler
    /// reads the key only once the cookie has produced nothing (the X-Api-Key branch of
    /// SessionAuthenticationHandler.HandleAuthenticateAsync). The
    /// call site cannot tell those two apart without revalidating the cookie, so it treats the header as the
    /// answer and leaves the session alone. The caller keeps the cookie and the token it arrived with.
    /// </summary>
    [Fact]
    public async Task CookieCallerSendingTheKeyToo_KeepsTheTokenItArrivedWith()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);

        var context = RequestFor(created!.Value.Session);
        context.Request.Headers.Cookie = $"{CookieName}={created.Value.RawToken}";
        context.Request.Headers["X-Api-Key"] = _apiKeyService.GetApiKey();

        await MoveClockAsync(database, created!.Value.Session.Id, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await StatusAsync(service, database, context);

        Assert.Null(IssuedSessionCookie(context));
        Assert.NotNull(await service.ValidateSessionAsync(created.Value.RawToken));
    }

    /// <summary>
    /// With authentication disabled the shared admin session's cookie is the credential every browser
    /// runs on: the hubs and the preferences routes read it, and the request handler sets it on every
    /// response (the SetSessionCookie call in SessionAuthenticationHandler.HandleAuthenticateAsync). Status
    /// renews that token once renewal is due and writes the new cookie back.
    /// </summary>
    [Fact]
    public async Task AuthDisabledCaller_IsHandedACookieWithoutSendingOne()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: false);
        var shared = await service.GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext());
        Assert.NotNull(shared);

        await MoveClockAsync(database, shared!.Value.Session.Id, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        var context = RequestFor(shared.Value.Session);
        await StatusAsync(service, database, context);

        var issued = IssuedSessionCookie(context);
        Assert.NotNull(issued);
        Assert.NotNull(await service.ValidateSessionAsync(issued!));
    }

    /// <summary>
    /// The cookie is HttpOnly so that script cannot read the session token. Answering the same token in
    /// the body of this response undoes that, so the body is checked for the token as a value rather than
    /// for a field by name: a token that reappears under any name is the same leak.
    /// </summary>
    [Fact]
    public async Task CookieCaller_IsAnsweredABodyCarryingNoRawToken()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);

        await MoveClockAsync(database, created!.Value.Session.Id, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        var context = RequestFor(created.Value.Session);
        context.Request.Headers.Cookie = $"{CookieName}={created.Value.RawToken}";

        var status = await StatusAsync(service, database, context);
        var body = JsonSerializer.Serialize(status);

        var issued = IssuedSessionCookie(context);
        Assert.NotNull(issued);
        Assert.DoesNotContain(issued!, body, StringComparison.Ordinal);
        Assert.DoesNotContain(created.Value.RawToken, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStatusReplyTheBrowserNeverReceives_LeavesItSignedIn()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var sessionBefore = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionBefore);
        var firstContext = RequestFor(sessionBefore!);
        firstContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, firstContext);
        Assert.NotNull(IssuedSessionCookie(firstContext));

        // Drop the issued cookie as if the status reply never reached the browser.
        await MoveClockAsync(database, sessionId, TimeSpan.FromSeconds(31));

        var sessionAfter = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionAfter);

        var followUpContext = RequestFor(sessionAfter!);
        followUpContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        var followUpStatus = await StatusAsync(service, database, followUpContext);
        Assert.True(followUpStatus.IsAuthenticated);
    }

    [Fact]
    public async Task TheReplacedToken_KeepsWorkingBrieflyAfterTheNewOneIsFirstUsed()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var sessionBefore = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionBefore);
        var firstContext = RequestFor(sessionBefore!);
        firstContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, firstContext);
        var tokenB = IssuedSessionCookie(firstContext);
        Assert.NotNull(tokenB);

        // Make renewal due before the browser first uses the new cookie, so the overlap status call below
        // reaches the cut-cap check instead of returning early on the renewal timer.
        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        var hashOfB = await StoredTokenHashAsync(database, sessionId);

        Assert.NotNull(await service.ValidateSessionAsync(tokenB!));

        var sessionA = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionA);

        var overlapContext = RequestFor(sessionA!);
        overlapContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        var overlapStatus = await StatusAsync(service, database, overlapContext);
        Assert.True(overlapStatus.IsAuthenticated);
        Assert.Null(IssuedSessionCookie(overlapContext));
        Assert.Equal(hashOfB, await StoredTokenHashAsync(database, sessionId));

        await MoveClockAsync(database, sessionId, TimeSpan.FromSeconds(31));

        Assert.Null(await service.ValidateSessionAsync(tokenA));
        Assert.NotNull(await service.ValidateSessionAsync(tokenB!));
    }

    [Fact]
    public async Task AStatusCallBeforeRenewalIsDue_IssuesNoCookie()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        var sessionA = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionA);
        var earlyContext = RequestFor(sessionA!);
        earlyContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, earlyContext);
        Assert.Null(IssuedSessionCookie(earlyContext));

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var dueContext = RequestFor(sessionA!);
        dueContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, dueContext);
        var tokenB = IssuedSessionCookie(dueContext);
        Assert.NotNull(tokenB);

        var sessionB = await service.ValidateSessionAsync(tokenB!);
        Assert.NotNull(sessionB);
        var hashOfB = await StoredTokenHashAsync(database, sessionId);

        await MoveClockAsync(database, sessionId, TimeSpan.FromSeconds(31));

        var afterContext = RequestFor(sessionB!);
        afterContext.Request.Headers.Cookie = $"{CookieName}={tokenB}";
        await StatusAsync(service, database, afterContext);
        Assert.Null(IssuedSessionCookie(afterContext));
        Assert.Equal(hashOfB, await StoredTokenHashAsync(database, sessionId));
    }

    [Fact]
    public async Task ALostReplyIsRetriedAtTheNextRenewal()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var sessionBefore = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionBefore);
        var firstContext = RequestFor(sessionBefore!);
        firstContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, firstContext);
        var tokenB = IssuedSessionCookie(firstContext);
        Assert.NotNull(tokenB);

        // Drop tokenB and move past the next renewal period.
        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var sessionRetry = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionRetry);
        var retryContext = RequestFor(sessionRetry!);
        retryContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, retryContext);
        var tokenC = IssuedSessionCookie(retryContext);
        Assert.NotNull(tokenC);
        Assert.NotEqual(tokenA, tokenC);
        Assert.NotEqual(tokenB, tokenC);

        // Assert A before C so C's validation is its first use and cuts A's cap to the overlap.
        Assert.NotNull(await service.ValidateSessionAsync(tokenA));
        Assert.NotNull(await service.ValidateSessionAsync(tokenC!));

        await MoveClockAsync(database, sessionId, TimeSpan.FromSeconds(31));

        Assert.Null(await service.ValidateSessionAsync(tokenA));
        Assert.NotNull(await service.ValidateSessionAsync(tokenC!));
    }

    [Fact]
    public async Task ThePreviousToken_StopsAtItsCap()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var sessionBefore = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionBefore);
        var firstContext = RequestFor(sessionBefore!);
        firstContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, firstContext);
        var tokenB = IssuedSessionCookie(firstContext);
        Assert.NotNull(tokenB);

        await MoveClockAsync(database, sessionId, TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1));

        Assert.Null(await service.ValidateSessionAsync(tokenA));
        Assert.NotNull(await service.ValidateSessionAsync(tokenB!));
    }

    [Fact]
    public async Task RenewingAgain_DoesNotExtendThePreviousTokensCap()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var firstSession = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(firstSession);
        var firstContext = RequestFor(firstSession!);
        firstContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, firstContext);
        Assert.NotNull(IssuedSessionCookie(firstContext));

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var secondSession = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(secondSession);
        var secondContext = RequestFor(secondSession!);
        secondContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, secondContext);
        Assert.NotNull(IssuedSessionCookie(secondContext));

        await MoveClockAsync(database, sessionId, TimeSpan.FromDays(30) - TimeSpan.FromHours(1));

        Assert.Null(await service.ValidateSessionAsync(tokenA));
    }

    [Fact]
    public async Task AReplacedTokenPresentedAfterItsCap_IsLoggedWithTheSessionId()
    {
        await using var database = await TestDatabase.CreateAsync();
        var logger = new CapturingLogger<SessionService>();
        var service = new SessionService(
            database.Factory,
            _apiKeyService,
            logger,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            StateTestMethods.Configuration(_root, authenticationEnabled: true));
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var sessionBefore = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionBefore);
        var firstContext = RequestFor(sessionBefore!);
        firstContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, firstContext);
        var tokenB = IssuedSessionCookie(firstContext);
        Assert.NotNull(tokenB);

        await MoveClockAsync(database, sessionId, TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1));

        Assert.Null(await service.ValidateSessionAsync(tokenA));
        Assert.NotNull(await service.ValidateSessionAsync(tokenB!));

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(sessionId.ToString(), warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(tokenA, warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignOut_IsLoggedAtWarning()
    {
        await using var database = await TestDatabase.CreateAsync();
        var logger = new CapturingLogger<SessionService>();
        var service = new SessionService(
            database.Factory,
            _apiKeyService,
            logger,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            StateTestMethods.Configuration(_root, authenticationEnabled: true));
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var sessionId = created!.Value.Session.Id;

        Assert.True(await service.RevokeSessionAsync(sessionId, signedOut: true));

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(sessionId.ToString(), warning.Message, StringComparison.Ordinal);
        Assert.Contains("True", warning.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sign-in, guest-start, sign-out and account setup validate the cookie a second time after the
    /// authentication handler already ran on the same scoped service instance. Each refused request
    /// must still produce a single Warning line.
    /// </summary>
    [Fact]
    public async Task RepeatedValidationOfTheSameRefusedTokenInOneRequest_LogsOneWarning()
    {
        await using var database = await TestDatabase.CreateAsync();
        var logger = new CapturingLogger<SessionService>();
        var service = new SessionService(
            database.Factory,
            _apiKeyService,
            logger,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            StateTestMethods.Configuration(_root, authenticationEnabled: true));

        var revokedCreated = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(revokedCreated);
        var (revokedToken, revokedSession) = revokedCreated!.Value;
        Assert.True(await service.RevokeSessionAsync(revokedSession.Id));
        var beforeRevoked = logger.Entries.Count;

        Assert.Null(await service.ValidateSessionAsync(revokedToken));
        Assert.Null(await service.ValidateSessionAsync(revokedToken));

        var revokedWarning = Assert.Single(
            logger.Entries.Skip(beforeRevoked),
            entry => entry.Level == LogLevel.Warning);
        Assert.Contains(revokedSession.Id.ToString(), revokedWarning.Message, StringComparison.Ordinal);
        LogAssertions.AssertNoTokenLeak(
            logger.Entries.Skip(beforeRevoked), revokedToken, revokedSession.SessionTokenHash);

        var expiredCreated = await service.CreateGuestSessionAsync(new DefaultHttpContext());
        Assert.NotNull(expiredCreated);
        var (expiredToken, expiredSession) = expiredCreated!.Value;
        await using (var context = database.Factory.CreateDbContext())
        {
            var row = await context.UserSessions.FirstAsync(s => s.Id == expiredSession.Id);
            row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
            await context.SaveChangesAsync();
        }
        var beforeExpired = logger.Entries.Count;

        Assert.Null(await service.ValidateSessionAsync(expiredToken));
        Assert.Null(await service.ValidateSessionAsync(expiredToken));

        var expiredWarning = Assert.Single(
            logger.Entries.Skip(beforeExpired),
            entry => entry.Level == LogLevel.Warning);
        Assert.Contains(expiredSession.Id.ToString(), expiredWarning.Message, StringComparison.Ordinal);
        LogAssertions.AssertNoTokenLeak(
            logger.Entries.Skip(beforeExpired), expiredToken, expiredSession.SessionTokenHash);

        var replacedCreated = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(replacedCreated);
        var (replacedToken, replacedSession) = replacedCreated!.Value;
        await MoveClockAsync(database, replacedSession.Id, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        var sessionBeforeRotate = await service.ValidateSessionAsync(replacedToken);
        Assert.NotNull(sessionBeforeRotate);
        var rotateContext = RequestFor(sessionBeforeRotate!);
        rotateContext.Request.Headers.Cookie = $"{CookieName}={replacedToken}";
        await StatusAsync(service, database, rotateContext);
        await MoveClockAsync(database, replacedSession.Id, TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1));
        var beforeReplaced = logger.Entries.Count;

        Assert.Null(await service.ValidateSessionAsync(replacedToken));
        Assert.Null(await service.ValidateSessionAsync(replacedToken));

        var replacedWarning = Assert.Single(
            logger.Entries.Skip(beforeReplaced),
            entry => entry.Level == LogLevel.Warning);
        Assert.Contains(replacedSession.Id.ToString(), replacedWarning.Message, StringComparison.Ordinal);
        LogAssertions.AssertNoTokenLeak(
            logger.Entries.Skip(beforeReplaced), replacedToken, replacedSession.SessionTokenHash);

        var unknownToken = $"unknown-same-request-{Guid.NewGuid():N}";
        var unknownHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(unknownToken)));
        var beforeUnknown = logger.Entries.Count;

        Assert.Null(await service.ValidateSessionAsync(unknownToken));
        Assert.Null(await service.ValidateSessionAsync(unknownToken));

        Assert.Single(
            logger.Entries.Skip(beforeUnknown),
            entry => entry.Level == LogLevel.Warning);
        LogAssertions.AssertNoTokenLeak(logger.Entries.Skip(beforeUnknown), unknownToken, unknownHash);
    }

    /// <summary>
    /// Unknown session cookies can repeat across requests from a stale client or from scanners.
    /// The first refusal writes one Warning with no token text, repeats inside the 5-second hold-off
    /// drop to Debug, and the next refusal after the hold-off writes a Warning again.
    /// </summary>
    [Fact]
    public async Task RepeatedUnknownTokensAcrossRequests_AreHeldOffForFiveSecondsAndResumeAfter()
    {
        await using var database = await TestDatabase.CreateAsync();
        var logger = new CapturingLogger<SessionService>();
        var configuration = StateTestMethods.Configuration(_root, authenticationEnabled: true);
        var firstToken = $"unknown-flood-first-{Guid.NewGuid():N}";
        var firstHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(firstToken)));

        for (var i = 0; i < 25; i++)
        {
            var perRequestService = new SessionService(
                database.Factory,
                _apiKeyService,
                logger,
                _stateService,
                signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                configuration);
            var candidate = i < 15 ? firstToken : $"unknown-scanner-{i}-{Guid.NewGuid():N}";
            Assert.Null(await perRequestService.ValidateSessionAsync(candidate));
        }

        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Equal(24, logger.Entries.Count(entry => entry.Level == LogLevel.Debug));
        LogAssertions.AssertNoTokenLeak(logger.Entries, firstToken, firstHash);

        // Advance past the hold-off without sleeping to confirm it is not a permanent latch.
        var table = Assert.IsType<ConditionalWeakTable<ILogger<SessionService>, StrongBox<DateTime>>>(
            SessionServiceField("_unknownTokenWarningAfterUtc").GetValue(null));
        Assert.True(table.TryGetValue(logger, out var gate));
        gate!.Value = DateTime.MinValue;

        var afterHoldOffService = new SessionService(
            database.Factory,
            _apiKeyService,
            logger,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            configuration);
        Assert.Null(await afterHoldOffService.ValidateSessionAsync(firstToken));

        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Warning));
    }

    /// <summary>
    /// With authentication disabled, a refused cookie is immediately replaced with the shared session
    /// cookie and nobody is signed out, so refused tokens must log no Warning and must not arm the
    /// unknown-token hold-off.
    /// </summary>
    [Fact]
    public async Task RefusedSessionTokensWithAuthDisabled_LogNoWarning()
    {
        await using var database = await TestDatabase.CreateAsync();
        var logger = new CapturingLogger<SessionService>();
        var authOffService = new SessionService(
            database.Factory,
            _apiKeyService,
            logger,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            StateTestMethods.Configuration(_root, authenticationEnabled: false));

        var revokedCreated = await authOffService.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(revokedCreated);
        var (revokedToken, revokedSession) = revokedCreated!.Value;
        Assert.True(await authOffService.RevokeSessionAsync(revokedSession.Id));

        var expiredCreated = await authOffService.CreateGuestSessionAsync(new DefaultHttpContext());
        Assert.NotNull(expiredCreated);
        var (expiredToken, expiredSession) = expiredCreated!.Value;
        await using (var context = database.Factory.CreateDbContext())
        {
            var row = await context.UserSessions.FirstAsync(s => s.Id == expiredSession.Id);
            row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
            await context.SaveChangesAsync();
        }

        var beforeValidation = logger.Entries.Count;
        Assert.Null(await authOffService.ValidateSessionAsync($"unknown-auth-off-{Guid.NewGuid():N}"));
        Assert.Null(await authOffService.ValidateSessionAsync(revokedToken));
        Assert.Null(await authOffService.ValidateSessionAsync(expiredToken));

        Assert.DoesNotContain(
            logger.Entries.Skip(beforeValidation),
            entry => entry.Level == LogLevel.Warning);

        // Confirm the auth-disabled unknown-token check did not arm the hold-off for auth-enabled traffic.
        var authOnService = new SessionService(
            database.Factory,
            _apiKeyService,
            logger,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            StateTestMethods.Configuration(_root, authenticationEnabled: true));
        Assert.Null(await authOnService.ValidateSessionAsync($"unknown-auth-on-{Guid.NewGuid():N}"));

        Assert.Single(logger.Entries.Skip(beforeValidation), entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ARenewalFromTheNewToken_KeepsItWorkingWhenItsFirstUseWasNotRecorded()
    {
        await using var database = await TestDatabase.CreateAsync();
        var service = NewSessionService(database.Factory, authenticationEnabled: true);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var sessionId = created.Value.Session.Id;

        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        var sessionBefore = await service.ValidateSessionAsync(tokenA);
        Assert.NotNull(sessionBefore);
        var firstContext = RequestFor(sessionBefore!);
        firstContext.Request.Headers.Cookie = $"{CookieName}={tokenA}";
        await StatusAsync(service, database, firstContext);
        var tokenB = IssuedSessionCookie(firstContext);
        Assert.NotNull(tokenB);

        // Skip validating tokenB to stand in for a cap cut write that failed, then renew with cookie B.
        await MoveClockAsync(database, sessionId, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        UserSession row;
        await using (var context = database.Factory.CreateDbContext())
        {
            row = await context.UserSessions.AsNoTracking().FirstAsync(s => s.Id == sessionId);
        }

        var renewContext = RequestFor(row);
        renewContext.Request.Headers.Cookie = $"{CookieName}={tokenB}";
        var tokenC = await service.RotateSessionTokenAsync(row, renewContext);

        Assert.NotNull(tokenC);
        Assert.NotEqual(tokenB, tokenC);
        Assert.NotNull(await service.ValidateSessionAsync(tokenB!));
        Assert.Null(await service.ValidateSessionAsync(tokenA));
    }

    [Fact]
    public async Task AReissuedToken_DropsTheSessionsOpenHubConnectionsButNotTheSession()
    {
        await using var database = await TestDatabase.CreateAsync();
        var tracking = new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance);
        var service = new SessionService(
            database.Factory,
            _apiKeyService,
            NullLogger<SessionService>.Instance,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            StateTestMethods.Configuration(_root, authenticationEnabled: true),
            connectionTrackingService: tracking);
        var created = await service.CreateAdminSessionAsync(
            _apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(created);
        var tokenA = created!.Value.RawToken;
        var session = created.Value.Session;

        var beforeAborted = false;
        tracking.RegisterConnection(session.Id, "before", () => beforeAborted = true);

        var reissued = await service.ReissueSessionTokenAsync(session, RequestFor(session));

        Assert.NotNull(reissued);
        Assert.NotEqual(tokenA, reissued);
        Assert.True(beforeAborted);
        Assert.False(tracking.IsDisconnected(session.Id));

        var afterAborted = false;
        tracking.RegisterConnection(session.Id, "after", () => afterAborted = true);
        Assert.False(afterAborted);

        Assert.Null(await service.ValidateSessionAsync(tokenA));
        Assert.NotNull(await service.ValidateSessionAsync(reissued!));
    }

    private static async Task MoveClockAsync(TestDatabase database, Guid sessionId, TimeSpan elapsed)
    {
        await using var context = database.Factory.CreateDbContext();
        var session = await context.UserSessions.FirstAsync(s => s.Id == sessionId);
        if (session.PreviousTokenValidUntilUtc.HasValue)
        {
            session.PreviousTokenValidUntilUtc = session.PreviousTokenValidUntilUtc.Value - elapsed;
        }
        if (session.TokenRenewalDueAtUtc.HasValue)
        {
            session.TokenRenewalDueAtUtc = session.TokenRenewalDueAtUtc.Value - elapsed;
        }

        await context.SaveChangesAsync();
    }

    private async Task AssertCookieCallerIsRotatedAsync(
        SessionService service, TestDatabase database, string rawToken, UserSession session)
    {
        await MoveClockAsync(database, session.Id, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        var context = RequestFor(session);
        context.Request.Headers.Cookie = $"{CookieName}={rawToken}";

        await StatusAsync(service, database, context);

        var issued = IssuedSessionCookie(context);
        Assert.NotNull(issued);
        Assert.NotEqual(rawToken, issued);
        Assert.NotNull(await service.ValidateSessionAsync(issued!));
    }

    /// <summary>
    /// The session the request handler resolved, published the way the handler publishes it.
    /// </summary>
    private static DefaultHttpContext RequestFor(UserSession session)
    {
        var context = new DefaultHttpContext();
        context.Items["Session"] = session;
        return context;
    }

    private async Task<AuthStatusResponse> StatusAsync(
        SessionService service, TestDatabase database, HttpContext context)
    {
        var controller = new AuthController(
            service,
            NullLogger<AuthController>.Instance,
            database.Factory,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            apiKeyService: null!,
            passwordHasher: null!,
            accountLockout: null!,
            identityAuditService: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var result = await controller.GetStatusAsync(_antiforgeryToken);
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        return Assert.IsType<AuthStatusResponse>(ok.Value);
    }

    private static async Task<string> StoredTokenHashAsync(TestDatabase database, Guid sessionId)
    {
        await using var context = database.Factory.CreateDbContext();
        return (await context.UserSessions.AsNoTracking().FirstAsync(s => s.Id == sessionId)).SessionTokenHash;
    }

    private static string? IssuedSessionCookie(HttpContext context) =>
        context.Response.Headers.SetCookie
            .Select(header => header ?? string.Empty)
            .Where(header => header.StartsWith($"{CookieName}=", StringComparison.Ordinal))
            .Select(header => header[$"{CookieName}=".Length..].Split(';')[0])
            .LastOrDefault();

    /// <summary>
    /// The shared auth-disabled session's id is the key the clock and guest refresh-rate preferences
    /// hang off, and its only in-process record is a static that dies with the process. Recording the id
    /// in state.json is what lets a restart adopt the same session instead of minting a new one and
    /// orphaning those preferences, which reset the header on every restart.
    /// </summary>
    [Fact]
    public async Task SharedAuthDisabledSession_KeepsItsIdAcrossARestart()
    {
        await using var database = await TestDatabase.CreateAsync();
        var beforeRestart = await NewSessionService(database.Factory, authenticationEnabled: false)
            .GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext());
        Assert.NotNull(beforeRestart);

        // Everything a restart clears, and nothing it does not: the statics go, state.json stays.
        ResetSharedSessions();

        var afterRestart = await NewSessionService(database.Factory, authenticationEnabled: false)
            .GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext());
        Assert.NotNull(afterRestart);

        Assert.Equal(beforeRestart!.Value.Session.Id, afterRestart!.Value.Session.Id);
        Assert.Equal(beforeRestart.Value.Session.Id, _stateService.GetSharedAdminSessionId());

        // The token is reissued rather than recovered, so the new one works and the old one does not.
        var sessions = NewSessionService(database.Factory, authenticationEnabled: false);
        Assert.NotNull(await sessions.ValidateSessionAsync(afterRestart.Value.RawToken));
        Assert.Null(await sessions.ValidateSessionAsync(beforeRestart.Value.RawToken));
    }

    private SessionService NewSessionService(
        IDbContextFactory<AppDbContext> dbContextFactory, bool authenticationEnabled) =>
        new(
            dbContextFactory,
            _apiKeyService,
            NullLogger<SessionService>.Instance,
            _stateService,
            signalR: DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            StateTestMethods.Configuration(_root, authenticationEnabled));

    /// <summary>
    /// Both shared sessions are held in process-wide statics, so each test starts from the state a freshly
    /// started process has instead of inheriting the previous test's leftovers.
    /// </summary>
    private static void ResetSharedSessions()
    {
        SessionServiceField("_apiKeySession").SetValue(null, null);
        SessionServiceField("_apiKeySessionRetryAfterUtc").SetValue(null, DateTime.MinValue);
        SessionServiceField("_authDisabledAdminSession").SetValue(null, null);
        SessionServiceField("_authDisabledRetryAfterUtc").SetValue(null, DateTime.MinValue);
    }

    private static FieldInfo SessionServiceField(string name) =>
        typeof(SessionService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"SessionService no longer has a static {name}.");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp directory that will not delete is not worth failing a test over.
        }
    }

    private sealed class TempDirPathResolver : PathResolverBase
    {
        private readonly string _basePath;

        public TempDirPathResolver(string basePath) : base(NullLogger.Instance)
        {
            _basePath = basePath;
        }

        protected override string BasePath => _basePath;
        protected override string RustExecutableExtension => string.Empty;

        public override string ResolvePath(string relativePath) => relativePath;
        public override string NormalizePath(string path) => path;
        public override bool IsDockerSocketAvailable() => false;
    }
}
