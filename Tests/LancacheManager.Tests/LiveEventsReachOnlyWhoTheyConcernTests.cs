using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static LancacheManager.Core.Services.UserPreferencesService;
using HubOverLongPolling = LancacheManager.Tests.DownloadHubCookieConnectionTests.HubOverLongPolling;

namespace LancacheManager.Tests;

/// <summary>
/// A live event tells a browser no more than the page behind it may read. A guest hears nothing about another
/// person's session, a hidden client name or a saved game login, nobody but the owner hears about the owner's
/// sessions, and a user hears nothing about another person's session. The person a change concerns still hears it.
/// </summary>
// The host boots the app on the suite's shared database and shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class LiveEventsReachOnlyWhoTheyConcernTests
{
    /// <summary>
    /// The events a guest's browser may receive when the server sends them to everyone: the settings, download,
    /// calendar and cache changes its own pages read again, and signals that carry no value. An event outside this
    /// list says something about a session, a saved game login or a setting a guest may not read.
    /// </summary>
    private static readonly HashSet<string> ForEveryone = new(StringComparer.Ordinal)
    {
        SignalREvents.AccountsChanged,
        SignalREvents.AllowedTimeFormatsChanged,
        SignalREvents.BattleNetGuestPrefillConfigChanged,
        SignalREvents.CacheClearingComplete,
        SignalREvents.CacheRemovalModeChanged,
        SignalREvents.CacheScanBlockedChanged,
        SignalREvents.CacheScanComplete,
        SignalREvents.CacheSizeOutdated,
        SignalREvents.CacheSliceSizeChanged,
        SignalREvents.ClientGroupCreated,
        SignalREvents.ClientGroupDeleted,
        SignalREvents.ClientGroupsCleared,
        SignalREvents.ClientGroupUpdated,
        SignalREvents.ClientHostnamesChanged,
        SignalREvents.CorruptionRemovalComplete,
        SignalREvents.DatabaseResetProgress,
        SignalREvents.DatasourceCacheSizeChanged,
        SignalREvents.DefaultGuestPreferencesChanged,
        SignalREvents.DefaultGuestRefreshRateChanged,
        SignalREvents.DefaultGuestThemeChanged,
        SignalREvents.DirectoryPermissionsChanged,
        SignalREvents.DownloadHistoryChanged,
        SignalREvents.DownloadHistoryMergeComplete,
        SignalREvents.DownloadSpeedUpdate,
        SignalREvents.DownloadsRefresh,
        SignalREvents.EpicGameMappingsUpdated,
        SignalREvents.EpicGuestPrefillConfigChanged,
        SignalREvents.EventCreated,
        SignalREvents.EventDeleted,
        SignalREvents.EventsCleared,
        SignalREvents.EventUpdated,
        SignalREvents.EvictionRemovalComplete,
        SignalREvents.EvictionScanComplete,
        SignalREvents.EvictionSettingsChanged,
        SignalREvents.GameDetectionComplete,
        SignalREvents.GameImagesUpdated,
        SignalREvents.GameRemovalComplete,
        SignalREvents.GuestDurationUpdated,
        SignalREvents.GuestModeLockChanged,
        SignalREvents.GuestPrefillConfigChanged,
        SignalREvents.GuestRefreshRateLockChanged,
        SignalREvents.LogProcessingComplete,
        SignalREvents.LogRemovalComplete,
        SignalREvents.NginxReopenAvailabilityChanged,
        SignalREvents.PrefillCacheChanged,
        SignalREvents.PrefillDefaultsChanged,
        SignalREvents.PrefillTrafficSettingChanged,
        SignalREvents.RiotGuestPrefillConfigChanged,
        SignalREvents.ServiceCountsChanged,
        SignalREvents.ServiceRemovalComplete,
        SignalREvents.SignInConnectionsChanged,
        SignalREvents.StatusCheckResolverModeChanged,
        SignalREvents.SystemRefreshRateChanged,
        SignalREvents.ThemesChanged,
        SignalREvents.UnmappedFileRemovalComplete,
        // Sent after every guest's saved settings were deleted; it names no session, and each guest's page needs it.
        SignalREvents.UserPreferencesReset,
        SignalREvents.XboxGameMappingsUpdated,
        SignalREvents.XboxGuestPrefillConfigChanged
    };

    /// <summary>
    /// Every event the server's code sends to all browsers by name, found in the source, is sent once and read on a
    /// guest's own connection. A finished work's event reaches the guest without its contents, which can hold an error
    /// text or the name of a log source, so its dashboard still reads its numbers again. A settings event a guest may
    /// not read goes on reaching an account, whose pages show the setting.
    /// </summary>
    [Fact]
    public async Task NoEventSentToEveryoneTellsAGuestMoreThanItsPagesMayReadAsync()
    {
        // Read before the host starts: the host moves the working directory to a temporary root.
        List<string> sentToAll = EventsSentToAll();
        Assert.NotEmpty(sentToAll);

        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using HttpClient guestClient = await host.CreateGuestClientAsync();
        using HubOverLongPolling guest = await ConnectAsync(host, CookieOf(guestClient));
        using IServiceScope scope = host.Application.Services.CreateScope();
        (string userCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User);
        using HubOverLongPolling user = await ConnectAsync(host, userCookie);

        ISignalRNotificationService notifications = host.Application.Services.GetRequiredService<ISignalRNotificationService>();
        var markers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string eventName in sentToAll)
        {
            markers[eventName] = $"{eventName}-{Guid.NewGuid():N}";
            await notifications.NotifyAllAsync(eventName, markers[eventName]);
        }

        await SettleAsync(host, guest, user);
        var wrong = new List<string>();
        List<string> leaked = [.. sentToAll.Where(eventName => guest.HasReceived(markers[eventName]) && !ForEveryone.Contains(eventName))];
        if (leaked.Count > 0)
            wrong.Add($"it receives events about other people's sessions, the saved game logins or settings it may not read: {string.Join(", ", leaked)}");
        List<string> finished = [.. sentToAll.Where(eventName => ForEveryone.Contains(eventName) && eventName.EndsWith("Complete", StringComparison.Ordinal))];
        Assert.NotEmpty(finished);
        List<string> told = [.. finished.Where(eventName => guest.HasReceived(markers[eventName]))];
        if (told.Count > 0)
            wrong.Add($"it receives the contents of finished work: {string.Join(", ", told)}");
        List<string> silent = [.. finished.Where(eventName => !guest.HasReceived($"\"target\":\"{eventName}\""))];
        if (silent.Count > 0)
            wrong.Add($"its dashboard no longer hears that work finished: {string.Join(", ", silent)}");
        List<string> lost = [.. finished.Concat(
        [
            SignalREvents.MetricsSecurityUpdated, SignalREvents.NotificationDisplayModeChanged, SignalREvents.CacheDomainsRefreshed
        ]).Where(eventName => !user.HasReceived(markers[eventName]))];
        if (lost.Count > 0)
            wrong.Add($"an account, whose pages show these, no longer hears the contents of {string.Join(", ", lost)}");

        Assert.True(wrong.Count == 0, "a guest's browser: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// The list of prefilled games is answered to guests and to every account, so it does not say which game account
    /// loaded a game.
    /// </summary>
    [Fact]
    public async Task TheListOfPrefilledGamesNamesNoGameAccountAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        string game = $"prefilled-{Guid.NewGuid():N}";
        const string gameAccount = "steam-login-of-somebody";
        await host.Application.Services.GetRequiredService<PrefillCacheService>()
            .RecordCachedAppAsync(PrefillPlatform.Epic, game, "Quiet Harbor Simulator", 1, gameAccount);
        using HttpClient owner = await host.CreateAdminClientAsync();
        using HttpClient guest = await host.CreateGuestClientAsync();
        Guid guestSession = await AccountHolderRouteAccessTests.SessionIdAsync(guest);
        await SendAsync(owner.PostAsJsonAsync(
            $"/api/auth/guest/prefill/toggle/{guestSession}?service=epic", new GuestPrefillToggleRequest { Enabled = true }));

        foreach (HttpClient reader in new[] { owner, guest })
        {
            using HttpResponseMessage answer = await reader.GetAsync("/api/prefill-admin/cache?service=Epic");
            string body = await answer.Content.ReadAsStringAsync();
            Assert.Contains(game, body, StringComparison.Ordinal);
            Assert.False(
                body.Contains(gameAccount, StringComparison.Ordinal),
                "GET /api/prefill-admin/cache tells its reader which game account loaded a game");
        }
    }

    /// <summary>
    /// The owner changes a guest's and a user's settings and rights, uses their own second session and ends the
    /// others, each through the shipped route. A guest standing by hears none of it, a user and a second
    /// administrator hear nothing about the owner, and each person hears what happened to their own session.
    /// </summary>
    [Fact]
    public async Task AChangeToASessionReachesItsPersonAndNobodyWhoMayNotSeeItAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using IServiceScope scope = host.Application.Services.CreateScope();
        SessionService sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        IDbContextFactory<AppDbContext> contexts = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

        // The first account of the shared database owns the installation.
        await host.NewAccountAsync();
        UserAccount ownerAccount;
        await using (AppDbContext read = await contexts.CreateDbContextAsync())
        {
            ownerAccount = await read.UserAccounts.AsNoTracking().SingleAsync(account => account.IsMainAdmin);
        }

        (string ownerCookie, string ownerToken) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin, ownerAccount);
        (string secondAdminCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin);
        (string userCookie, string userToken) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User);
        Guid ownerSession = await SessionIdAsync(sessions, ownerToken);
        Guid userSession = await SessionIdAsync(sessions, userToken);
        using HttpClient guestClient = await host.CreateGuestClientAsync();
        Guid guestSession = await AccountHolderRouteAccessTests.SessionIdAsync(guestClient);
        using HttpClient bystanderClient = await host.CreateGuestClientAsync();

        using HubOverLongPolling owner = await ConnectAsync(host, ownerCookie);
        using HubOverLongPolling secondAdmin = await ConnectAsync(host, secondAdminCookie);
        using HubOverLongPolling user = await ConnectAsync(host, userCookie);
        using HubOverLongPolling guest = await ConnectAsync(host, CookieOf(guestClient));
        using HubOverLongPolling bystander = await ConnectAsync(host, CookieOf(bystanderClient));

        // The owner signs in on a second browser, which is where every change below is made.
        using HttpClient ownerClient = await host.CreateAdminClientAsync();
        Guid ownerBrowserSession = await AccountHolderRouteAccessTests.SessionIdAsync(ownerClient);

        var wrong = new List<string>();
        var sent = new List<(string EventName, Guid SessionId)> { (SignalREvents.UserSessionCreated, ownerBrowserSession) };

        await SendAsync(ownerClient.PatchAsJsonAsync($"/api/sessions/{guestSession}/refresh-rate", new RefreshRateRequest { RefreshRate = "SLOW" }));
        sent.Add((SignalREvents.GuestRefreshRateUpdated, guestSession));
        foreach (string service in new[] { "steam", "epic", "battlenet", "riot", "xbox" })
        {
            await SendAsync(ownerClient.PostAsJsonAsync(
                $"/api/auth/guest/prefill/toggle/{guestSession}?service={service}", new GuestPrefillToggleRequest { Enabled = true }));
        }
        sent.Add((SignalREvents.GuestPrefillPermissionChanged, guestSession));
        await SendAsync(guestClient.PutAsJsonAsync("/api/user-preferences", new UserPreferencesDto { DisableTooltips = true }));
        sent.Add((SignalREvents.UserPreferencesUpdated, guestSession));
        await SendAsync(ownerClient.PutAsJsonAsync($"/api/user-preferences/session/{userSession}", new UserPreferencesDto { SharpCorners = true }));
        sent.Add((SignalREvents.UserPreferencesUpdated, userSession));
        await SendAsync(ownerClient.PutAsJsonAsync("/api/user-preferences", new UserPreferencesDto { SharpCorners = true }));
        sent.Add((SignalREvents.UserPreferencesUpdated, ownerBrowserSession));
        await SendAsync(ownerClient.PatchAsJsonAsync($"/api/sessions/{ownerSession}/refresh-rate", new RefreshRateRequest { RefreshRate = "SLOW" }));
        sent.Add((SignalREvents.GuestRefreshRateUpdated, ownerSession));
        foreach (Guid active in new[] { guestSession, ownerSession })
        {
            await UseAgainAfterAPauseAsync(contexts, sessions, active);
            sent.Add((SignalREvents.SessionLastSeenUpdated, active));
        }

        // Each person's own page follows the change without a reload.
        foreach ((string person, HubOverLongPolling connection, string eventName, Guid session) in new[]
        {
            ("guest", guest, SignalREvents.GuestRefreshRateUpdated, guestSession),
            ("guest", guest, SignalREvents.GuestPrefillPermissionChanged, guestSession),
            ("guest", guest, SignalREvents.UserPreferencesUpdated, guestSession),
            ("user", user, SignalREvents.UserPreferencesUpdated, userSession),
            ("owner", owner, SignalREvents.GuestRefreshRateUpdated, ownerSession)
        })
        {
            if (!await connection.ReceivedAsync(Frame(eventName, session)))
                wrong.Add($"the {person} no longer hears {eventName} about their own session");
        }
        foreach (string service in new[] { "steam", "epic", "battlenet", "riot", "xbox" })
        {
            if (!await guest.ReceivedAsync($"\"service\":\"{service}\""))
                wrong.Add($"the guest never heard that {service} was turned on for them");
        }

        await SendAsync(ownerClient.PatchAsync($"/api/sessions/{guestSession}/revoke", null));
        sent.Add((SignalREvents.UserSessionRevoked, guestSession));
        await SendAsync(ownerClient.DeleteAsync($"/api/sessions/{guestSession}"));
        sent.Add((SignalREvents.UserSessionDeleted, guestSession));
        // An ended session's page learns it from the event or from its connection, which the server closes.
        if (!await guest.ReceivedAsync(Frame(SignalREvents.UserSessionRevoked, guestSession)) && !await guest.ClosedAsync())
            wrong.Add("the guest never learned that their own session ended");
        await SendAsync(ownerClient.PostAsync("/api/auth/logout", null));
        sent.Add((SignalREvents.UserSessionRevoked, ownerBrowserSession));

        // The owner may see every session, so once the owner holds every event, each has been sent.
        foreach ((string eventName, Guid session) in sent)
        {
            if (!await owner.ReceivedAsync(Frame(eventName, session)))
                wrong.Add($"the owner's Users page never heard {eventName}");
        }

        await SettleAsync(host, bystander, user, secondAdmin);
        foreach ((string eventName, Guid session) in sent)
        {
            bool aboutTheOwner = session == ownerSession || session == ownerBrowserSession;
            string whose = aboutTheOwner ? "the owner's" : session == guestSession ? "another guest's" : "a user's";
            if (bystander.HasReceived(Frame(eventName, session)))
                wrong.Add($"a guest hears {eventName} with {whose} session id");
            // The second administrator hears every session except the owner's.
            bool adminHeard = aboutTheOwner
                ? secondAdmin.HasReceived(Frame(eventName, session))
                : await secondAdmin.ReceivedAsync(Frame(eventName, session));
            if (adminHeard && aboutTheOwner)
                wrong.Add($"a second administrator hears {eventName} with the owner's session id");
            if (!adminHeard && !aboutTheOwner)
                wrong.Add($"the Users page of a second administrator no longer hears {eventName}");
            // A user hears only events about their own session.
            bool aboutTheUser = session == userSession;
            bool userHeard = aboutTheUser
                ? await user.ReceivedAsync(Frame(eventName, session))
                : user.HasReceived(Frame(eventName, session));
            if (userHeard && !aboutTheUser)
                wrong.Add($"a user hears {eventName} with {whose} session id");
            if (!userHeard && aboutTheUser)
                wrong.Add($"a user no longer hears {eventName} about their own session");
        }
        // The same ids under any other event or shape.
        foreach (Guid session in sent.Select(entry => entry.SessionId).Distinct())
        {
            if (bystander.HasReceived(session.ToString()))
                wrong.Add($"a guest's browser holds the session id {session} of somebody else");
        }
        foreach (Guid session in new[] { ownerSession, ownerBrowserSession })
        {
            if (user.HasReceived(session.ToString()) || secondAdmin.HasReceived(session.ToString()))
                wrong.Add($"an account other than the owner's holds the owner's session id {session}");
        }

        Assert.True(wrong.Count == 0, "live events about sessions reach the wrong people: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// The owner ends every guest's session on the Users page, or every session with a reset on the Data page. Each
    /// window learns that its own session ended, from the event or from the connection the server closes, and none reads
    /// whose else did.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndingManySessionsTellsEachWindowOnlyOfItsOwnEndAsync(bool everySession)
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using IServiceScope scope = host.Application.Services.CreateScope();
        SessionService sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        using HttpClient ownerClient = await host.CreateAdminClientAsync();
        Guid ownerSession = await AccountHolderRouteAccessTests.SessionIdAsync(ownerClient);
        (string userCookie, string userToken) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User);
        using HttpClient firstClient = await host.CreateGuestClientAsync();
        using HttpClient secondClient = await host.CreateGuestClientAsync();
        using HubOverLongPolling? secondAdmin = everySession
            ? null
            : await ConnectAsync(host, (await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin)).Cookie);
        using HubOverLongPolling user = await ConnectAsync(host, userCookie);
        using HubOverLongPolling first = await ConnectAsync(host, CookieOf(firstClient));
        using HubOverLongPolling second = await ConnectAsync(host, CookieOf(secondClient));
        Guid userSession = await SessionIdAsync(sessions, userToken);
        Guid firstSession = await AccountHolderRouteAccessTests.SessionIdAsync(firstClient);
        Guid secondSession = await AccountHolderRouteAccessTests.SessionIdAsync(secondClient);

        using var ending = new HttpRequestMessage(
            HttpMethod.Delete, everySession ? "/api/database/tables" : "/api/sessions/bulk/clear-guests");
        if (everySession)
            ending.Content = JsonContent.Create(new { tables = new[] { "UserSessions" } });
        await SendAsync(ownerClient.SendAsync(ending));

        var wrong = new List<string>();
        if (secondAdmin is not null)
        {
            if (!await secondAdmin.ReceivedAsync($"\"target\":\"{SignalREvents.UserSessionsCleared}\""))
                wrong.Add("the Users page of the second administrator no longer hears that the guests' sessions ended");
            await SettleAsync(host, user);
            if (user.HasReceived($"\"target\":\"{SignalREvents.UserSessionsCleared}\""))
                wrong.Add("a user hears that the guests' sessions ended");
        }
        foreach ((string person, HubOverLongPolling window, Guid own) in new[]
        {
            ("the first guest", first, firstSession), ("the second guest", second, secondSession), ("the user", user, userSession)
        }.Where(entry => everySession || entry.Item3 != userSession))
        {
            if (!await window.ReceivedAsync(own.ToString()) && !await window.ClosedAsync())
                wrong.Add($"{person} never learned that their session ended");
        }
        foreach ((string person, HubOverLongPolling window, Guid[] others) in new[]
        {
            ("the first guest", first, new[] { ownerSession, userSession, secondSession }),
            ("the second guest", second, new[] { ownerSession, userSession, firstSession }),
            ("the user", user, new[] { ownerSession })
        })
        {
            int read = others.Count(other => window.HasReceived(other.ToString()));
            if (read != 0)
                wrong.Add($"{person} reads the ids of {read} sessions they may not see");
        }

        Assert.True(
            wrong.Count == 0,
            $"after {(everySession ? "a reset of every session" : "the end of every guest's session")}: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Two users A and B, a second administrator and a guest are connected. Every session event for B reaches
    /// the administrator and B's own open window exactly once, and never reaches A or the guest. A's second
    /// browser sign-in reaches A's first window and the administrator exactly once.
    /// </summary>
    [Fact]
    public async Task ASessionEventReachesItsUserAndAdministratorsOnceAndNeverAnotherUserAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using IServiceScope scope = host.Application.Services.CreateScope();
        SessionService sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        IDbContextFactory<AppDbContext> contexts = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

        // Open the owner and guest sessions before the listeners connect so A does not receive their sign-in frames.
        // CreateAdminClientAsync creates the main administrator if the shared database has none yet, so every
        // NewAccountAsync call below creates a user-role account.
        using HttpClient ownerClient = await host.CreateAdminClientAsync();
        (string aUsername, string aPassword) = await host.NewAccountAsync();
        (string bUsername, string bPassword) = await host.NewAccountAsync();
        UserAccount accountA;
        UserAccount accountB;
        await using (AppDbContext read = await contexts.CreateDbContextAsync())
        {
            accountA = await read.UserAccounts.AsNoTracking().SingleAsync(account => account.Username == aUsername);
            accountB = await read.UserAccounts.AsNoTracking().SingleAsync(account => account.Username == bUsername);
        }

        using HttpClient guestClient = await host.CreateGuestClientAsync();
        (string secondAdminCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin);
        (string aFirstCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, accountA);
        (string bWindowCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, accountB);
        (_, string bOtherToken) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, accountB);
        Guid bOtherSession = await SessionIdAsync(sessions, bOtherToken);

        using HubOverLongPolling secondAdmin = await ConnectAsync(host, secondAdminCookie);
        using HubOverLongPolling aFirst = await ConnectAsync(host, aFirstCookie);
        using HubOverLongPolling bWindow = await ConnectAsync(host, bWindowCookie);
        using HubOverLongPolling guest = await ConnectAsync(host, CookieOf(guestClient));

        using HttpClient bClient = await AccountPasswordTests.SignedInClientAsync(host, bUsername, bPassword);
        Guid bSession = await AccountHolderRouteAccessTests.SessionIdAsync(bClient);
        await SendAsync(ownerClient.PutAsJsonAsync($"/api/user-preferences/session/{bSession}", new UserPreferencesDto { SharpCorners = true }));
        await SendAsync(ownerClient.PatchAsJsonAsync($"/api/sessions/{bSession}/refresh-rate", new RefreshRateRequest { RefreshRate = "SLOW" }));
        await UseAgainAfterAPauseAsync(contexts, sessions, bSession);
        await SendAsync(bClient.PostAsync("/api/auth/logout", null));
        await SendAsync(ownerClient.DeleteAsync($"/api/sessions/{bOtherSession}"));

        using HttpClient aSecondClient = await AccountPasswordTests.SignedInClientAsync(host, aUsername, aPassword);
        Guid aSecondSession = await AccountHolderRouteAccessTests.SessionIdAsync(aSecondClient);

        List<(string EventName, Guid SessionId)> bEvents =
        [
            (SignalREvents.UserSessionCreated, bSession),
            (SignalREvents.UserPreferencesUpdated, bSession),
            (SignalREvents.GuestRefreshRateUpdated, bSession),
            (SignalREvents.SessionLastSeenUpdated, bSession),
            (SignalREvents.UserSessionRevoked, bSession),
            (SignalREvents.UserSessionRevoked, bOtherSession),
            (SignalREvents.UserSessionDeleted, bOtherSession)
        ];
        (string EventName, Guid SessionId) aSignIn = (SignalREvents.UserSessionCreated, aSecondSession);

        var wrong = new List<string>();
        foreach ((string eventName, Guid session) in bEvents)
        {
            if (!await secondAdmin.ReceivedAsync(Frame(eventName, session)))
                wrong.Add($"the administrator never heard {eventName} for B's session {session}");
            if (!await bWindow.ReceivedAsync(Frame(eventName, session)))
                wrong.Add($"B's open window never heard {eventName} for B's session {session}");
        }
        if (!await secondAdmin.ReceivedAsync(Frame(aSignIn.EventName, aSignIn.SessionId)))
            wrong.Add("the administrator never heard A's second sign-in");
        if (!await aFirst.ReceivedAsync(Frame(aSignIn.EventName, aSignIn.SessionId)))
            wrong.Add("A's first window never heard A's second sign-in");

        await SettleAsync(host, secondAdmin, aFirst, bWindow, guest);

        foreach ((string eventName, Guid session) in bEvents)
        {
            string frame = Frame(eventName, session);
            int adminCount = RustLogProcessorRefreshContractTests.CountOccurrences(secondAdmin.Received, frame);
            int bCount = RustLogProcessorRefreshContractTests.CountOccurrences(bWindow.Received, frame);
            int aCount = RustLogProcessorRefreshContractTests.CountOccurrences(aFirst.Received, frame);
            int guestCount = RustLogProcessorRefreshContractTests.CountOccurrences(guest.Received, frame);
            if (adminCount != 1)
                wrong.Add($"the administrator heard {eventName} for B's session {session} {adminCount} times");
            if (bCount != 1)
                wrong.Add($"B's open window heard {eventName} for B's session {session} {bCount} times");
            if (aCount != 0)
                wrong.Add($"A heard {eventName} for B's session {session} {aCount} times");
            if (guestCount != 0)
                wrong.Add($"the guest heard {eventName} for B's session {session} {guestCount} times");
        }

        string aSignInFrame = Frame(aSignIn.EventName, aSignIn.SessionId);
        int aSignInCount = RustLogProcessorRefreshContractTests.CountOccurrences(aFirst.Received, aSignInFrame);
        int adminASignInCount = RustLogProcessorRefreshContractTests.CountOccurrences(secondAdmin.Received, aSignInFrame);
        int bASignInCount = RustLogProcessorRefreshContractTests.CountOccurrences(bWindow.Received, aSignInFrame);
        int guestASignInCount = RustLogProcessorRefreshContractTests.CountOccurrences(guest.Received, aSignInFrame);
        if (aSignInCount != 1)
            wrong.Add($"A's first window heard A's second sign-in {aSignInCount} times");
        if (adminASignInCount != 1)
            wrong.Add($"the administrator heard A's second sign-in {adminASignInCount} times");
        if (bASignInCount != 0)
            wrong.Add($"B heard A's second sign-in {bASignInCount} times");
        if (guestASignInCount != 0)
            wrong.Add($"the guest heard A's second sign-in {guestASignInCount} times");
        foreach (Guid bId in new[] { bSession, bOtherSession })
        {
            if (aFirst.Received.Contains(bId.ToString(), StringComparison.Ordinal))
                wrong.Add($"A received B's session id {bId} in a live event");
        }

        var allowedForA = new HashSet<string>(StringComparer.Ordinal)
        {
            SignalREvents.ActivityUpdated,
            SignalREvents.UserSessionCreated
        };
        List<string> receivedByA = ReceivedEventNames(aFirst.Received);
        List<string> unexpectedForA = [.. receivedByA.Where(name => !allowedForA.Contains(name)).Distinct(StringComparer.Ordinal)];
        if (unexpectedForA.Count > 0)
            wrong.Add($"A received events outside the allowed list: {string.Join(", ", unexpectedForA)}");

        Assert.True(wrong.Count == 0, "user session events reached the wrong windows: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// Prefill session events, run endings, sign-in run updates and activity snapshots for user B reach B's
    /// window and an administrator exactly once each, and never reach user A or a guest. A guest's sign-in
    /// run emits no OperationUpdated to the guest or to user A.
    /// </summary>
    [Fact]
    public async Task BPrefillAndRunEventsReachBAndAdministratorsOnceAndNeverAAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using IServiceScope scope = host.Application.Services.CreateScope();
        SessionService sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        IDbContextFactory<AppDbContext> contexts = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        ISignalRNotificationService notifications = host.Application.Services.GetRequiredService<ISignalRNotificationService>();
        IUnifiedOperationTracker tracker = host.Application.Services.GetRequiredService<IUnifiedOperationTracker>();
        IActivityRegistry activity = host.Application.Services.GetRequiredService<IActivityRegistry>();

        using HttpClient ownerClient = await host.CreateAdminClientAsync();
        (string aUsername, string aPassword) = await host.NewAccountAsync();
        (string bUsername, string bPassword) = await host.NewAccountAsync();
        UserAccount accountA;
        UserAccount accountB;
        await using (AppDbContext read = await contexts.CreateDbContextAsync())
        {
            accountA = await read.UserAccounts.AsNoTracking().SingleAsync(account => account.Username == aUsername);
            accountB = await read.UserAccounts.AsNoTracking().SingleAsync(account => account.Username == bUsername);
        }

        using HttpClient guestClient = await host.CreateGuestClientAsync();
        Guid guestSession = await AccountHolderRouteAccessTests.SessionIdAsync(guestClient);
        (string secondAdminCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin);
        (string aCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, accountA);
        (string bCookie, string bToken) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User, accountB);
        Guid bSession = await SessionIdAsync(sessions, bToken);

        string bDaemonId = Guid.NewGuid().ToString("N")[..16];
        Guid bPrefillRunId = Guid.NewGuid();
        var bAudience = new SessionAudience(bSession, MainAdminOnly: false, OwnGroup: false, UserAccountId: accountB.Id);
        var guestAudience = new SessionAudience(guestSession, MainAdminOnly: false, OwnGroup: true);
        await using (AppDbContext seed = await contexts.CreateDbContextAsync())
        {
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = bDaemonId,
                CreatedBySessionId = bSession,
                CreatedByAccountId = accountB.Id,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            await seed.SaveChangesAsync();
        }

        var daemon = new TestableSteamDaemonService(
            NullLogger<SteamDaemonService>.Instance,
            notifications,
            host.Application.Services.GetRequiredService<IConfiguration>(),
            host.Application.Services.GetRequiredService<IPathResolver>(),
            host.Application.Services.GetRequiredService<IStateService>(),
            host.Application.Services.GetRequiredService<PrefillSessionService>(),
            host.Application.Services.GetRequiredService<PrefillCacheService>(),
            host.Application.Services.GetRequiredService<IOptionsMonitor<PrefillNetworkOptions>>(),
            operationTracker: tracker);
        var bDaemon = new DaemonSession
        {
            Id = bDaemonId,
            UserId = bSession,
            IsPersistent = false,
            Status = DaemonSessionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        daemon.InjectSession(bDaemon);

        using HubOverLongPolling secondAdmin = await ConnectAsync(host, secondAdminCookie);
        using HubOverLongPolling aFirst = await ConnectAsync(host, aCookie);
        using HubOverLongPolling bWindow = await ConnectAsync(host, bCookie);
        using HubOverLongPolling guest = await ConnectAsync(host, CookieOf(guestClient));

        MethodInfo notifySessionAdmins = typeof(PrefillDaemonServiceBase).GetMethod(
            "NotifySessionAdminsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(DaemonSession), typeof(string), typeof(object)])!;
        Task SendViaBaseAsync(string eventName, object body) =>
            (Task)notifySessionAdmins.Invoke(daemon, [bDaemon, eventName, body])!;

        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon, "NotifyHubAsync", bDaemon, SignalREvents.DaemonSessionCreated, DaemonSessionDto.FromSession(bDaemon));
        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon, "NotifyHubAsync", bDaemon, SignalREvents.DaemonSessionUpdated, DaemonSessionDto.FromSession(bDaemon));
        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon, "BroadcastHistoryUpdatedAsync", bDaemon.Id, bAudience, false);
        await SendViaBaseAsync(SignalREvents.PrefillStateChanged, new
        {
            sessionId = bDaemon.Id,
            operationId = bPrefillRunId,
            state = "completed"
        });
        await SendViaBaseAsync(SignalREvents.DaemonSessionTerminated, new
        {
            sessionId = bDaemon.Id,
            reason = "ended"
        });
        using var bLoginCts = new CancellationTokenSource();
        Guid bLoginRunId = tracker.RegisterOperation(
            OperationType.PrefillLogin,
            "Steam Prefill Sign-In",
            bLoginCts,
            metadata: PrefillPlatform.Steam,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual) { Audience = bAudience },
            ownerSessionId: bSession);
        using var guestLoginCts = new CancellationTokenSource();
        Guid guestLoginRunId = tracker.RegisterOperation(
            OperationType.PrefillLogin,
            "Steam Prefill Sign-In",
            guestLoginCts,
            metadata: PrefillPlatform.Steam,
            notice: new RunNotice(NotificationMode.All, RunTrigger.Manual) { Audience = guestAudience },
            ownerSessionId: guestSession);
        await activity.ReportAsync(ActivityDomains.PrefillSession, bDaemon.Id, ActivityAspects.Present, true, audience: bAudience);
        await activity.ReportAsync(ActivityDomains.PrefillSession, bDaemon.Id, ActivityAspects.Present, false);

        (string EventName, string Marker)[] expectedForB =
        [
            (SignalREvents.DaemonSessionCreated, $"\"target\":\"{SignalREvents.DaemonSessionCreated}\""),
            (SignalREvents.DaemonSessionUpdated, $"\"target\":\"{SignalREvents.DaemonSessionUpdated}\""),
            (SignalREvents.PrefillHistoryUpdated, $"\"target\":\"{SignalREvents.PrefillHistoryUpdated}\""),
            (SignalREvents.PrefillStateChanged, $"\"target\":\"{SignalREvents.PrefillStateChanged}\""),
            (SignalREvents.DaemonSessionTerminated, $"\"target\":\"{SignalREvents.DaemonSessionTerminated}\""),
            (SignalREvents.OperationUpdated, bLoginRunId.ToString())
        ];
        var wrong = new List<string>();
        foreach ((string eventName, string marker) in expectedForB)
        {
            if (!await secondAdmin.ReceivedAsync(marker))
                wrong.Add($"the administrator never heard {eventName} for B");
            if (!await bWindow.ReceivedAsync(marker))
                wrong.Add($"B's window never heard {eventName} for B");
        }
        if (!await secondAdmin.ReceivedAsync(guestLoginRunId.ToString()))
            wrong.Add("the administrator never heard the guest's sign-in run");

        await SettleAsync(host, secondAdmin, aFirst, bWindow, guest);

        foreach ((string eventName, string marker) in expectedForB)
        {
            int adminCount = RustLogProcessorRefreshContractTests.CountOccurrences(secondAdmin.Received, marker);
            int bCount = RustLogProcessorRefreshContractTests.CountOccurrences(bWindow.Received, marker);
            if (adminCount != 1)
                wrong.Add($"the administrator heard {eventName} for B {adminCount} times");
            if (bCount != 1)
                wrong.Add($"B's window heard {eventName} for B {bCount} times");
        }
        if (RustLogProcessorRefreshContractTests.CountOccurrences(secondAdmin.Received, guestLoginRunId.ToString()) != 1)
            wrong.Add("the administrator did not hear the guest's sign-in run exactly once");
        if (guest.Received.Contains(SignalREvents.OperationUpdated, StringComparison.Ordinal))
            wrong.Add("the guest's window received OperationUpdated for its sign-in run");

        foreach (string secret in new[] { bDaemonId, bPrefillRunId.ToString(), bLoginRunId.ToString(), bSession.ToString(), guestLoginRunId.ToString() })
        {
            if (aFirst.Received.Contains(secret, StringComparison.Ordinal))
                wrong.Add($"A received {secret}");
        }
        foreach (string secret in new[] { bDaemonId, bPrefillRunId.ToString(), bLoginRunId.ToString(), bSession.ToString() })
        {
            if (guest.Received.Contains(secret, StringComparison.Ordinal))
                wrong.Add($"the guest received {secret}");
        }
        var allowedForA = new HashSet<string>(StringComparer.Ordinal) { SignalREvents.ActivityUpdated };
        List<string> unexpectedForA = [.. ReceivedEventNames(aFirst.Received).Where(name => !allowedForA.Contains(name)).Distinct(StringComparer.Ordinal)];
        if (unexpectedForA.Count > 0)
            wrong.Add($"A received events outside the allowed list: {string.Join(", ", unexpectedForA)}");
        if (!bWindow.Received.Contains(bDaemonId, StringComparison.Ordinal))
            wrong.Add("B's window never received B's prefill session activity");

        Assert.True(wrong.Count == 0, "prefill, run and activity events reached the wrong windows: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// While client names are hidden from guests, a group that is made, renamed, given an address and deleted tells a
    /// guest's browser only that the groups changed, so its dashboard still reads its rows again.
    /// </summary>
    [Fact]
    public async Task AHiddenClientNameAndItsAddressReachNoGuestAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        host.Application.Services.GetRequiredService<StateService>()
            .UpdateState(state => state.DefaultGuestShowClientNicknames = false);
        using HttpClient ownerClient = await host.CreateAdminClientAsync();
        using HttpClient guestClient = await host.CreateGuestClientAsync();
        using HubOverLongPolling guest = await ConnectAsync(host, CookieOf(guestClient));
        using (HttpResponseMessage refused = await guestClient.GetAsync("/api/client-groups"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        string made = $"made-{Guid.NewGuid():N}"[..20];
        string renamed = $"renamed-{Guid.NewGuid():N}"[..20];
        const string firstAddress = "10.231.77.41";
        const string secondAddress = "10.231.77.42";
        using HttpResponseMessage created = await ownerClient.PostAsJsonAsync(
            "/api/client-groups", new CreateClientGroupRequest { Nickname = made, InitialIps = [firstAddress] });
        Assert.True(created.IsSuccessStatusCode, $"the group was answered {(int)created.StatusCode}");
        long group = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await SendAsync(ownerClient.PutAsJsonAsync(
            $"/api/client-groups/{group}", new UpdateClientGroupRequest { Nickname = renamed, SeparateMemberRows = false }));
        await SendAsync(ownerClient.PutAsJsonAsync(
            $"/api/client-groups/{group}/members", new SetMembersRequest { ClientIps = [firstAddress, secondAddress] }));
        await SendAsync(ownerClient.DeleteAsync($"/api/client-groups/{group}"));

        var wrong = new List<string>();
        foreach (string eventName in new[] { SignalREvents.ClientGroupCreated, SignalREvents.ClientGroupUpdated, SignalREvents.ClientGroupDeleted })
        {
            if (!await guest.ReceivedAsync($"\"target\":\"{eventName}\""))
                wrong.Add($"the guest's dashboard no longer hears {eventName}");
        }
        await SettleAsync(host, guest);
        foreach (string hidden in new[] { made, renamed, firstAddress, secondAddress })
        {
            if (guest.HasReceived(hidden))
                wrong.Add($"the guest's browser received {hidden}");
        }

        Assert.True(wrong.Count == 0, "client names are hidden from guests, but: " + string.Join("; ", wrong));
    }

    /// <summary>The events the server's source names in a call that sends to every browser.</summary>
    private static List<string> EventsSentToAll()
    {
        string api = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager");
        return [.. Directory.EnumerateFiles(api, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(file => Regex.Matches(
                File.ReadAllText(file),
                @"NotifyAll(?:Async|FireAndForget)\(\s*SignalREvents\.(?<name>\w+)",
                RegexOptions.None,
                TimeSpan.FromSeconds(5)))
            .Select(match => match.Groups["name"].Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    internal static async Task<HubOverLongPolling> ConnectAsync(EndpointAuthorizationHost host, string cookie)
    {
        var connection = new HubOverLongPolling(host.Application.Server.CreateClient(), cookie);
        await connection.AddTokenAsync();
        Assert.Equal(HttpStatusCode.OK, await connection.NegotiateAsync());
        await connection.StartAsync();
        // The hub joins the groups first and seeds the caller last.
        Assert.True(await connection.ReceivedAsync(SignalREvents.ActivityUpdated), "the hub never seeded the connection");
        return connection;
    }

    /// <summary>
    /// Sends one last message to every browser and waits for it. A connection receives its messages in send order, so
    /// what it does not hold by then was never sent to it.
    /// </summary>
    private static async Task SettleAsync(EndpointAuthorizationHost host, params HubOverLongPolling[] connections)
    {
        string last = $"last-{Guid.NewGuid():N}";
        await host.Application.Services.GetRequiredService<IHubContext<DownloadHub>>()
            .Clients.All.SendAsync(SignalREvents.ActivityUpdated, last);
        foreach (HubOverLongPolling connection in connections)
        {
            Assert.True(await connection.ReceivedAsync(last), "a connection stopped receiving live updates");
        }
    }

    /// <summary>The session is used again two minutes after its last use, as the sign-in check records it.</summary>
    private static async Task UseAgainAfterAPauseAsync(
        IDbContextFactory<AppDbContext> contexts, SessionService sessions, Guid sessionId)
    {
        DateTime before = DateTime.UtcNow.AddMinutes(-2);
        await using (AppDbContext context = await contexts.CreateDbContextAsync())
        {
            await context.UserSessions.Where(session => session.Id == sessionId)
                .ExecuteUpdateAsync(update => update.SetProperty(session => session.LastSeenAtUtc, before));
        }
        UserSession used = Assert.IsType<UserSession>(await sessions.GetSessionByIdAsync(sessionId));
        await sessions.UpdateLastSeenAsync(used);
    }

    private static async Task SendAsync(Task<HttpResponseMessage> request)
    {
        using HttpResponseMessage response = await request;
        Assert.True(
            response.IsSuccessStatusCode,
            $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<Guid> SessionIdAsync(SessionService sessions, string rawToken)
        => Assert.IsType<UserSession>(await sessions.ValidateSessionAsync(rawToken)).Id;

    private static string CookieOf(HttpClient client) => client.DefaultRequestHeaders.GetValues("Cookie").Single();

    private static string Frame(string eventName, Guid sessionId)
        => $"\"target\":\"{eventName}\",\"arguments\":[{{\"sessionId\":\"{sessionId}\"";

    private static List<string> ReceivedEventNames(string frames)
    {
        var names = new List<string>();
        foreach (string chunk in frames.Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
        {
            using JsonDocument document = JsonDocument.Parse(chunk);
            if (document.RootElement.TryGetProperty("type", out JsonElement kind)
                && kind.GetInt32() == 1
                && document.RootElement.TryGetProperty("target", out JsonElement target)
                && target.GetString() is string name)
            {
                names.Add(name);
            }
        }
        return names;
    }
}
