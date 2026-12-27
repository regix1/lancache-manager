using System.Net;
using System.Reflection;
using System.Text.Json;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An unfinished reset of user sessions names only platforms and prefill daemons that had an active,
/// saved, or unreadable login to clear.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetNamedSignInsTests
{
    private const string SignInsClearedKey = "common.notifications.warnings.signInsCleared";
    private const string PrefillSignInsClearedKey = "common.notifications.warnings.prefillSignInsCleared";

    [Fact]
    public async Task CancelWithOnlySteamSignedIn_NamesSteamAloneAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();
        SteamAuthData steamAuth = logins.Credentials();
        steamAuth.SteamApiKey = null;
        logins.Storage.SaveAuthData(steamAuth);

        (OperationInfo reset, UnifiedOperationTracker tracker) = await RunCanceledPlatformResetAsync(database, logins);

        Assert.Equal(OperationStatus.Canceled, reset.Status);
        AssertSingleWarningPlatforms(tracker, reset.Id, SignInsClearedKey, expected: ["Steam"], excluded: ["Xbox", "Epic"]);
    }

    [Fact]
    public async Task CancelWithOnlySavedAccountLogin_NamesThatPlatformAloneAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();
        logins.Storage.SaveSavedLogin(Guid.NewGuid(), logins.Credentials());

        (OperationInfo reset, UnifiedOperationTracker tracker) = await RunCanceledPlatformResetAsync(database, logins);

        Assert.Equal(OperationStatus.Canceled, reset.Status);
        AssertSingleWarningPlatforms(tracker, reset.Id, SignInsClearedKey, expected: ["Steam"], excluded: ["Xbox", "Epic"]);
    }

    [Fact]
    public async Task CancelWithUnreadableAuthFile_KeepsThatPlatformOnTheListAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();
        Directory.CreateDirectory(logins.Xbox.GetAuthDirectory());
        await File.WriteAllTextAsync(logins.Xbox.GetCredentialsFilePath(), "{broken json");

        (OperationInfo reset, UnifiedOperationTracker tracker) = await RunCanceledPlatformResetAsync(database, logins);

        Assert.Equal(OperationStatus.Canceled, reset.Status);
        AssertSingleWarningPlatforms(tracker, reset.Id, SignInsClearedKey, expected: ["Xbox"], excluded: ["Steam", "Epic"]);
    }

    [Fact]
    public async Task CancelWithNoPlatformSignedIn_EmitsNoSignInsClearedWarningAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();

        (OperationInfo reset, UnifiedOperationTracker tracker) = await RunCanceledPlatformResetAsync(database, logins);

        Assert.Equal(OperationStatus.Canceled, reset.Status);
        IReadOnlyList<RunWarning> warnings = tracker.GetRuns().Runs.Single(run => run.OperationId == reset.Id).Warnings;
        Assert.DoesNotContain(warnings, warning => warning.StageKey == SignInsClearedKey);
    }

    [Fact]
    public async Task CancelAfterPrefillLoginSweep_NamesOnlyClearedVolumesAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();
        using var orchestration = new PrefillContainerOrchestrationTests();
        using var platforms = new SignedOutProcesses(database.Factory);
        var history = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = orchestration.MakeDeps(
            database.Factory, history, PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true));
        var steamGateway = new RecordingContainerGateway();
        var epicGateway = new RecordingContainerGateway();
        var xboxGateway = new RecordingContainerGateway();
        epicGateway.FailNextRemoveVolume(new DockerApiException(HttpStatusCode.NotFound, "no such volume"));
        xboxGateway.FailNextRemoveVolume(new DockerApiException(HttpStatusCode.NotFound, "no such volume"));

        await using ServiceProvider app = new ServiceCollection()
            .AddSingleton(new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance))
            .AddSingleton<SteamAuthStorageService>(logins.Storage)
            .AddSingleton(logins.Epic)
            .AddSingleton(logins.Xbox)
            .AddSingleton((SteamDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Steam, deps, steamGateway))
            .AddSingleton((EpicPrefillDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Epic, deps, epicGateway))
            .AddSingleton((XboxPrefillDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Xbox, deps, xboxGateway))
            .BuildServiceProvider();

        using var resetCancel = new CancellationTokenSource();
        await using var serviceContext = new AppDbContext(database.Options);
        ISignalRNotificationService notifications = NewCancelAfterSessionsDeleted(resetCancel);
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, serviceContext, app, notifications,
            steam: platforms.SteamOver(logins),
            xbox: platforms.XboxOver(logins.Xbox),
            epic: platforms.EpicOver(logins.Epic));

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["UserSessions"], resetCancel.Token);

        OperationInfo reset = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Canceled, reset.Status);
        AssertSingleWarningPlatforms(tracker, reset.Id, PrefillSignInsClearedKey, expected: ["Steam"], excluded: ["Xbox", "Epic"]);
        IReadOnlyList<RunWarning> warnings = tracker.GetRuns().Runs.Single(run => run.OperationId == reset.Id).Warnings;
        Assert.DoesNotContain(warnings, warning => warning.StageKey == SignInsClearedKey);
    }

    [Fact]
    public async Task CancelMidPrefillLoginSweep_NamesOnlyRegisteredDaemonsAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();
        using var orchestration = new PrefillContainerOrchestrationTests();
        using var platforms = new SignedOutProcesses(database.Factory);
        var history = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = orchestration.MakeDeps(
            database.Factory, history, PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true));
        using var resetCancel = new CancellationTokenSource();
        var steamGateway = new RecordingContainerGateway
        {
            OnRemoveVolume = () =>
            {
                resetCancel.Cancel();
                throw new OperationCanceledException(resetCancel.Token);
            }
        };

        var epicGateway = new RecordingContainerGateway();
        var xboxGateway = new RecordingContainerGateway();

        await using ServiceProvider app = new ServiceCollection()
            .AddSingleton(new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance))
            .AddSingleton<SteamAuthStorageService>(logins.Storage)
            .AddSingleton(logins.Epic)
            .AddSingleton(logins.Xbox)
            .AddSingleton((SteamDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Steam, deps, steamGateway))
            .AddSingleton((EpicPrefillDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Epic, deps, epicGateway))
            .AddSingleton((XboxPrefillDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Xbox, deps, xboxGateway))
            .BuildServiceProvider();

        await using var serviceContext = new AppDbContext(database.Options);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, serviceContext, app, notifications,
            steam: platforms.SteamOver(logins),
            xbox: platforms.XboxOver(logins.Xbox),
            epic: platforms.EpicOver(logins.Epic));

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["UserSessions"], resetCancel.Token);

        OperationInfo reset = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Canceled, reset.Status);
        AssertSingleWarningPlatforms(tracker, reset.Id, PrefillSignInsClearedKey, expected: ["Steam"], excluded: ["Xbox", "Epic"]);
    }

    [Fact]
    public async Task CancelAfterSignedOutRunningPrefillContainer_DoesNotNameThatPlatformAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();
        using var orchestration = new PrefillContainerOrchestrationTests();
        using var platforms = new SignedOutProcesses(database.Factory);
        var history = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        DaemonDeps deps = orchestration.MakeDeps(
            database.Factory, history, PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true));
        using var resetCancel = new CancellationTokenSource();
        var steamGateway = new RecordingContainerGateway();
        var epicGateway = new RecordingContainerGateway();
        var xboxGateway = new RecordingContainerGateway
        {
            OnRemoveVolume = () =>
            {
                resetCancel.Cancel();
                throw new OperationCanceledException(resetCancel.Token);
            }
        };
        var epicDaemon = (EpicPrefillDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Epic, deps, epicGateway);
        IDaemonClient epicClientProxy = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        var epicClient = (PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)(object)epicClientProxy;
        epicClient.LiveStatus = "awaiting-login";
        epicClient.Logout = _ => Task.FromResult(new LogoutOutcome(true, RequiresLogin: false));
        var epicSession = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.NotAuthenticated,
            ContainerId = "epic-container",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = epicClientProxy
        };
        PrefillContainerOrchestrationTests.SessionsOf(epicDaemon)[epicSession.Id] = epicSession;
        epicGateway.AddContainer(new FakeContainer { Id = "epic-container", Name = "epic-container", Running = true });

        await using ServiceProvider app = new ServiceCollection()
            .AddSingleton(new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance))
            .AddSingleton<SteamAuthStorageService>(logins.Storage)
            .AddSingleton(logins.Epic)
            .AddSingleton(logins.Xbox)
            .AddSingleton((SteamDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Steam, deps, steamGateway))
            .AddSingleton(epicDaemon)
            .AddSingleton((XboxPrefillDaemonService)PrefillContainerOrchestrationTests.BuildDaemon(PrefillPlatform.Xbox, deps, xboxGateway))
            .BuildServiceProvider();

        await using var serviceContext = new AppDbContext(database.Options);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, serviceContext, app, notifications,
            steam: platforms.SteamOver(logins),
            xbox: platforms.XboxOver(logins.Xbox),
            epic: platforms.EpicOver(logins.Epic));

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["UserSessions"], resetCancel.Token);

        OperationInfo reset = tracker.GetOperation(operationId)!;
        Assert.Equal(OperationStatus.Canceled, reset.Status);
        Assert.Contains(nameof(IDaemonClient.LogoutWithReasonAsync), epicClient.InvokedMethods);
        AssertSingleWarningPlatforms(tracker, reset.Id, PrefillSignInsClearedKey, expected: ["Steam", "Xbox"], excluded: ["Epic"]);
    }

    [Fact]
    public async Task CancelWithOnlyPendingPlatformSignIn_NamesThatPlatformAloneAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        using var logins = new IntegrationFixture();
        await logins.Storage.BeginIntegrationLoginAsync(
            new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), AuthenticationEnabled: true));

        (OperationInfo reset, UnifiedOperationTracker tracker) = await RunCanceledPlatformResetAsync(database, logins);

        Assert.Equal(OperationStatus.Canceled, reset.Status);
        AssertSingleWarningPlatforms(tracker, reset.Id, SignInsClearedKey, expected: ["Steam"], excluded: ["Xbox", "Epic"]);
    }

    private static async Task<(OperationInfo Reset, UnifiedOperationTracker Tracker)> RunCanceledPlatformResetAsync(
        TestDatabase database, IntegrationFixture logins)
    {
        using var platforms = new SignedOutProcesses(database.Factory);
        SteamKit2Service steam = platforms.SteamOver(logins);
        XboxCatalogMappingService xbox = platforms.XboxOver(logins.Xbox);
        EpicMappingService epic = platforms.EpicOver(logins.Epic);
        using ServiceProvider app = DatabaseResetSessionsClearedTests.NewApp(logins);
        using var resetCancel = new CancellationTokenSource();
        await using var serviceContext = new AppDbContext(database.Options);
        ISignalRNotificationService notifications = NewCancelAfterSessionsDeleted(resetCancel);
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, serviceContext, app, notifications, steam: steam, xbox: xbox, epic: epic);

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["UserSessions"], resetCancel.Token);
        return (tracker.GetOperation(operationId)!, tracker);
    }

    private static ISignalRNotificationService NewCancelAfterSessionsDeleted(CancellationTokenSource cancel)
    {
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var sent = (RecordingNotificationProxy)(object)notifications;
        sent.OnInvoked = (_, args) =>
        {
            if (args.Length > 1 && args[1] is DatabaseResetProgress { StageKey: "signalr.dbReset.clearedUserSessions" })
            {
                cancel.Cancel();
            }
        };
        return notifications;
    }

    private static void AssertSingleWarningPlatforms(
        UnifiedOperationTracker tracker, Guid operationId, string stageKey, string[] expected, string[] excluded)
    {
        IReadOnlyList<RunWarning> warnings = tracker.GetRuns().Runs.Single(run => run.OperationId == operationId).Warnings;
        Assert.DoesNotContain(warnings, warning => warning.StageKey == "common.notifications.warnings.signInsNotReset");
        Assert.DoesNotContain(warnings, warning => warning.StageKey == "common.notifications.warnings.prefillSignInsNotReset");
        RunWarning warning = Assert.Single(warnings, item => item.StageKey == stageKey);
        foreach ((string language, JsonElement texts) in new[] { "en", "zh" }.Zip(LocaleKeys.Locales.Value))
        {
            string card = warning.Context.Aggregate(
                LocaleKeys.TextAt(texts, warning.StageKey)!,
                (text, value) => text.Replace($"{{{{{value.Key}}}}}", value.Value?.ToString(), StringComparison.Ordinal));
            foreach (string name in expected)
            {
                Assert.True(card.Contains(name, StringComparison.Ordinal), $"{language}: expected '{name}' in '{card}'");
            }
            foreach (string name in excluded)
            {
                Assert.False(card.Contains(name, StringComparison.Ordinal), $"{language}: did not expect '{name}' in '{card}'");
            }
        }
    }
}
