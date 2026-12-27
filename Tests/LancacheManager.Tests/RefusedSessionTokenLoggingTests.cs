using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using LancacheManager.Core.Interfaces;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// Production logging keeps LancacheManager.Security at Warning, so every refused session token
/// (expired, revoked, or unknown) must log at Warning or above without writing the raw token or
/// its hash into any log line.
/// </summary>
public sealed class RefusedSessionTokenLoggingTests : IDisposable
{
    private const string CookieName = "LancacheManager.Session";
    private readonly string _root;

    public RefusedSessionTokenLoggingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lcm-refused-token-logs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task ExpiredRevokedAndUnknownSessionTokens_EachLogAWarningWithoutTheToken()
    {
        await using var database = await TestDatabase.CreateAsync();
        var configuration = StateTestMethods.Configuration(_root, authenticationEnabled: true);
        var stateService = StateTestMethods.CreateStateService(_root);
        var apiKeyService = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!);
        var serviceLogger = new CapturingLogger<SessionService>();
        var handlerLogger = new CapturingLogger<SessionAuthenticationHandler>();
        var sessionService = new SessionService(
            database.Factory,
            apiKeyService,
            serviceLogger,
            stateService,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            configuration);

        var expiredCreated = await sessionService.CreateGuestSessionAsync(new DefaultHttpContext());
        Assert.NotNull(expiredCreated);
        var (expiredToken, expiredSession) = expiredCreated!.Value;
        await using (var context = database.Factory.CreateDbContext())
        {
            var row = await context.UserSessions.FirstAsync(s => s.Id == expiredSession.Id);
            row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
            await context.SaveChangesAsync();
        }

        var revokedCreated = await sessionService.CreateAdminSessionAsync(
            apiKeyService.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(revokedCreated);
        var (revokedToken, revokedSession) = revokedCreated!.Value;
        Assert.True(await sessionService.RevokeSessionAsync(revokedSession.Id));

        var unknownToken = $"unknown-session-token-{Guid.NewGuid():N}";
        var unknownTokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(unknownToken)));

        var accessService = new AccessService(stateService, configuration, database.Factory);

        var expiredLogs = await PresentRefusedCookieAsync(
            sessionService, accessService, serviceLogger, handlerLogger, expiredToken);
        var revokedLogs = await PresentRefusedCookieAsync(
            sessionService, accessService, serviceLogger, handlerLogger, revokedToken);
        var unknownLogs = await PresentRefusedCookieAsync(
            sessionService, accessService, serviceLogger, handlerLogger, unknownToken);

        LogAssertions.AssertNoTokenLeak(expiredLogs, expiredToken, expiredSession.SessionTokenHash);
        LogAssertions.AssertNoTokenLeak(revokedLogs, revokedToken, revokedSession.SessionTokenHash);
        LogAssertions.AssertNoTokenLeak(unknownLogs, unknownToken, unknownTokenHash);

        var missing = new List<string>();
        if (!expiredLogs.Any(entry =>
                entry.Level >= LogLevel.Warning
                && entry.Message.Contains(expiredSession.Id.ToString(), StringComparison.Ordinal)))
        {
            missing.Add($"expired session {expiredSession.Id}");
        }

        if (!revokedLogs.Any(entry =>
                entry.Level >= LogLevel.Warning
                && entry.Message.Contains(revokedSession.Id.ToString(), StringComparison.Ordinal)))
        {
            missing.Add($"revoked session {revokedSession.Id}");
        }

        if (!unknownLogs.Any(entry => entry.Level >= LogLevel.Warning))
        {
            missing.Add("unknown token");
        }

        Assert.True(
            missing.Count == 0,
            $"Expected a Warning or higher log entry for each refused token, missing: {string.Join(", ", missing)}");
    }

    private static async Task<IReadOnlyList<LogEntry>> PresentRefusedCookieAsync(
        SessionService sessionService,
        AccessService accessService,
        CapturingLogger<SessionService> serviceLogger,
        CapturingLogger<SessionAuthenticationHandler> handlerLogger,
        string rawToken)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton(sessionService);
        services.AddSingleton(accessService);
        await using var serviceScope = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = serviceScope };
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
        context.Request.Headers.Cookie = $"{CookieName}={rawToken}";
        Assert.Equal(rawToken, SessionService.TokenFromCookie(context));

        var handler = new SessionAuthenticationHandler(
            serviceScope.GetRequiredService<IOptionsMonitor<AuthenticationSchemeOptions>>(),
            new SharedSessionEndFailureLogTests.HandlerLogs(handlerLogger),
            UrlEncoder.Default);

        await handler.InitializeAsync(
            new AuthenticationScheme(
                SessionAuthenticationHandler.SchemeName, null, typeof(SessionAuthenticationHandler)),
            context);

        var serviceBefore = serviceLogger.Entries.Count;
        var handlerBefore = handlerLogger.Entries.Count;

        var result = await handler.AuthenticateAsync();

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failure);

        return
        [
            ..serviceLogger.Entries.Skip(serviceBefore),
            ..handlerLogger.Entries.Skip(handlerBefore)
        ];
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Temp cleanup failure does not affect test assertions.
        }
    }
}
