using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A database reset deletes its rows inside one transaction, and the person reads its ending from whether that
/// transaction committed. A reset that committed has emptied the tables, so a later step that fails (the save of the
/// cleared log positions to state.json on a full disk or a read-only data folder) must not report the reset as failed
/// with "your change was not saved". A reset that did not commit (canceled, or its commit failed) has its rows back,
/// so it must also have every file it would delete with them: the PICS depot JSON that a later scan imports again,
/// and the log processing files in the data folder.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetCommitEndingTests
{
    private const string PicsFile = "pics_depot_mappings.json";
    private const string PositionFile = "position.txt";

    [Fact]
    public async Task AResetWhoseStateSaveFailsAfterItsDeleteCommittedIsNotReportedFailedAsync()
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, DatabaseResetFailedAfterCommitSignsOutTests.FailStateWritesAtCleanupProxy>();
        var sent = (DatabaseResetFailedAfterCommitSignsOutTests.FailStateWritesAtCleanupProxy)(object)notifications;
        await using var scene = await ResetScene.CreateAsync(notifications);
        sent.State = scene.State;
        await using (var seed = await scene.Database.Factory.CreateDbContextAsync())
        {
            seed.LogEntries.Add(new LogEntryRecord
            {
                Service = "steam",
                Url = "/depot/570/chunk/reset",
                ClientIp = "10.0.0.1",
                Timestamp = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        try
        {
            await DatabaseResetSessionsClearedTests.RunResetAsync(scene.Service, scene.OperationId, ["LogEntries"], CancellationToken.None);
        }
        finally
        {
            scene.State.FailWrites = false;
        }

        Assert.True(sent.Armed, "the reset never reported its file cleanup, so the state write failure was never injected");
        Assert.True(scene.RefusedWrites > 0, "no state write was refused after the commit, so the reset never met the failure");
        await using (var read = await scene.Database.Factory.CreateDbContextAsync())
            Assert.False(await read.LogEntries.AnyAsync(), "the log rows are still there, so the delete did not commit before the failure");

        var run = scene.Tracker.GetOperation(scene.OperationId)!;
        var ending = sent.Invocations
            .Select(call => call.Args.ElementAtOrDefault(1))
            .OfType<DatabaseResetProgress>()
            .LastOrDefault(progress => !progress.IsProcessing);
        Assert.True(
            run.Status == OperationStatus.Completed && ending?.Status == OperationStatus.Completed && run.Warnings.Count > 0,
            $"the reset deleted and committed every log row, then the save of the cleared log positions failed, and the card "
            + $"ended {run.Status} on {ending?.StageKey} with {run.Warnings.Count} warning(s), so the person reads that the reset "
            + "failed and their change was not saved while the rows are gone, and is not told the log positions were not reset");
    }

    [Fact]
    public async Task AResetThatDoesNotCommitKeepsEveryFileItWouldDeleteAsync()
    {
        // A reset that nothing stops deletes both files, and names the stages it reports on its way to the commit.
        List<string> stages;
        {
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var sent = (RecordingNotificationProxy)(object)notifications;
            await using var scene = await ResetScene.CreateAsync(notifications);
            var files = WriteResetFiles(scene);
            await DatabaseResetSessionsClearedTests.RunResetAsync(scene.Service, scene.OperationId, ResetTables(), CancellationToken.None);
            var status = scene.Tracker.GetOperation(scene.OperationId)!.Status;
            Assert.True(
                status == OperationStatus.Completed && files.All(file => !File.Exists(file)),
                $"a reset nothing stopped ended {status} and left {string.Join(", ", files.Where(File.Exists).Select(Path.GetFileName))}, "
                + "so these files are not the ones it deletes and this test proves nothing");
            stages = sent.Invocations
                .Select(call => call.Args.ElementAtOrDefault(1))
                .OfType<DatabaseResetProgress>()
                .Where(progress => progress.Status == OperationStatus.Running)
                .Select(progress => progress.StageKey)
                .Distinct()
                .ToList();
        }

        // Every order of the person's Cancel against the two file deletes: at each stage the reset reports, so before,
        // between and after them. Then a commit that fails after both.
        var endings = stages
            .Select(stage => (Name: "Cancel at " + stage, CancelStage: (string?)stage))
            .Append((Name: "The delete's commit fails", CancelStage: (string?)null))
            .ToList();
        var wrong = new List<string>();
        var notCommitted = 0;
        foreach (var (name, cancelStage) in endings)
        {
            var notifications = DispatchProxy.Create<ISignalRNotificationService, DatabaseResetRefetchEventsTests.CancelOrRereadProxy>();
            var sent = (DatabaseResetRefetchEventsTests.CancelOrRereadProxy)(object)notifications;
            await using var scene = await ResetScene.CreateAsync(
                notifications,
                cancelStage is null ? new ResetCommitFault(2, after: false) : null);
            if (cancelStage is not null)
            {
                sent.Cancel = scene.Cancel;
                sent.CancelStageKey = cancelStage;
            }
            var files = WriteResetFiles(scene);

            await DatabaseResetSessionsClearedTests.RunResetAsync(scene.Service, scene.OperationId, ResetTables(), scene.Cancel.Token);

            var status = scene.Tracker.GetOperation(scene.OperationId)!.Status;
            if (status == OperationStatus.Completed)
            {
                continue;
            }
            notCommitted++;
            var gone = files.Where(file => !File.Exists(file)).Select(Path.GetFileName).ToList();
            if (gone.Count > 0)
            {
                wrong.Add($"{name}: the reset ended {status} and rolled its rows back, but it had already deleted "
                    + string.Join(", ", gone));
            }
        }

        Assert.True(notCommitted > 0, "no order ended the reset before its commit, so this test proves nothing");
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // The depot mappings (whose clear deletes the PICS JSON) and the downloads (whose clear deletes the log processing
    // files), cleared together in one transaction.
    private static List<string> ResetTables() => ["SteamDepotMappings", "Downloads"];

    private static List<string> WriteResetFiles(ResetScene scene)
    {
        var pics = Path.Combine(scene.Paths.GetPicsDirectory(), PicsFile);
        var position = Path.Combine(scene.Paths.GetDataDirectory(), PositionFile);
        foreach (var file in new[] { pics, position })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "{}");
        }

        return [pics, position];
    }

    /// <summary>
    /// A reset over its own schema and folder: the shipped DatabaseService with the repair owner the log lock comes
    /// from, a state file whose writes the test can refuse, and, when given, an interceptor on the reset's database
    /// contexts.
    /// </summary>
    internal sealed class ResetScene : IAsyncDisposable
    {
        private readonly string _root;
        private readonly OperationRepairTests.RepairHarness _harness;
        private readonly ServiceProvider _services;
        private readonly AppDbContext _serviceContext;

        private ResetScene(
            string root,
            TestDatabase database,
            IPathResolver paths,
            ScheduledPrefillServiceTests.TestStateService state,
            ConnectionTrackingService connections,
            OperationRepairTests.RepairHarness harness,
            ServiceProvider services,
            AppDbContext serviceContext,
            DatabaseService service,
            CancellationTokenSource cancel,
            Guid operationId)
        {
            _root = root;
            Database = database;
            Paths = paths;
            State = state;
            Connections = connections;
            _harness = harness;
            _services = services;
            _serviceContext = serviceContext;
            Service = service;
            Cancel = cancel;
            OperationId = operationId;
            State.BeforeWrite = () =>
            {
                if (State.FailWrites)
                    RefusedWrites++;
            };
        }

        public TestDatabase Database { get; }
        public IPathResolver Paths { get; }
        public ScheduledPrefillServiceTests.TestStateService State { get; }
        public ConnectionTrackingService Connections { get; }
        public UnifiedOperationTracker Tracker => _harness.Tracker;
        public DatabaseService Service { get; }
        public CancellationTokenSource Cancel { get; }
        public Guid OperationId { get; }
        public int RefusedWrites { get; private set; }

        public static async Task<ResetScene> CreateAsync(ISignalRNotificationService notifications, IInterceptor? interceptor = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "lcm-reset-commit-ending-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var database = await TestDatabase.CreateAsync();
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var configuration = DatabaseResetPreCommitFilesTests.BuildConfiguration(root);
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
            var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, stateService: state);
            var services = new ServiceCollection()
                .AddSingleton(harness.Owner)
                .AddSingleton(new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance))
                .AddSingleton(connections)
                .BuildServiceProvider();
            var contexts = interceptor is null
                ? database.Factory
                : new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(interceptor).Options);
            var serviceContext = new AppDbContext(database.Options);
            var service = new DatabaseService(
                serviceContext,
                notifications,
                NullLogger<DatabaseService>.Instance,
                paths,
                contexts,
                steamKit2Service: null!,
                xboxCatalogMappingService: null!,
                epicMappingService: null!,
                serviceProvider: services,
                cacheManagementService: null!,
                state,
                new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance),
                harness.Tracker);
            var cancel = new CancellationTokenSource();
            var operationId = harness.Tracker.RegisterOperation(OperationType.DatabaseReset, "Database reset", cancel);
            return new ResetScene(root, database, paths, state, connections, harness, services, serviceContext, service, cancel, operationId);
        }

        public async ValueTask DisposeAsync()
        {
            State.FailWrites = false;
            await _serviceContext.DisposeAsync();
            await _services.DisposeAsync();
            await _harness.DisposeAsync();
            await Database.DisposeAsync();
            Cancel.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
