using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The download reads forward the request token, so a browser that goes away stops them. Nothing listens on port 1: a query that ignores the token tries to connect and
/// fails with a connection error, and only one that observes the canceled token ends in
/// OperationCanceledException.
/// </summary>
public sealed class DownloadsControllerCancelTests
{
    private static readonly DbContextOptions<AppDbContext> Unreachable = new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Port=1;Database=cancel_test;Username=u;Password=p;Timeout=1")
        .Options;

    [Fact]
    public async Task ACanceledDownloadReadStopsInsteadOfQueryingAsync()
    {
        await using AppDbContext context = new(Unreachable);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Downloads(context).GetByIdAsync(1, canceled.Token));
    }

    [Fact]
    public async Task ACanceledBatchEventReadStopsInsteadOfQueryingAsync()
    {
        await using AppDbContext context = new(Unreachable);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Downloads(context).GetBatchEventsAsync(new BatchDownloadEventsRequest { DownloadIds = [1, 2] }, canceled.Token));
    }

    [Fact]
    public async Task ACanceledDownloadListWithEventsStopsInsteadOfQueryingAsync()
    {
        await using AppDbContext context = new(Unreachable);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Downloads(context).GetWithEventsAsync(cancellationToken: canceled.Token));
    }

    [Fact]
    public async Task ACanceledGroupMemberReadStopsInsteadOfQueryingAsync()
    {
        await using AppDbContext context = new(Unreachable);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Downloads(context).GetByIdsAsync(new BatchDownloadEventsRequest { DownloadIds = [1, 2] }, canceled.Token));
    }

    private static DownloadsController Downloads(AppDbContext context) => new(
        context,
        DispatchProxy.Create<IStateService, RetroStateProxy>(),
        DispatchProxy.Create<IEventsService, NullReturningProxy>(),
        NullLogger<DownloadsController>.Instance);
}
