using LancacheManager.Controllers;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The sign-in status read forwards the request token to its database calls, so a browser that goes
/// away stops it. Nothing listens on port 1: a call that ignores the token tries to connect and fails
/// with a connection error, and only a call that observes the canceled token ends in
/// OperationCanceledException.
/// </summary>
public sealed class AuthControllerCancelTests
{
    [Fact]
    public async Task ACanceledStatusReadStopsAtItsDownloadCheckAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        var sessions = new SessionService(
            new TestDbContextFactory(AccountsControllerCancelTests.Unreachable),
            apiKeyService: null!,
            NullLogger<SessionService>.Instance,
            stateService: null!,
            signalR: null!,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:EnableAuthentication"] = "false" })
                .Build());
        var controller = new AuthController(
            sessions,
            NullLogger<AuthController>.Instance,
            new TestDbContextFactory(AccountsControllerCancelTests.Unreachable),
            stateService: null!,
            signalR: null!,
            apiKeyService: null!,
            passwordHasher: null!,
            accountLockout: null!,
            identityAuditService: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetStatusAsync(antiforgeryToken: null!, canceled.Token));
    }
}
