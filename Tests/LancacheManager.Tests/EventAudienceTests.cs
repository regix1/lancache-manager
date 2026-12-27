using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Whom the server tells what. An event about the saved game logins goes to administrators, and an event that a
/// guest's page needs reaches it without the parts that only a management page may show.
/// </summary>
public sealed class EventAudienceTests
{
    [Theory]
    [InlineData(SignalREvents.IntegrationLoginEnded)]
    [InlineData(SignalREvents.SteamAutoLogout)]
    [InlineData(SignalREvents.SteamSessionError)]
    [InlineData(SignalREvents.XboxMappingAuthStateChanged)]
    public async Task AGameLoginEventReachesAdministratorsAloneAsync(string eventName)
    {
        IReadOnlyList<(string Group, object? Body)> sends = await SendsOfAsync(eventName, new { accountName = "someone" });

        (string group, _) = Assert.Single(sends);
        Assert.Equal(DownloadHub.AdminRoleGroup, group);
    }

    [Fact]
    public async Task AFailedResetReachesAGuestWithoutTheTextOfItsErrorAsync()
    {
        var failed = new DatabaseResetProgress(
            OperationId: Guid.NewGuid(),
            IsProcessing: false,
            PercentComplete: 40,
            Status: OperationStatus.Failed,
            StageKey: "signalr.dbReset.failed",
            Message: "Host=database.example;Username=someone",
            TablesCleared: 2,
            TotalTables: 5,
            FilesDeleted: 0,
            Timestamp: DateTime.UtcNow,
            Context: new Dictionary<string, object?> { ["errorDetail"] = "Host=database.example", ["count"] = 5 },
            ResetTables: ["Downloads"]);

        IReadOnlyList<(string Group, object? Body)> sends = await SendsOfAsync(SignalREvents.DatabaseResetProgress, failed);

        Assert.Equal([DownloadHub.AdminGroup, DownloadHub.GuestGroup], sends.Select(send => send.Group));
        Assert.Same(failed, sends[0].Body);
        DatabaseResetProgress heard = Assert.IsType<DatabaseResetProgress>(sends[1].Body);
        Assert.Null(heard.Message);
        Assert.Equal(["count"], heard.Context.Keys);
        // What the guest's page needs to stop its progress bar and to load the emptied tables again.
        Assert.Equal(failed with { Message = null, Context = heard.Context }, heard);
    }

    [Fact]
    public async Task AnEventNobodyListedStaysWithAccountHoldersAsync()
    {
        IReadOnlyList<(string Group, object? Body)> sends = await SendsOfAsync("AnEventAddedLater", new { path = "/cache" });

        (string group, _) = Assert.Single(sends);
        Assert.Equal(DownloadHub.AdminGroup, group);
    }

    [Fact]
    public async Task ASessionEventReachesOnlyTheGroupsItsAudienceNamesAsync()
    {
        Guid userAccountId = Guid.NewGuid();
        Guid guestSessionId = Guid.NewGuid();

        IReadOnlyList<(string Group, object? Body)> adminSends =
            await SessionSendsOfAsync(new SessionAudience(Guid.NewGuid(), MainAdminOnly: false, OwnGroup: false));
        Assert.Equal([DownloadHub.AdminRoleGroup], adminSends.Select(send => send.Group));

        IReadOnlyList<(string Group, object? Body)> mainAdminSends =
            await SessionSendsOfAsync(new SessionAudience(Guid.NewGuid(), MainAdminOnly: true, OwnGroup: false));
        Assert.Equal([DownloadHub.MainAdminGroup], mainAdminSends.Select(send => send.Group));

        IReadOnlyList<(string Group, object? Body)> userSends =
            await SessionSendsOfAsync(new SessionAudience(Guid.NewGuid(), MainAdminOnly: false, OwnGroup: false, userAccountId));
        Assert.Equal([DownloadHub.AdminRoleGroup, DownloadHub.AccountGroup(userAccountId)], userSends.Select(send => send.Group));

        IReadOnlyList<(string Group, object? Body)> guestSends =
            await SessionSendsOfAsync(new SessionAudience(guestSessionId, MainAdminOnly: false, OwnGroup: true));
        Assert.Equal([DownloadHub.AdminRoleGroup, DownloadHub.SessionGroup(guestSessionId)], guestSends.Select(send => send.Group));
    }

    // The group and the body of each send. A send to every connection counts as the group "get_All".
    private static async Task<IReadOnlyList<(string Group, object? Body)>> SendsOfAsync(string eventName, object body)
    {
        var sends = new List<(string Group, object? Body)>();
        using ServiceProvider services = CreateServices();
        SignalRNotificationService notifications = CreateNotifications(eventName, sends, services);

        await notifications.NotifyAllAsync(eventName, body);
        return sends;
    }

    private static async Task<IReadOnlyList<(string Group, object? Body)>> SessionSendsOfAsync(SessionAudience audience)
    {
        var sends = new List<(string Group, object? Body)>();
        var body = new { sessionId = audience.SessionId.ToString() };
        using ServiceProvider services = CreateServices();
        SignalRNotificationService notifications = CreateNotifications(SignalREvents.UserPreferencesUpdated, sends, services);

        await notifications.NotifySessionAsync(SignalREvents.UserPreferencesUpdated, body, audience);
        Assert.All(sends, send => Assert.Same(body, send.Body));
        return sends;
    }

    // The end of a reset empties the dashboard's cache before it is sent.
    private static ServiceProvider CreateServices()
        => new ServiceCollection()
            .AddSingleton(DashboardBatchCacheContractTests.CreateProxy<IDashboardBatchService>((_, _) => null))
            .BuildServiceProvider();

    private static SignalRNotificationService CreateNotifications(
        string eventName,
        List<(string Group, object? Body)> sends,
        ServiceProvider services)
    {
        IHubContext<DownloadHub> hub = CacheDashboardRefreshTests.HubSending((target, sentName, sentBody) =>
        {
            Assert.Equal(eventName, sentName);
            sends.Add((target.Names.Count == 0 ? target.Member : string.Join(",", target.Names), sentBody));
            return Task.CompletedTask;
        });
        return new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!, NullLogger<SignalRNotificationService>.Instance, services);
    }
}
