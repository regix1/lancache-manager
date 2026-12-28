using System.Data.Common;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The other direction of the drift <see cref="DatabaseResetOfferedTablesTests"/> guards. The full
/// wipe reads its table list off the EF model, and the reset then puts that list back through the
/// hand-maintained allowlist, discarding anything missing from it with no log and no default arm.
/// Map a new entity, forget the allowlist entry, and the endpoint that claims to wipe everything
/// quietly leaves that table full.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetFullWipeTablesTests
{
    [Fact]
    public void EveryTableTheFullWipeResolvesSurvivesResetResolution()
    {
        // Table names are relational metadata: the in-memory provider builds the model without the
        // relational conventions and every GetTableName() comes back null, which silently empties
        // both lists below. No connection is ever opened here - the model is read, not queried.
        using var context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=127.0.0.1;Database=lancache")
                .Options);

        var wiped = DatabaseService.ResolveFullResetTables(context);
        Assert.NotEmpty(wiped);

        var mapped = context.Model.GetEntityTypes()
            .Select(entityType => entityType.GetTableName())
            .Where(tableName => !string.IsNullOrEmpty(tableName))
            .Select(tableName => tableName!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // The reset journal prevents a later start from deleting accounts created after the reset,
        // and DeletedAccounts keeps unfinished sign-in link clean-ups until they finish.
        Assert.Equal(["AccountResets", "DeletedAccounts", "UserAccounts"], mapped.Except(wiped, StringComparer.Ordinal).Order().ToList());

        foreach (var table in wiped)
        {
            Assert.Contains(table, DatabaseService.ResolveResetTables([table]));
        }
    }

    [Fact]
    public async Task EvictionScanCheckpointResetCountsDeletesAndReportsAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var now = DateTime.UtcNow;
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.EvictionScanCheckpoints.AddRange(
                new EvictionScanCheckpoint
                {
                    OperationId = Guid.NewGuid(),
                    Processed = 12,
                    Evicted = 3,
                    UnEvicted = 1,
                    StartedAtUtc = now.AddMinutes(-3),
                    FinalizedAtUtc = now.AddMinutes(-2)
                },
                new EvictionScanCheckpoint
                {
                    OperationId = Guid.NewGuid(),
                    Processed = 5,
                    Evicted = 1,
                    UnEvicted = 0,
                    StartedAtUtc = now.AddMinutes(-1)
                });
            seed.Downloads.Add(new Download
            {
                Service = "steam",
                ClientIp = "192.0.2.10",
                StartTimeUtc = now.AddMinutes(-2),
                EndTimeUtc = now,
                CacheHitBytes = 4096
            });
            await seed.SaveChangesAsync();

            Assert.Equal(
                2,
                await DatabaseService.CountResetTableRowsAsync(
                    seed,
                    "EvictionScanCheckpoints",
                    CancellationToken.None));
        }

        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var recorder = (RecordingNotificationProxy)(object)notifications;
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        await using var serviceContext = new AppDbContext(database.Options);
        var service = new DatabaseService(
            serviceContext,
            notifications,
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            dbContextFactory: new TestDbContextFactory(database.Options),
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: new ServiceCollection().BuildServiceProvider(),
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        var operationId = tracker.RegisterOperation(
            OperationType.DatabaseReset,
            "Database reset",
            new CancellationTokenSource());
        var reset = typeof(DatabaseService).GetMethod(
            "DoResetAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        await ((Task)reset.Invoke(
            service,
            [operationId, new List<string> { "EvictionScanCheckpoints" }, false, CancellationToken.None])!);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        await using (var verify = new AppDbContext(database.Options))
        {
            Assert.Empty(await verify.EvictionScanCheckpoints.AsNoTracking().ToListAsync());
            Assert.Single(await verify.Downloads.AsNoTracking().ToListAsync());
        }

        var cleared = Assert.Single(
            recorder.Invocations
                .Where(call => call.Method == nameof(ISignalRNotificationService.NotifyAllAsync))
                .Where(call => Assert.IsType<string>(call.Args[0]) == SignalREvents.DatabaseResetProgress)
                .Select(call => Assert.IsType<DatabaseResetProgress>(call.Args[1])),
            progress => progress.StageKey == "signalr.dbReset.clearedTable");
        Assert.Equal(
            "EvictionScanCheckpoints",
            Assert.IsType<string>(cleared.Context["tableName"]));
        Assert.Equal(2, Assert.IsType<int>(cleared.Context["count"]));
    }

    // A full reset empties the measured-address hits of host-mode and bridge-mode runs alike, and
    // counts and reports the table like its neighbors.
    [Fact]
    public async Task PrefillAddressProbeResetCountsDeletesAndReportsAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.PrefillAddressProbes.AddRange(
                new PrefillAddressProbe { Token = Guid.NewGuid(), ClientIp = "172.16.2.104", Datasource = "default" },
                new PrefillAddressProbe { Token = Guid.NewGuid(), ClientIp = "172.22.0.1", Datasource = "default" });
            await seed.SaveChangesAsync();

            Assert.Equal(2, await DatabaseService.CountResetTableRowsAsync(seed, "PrefillAddressProbes", CancellationToken.None));
        }

        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var recorder = (RecordingNotificationProxy)(object)notifications;
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        await using var serviceContext = new AppDbContext(database.Options);
        var service = new DatabaseService(
            serviceContext,
            notifications,
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            dbContextFactory: new TestDbContextFactory(database.Options),
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: new ServiceCollection().BuildServiceProvider(),
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        var operationId = tracker.RegisterOperation(
            OperationType.DatabaseReset,
            "Database reset",
            new CancellationTokenSource());
        var reset = typeof(DatabaseService).GetMethod(
            "DoResetAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        await ((Task)reset.Invoke(
            service,
            [operationId, new List<string> { "PrefillAddressProbes" }, false, CancellationToken.None])!);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        await using (var verify = new AppDbContext(database.Options))
        {
            Assert.Empty(await verify.PrefillAddressProbes.AsNoTracking().ToListAsync());
        }
        var cleared = Assert.Single(
            recorder.Invocations
                .Where(call => call.Method == nameof(ISignalRNotificationService.NotifyAllAsync))
                .Where(call => Assert.IsType<string>(call.Args[0]) == SignalREvents.DatabaseResetProgress)
                .Select(call => Assert.IsType<DatabaseResetProgress>(call.Args[1])),
            progress => progress.StageKey == "signalr.dbReset.clearedTable");
        Assert.Equal("PrefillAddressProbes", Assert.IsType<string>(cleared.Context["tableName"]));
        Assert.Equal(2, Assert.IsType<int>(cleared.Context["count"]));
    }

    // An app role that is not a superuser may not set session_replication_role, so the reset must
    // send no such statement.
    [Fact]
    public async Task ResetSendsOnlyStatementsAnOrdinaryRoleMayRunAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.ClientGroups.Add(new ClientGroup
            {
                Nickname = "Living Room",
                Members = { new ClientGroupMember { ClientIp = "192.0.2.20" } }
            });
            await seed.SaveChangesAsync();
        }

        var recorder = new CommandRecorder();
        var recordedOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(recorder)
            .Options;
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        await using var serviceContext = new AppDbContext(database.Options);
        var service = new DatabaseService(
            serviceContext,
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>(),
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            dbContextFactory: new TestDbContextFactory(recordedOptions),
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: new ServiceCollection().BuildServiceProvider(),
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        var operationId = tracker.RegisterOperation(
            OperationType.DatabaseReset,
            "Database reset",
            new CancellationTokenSource());
        var reset = typeof(DatabaseService).GetMethod(
            "DoResetAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        await ((Task)reset.Invoke(
            service,
            [operationId, new List<string> { "ClientGroups" }, false, CancellationToken.None])!);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.Contains(recorder.Commands, command => command.Contains("DELETE FROM \"ClientGroups\"", StringComparison.Ordinal));
        Assert.DoesNotContain(recorder.Commands, command => command.Contains("session_replication_role", StringComparison.OrdinalIgnoreCase));
        await using var verify = new AppDbContext(database.Options);
        Assert.Empty(await verify.ClientGroupMembers.AsNoTracking().ToListAsync());
    }

    // The import reads every log from the first line again after this reset, so rows of runs that
    // ended long before the last marking pass come back and must be marked.
    [Fact]
    public async Task ALogEntriesResetLetsTheNextMarkingPassReadEveryEndedRunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lcm-reset-marking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var database = await TestDatabase.CreateAsync();
            var window = DateTime.UtcNow.AddHours(-2);
            const string container = "172.17.0.2";
            await using (var seed = new AppDbContext(database.Options))
            {
                seed.PrefillSessions.Add(new PrefillSession
                {
                    SessionId = "steam-session",
                    Platform = PrefillPlatform.Steam,
                    CreatedAtUtc = window,
                    LastLoginAtUtc = window,
                    ExpiresAtUtc = window.AddDays(1)
                });
                seed.PrefillRuns.Add(new PrefillRun
                {
                    Id = Guid.NewGuid(),
                    SessionId = "steam-session",
                    DaemonInstanceId = Guid.NewGuid().ToString(),
                    OptionsJson = "{}",
                    SnapshotJson = "{}",
                    ClientAddressesJson = $"[\"{container}\"]",
                    StartedAtUtc = window,
                    CompletedAtUtc = window.AddMinutes(10)
                });
                await seed.SaveChangesAsync();
            }
            var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
            // A pass that read to the end after the run ended: a pass from its cursor skips that run.
            var cursor = await sessions.MarkPrefillRowsAsync("alpha", DateTime.UtcNow, null,
                new Dictionary<Guid, string>(), CancellationToken.None);
            var generation = sessions.MarkingResetGeneration;

            await using var harness = await OperationRepairTests.RepairHarness.CreateAsync(root);
            var configuration = DatabaseResetPreCommitFilesTests.BuildConfiguration(root);
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var datasources = new DatasourceService(configuration, paths, NullLogger<DatasourceService>.Instance);
            await using var resetServices = new ServiceCollection()
                .AddSingleton(harness.Owner)
                .AddSingleton(sessions)
                .BuildServiceProvider();
            await using var serviceContext = new AppDbContext(database.Options);
            var service = new DatabaseService(
                serviceContext,
                DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>(),
                NullLogger<DatabaseService>.Instance,
                paths,
                database.Factory,
                steamKit2Service: null!,
                xboxCatalogMappingService: null!,
                epicMappingService: null!,
                serviceProvider: resetServices,
                cacheManagementService: null!,
                StateTestMethods.CreateStateService(Path.Combine(root, "state")),
                datasources,
                harness.Tracker);
            var operationId = harness.Tracker.RegisterOperation(
                OperationType.DatabaseReset,
                "Database reset",
                new CancellationTokenSource());
            var reset = typeof(DatabaseService).GetMethod(
                "DoResetAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await ((Task)reset.Invoke(
                service,
                [operationId, new List<string> { "LogEntries" }, false, CancellationToken.None])!);
            Assert.Equal(OperationStatus.Completed, harness.Tracker.GetOperation(operationId)!.Status);

            // The reset raised the generation, so the log ingest clears the stored cursors before its next
            // pass; the re-import brings the run's download back, then marks.
            Assert.NotEqual(generation, sessions.MarkingResetGeneration);
            Assert.NotNull(cursor);
            var row = new Download
            {
                Service = "steam",
                ClientIp = container,
                StartTimeUtc = window.AddMinutes(1),
                EndTimeUtc = window.AddMinutes(5),
                CacheMissBytes = 100,
                Datasource = "alpha"
            };
            await using (var seed = new AppDbContext(database.Options))
            {
                seed.Downloads.Add(row);
                await seed.SaveChangesAsync();
            }
            await sessions.MarkPrefillRowsAsync("alpha", DateTime.UtcNow, null,
                new Dictionary<Guid, string>(), CancellationToken.None);

            await using var read = new AppDbContext(database.Options);
            Assert.True(await read.Downloads.Where(d => d.Id == row.Id).Select(d => d.IsPrefill).SingleAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ScheduleHistoryHasCountDeleteAndReportArms()
    {
        var source = ReadSource("Infrastructure", "Services", "System", "DatabaseService.cs");

        Assert.Contains(
            "\"ScheduleExecutions\" => await context.ScheduleExecutions.CountAsync",
            source,
            StringComparison.Ordinal);
        Assert.Contains("case \"ScheduleExecutions\":", source, StringComparison.Ordinal);
        Assert.Contains(
            "context.ScheduleExecutions.ExecuteDeleteAsync",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"ScheduleExecutions\", scheduleExecutionsCount",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ResetLocksDownloadsBeforeLogEntries()
    {
        var source = ReadSource("Infrastructure", "Services", "System", "DatabaseService.cs");
        var transaction = source.IndexOf("using var deleteTransaction", StringComparison.Ordinal);
        var downloadsLock = source.IndexOf(
            "LOCK TABLE \\\"Downloads\\\" IN SHARE ROW EXCLUSIVE MODE",
            transaction,
            StringComparison.Ordinal);
        var logEntriesLock = source.IndexOf(
            "LOCK TABLE \\\"LogEntries\\\" IN SHARE ROW EXCLUSIVE MODE",
            transaction,
            StringComparison.Ordinal);
        var firstMutationBranch = source.IndexOf(
            "foreach (var tableName in orderedTables)",
            transaction,
            StringComparison.Ordinal);

        Assert.True(transaction >= 0);
        Assert.True(downloadsLock > transaction);
        Assert.True(logEntriesLock > downloadsLock);
        Assert.True(firstMutationBranch > logEntriesLock);
    }

    [Fact]
    public void ResetLogEntriesClearsEveryCheckpointMap()
    {
        var stateSource = ReadSource("Infrastructure", "Services", "State", "StateService.cs");
        var method = stateSource.IndexOf("public void ClearLogProcessingPositions()", StringComparison.Ordinal);
        var methodEnd = stateSource.IndexOf("public LogIngestDiagnostics?", method, StringComparison.Ordinal);
        var body = stateSource[method..methodEnd];

        Assert.Contains("state.LogProcessing.Position = 0", body, StringComparison.Ordinal);
        Assert.Contains("DatasourcePositions.Clear()", body, StringComparison.Ordinal);
        Assert.DoesNotContain("DatasourceTotalLines.Clear()", body, StringComparison.Ordinal);
        Assert.Contains("DatasourceSourcePositions.Clear()", body, StringComparison.Ordinal);

        var resetSource = ReadSource("Infrastructure", "Services", "System", "DatabaseService.cs");
        Assert.Contains(
            "if (tablesToClear.Contains(\"LogEntries\"))",
            resetSource,
            StringComparison.Ordinal);
        Assert.Contains("_stateRepository.ClearLogProcessingPositions();", resetSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResettingGameImagesEvictsMemoryCacheOnceAfterCommitAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (AppDbContext seed = new AppDbContext(database.Options))
        {
            seed.GameImages.Add(new GameImage
            {
                AppId = "730",
                Service = "steam",
                ImageData = [1, 2, 3],
                ContentType = "image/jpeg",
                FetchedAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        int evictCalls = 0;
        bool rowPresentAtEvict = false;
        IImageCacheService imageCache = CacheScanGateHarness.CreateProxy<IImageCacheService>((method, _) =>
        {
            if (method.Name == nameof(IImageCacheService.EvictMemoryCache))
            {
                Interlocked.Increment(ref evictCalls);
                using AppDbContext verify = new AppDbContext(database.Options);
                rowPresentAtEvict = verify.GameImages.Any();
            }

            return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        });

        ServiceCollection services = new ServiceCollection();
        services.AddSingleton(imageCache);
        await using ServiceProvider container = services.BuildServiceProvider();

        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        UnifiedOperationTracker tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        await using AppDbContext serviceContext = new AppDbContext(database.Options);
        DatabaseService service = new DatabaseService(
            serviceContext,
            notifications,
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            dbContextFactory: new TestDbContextFactory(database.Options),
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: container,
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        using CancellationTokenSource resetCancellation = new();
        Guid operationId = tracker.RegisterOperation(
            OperationType.DatabaseReset,
            "Database reset",
            resetCancellation);
        MethodInfo reset = typeof(DatabaseService).GetMethod(
            "DoResetAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)reset.Invoke(
            service,
            [operationId, new List<string> { "GameImages" }, false, CancellationToken.None])!;

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(1, evictCalls);
        Assert.False(rowPresentAtEvict);
    }

    [Fact]
    public async Task ResettingAnotherTableDoesNotEvictGameImageMemoryCacheAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        int evictCalls = 0;
        IImageCacheService imageCache = CacheScanGateHarness.CreateProxy<IImageCacheService>((method, _) =>
        {
            if (method.Name == nameof(IImageCacheService.EvictMemoryCache))
            {
                Interlocked.Increment(ref evictCalls);
            }

            return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        });

        ServiceCollection services = new ServiceCollection();
        services.AddSingleton(imageCache);
        await using ServiceProvider container = services.BuildServiceProvider();

        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        UnifiedOperationTracker tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        await using AppDbContext serviceContext = new AppDbContext(database.Options);
        DatabaseService service = new DatabaseService(
            serviceContext,
            notifications,
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            dbContextFactory: new TestDbContextFactory(database.Options),
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: container,
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        using CancellationTokenSource resetCancellation = new();
        Guid operationId = tracker.RegisterOperation(
            OperationType.DatabaseReset,
            "Database reset",
            resetCancellation);
        MethodInfo reset = typeof(DatabaseService).GetMethod(
            "DoResetAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)reset.Invoke(
            service,
            [operationId, new List<string> { "EvictionScanCheckpoints" }, false, CancellationToken.None])!;

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(0, evictCalls);
    }

    private static string ReadSource(params string[] segments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "lancache-manager.sln")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found");
        return File.ReadAllText(Path.Combine([root, "Api", "LancacheManager", .. segments]));
    }

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData commandEvent,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, commandEvent, result, cancellationToken);
        }
    }
}
