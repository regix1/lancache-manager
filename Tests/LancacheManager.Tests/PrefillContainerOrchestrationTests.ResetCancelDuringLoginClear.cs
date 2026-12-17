using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A person cancels a User sessions reset while it clears the prefill containers' saved logins. The reset ends
    // canceled; it does not log a failed clear or name every platform's login as one that survived.
    [Fact]
    public async Task ACancelDuringTheResetsSavedLoginClearIsNotLoggedAsAFailedClearAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var history = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        var deps = MakeDeps(database.Factory, history, Config(PersistenceMode.FullPersistence, true));
        using var reset = new CancellationTokenSource();
        var steamGateway = new RecordingContainerGateway();
        // Docker answers a call whose caller has stopped with the caller's cancel.
        steamGateway.FailNextListContainers(new OperationCanceledException(reset.Token));
        var daemons = new PrefillDaemonServiceBase[]
        {
            new TestSteamDaemon(deps, steamGateway), new TestEpicDaemon(deps, new RecordingContainerGateway()),
            new TestXboxDaemon(deps, new RecordingContainerGateway()), new TestBattleNetDaemon(deps, new RecordingContainerGateway()),
            new TestRiotDaemon(deps, new RecordingContainerGateway())
        };
        var services = new ServiceCollection();
        services.AddSingleton((SteamDaemonService)daemons[0]);
        services.AddSingleton((EpicPrefillDaemonService)daemons[1]);
        services.AddSingleton((XboxPrefillDaemonService)daemons[2]);
        services.AddSingleton((BattleNetDaemonService)daemons[3]);
        services.AddSingleton((RiotDaemonService)daemons[4]);
        await using var app = services.BuildServiceProvider();
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var log = new global::LancacheManager.Tests.CapturingLogger<DatabaseService>();
        // The Epic sign-out is the last step before the saved-login clear; the person cancels as it ends.
        log.OnLogged = entry =>
        {
            if (entry.Message.Contains("Epic auth", StringComparison.Ordinal))
            {
                reset.Cancel();
            }
        };
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        // The platform sign-in services are left out, so each of their sign-outs throws into the reset's own
        // catch, as in UserSessionsReset_StopsThePrefillEachClearedSessionStarted.
        var service = new DatabaseService(
            serviceContext,
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>(),
            log,
            pathResolver: null!,
            dbContextFactory: database.Factory,
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            serviceProvider: app,
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        using CancellationTokenSource operationCancel = new();
        var operationId = tracker.RegisterOperation(OperationType.DatabaseReset, "Database reset", operationCancel);
        var doReset = typeof(DatabaseService).GetMethod("DoResetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await Record.ExceptionAsync(() => ((Task)doReset.Invoke(
            service, [operationId, new List<string> { "UserSessions" }, false, reset.Token])!).WaitAsync(TestTimeout));

        Assert.True(reset.IsCancellationRequested, "the reset never reached the Epic sign-out");
        LogEntry[] failedClears = log.Entries
            .Where(entry => entry.Level >= LogLevel.Warning
                && entry.Message.Contains("prefill persistent logins", StringComparison.Ordinal))
            .ToArray();
        Assert.True(failedClears.Length == 0,
            "a person's cancel during the reset's saved-login clear was logged as a failed clear: "
            + string.Join(" | ", failedClears.Select(entry => $"{entry.Level}: {entry.Message}")));
    }
}
