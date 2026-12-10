using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Once an irreversible delete has landed (a committed database reset or a deleted log file),
/// a state.json write failure during the follow-up position reset must not report the completed
/// action as failed ("your change was not saved"). Both paths report completion with typed
/// warning keys naming what could not be saved.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class PostCommitStateWriteFailureTests
{
    [Fact]
    public async Task DatabaseReset_WhenStateWriteFailsAfterCommit_CompletesWithWarningsInsteadOfFailedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lcm-reset-postcommit-warn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var database = await TestDatabase.CreateAsync();
            var sessionId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            await using (var seed = new AppDbContext(database.Options))
            {
                seed.UserSessions.Add(new UserSession
                {
                    Id = sessionId,
                    SessionTokenHash = "hash-" + sessionId.ToString("N"),
                    SessionType = SessionType.Guest,
                    CreatedAtUtc = now,
                    ExpiresAtUtc = now.AddDays(1),
                    LastSeenAtUtc = now
                });
                await seed.SaveChangesAsync();
            }

            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = "alpha",
                    ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "cache"),
                    ["LanCache:DataSources:0:LogPath"] = Path.Combine(root, "logs"),
                    ["LanCache:DataSources:0:Enabled"] = "false"
                })
                .Build();
            var encryption = new SecureStateEncryptionService(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "dp-keys"))),
                new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, paths),
                NullLogger<SecureStateEncryptionService>.Instance);
            var state = new ScheduledPrefillServiceTests.TestStateService(
                NullLogger<StateService>.Instance,
                paths,
                encryption,
                new SteamAuthStorageService(NullLogger<SteamAuthStorageService>.Instance, paths, encryption));

            var connections = new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connections.RegisterConnection(sessionId, "guest-window", () => closed.TrySetResult());

            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, stateService: state);
            try
            {
                await using var resetServices = new ServiceCollection()
                    .AddSingleton(harness.Owner)
                    .AddSingleton(new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance))
                    .AddSingleton(connections)
                    .BuildServiceProvider();
                var notifications = DispatchProxy.Create<ISignalRNotificationService, DatabaseResetFailedAfterCommitSignsOutTests.FailStateWritesAtCleanupProxy>();
                var sent = (DatabaseResetFailedAfterCommitSignsOutTests.FailStateWritesAtCleanupProxy)(object)notifications;
                sent.State = state;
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
                    [operationId, new List<string> { "UserSessions", "LogEntries" }, false, CancellationToken.None])!);

                Assert.True(sent.Armed, "cleanup progress never fired, so state write failure was not armed");
                await using (var read = new AppDbContext(database.Options))
                    Assert.False(await read.UserSessions.AnyAsync(row => row.Id == sessionId));

                var operation = harness.Tracker.GetOperation(operationId);
                Assert.NotNull(operation);
                Assert.Equal(OperationStatus.Completed, operation!.Status);
                Assert.Contains(operation.Warnings, warning =>
                    warning.StageKey == "common.notifications.warnings.logPositionsNotReset");
                Assert.Contains(operation.Warnings, warning =>
                    warning.StageKey == "common.notifications.warnings.prefillMarkingNotReset");
                Assert.True(closed.Task.IsCompleted);
            }
            finally
            {
                state.FailWrites = false;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteLogFile_WhenStateWriteFailsAfterDelete_ReturnsOkWithWarningStageKeyAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        var logPath = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(logPath, "sixsix");
        fixture.State.SetLogPosition("alpha", 9);
        fixture.State.SetLogTotalLines("alpha", 9);
        var failWritesProperty = fixture.State.GetType().GetProperty("FailWrites")!;
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            var bytes = new FileInfo(path).Length;
            File.Delete(path);
            failWritesProperty.SetValue(fixture.State, true);
            return Task.FromResult(new LogFileDeletionResult(bytes));
        };

        var thrown = await Record.ExceptionAsync(async () =>
        {
            var result = await fixture.Controller.DeleteLogFileAsync("alpha");
            var ok = Assert.IsType<OkObjectResult>(result);
            var response = Assert.IsType<LogFileDeleteResponse>(ok.Value);
            var json = JsonSerializer.SerializeToElement(
                response,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Assert.True(
                json.TryGetProperty("warningStageKey", out var warningKey),
                "LogFileDeleteResponse must carry warningStageKey when position persistence fails");
            Assert.Equal("common.notifications.warnings.logFilePositionsNotSaved", warningKey.GetString());
        });

        Assert.Null(thrown);
        Assert.False(File.Exists(logPath));
    }
}
