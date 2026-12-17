using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class DataMigrationControllerCancelTests
{
    [Fact]
    public async Task ValidateConnectionAsync_CanceledToken_ThrowsOperationCanceledExceptionAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        DataMigrationController controller = new(
            NullLogger<DataMigrationController>.Instance,
            notifications: null!,
            operationTracker: null!,
            operationQueue: null!,
            configuration: null!,
            conflictChecker: null!,
            historyUpgrade: null!);
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.ValidateConnectionAsync(
                new MigrationConnectionRequest { ConnectionString = database.ConnectionString },
                cts.Token));
    }

    [Fact]
    public async Task GetLogCountAsync_CanceledToken_ThrowsOperationCanceledExceptionAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using AppDbContext context = database.Factory.CreateDbContext();
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        DatabaseService databaseService = new(
            context,
            notifications: null!,
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            database.Factory,
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: services,
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: null!);
        DatabaseController controller = new(
            databaseService,
            NullLogger<DatabaseController>.Instance,
            operationQueue: null!);
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetLogCountAsync(cts.Token));
    }
}
