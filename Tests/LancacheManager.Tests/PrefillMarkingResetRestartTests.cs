using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log reprocess re-imports rows of prefill runs that ended long ago, so the marking pass after it must read
/// every run again, even when the app restarts before that pass marks anything.
/// </summary>
public sealed class PrefillMarkingResetRestartTests : IDisposable
{
    private const string Container = "172.17.0.2";
    private static readonly DateTime Start = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlyDictionary<Guid, string> NoMeasured = new Dictionary<Guid, string>();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prefill-marking-reset-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>
    /// The run ended before the stored cursor. The person reprocesses the logs, the app restarts while the
    /// re-import runs, and the first pass after the restart marks from what the state stored: the re-imported row
    /// of that run must come out marked as prefill.
    /// </summary>
    [Fact]
    public async Task AReprocessFollowedByARestartStillMarksTheReimportedRowsOfOldRuns()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = "steam-session",
                Platform = PrefillPlatform.Steam,
                CreatedAtUtc = Start.AddDays(-3),
                LastLoginAtUtc = Start.AddDays(-3),
                ExpiresAtUtc = Start.AddDays(3)
            });
            seed.PrefillRuns.Add(new PrefillRun
            {
                Id = Guid.NewGuid(),
                SessionId = "steam-session",
                DaemonInstanceId = Guid.NewGuid().ToString(),
                OptionsJson = "{}",
                SnapshotJson = "{}",
                ClientAddressesJson = $"[\"{Container}\"]",
                StartedAtUtc = Start,
                CompletedAtUtc = Start.AddHours(1)
            });
            await seed.SaveChangesAsync();
        }

        // Before the reprocess: a pass after the run ended stored its cursor.
        var state = StateTestMethods.CreateStateService(_root);
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        var cursor = await sessions.MarkPrefillRowsAsync("default", Start.AddHours(2), null, NoMeasured, CancellationToken.None);
        state.SetPrefillMarkingCursorUtc("default", Assert.IsType<DateTime>(cursor));

        // The person reprocesses the logs of the datasource.
        await ProcessorOver(state, sessions).ResetLogPosition("default");

        // The re-import writes the old run's row again, and the app restarts before that pass marks it.
        var reimported = new Download
        {
            Service = "steam",
            ClientIp = Container,
            StartTimeUtc = Start.AddMinutes(10),
            EndTimeUtc = Start.AddMinutes(15),
            CacheMissBytes = 100,
            Datasource = "default"
        };
        await using (var seed = new AppDbContext(database.Options))
        {
            seed.Downloads.Add(reimported);
            await seed.SaveChangesAsync();
        }

        // After the restart: a new service, and the cursor the state stored.
        var restarted = StateTestMethods.CreateStateService(_root);
        await new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance)
            .MarkPrefillRowsAsync("default", Start.AddHours(3), restarted.GetPrefillMarkingCursorUtc("default"),
                NoMeasured, CancellationToken.None);

        await using var read = new AppDbContext(database.Options);
        Assert.True(await read.Downloads.Where(row => row.Id == reimported.Id).Select(row => row.IsPrefill).SingleAsync(),
            "the reprocessed row of a run that ended before the stored cursor was left counted as client traffic");
    }

    /// <summary>The log processor of one datasource named "default", over the given state and marking service.</summary>
    private RustLogProcessorService ProcessorOver(StateService state, PrefillSessionService sessions)
    {
        var logPath = Path.Combine(_root, "logs");
        var cachePath = Path.Combine(_root, "cache");
        Directory.CreateDirectory(logPath);
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(Path.Combine(_root, nameof(IPathResolver.GetOperationsDirectory)));
        File.WriteAllText(Path.Combine(logPath, LogSourceLayout.MonolithicStem), string.Empty);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "default",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true"
            })
            .Build();
        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
        var services = new ServiceCollection().AddSingleton(sessions).BuildServiceProvider();
        return new RustLogProcessorService(
            NullLogger<RustLogProcessorService>.Instance,
            pathResolver,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            state,
            services,
            new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processManager, pathResolver, tracker),
            new DatasourceService(configuration, pathResolver, NullLogger<DatasourceService>.Instance),
            tracker,
            TimeProvider.System);
    }
}
