using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The account reads forward the request token to their database calls, so a browser that goes away
/// stops them. Nothing listens on port 1: a call that ignores the token tries to connect and fails with
/// a connection error, and only a call that observes the canceled token ends in OperationCanceledException.
/// </summary>
public sealed class AccountsControllerCancelTests
{
    internal static readonly DbContextOptions<AppDbContext> Unreachable = new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Port=1;Database=cancel_test;Username=u;Password=p;Timeout=1")
        .Options;

    [Fact]
    public async Task ACanceledAccountListStopsInsteadOfQueryingAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Accounts().GetAccountsAsync(canceled.Token));
    }

    [Fact]
    public async Task ACanceledAccountReadStopsInsteadOfQueryingAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Accounts().GetAccountAsync(Guid.NewGuid(), canceled.Token));
    }

    private static AccountsController Accounts() =>
        new(
            new TestDbContextFactory(Unreachable),
            passwordHasher: null!,
            sessionService: null!,
            identityAuditService: null!,
            accountLockout: null!,
            notifications: null!,
            NullLogger<AccountsController>.Instance,
            accessService: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
}
