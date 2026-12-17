using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The speed history read forwards the request token, so a browser that goes away stops it instead of
/// querying for nobody.
/// </summary>
public sealed class SpeedsControllerCancelTests
{
    // Nothing listens on port 1: a query that ignores the token tries to connect and fails with a
    // connection error, and only one that observes the canceled token ends in OperationCanceledException.
    [Fact]
    public async Task ACanceledSpeedHistoryReadStopsInsteadOfQueryingAsync()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=cancel_test;Username=u;Password=p;Timeout=1")
            .Options;
        var controller = new SpeedsController(
            null!,
            new TestDbContextFactory(options),
            DispatchProxy.Create<IStateService, RetroStateProxy>(),
            null!);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetSpeedHistoryAsync(60, canceled.Token));
    }
}
