using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Stopping the app while the start-up cleanup runs cancels it. A shutdown cancel is not an error: no cleanup step
/// logs it at Error level, wherever in the cleanup the shutdown lands. The shutdown is placed at each database
/// command of the cleanup in turn, and once before the cleanup starts. The cleanup has one datasource and a log
/// count that names one service, so the datasource step and the orphaned-service step reach their database
/// commands too. The log count comes from a stand-in log_manager script, as in LogManagerCountTempFileTests.cs.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class StartupCleanupShutdownCancelTests
{
    [LinuxFact]
    public async Task AShutdownDuringTheStartupCleanupIsNeverLoggedAsAnErrorAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        string connectionString;
        await using (var context = database.Factory.CreateDbContext())
            connectionString = context.Database.GetConnectionString()!;

        var root = Path.Combine(Path.GetTempPath(), "lm-startup-cleanup-shutdown-" + Guid.NewGuid().ToString("N"));
        var logPath = Path.Combine(root, "logs");
        Directory.CreateDirectory(logPath);
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = root;
        Directory.CreateDirectory(pathResolver.GetOperationsDirectory());
        // The log manager is handed "count <log folder> <progress file>" and writes the counts it found there.
        var logManager = pathResolver.GetRustLogManagerPath();
        File.WriteAllText(logManager,
            "#!/bin/sh\nprintf '{\"is_processing\":false,\"percent_complete\":100,\"status\":\"complete\",\"message\":\"\","
            + "\"service_counts\":{\"steam\":5}}' > \"$3\"\n");
        File.SetUnixFileMode(logManager, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var datasources = new DatasourceService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "Default",
                ["LanCache:DataSources:0:CachePath"] = Path.Combine(root, "cache"),
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true"
            }).Build(),
            pathResolver,
            NullLogger<DatasourceService>.Instance);
        using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        await using var repairHarness = await OperationRepairTests.RepairHarness.CreateAsync(root);
        var cacheManagement = (CacheManagementService)RuntimeHelpers.GetUninitializedObject(typeof(CacheManagementService));
        foreach (var (field, value) in new (string, object)[]
                 {
                     ("_cacheLock", new SemaphoreSlim(1, 1)),
                     ("_logCountLock", new SemaphoreSlim(1, 1)),
                     ("_operationStateService", repairHarness.Owner),
                     ("_datasourceService", datasources),
                     ("_pathResolver", pathResolver),
                     ("_logger", NullLogger<CacheManagementService>.Instance),
                     ("_rustProcessHelper", new RustProcessHelper(
                         NullLogger<RustProcessHelper>.Instance, processManager, pathResolver, operationTracker: null!)
                     {
                         OomGroupPath = Path.Combine(root, "memory.oom.group")
                     })
                 })
        {
            (typeof(CacheManagementService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"CacheManagementService no longer has {field}."))
                .SetValue(cacheManagement, value);
        }
        var counted = await cacheManagement.GetServiceLogCountsAsync();
        Assert.True(counted.ContainsKey("steam"), "the log count names no service, so the orphaned-service step stops before its database work");

        var wrong = new List<string>();
        for (var shutdownAt = 0; shutdownAt < 100; shutdownAt++)
        {
            using var shutdown = new CancellationTokenSource();
            if (shutdownAt == 0) await shutdown.CancelAsync();
            var commands = new ShutdownAtCommand { ShutdownAt = shutdownAt, Shutdown = shutdown };
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(connectionString)
                .AddInterceptors(commands)
                .Options;
            await using var services = new ServiceCollection()
                .AddScoped(_ => new AppDbContext(options))
                .BuildServiceProvider();
            var logger = new CapturingLogger<DownloadCleanupService>();
            using var cleanup = new DownloadCleanupService(
                services,
                logger,
                new ConfigurationBuilder().Build(),
                cacheManagement,
                datasources,
                DispatchProxy.Create<IStateService, NullReturningProxy>());

            try
            {
                await (Task)typeof(DownloadCleanupService)
                    .GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(cleanup, [shutdown.Token])!;
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                // Ending the start-up work on the shutdown's own cancel is what a shutdown asks for.
            }

            if (!shutdown.IsCancellationRequested)
                break;
            var where = shutdownAt == 0 ? "before the cleanup" : $"at database command {shutdownAt}";
            wrong.AddRange(logger.Entries
                .Where(entry => entry.Level >= LogLevel.Error && entry.Exception is OperationCanceledException)
                .Select(entry => $"shutdown {where}: Error \"{entry.Message}\""));
        }

        await repairHarness.DisposeAsync();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
        Assert.True(wrong.Count == 0,
            "a shutdown during the start-up cleanup was logged as an error: " + string.Join("; ", wrong));
    }

    /// <summary>Stops the app (cancels the shutdown token) as the cleanup sends its Nth database command.</summary>
    private sealed class ShutdownAtCommand : DbCommandInterceptor
    {
        private int _sent;

        public int ShutdownAt { get; init; }

        public CancellationTokenSource Shutdown { get; init; } = null!;

        private void Count()
        {
            if (Interlocked.Increment(ref _sent) == ShutdownAt) Shutdown.Cancel();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData commandEvent, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count();
            return base.ReaderExecutingAsync(command, commandEvent, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData commandEvent, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Count();
            return base.NonQueryExecutingAsync(command, commandEvent, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData commandEvent, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Count();
            return base.ScalarExecutingAsync(command, commandEvent, result, cancellationToken);
        }
    }
}
