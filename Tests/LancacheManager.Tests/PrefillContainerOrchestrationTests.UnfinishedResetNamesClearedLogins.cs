using System.Net;
using System.Reflection;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A reset of the user sessions signs every platform out before it deletes a row, and a login does not come back when
/// the rows do. So the card of a reset that was canceled or failed names each login that is gone, and no login that is
/// still there.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    /// <summary>Where a reset of the user sessions ends early.</summary>
    public enum ResetStop
    {
        CancelBeforeTheSignOuts,
        CancelAsTheXboxSignOutEnds,
        CancelWhileTheEpicSignOutWaits,
        CancelAsTheFirstPrefillLoginGoes,
        CancelWhileItWaitsForTheLogs,
        ForceStopWhileItWaitsForTheLogs,
        TheCommitFails,
        Nowhere
    }

    [Theory]
    [InlineData(ResetStop.CancelBeforeTheSignOuts)]
    [InlineData(ResetStop.CancelAsTheXboxSignOutEnds)]
    [InlineData(ResetStop.CancelWhileTheEpicSignOutWaits)]
    [InlineData(ResetStop.CancelWhileItWaitsForTheLogs)]
    [InlineData(ResetStop.ForceStopWhileItWaitsForTheLogs)]
    [InlineData(ResetStop.TheCommitFails)]
    [InlineData(ResetStop.Nowhere)]
    public async Task AnUnfinishedReset_NamesThePlatformSignInsThatAreGoneAsync(ResetStop stop)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        using var steam = new SteamSessionPolicyTests.Fixture();
        using var logins = new IntegrationFixture();
        logins.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = logins.Owner.AccountId, RefreshToken = "epic" });
        logins.Xbox.SaveAuthData(new XboxAuthData { OwnerAccountId = logins.Owner.AccountId, RefreshToken = "xbox" });
        ISignalRNotificationService platformEvents = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        using var platforms = new SignedOutProcesses(database.Factory, notifications: platformEvents);
        // A sign-in that still runs holds the Epic login, so the reset's sign-out waits for it.
        IntegrationLease? signIn = stop == ResetStop.CancelWhileTheEpicSignOutWaits
            ? await logins.Epic.AcquireIntegrationLoginAsync(new IntegrationCaller(null, null, false))
            : null;
        if (stop is ResetStop.CancelAsTheXboxSignOutEnds or ResetStop.CancelWhileTheEpicSignOutWaits)
        {
            ((RecordingNotificationProxy)(object)platformEvents).OnInvoked = (_, sent) =>
            {
                if (Equals(sent[0], SignalREvents.XboxAuthStatusChanged)) CancelReset(host);
            };
        }

        OperationInfo reset = await RunResetToItsEndAsync(
            stop, database, host, new ServiceCollection(),
            [steam.Service, platforms.XboxOver(logins.Xbox), platforms.EpicOver(logins.Epic)]);
        if (signIn is not null)
        {
            await signIn.DisposeAsync();
            await CacheScanDetectionPhaseTests.WaitUntilAsync(() => logins.Epic.GetAuthData().RefreshToken is null);
        }

        var gone = new List<string>();
        if (steam.Storage.GetAuthData().RefreshToken is null) gone.Add("Steam");
        if (logins.Xbox.GetAuthData().RefreshToken is null) gone.Add("Xbox");
        if (logins.Epic.GetAuthData().RefreshToken is null) gone.Add("Epic");
        Assert.Equal(stop == ResetStop.CancelBeforeTheSignOuts, gone.Count == 0);
        AssertNamesClearedLogins(stop, host, reset, gone, stillThere: _loginNames.Except(gone));
    }

    [Theory]
    [InlineData(ResetStop.CancelBeforeTheSignOuts)]
    [InlineData(ResetStop.CancelAsTheFirstPrefillLoginGoes)]
    [InlineData(ResetStop.CancelWhileItWaitsForTheLogs)]
    [InlineData(ResetStop.ForceStopWhileItWaitsForTheLogs)]
    [InlineData(ResetStop.TheCommitFails)]
    [InlineData(ResetStop.Nowhere)]
    public async Task AnUnfinishedReset_NamesThePrefillLoginsThatAreGoneAsync(ResetStop stop)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
        var history = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = MakeDeps(database.Factory, history, Config(PersistenceMode.FullPersistence, steamEnabled: true));
        var gateways = new Dictionary<string, RecordingContainerGateway>();
        foreach (string name in _loginNames)
        {
            gateways[name] = new RecordingContainerGateway();
            if (stop == ResetStop.CancelAsTheFirstPrefillLoginGoes)
            {
                gateways[name].OnRemoveVolume = () =>
                {
                    CancelReset(host);
                    return Task.CompletedTask;
                };
            }
        }
        // A container still mounts this volume, so the login in it survives the reset.
        string? kept = stop == ResetStop.TheCommitFails ? "Xbox" : null;
        if (kept is not null)
            gateways[kept].FailNextRemoveVolume(new DockerApiException(HttpStatusCode.Conflict, "volume is in use"));
        IServiceCollection daemons = new ServiceCollection()
            .AddSingleton((SteamDaemonService)BuildDaemon(PrefillPlatform.Steam, deps, gateways["Steam"]))
            .AddSingleton((EpicPrefillDaemonService)BuildDaemon(PrefillPlatform.Epic, deps, gateways["Epic"]))
            .AddSingleton((XboxPrefillDaemonService)BuildDaemon(PrefillPlatform.Xbox, deps, gateways["Xbox"]));

        // The platform sign-in services are left out, so only the prefill logins can be gone.
        OperationInfo reset = await RunResetToItsEndAsync(stop, database, host, daemons, []);

        // A stopped container is gone, and its login is in the volume the reset deletes.
        List<string> gone = [.. _loginNames.Where(name => name != kept && gateways[name].CountOf("RemoveVolume:") > 0)];
        Assert.Equal(stop == ResetStop.CancelBeforeTheSignOuts, gone.Count == 0);
        // The prefill logins go in one call, and a call that was stopped does not say how far it came.
        AssertNamesClearedLogins(stop, host, reset, gone,
            stillThere: stop == ResetStop.CancelAsTheFirstPrefillLoginGoes ? [] : _loginNames.Except(gone));
    }

    private static readonly string[] _loginNames = ["Steam", "Xbox", "Epic"];

    private static void CancelReset(ForceStoppedOwnerHost host)
    {
        foreach (OperationInfo reset in host.Tracker.GetActiveOperations(OperationType.DatabaseReset))
            host.Tracker.CancelOperation(reset.Id);
    }

    // Starts the reset as its endpoint does, stops it at the given point and answers once its own code has ended.
    private static async Task<OperationInfo> RunResetToItsEndAsync(
        ResetStop stop, TestDatabase database, ForceStoppedOwnerHost host, IServiceCollection daemons, object[] platforms)
    {
        bool waitsForTheLogs = stop is ResetStop.CancelWhileItWaitsForTheLogs or ResetStop.ForceStopWhileItWaitsForTheLogs;
        OperationStateService logs = host.Services.GetRequiredService<OperationStateService>();
        await using ServiceProvider services = daemons
            .AddSingleton(logs)
            .AddSingleton<IOperationConflictChecker>(host.Checker)
            .AddSingleton(new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance))
            .BuildServiceProvider();
        // The first commit is the row count's.
        IDbContextFactory<AppDbContext> contexts = stop == ResetStop.TheCommitFails
            ? new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options)
                .AddInterceptors(new ResetCommitFault(2, after: false)).Options)
            : database.Factory;
        await using AppDbContext context = await database.Factory.CreateDbContextAsync();
        DatabaseService service = host.Create<DatabaseService>([context, contexts, services, .. platforms]);
        LogFileLock? import = waitsForTheLogs
            ? await logs.LockLogFilesAsync(null, OperationType.LogProcessing, LogFileLockKind.Ingest, CancellationToken.None)
            : null;
        if (stop == ResetStop.CancelBeforeTheSignOuts) host.Notifications.Hold(SignalREvents.DatabaseResetProgress);

        Guid operationId = service.StartResetAsync(waitsForTheLogs ? ["UserSessions", "LogEntries"] : ["UserSessions"]);
        if (stop == ResetStop.CancelBeforeTheSignOuts)
        {
            await host.Notifications.Entered.Task.WaitAsync(ForceStoppedOwnerHost.Timeout);
            CancelReset(host);
            host.Notifications.Release();
        }
        if (import is not null)
        {
            await CacheScanDetectionPhaseTests.WaitUntilAsync(
                () => host.Tracker.GetOperation(operationId) is { WaitingForLogLock: true });
            if (stop == ResetStop.CancelWhileItWaitsForTheLogs) CancelReset(host);
            else await host.ForceStopAsync(operationId);
        }
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !service.IsResetOperationRunning);
        if (import is not null) await import.DisposeAsync();

        return host.Tracker.GetOperation(operationId)!;
    }

    private static void AssertNamesClearedLogins(
        ResetStop stop, ForceStoppedOwnerHost host, OperationInfo reset, List<string> gone, IEnumerable<string> stillThere)
    {
        Assert.Equal(
            stop switch
            {
                ResetStop.Nowhere => OperationStatus.Completed,
                ResetStop.TheCommitFails => OperationStatus.Failed,
                _ => OperationStatus.Canceled
            },
            reset.Status);
        IReadOnlyList<RunWarning> warnings = host.Tracker.GetRuns().Runs
            .Single(run => run.OperationId == reset.Id).Warnings;
        var wrong = new List<string>();
        foreach (var (language, texts) in new[] { "en", "zh" }.Zip(LocaleKeys.Locales.Value))
        {
            // A sign-out that failed left its login in place, and these two say so.
            string card = string.Join(" ", warnings
                .Where(warning => warning.StageKey is not ("common.notifications.warnings.signInsNotReset"
                    or "common.notifications.warnings.prefillSignInsNotReset"))
                .Select(warning => warning.Context.Aggregate(
                    LocaleKeys.TextAt(texts, warning.StageKey) ?? "",
                    (text, value) => text.Replace($"{{{{{value.Key}}}}}", value.Value?.ToString(), StringComparison.Ordinal))));
            // The card of a finished reset has nothing to add: the dialog said that every login goes.
            string[] missing = stop == ResetStop.Nowhere ? [] : [.. gone.Where(name => !card.Contains(name, StringComparison.Ordinal))];
            string[] untrue = [.. (stop == ResetStop.Nowhere ? gone : stillThere).Where(name => card.Contains(name, StringComparison.Ordinal))];
            if (missing.Length + untrue.Length > 0)
            {
                wrong.Add($"{language}: the logins that are gone: {string.Join(", ", gone)}; not named: {string.Join(", ", missing)}; "
                    + $"named without a reason: {string.Join(", ", untrue)}; the card says: \"{card}\"");
            }
        }
        Assert.True(wrong.Count == 0, $"The reset ended {reset.Status} ({stop}). " + string.Join(" | ", wrong));
    }
}
