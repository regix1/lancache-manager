using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A new install skips the log history from before its first start. When its log folder hung at that start, the
/// starting line is counted a minute later. A game, service or unmapped file removal that reads the logs in that
/// minute, and the repair of a log removal a restart cut off, leave the old lines unread.
/// </summary>
public sealed class RemovalInTheRetryMinuteTests : IDisposable
{
    private const int OldLines = 4;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-removal-retry-minute-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(OperationType.GameRemoval, false)]
    [InlineData(OperationType.GameRemoval, true)]
    [InlineData(OperationType.ServiceRemoval, false)]
    [InlineData(OperationType.ServiceRemoval, true)]
    public async Task ACacheRemovalReadsNoLineFromBeforeTheFirstStartAsync(OperationType type, bool counted)
    {
        await using RemovalRepairHarness harness = await RemovalRepairHarness.CreateProducerAsync(_root, type);
        harness.Rust.BetaSucceeds = true;
        await using (AppDbContext seed = harness.Rust.Contexts.CreateDbContext())
        {
            // A service with no logged download is removed without a log step.
            RemovalLogStepTests.AddRow(seed, "alpha", "steam", steamAppId: 570, depotId: 1, "/depot/1/alpha");
            RemovalLogStepTests.AddRow(seed, "beta", "steam", steamAppId: 570, depotId: 1, "/depot/1/beta");
            await seed.SaveChangesAsync(CancellationToken.None);
        }
        await WriteLogAsync(Path.Combine(_root, "alpha-logs"));
        StartWithAHungLogFolder(harness.State, "alpha", counted);
        await using ServiceProvider services = ImportServices(harness.Owner);
        RustLogProcessorService processor = harness.CreateLogProcessor(CountingHelper(_root), services);
        ConcurrentQueue<long> importStarts = ReadThrough(
            harness.Importer, processor, "alpha", Path.Combine(_root, nameof(IPathResolver.GetOperationsDirectory)));

        // The import has no child to run here, so the removal can end refused; only where the import starts matters.
        _ = await Record.ExceptionAsync(() => type == OperationType.GameRemoval
            ? RemovalRepairHarness.RemoveSteamGameTrackedAsync(
                harness.Manager, harness.Tracker, harness.NotificationService, steamAppId: 570)
            : RemovalRepairHarness.RemoveServiceTrackedAsync(
                harness.Manager, harness.Tracker, harness.NotificationService, "steam"));

        AssertOldLinesStayUnread(importStarts, harness.State, "alpha", counted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnmappedFileRemovalReadsNoLineFromBeforeTheFirstStartAsync(bool counted)
    {
        await using UnmappedFileRemovalTests.Run run = await UnmappedFileRemovalTests.Run.CreateAsync();
        await run.Repairs.Owner.StartAsync(CancellationToken.None);
        await WriteLogAsync(run.Datasource.LogPath);
        StartWithAHungLogFolder(run.Repairs.StateService, run.Datasource.Name, counted);
        await using ServiceProvider services = ImportServices(run.Repairs.Owner);
        string operations = run.Paths.GetOperationsDirectory();
        Directory.CreateDirectory(operations);
        var processor = new RustLogProcessorService(
            NullLogger<RustLogProcessorService>.Instance,
            run.Paths,
            run.Notifications,
            run.Repairs.StateService,
            services,
            new LogsControllerRustFileOperationsTests.FakeRustProcessHelper(run.Paths) { CountHandler = CountAsync },
            run.Datasources,
            run.Repairs.Tracker,
            TimeProvider.System);
        ConcurrentQueue<long> importStarts = ReadThrough(run.Importer, processor, run.Datasource.Name, operations);

        await run.RemoveAsync();

        AssertOldLinesStayUnread(importStarts, run.Repairs.StateService, run.Datasource.Name, counted);
    }

    [Fact]
    public async Task TheRepairOfAnInterruptedLogRemovalLeavesTheOldLinesUnreadAsync()
    {
        Guid removalId = Guid.NewGuid();
        await using (OperationRepairTests.DispatchHarness stopped = await OperationRepairTests.DispatchHarness.CreateAsync(_root))
        {
            string logs = stopped.Datasources.GetDatasource("alpha")!.LogPath;
            await WriteLogAsync(logs);
            StartWithAHungLogFolder(stopped.State, "alpha", counted: false);
            await stopped.Owner.PrepareRepairAsync(
                new OperationRepair
                {
                    Id = removalId,
                    Type = OperationType.LogRemoval,
                    Name = "Log Removal",
                    StartedAt = DateTime.UtcNow,
                    LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = "alpha" },
                    Sources =
                    [
                        new OperationRepairSource
                        {
                            Datasource = "alpha",
                            LogRoot = logs,
                            ResetLogPositions = true,
                            RefreshDownloads = true
                        }
                    ]
                },
                CancellationToken.None);
            await stopped.Owner.StartWorkAsync(removalId, "alpha", CancellationToken.None);
            // The app stops inside the rewrite, so the next start redoes the log step.
            await stopped.Owner.MarkLogRewriteStartedAsync(removalId, "alpha");
        }

        OperationRepairTests.DispatchHarness? restarted = null;
        restarted = await OperationRepairTests.DispatchHarness.CreateAsync(
            _root,
            start: false,
            registrations: services => services
                .AddSingleton(container => new RustLogProcessorService(
                    NullLogger<RustLogProcessorService>.Instance,
                    restarted!.Paths,
                    restarted.Notifications,
                    restarted.State,
                    container,
                    CountingHelper(_root),
                    restarted.Datasources,
                    restarted.Repairs.Tracker,
                    TimeProvider.System))
                .AddSingleton(container => new RustLogRemovalService(
                    NullLogger<RustLogRemovalService>.Instance,
                    restarted!.Paths,
                    restarted.Notifications,
                    container.GetRequiredService<CacheManagementService>(),
                    new LogRemovalProgressTests.StepRustProcessHelper(
                        restarted.Paths, restarted.Repairs.Tracker, restarted.Owner),
                    new NginxLogRotationService(
                        NullLogger<NginxLogRotationService>.Instance,
                        restarted.Configuration,
                        new ProcessManager(NullLogger<ProcessManager>.Instance),
                        restarted.Paths),
                    dbContextFactory: null!,
                    restarted.Datasources,
                    restarted.Repairs.Tracker,
                    restarted.State,
                    restarted.Owner,
                    new OperationConflictChecker(
                        restarted.Repairs.Tracker, restarted.Owner, NullLogger<OperationConflictChecker>.Instance))));
        await using OperationRepairTests.DispatchHarness harness = restarted;
        Assert.True(harness.State.IsLogSeedPending("alpha"),
            "the restarted install is not waiting for its count, so this case proves nothing");

        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        // The log folder answers now, so the live import's own start counts the logs if it still has to.
        using var answering = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        await WriteLogAsync(answering.AlphaLogPath);
        answering.RustHelper.CountHandler = CountAsync;
        await new StalledLogMountLiveMonitorTests.MonitorRuns(
                answering, harness.State, NullLogger<LiveLogMonitorService>.Instance)
            .RunStartupAsync()
            .WaitAsync(TimeSpan.FromSeconds(30));

        long startLine = harness.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log");
        Assert.True(startLine >= OldLines,
            $"after the repair of an interrupted log removal the live import starts at line {startLine} of access.log "
            + $"and reads {OldLines - startLine} of the {OldLines} lines from before the first start");
    }

    /// <summary>The state a first start leaves whose count of the logs failed, or was made since.</summary>
    private static void StartWithAHungLogFolder(StateService state, string datasource, bool counted)
    {
        state.StartLogSeed([datasource]);
        Assert.True(state.IsLogSeedPending(datasource));
        if (counted)
        {
            state.SetLogSourcePositions(datasource, new Dictionary<string, long> { ["access.log"] = OldLines });
        }
    }

    /// <summary>
    /// Lets the removal's read of the logs run through <paramref name="processor"/>, and collects the line of access.log
    /// each import of <paramref name="datasourceName"/> starts at, which the import writes before its child starts.
    /// </summary>
    private static ConcurrentQueue<long> ReadThrough(
        UnmappedFileRemovalTests.ScriptedImporter importer,
        RustLogProcessorService processor,
        string datasourceName,
        string operationsDirectory)
    {
        var importStarts = new ConcurrentQueue<long>();
        string startFile = Path.Combine(operationsDirectory, $"rust_positions_{datasourceName}.json");
        importer.OnRead = async datasource =>
        {
            File.Delete(startFile);
            using CancellationTokenSource limit = new();
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                return await processor.ReadToEndAsync(datasource, limit.Token) == LogReadOutcome.EveryLogRead;
            }
            finally
            {
                if (datasource.Name == datasourceName && File.Exists(startFile))
                {
                    importStarts.Enqueue(await ReadImportStartAsync(startFile));
                }
            }
        };
        return importStarts;
    }

    private static void AssertOldLinesStayUnread(
        ConcurrentQueue<long> importStarts, StateService state, string datasource, bool counted)
    {
        long[] starts = [.. importStarts];
        Assert.True(!counted || starts.Length > 0, "the removal read no log after the count, so this case proves nothing");
        Assert.True(starts.All(start => start >= OldLines),
            $"the removal's import starts at line {starts.DefaultIfEmpty(0).Min()} of access.log and reads the "
            + $"{OldLines} lines from before the first start");
        Assert.True(
            state.IsLogSeedPending(datasource)
                || state.GetLogSourcePositions(datasource).GetValueOrDefault("access.log") >= OldLines,
            "the removal ended the wait for the count with no starting line, so the next live import reads the old lines");
    }

    internal static ServiceProvider ImportServices(OperationStateService owner) => new ServiceCollection()
        .AddSingleton(owner)
        .AddSingleton(new PrefillSessionService(contextFactory: null!, NullLogger<PrefillSessionService>.Instance))
        .BuildServiceProvider();

    /// <summary>
    /// The line of <paramref name="log"/> an import starts at, from the file the import writes before its child starts. A
    /// file that names no line starts the import at 0.
    /// </summary>
    internal static async Task<long> ReadImportStartAsync(string startFile, string log = "access.log")
    {
        using JsonDocument import = JsonDocument.Parse(await File.ReadAllTextAsync(startFile, CancellationToken.None));
        return import.RootElement.GetProperty("sources").TryGetProperty(log, out JsonElement line)
            ? line.GetInt64()
            : 0;
    }

    private static LogsControllerRustFileOperationsTests.FakeRustProcessHelper CountingHelper(string root) =>
        new(new AuthCredentialFormatTests.TempDirPathResolver(root)) { CountHandler = CountAsync };

    private static Task WriteLogAsync(string folder) => File.WriteAllLinesAsync(
        Path.Combine(folder, "access.log"), [.. Enumerable.Repeat("old", OldLines), "new"], CancellationToken.None);

    private static Task<LogLineCountResult> CountAsync(string logs, CancellationToken cancellationToken) => Task.FromResult(
        new LogLineCountResult(OldLines + 1, 1, new Dictionary<string, long> { ["access.log"] = OldLines + 1 })
        {
            SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 1 }
        });
}
