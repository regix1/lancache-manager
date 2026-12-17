using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// The service totals, the dashboard summary and the eviction settings save forward the request
/// token, so a browser that goes away stops them instead of querying or waiting for nobody.
/// </summary>
public sealed class StatsControllerCancelTests
{
    private static readonly DbContextOptions<AppDbContext> Unreachable = new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Port=1;Database=cancel_test;Username=u;Password=p;Timeout=1")
        .Options;

    // Nothing listens on port 1: a query that ignores the token tries to connect and fails with a
    // connection error, and only one that observes the canceled token ends in OperationCanceledException.
    [Fact]
    public async Task ACanceledServiceTotalsReadStopsInsteadOfQueryingAsync()
    {
        await using AppDbContext context = new(Unreachable);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Stats(context).GetServicesAsync(cancellationToken: canceled.Token));
    }

    // Nothing listens on port 1, and the dashboard's all-time totals are its first queries: a total that
    // ignores the token tries to connect and fails with a connection error instead of ending as a cancel.
    [Fact]
    public async Task ACanceledDashboardStopsAtItsFirstTotalAsync()
    {
        await using AppDbContext context = new(Unreachable);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Stats(context).DashboardStatsAsync(cancellationToken: canceled.Token));
    }

    // The request is canceled only as the unique-client query starts, after the totals have read their
    // rows, so this checks that query on its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACanceledDashboardStopsAtTheUniqueClientCountAsync(bool forAPeriod)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using CancellationTokenSource request = new();
        UniqueClientQueryCancel cancel = new(request);
        await using AppDbContext context = new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(cancel)
            .Options);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Stats(context).DashboardStatsAsync(
            startTime: forAPeriod ? DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds() : null,
            cancellationToken: request.Token));
        Assert.True(cancel.Reached, "the dashboard never ran its unique-client query");
    }

    // A save that sends no display mode goes straight to the settings lock.
    [Fact]
    public async Task ACanceledEvictionSettingsSaveStopsAtTheSettingsLockAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Stats(context: null!).UpdateEvictionSettingsAsync(
            new UpdateEvictionSettingsRequest { EvictedDataMode = string.Empty },
            canceled.Token));
    }

    private static StatsController Stats(AppDbContext context) => new(
        context,
        clientGroupsRepository: null!,
        DispatchProxy.Create<IStateService, RetroStateProxy>(),
        Options.Create(new ApiOptions()),
        DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
        reconciliationService: null!,
        operationTracker: null!,
        operationQueue: null!,
        capabilityService: null!,
        clientHostnameService: null!,
        eventsService: null!,
        (RustSpeedTrackerService)RuntimeHelpers.GetUninitializedObject(typeof(RustSpeedTrackerService)),
        operationStateService: null!);

    /// <summary>Cancels the request as the unique-client query (the only DISTINCT read) starts.</summary>
    private sealed class UniqueClientQueryCancel(CancellationTokenSource request) : DbCommandInterceptor
    {
        public bool Reached { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData commandEvent, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SELECT DISTINCT", StringComparison.Ordinal))
            {
                Reached = true;
                request.Cancel();
            }

            return base.ReaderExecutingAsync(command, commandEvent, result, cancellationToken);
        }
    }
}
