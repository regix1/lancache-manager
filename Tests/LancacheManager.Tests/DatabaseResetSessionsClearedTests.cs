using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Every window signs out when it hears <c>UserSessionsCleared</c>. A User sessions reset deletes the rows first
/// inside one transaction, and a cancel or a later table's failure rolls that delete back, so the windows are
/// told only once the delete is committed: a window told earlier would sit on the sign-in screen while its
/// session still works. The window that started the reset also hears its Completed report before it signs out.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetSessionsClearedTests
{
    [Fact]
    public async Task UserSessionsReset_CanceledAfterTheDelete_TellsNoWindowToSignOutAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var session = await SeedSessionAsync(database);
        using var cancel = new CancellationTokenSource();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, CancelAfterSessionsDeletedProxy>();
        var sent = (CancelAfterSessionsDeletedProxy)(object)notifications;
        sent.Cancel = cancel;
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = NewApp();
        var (service, tracker, operationId) = NewReset(database, serviceContext, app, notifications);

        await RunResetAsync(service, operationId, ["UserSessions"], cancel.Token);

        Assert.True(sent.Canceled, "the reset never reported the User sessions delete, so the cancel never ran after it");
        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)!.Status);
        await using (var read = await database.Factory.CreateDbContextAsync())
            Assert.True(await read.UserSessions.AnyAsync(row => row.Id == session), "the canceled reset did not roll the session delete back");
        Assert.DoesNotContain(sent.Invocations, call => call.Args.Contains(SignalREvents.UserSessionsCleared));
    }

    [Fact]
    public async Task UserSessionsReset_Completed_TellsEveryWindowAfterTheCompletedReportAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var session = await SeedSessionAsync(database);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var sent = (RecordingNotificationProxy)(object)notifications;
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = NewApp();
        var (service, tracker, operationId) = NewReset(database, serviceContext, app, notifications);

        await RunResetAsync(service, operationId, ["UserSessions"], CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        var completedReport = sent.Invocations.FindIndex(call =>
            call.Method == nameof(ISignalRNotificationService.NotifyAllAsync)
            && Equals(call.Args[0], SignalREvents.DatabaseResetProgress)
            && call.Args[1] is DatabaseResetProgress { Status: OperationStatus.Completed });
        var signOut = sent.Invocations.FindIndex(call =>
            call.Method == nameof(ISignalRNotificationService.NotifyGroupAsync)
            && Equals(call.Args[0], DownloadHub.OtherAdminGroup)
            && Equals(call.Args[1], SignalREvents.UserSessionsCleared));
        Assert.True(completedReport >= 0, "the reset sent no Completed progress report");
        Assert.True(signOut >= 0, "the completed reset never told the windows their sessions are gone");
        Assert.True(
            signOut > completedReport,
            "the windows were told to sign out before the reset's Completed report, so the window that started it signs out without learning it finished");

        // A window signs out only when the event names its session, so one that signed in while the reset
        // was still stopping prefill keeps its new session.
        Assert.True(
            SessionsNamedTo(sent, DownloadHub.OtherAdminGroup).Contains(session.ToString()),
            "the reset's UserSessionsCleared does not name the session it deleted, so no window can tell whether its own session ended");
    }

    [Fact]
    public async Task UserSessionsReset_NamesToEachWindowOnlyTheSessionsItMaySeeAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await using (AppDbContext seed = await database.Factory.CreateDbContextAsync())
        {
            seed.UserAccounts.AddRange(owner, member);
            await seed.SaveChangesAsync();
        }
        Guid ownerSession = await SeedSessionAsync(database, SessionType.Admin, owner.Id);
        Guid memberSession = await SeedSessionAsync(database, SessionType.User, member.Id);
        Guid firstGuest = await SeedSessionAsync(database, SessionType.Guest);
        Guid secondGuest = await SeedSessionAsync(database, SessionType.Guest);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var sent = (RecordingNotificationProxy)(object)notifications;
        await using AppDbContext serviceContext = await database.Factory.CreateDbContextAsync();
        await using ServiceProvider app = NewApp();
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) =
            NewReset(database, serviceContext, app, notifications);

        await RunResetAsync(service, operationId, ["UserSessions"], CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(
            new[] { ownerSession, memberSession, firstGuest, secondGuest }.Select(id => id.ToString()).Order(),
            SessionsNamedTo(sent, DownloadHub.MainAdminGroup).Order());
        Assert.Equal(
            new[] { memberSession, firstGuest, secondGuest }.Select(id => id.ToString()).Order(),
            SessionsNamedTo(sent, DownloadHub.OtherAdminGroup).Order());
        Assert.Equal([memberSession.ToString()], SessionsNamedTo(sent, DownloadHub.AccountGroup(member.Id)));
        Assert.Equal([firstGuest.ToString()], SessionsNamedTo(sent, DownloadHub.SessionGroup(firstGuest)));
        Assert.Equal([secondGuest.ToString()], SessionsNamedTo(sent, DownloadHub.SessionGroup(secondGuest)));
        Assert.Equal(5, sent.Invocations.Count(call => call.Args.Contains(SignalREvents.UserSessionsCleared)));
    }

    internal static IEnumerable<string> SessionsNamedTo(RecordingNotificationProxy sent, string group)
    {
        object cleared = sent.Invocations.Single(call =>
            call.Method == nameof(ISignalRNotificationService.NotifyGroupAsync)
            && Equals(call.Args[0], group)
            && Equals(call.Args[1], SignalREvents.UserSessionsCleared)).Args[2]!;
        return Assert.IsAssignableFrom<IEnumerable<string>>(cleared.GetType().GetProperty("sessionIds")?.GetValue(cleared));
    }

    private static async Task<Guid> SeedSessionAsync(
        TestDatabase database, SessionType type = SessionType.Admin, Guid? accountId = null)
    {
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        await using var seed = await database.Factory.CreateDbContextAsync();
        seed.UserSessions.Add(new UserSession
        {
            Id = id,
            AccountId = accountId,
            SessionTokenHash = "hash-" + id.ToString("N"),
            SessionType = type,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddDays(1),
            LastSeenAtUtc = now
        });
        await seed.SaveChangesAsync();
        return id;
    }

    /// <param name="logins">The stores of the game logins. Left null the app has none.</param>
    internal static ServiceProvider NewApp(IntegrationFixture? logins = null)
    {
        IServiceCollection services = new ServiceCollection()
            .AddSingleton(new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance))
            // A reset only drops this service's kept records, which reads no database.
            .AddSingleton(DepotOwnerLockTests.NewService(new DbContextOptionsBuilder<AppDbContext>().Options));
        if (logins is not null)
        {
            services.AddSingleton<SteamAuthStorageService>(logins.Storage).AddSingleton(logins.Epic).AddSingleton(logins.Xbox);
        }
        return services.BuildServiceProvider();
    }

    internal static (DatabaseService Service, UnifiedOperationTracker Tracker, Guid OperationId) NewReset(
        TestDatabase database,
        AppDbContext serviceContext,
        ServiceProvider app,
        ISignalRNotificationService notifications,
        IInterceptor? interceptor = null,
        SteamKit2Service? steam = null,
        XboxCatalogMappingService? xbox = null,
        EpicMappingService? epic = null)
    {
        // An interceptor stops or fails the reset at one database step; the reset opens its own contexts from the factory.
        var contexts = interceptor is null
            ? database.Factory
            : new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(interceptor).Options);
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        // A platform sign-in service that is left out throws at its sign-out into the reset's own catch, as in
        // DatabaseResetInitiatorWindowTests.
        var service = new DatabaseService(
            serviceContext,
            notifications,
            NullLogger<DatabaseService>.Instance,
            pathResolver: null!,
            dbContextFactory: contexts,
            steamKit2Service: steam!,
            xboxCatalogMappingService: xbox!,
            epicMappingService: epic!,
            serviceProvider: app,
            cacheManagementService: null!,
            stateRepository: null!,
            datasourceService: null!,
            operationTracker: tracker);
        var operationId = tracker.RegisterOperation(OperationType.DatabaseReset, "Database reset", new CancellationTokenSource());
        return (service, tracker, operationId);
    }

    internal static Task RunResetAsync(DatabaseService service, Guid operationId, List<string> tables, CancellationToken cancellationToken)
    {
        var reset = typeof(DatabaseService).GetMethod("DoResetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)reset.Invoke(service, [operationId, tables, false, cancellationToken])!;
    }

    /// <summary>
    /// Cancels the reset when it reports the User sessions delete, which runs after the delete and before the
    /// commit.
    /// </summary>
    private class CancelAfterSessionsDeletedProxy : RecordingNotificationProxy
    {
        public CancellationTokenSource? Cancel { get; set; }

        public bool Canceled { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is [_, DatabaseResetProgress { StageKey: "signalr.dbReset.clearedUserSessions" }])
            {
                Cancel!.Cancel();
                Canceled = true;
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
