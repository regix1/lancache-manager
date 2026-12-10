using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A database reset must not delete PICS JSON, data-directory files, or overwrite saved log
/// positions before its delete transaction passes the final cancel check and commits.
/// A committed Downloads-only reset still cleans up the data-directory files after commit.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetPreCommitFilesTests
{
    private static readonly string[] CleanupFiles =
    [
        "position.txt",
        "performance_data.json",
        "processing.marker",
        "rust_progress.json"
    ];

    [Fact]
    public async Task DatabaseReset_CanceledBeforeCommit_PreservesPicsJsonCleanupFilesAndLogPositionsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lcm-reset-precommit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var database = await TestDatabase.CreateAsync();
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            Directory.CreateDirectory(paths.GetPicsDirectory());
            Directory.CreateDirectory(paths.GetDataDirectory());

            var picsJsonPath = Path.Combine(paths.GetPicsDirectory(), "pics_depot_mappings.json");
            await File.WriteAllTextAsync(picsJsonPath, "{\"mappings\":[]}");
            foreach (var file in CleanupFiles)
            {
                await File.WriteAllTextAsync(Path.Combine(paths.GetDataDirectory(), file), "seeded");
            }

            var configuration = BuildConfiguration(root);
            var state = CreateStateService(root, configuration, paths);
            state.SetLogPosition("alpha", 42);
            state.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 42 });

            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, stateService: state);
            await using var resetServices = new ServiceCollection()
                .AddSingleton(harness.Owner)
                .AddSingleton(new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance))
                .BuildServiceProvider();

            using var cancel = new CancellationTokenSource();
            var notifications = DispatchProxy.Create<ISignalRNotificationService, DatabaseResetRefetchEventsTests.CancelOrRereadProxy>();
            var sent = (DatabaseResetRefetchEventsTests.CancelOrRereadProxy)(object)notifications;
            sent.Cancel = cancel;
            sent.CancelStageKey = "signalr.dbReset.clearedDepotMappings";

            await using var serviceContext = new AppDbContext(database.Options);
            var service = new DatabaseService(
                serviceContext,
                notifications,
                NullLogger<DatabaseService>.Instance,
                paths,
                database.Factory,
                steamKit2Service: null!,
                xboxCatalogMappingService: null!,
                epicMappingService: null!,
                serviceProvider: resetServices,
                cacheManagementService: null!,
                state,
                new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance),
                harness.Tracker);
            var operationId = harness.Tracker.RegisterOperation(
                OperationType.DatabaseReset,
                "Database reset",
                cancel);
            var reset = typeof(DatabaseService).GetMethod("DoResetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            await ((Task)reset.Invoke(
                service,
                [operationId, new List<string> { "LogEntries", "Downloads", "SteamDepotMappings" }, false, cancel.Token])!);

            Assert.True(cancel.IsCancellationRequested, "depot mappings progress never fired, so cancel did not run before commit");
            Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(operationId)!.Status);
            Assert.True(File.Exists(picsJsonPath), "pics_depot_mappings.json was deleted before commit");
            foreach (var file in CleanupFiles)
            {
                Assert.True(
                    File.Exists(Path.Combine(paths.GetDataDirectory(), file)),
                    $"{file} was deleted before commit");
            }
            Assert.Equal(42, state.GetLogPosition("alpha"));
            Assert.Equal(42, state.GetLogSourcePositions("alpha")["access.log"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DatabaseReset_DownloadsOnlyCompleted_DeletesCleanupFilesAfterCommitAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lcm-reset-downloads-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var database = await TestDatabase.CreateAsync();
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            Directory.CreateDirectory(paths.GetDataDirectory());
            foreach (var file in CleanupFiles)
            {
                await File.WriteAllTextAsync(Path.Combine(paths.GetDataDirectory(), file), "seeded");
            }

            var configuration = BuildConfiguration(root);
            var state = CreateStateService(root, configuration, paths);
            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, stateService: state);
            await using var resetServices = new ServiceCollection()
                .AddSingleton(harness.Owner)
                .AddSingleton(new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance))
                .BuildServiceProvider();

            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            await using var serviceContext = new AppDbContext(database.Options);
            var service = new DatabaseService(
                serviceContext,
                notifications,
                NullLogger<DatabaseService>.Instance,
                paths,
                database.Factory,
                steamKit2Service: null!,
                xboxCatalogMappingService: null!,
                epicMappingService: null!,
                serviceProvider: resetServices,
                cacheManagementService: null!,
                state,
                new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance),
                harness.Tracker);
            var operationId = harness.Tracker.RegisterOperation(
                OperationType.DatabaseReset,
                "Database reset",
                new CancellationTokenSource());
            var reset = typeof(DatabaseService).GetMethod("DoResetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            await ((Task)reset.Invoke(
                service,
                [operationId, new List<string> { "Downloads" }, false, CancellationToken.None])!);

            Assert.Equal(OperationStatus.Completed, harness.Tracker.GetOperation(operationId)!.Status);
            foreach (var file in CleanupFiles)
            {
                Assert.False(
                    File.Exists(Path.Combine(paths.GetDataDirectory(), file)),
                    $"{file} was not deleted after committed Downloads reset");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static IConfiguration BuildConfiguration(string root) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "cache"),
                ["LanCache:DataSources:0:LogPath"] = Path.Combine(root, "logs"),
                ["LanCache:DataSources:0:Enabled"] = "false"
            })
            .Build();

    private static ScheduledPrefillServiceTests.TestStateService CreateStateService(
        string root,
        IConfiguration configuration,
        IPathResolver paths)
    {
        var encryption = new SecureStateEncryptionService(
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "dp-keys"))),
            new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, paths),
            NullLogger<SecureStateEncryptionService>.Instance);
        return new ScheduledPrefillServiceTests.TestStateService(
            NullLogger<StateService>.Instance,
            paths,
            encryption,
            new SteamAuthStorageService(NullLogger<SteamAuthStorageService>.Instance, paths, encryption));
    }
}
