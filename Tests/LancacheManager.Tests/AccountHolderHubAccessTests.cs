using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// The hubs decide group membership and admission themselves, outside the route authorization the
/// endpoint contract test covers. Getting a user into the wrong group is silent: the page renders and
/// then never updates, because the group is the broadcast fan-out.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountHolderHubAccessTests
{
    // The page's create answers each refusal with the access key; a page still open from the previous version
    // calls the older method and still reads the sentence.
    [Theory]
    [InlineData("revoked", false)]
    [InlineData("deleted", false)]
    [InlineData("expired", false)]
    [InlineData("grant", false)]
    [InlineData("revoked", true)]
    public async Task GuestAuthorizationAsync(string change, bool previousPage)
    {
        using var host = new EndpointAuthorizationHost(authenticationEnabled: true);
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using var scope = host.Application.Services.CreateScope();
        var request = await SessionCookieAsync(host, scope, SessionType.Guest,
            session => session.SteamPrefillExpiresAtUtc = DateTime.UtcNow.AddHours(1));
        var (hub, connection) = await ConnectToSteamDaemonHubAsync(host, scope, request);
        var owner = Assert.IsType<Guid>(connection.Items["SessionId"]);
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        if (change == "revoked")
            await sessions.RevokeSessionAsync(owner);
        else if (change == "deleted")
            await sessions.DeleteSessionAsync(owner);
        else
        {
            await using var database = await host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var row = await database.UserSessions.SingleAsync(session => session.Id == owner);
            if (change == "expired") row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            else row.SteamPrefillExpiresAtUtc = null;
            await database.SaveChangesAsync();
        }
        if (previousPage)
        {
            var error = await Assert.ThrowsAsync<HubException>(() => hub.CreateSessionAsync());
            Assert.Equal("Session access is no longer valid.", error.Message);
        }
        else
        {
            CreateSessionResult? answer = null;
            var refused = await Record.ExceptionAsync(async () => answer = await hub.OpenSessionAsync());
            Assert.Null(refused);
            Assert.Null(answer!.Session);
            Assert.Equal("errors.prefill.accessEnded", answer.StageKey);
        }
        Assert.Empty(host.Application.Services.GetRequiredService<SteamDaemonService>().GetUserSessions(owner));
    }

    [Fact]
    public async Task SharedManagementAccessEndsOnlyAfterASecureModeIsSaved()
    {
        using var host = new EndpointAuthorizationHost(authenticationEnabled: false);
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using var scope = host.Application.Services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var shared = await sessions.GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext());
        Assert.NotNull(shared);
        Assert.True(sessions.CanManage(shared.Value.Session));

        host.Application.Services.GetRequiredService<LancacheManager.Infrastructure.Services.StateService>()
            .UpdateAccess(access => access.Mode = AccountMode.Password);

        Assert.False(sessions.CanManage(shared.Value.Session));
        Assert.True(sessions.CanManage(new UserSession
        {
            Id = Guid.NewGuid(),
            AccountId = Guid.NewGuid(),
            SessionType = SessionType.User,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        }));
    }

    [Fact]
    public void DisconnectingASessionAbortsEveryConnectionAndAnyLateRegistration()
    {
        var connections = new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance);
        var sessionId = Guid.NewGuid();
        var aborted = new List<string>();
        connections.RegisterConnection(sessionId, "first", () => aborted.Add("first"));
        connections.RegisterConnection(sessionId, "second", () => aborted.Add("second"));

        Assert.Equal(2, connections.DisconnectSession(sessionId));
        connections.RegisterConnection(sessionId, "late", () => aborted.Add("late"));

        Assert.True(connections.IsDisconnected(sessionId));
        Assert.Equal(new[] { "first", "late", "second" }, aborted.Order());
    }

    [Fact]
    public void ReplacementRemainsTrackedAcrossBothUnregisterOrderings()
    {
        foreach (var unregisterFirst in new[] { true, false })
        {
            var connections = new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance);
            var sessionId = Guid.NewGuid();
            var replacementAborted = false;
            connections.RegisterConnection(sessionId, "old");

            if (unregisterFirst)
            {
                connections.UnregisterConnection("old");
                connections.RegisterConnection(sessionId, "replacement", () => replacementAborted = true);
            }
            else
            {
                connections.RegisterConnection(sessionId, "replacement", () => replacementAborted = true);
                connections.UnregisterConnection("old");
            }

            Assert.Equal(1, connections.DisconnectSession(sessionId));
            Assert.True(replacementAborted);
        }
    }

    [Fact]
    public void AbortMarksDropWhenSessionEndsOrRetentionExpires()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<ConnectionTrackingService>>(NullLogger<ConnectionTrackingService>.Instance);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ConnectionTrackingService>();
        using var container = services.BuildServiceProvider();
        var connections = container.GetRequiredService<ConnectionTrackingService>();

        // Disconnecting a session permanently ends it without adding an abort mark.
        var endedSession = Guid.NewGuid();
        connections.DisconnectSession(endedSession);
        Assert.Equal(0, SessionAbortedAtCount(connections));
        Assert.True(connections.IsDisconnected(endedSession));
        Assert.False(connections.RegisterConnection(endedSession, "late-after-disconnect"));

        // Ending a session that already had a password-change abort mark drops that mark at once.
        var reissuedThenEnded = Guid.NewGuid();
        var seqBeforeEnd = connections.CurrentAbortSequence();
        connections.AbortConnections(reissuedThenEnded);
        Assert.Equal(1, SessionAbortedAtCount(connections));
        Assert.True(connections.IsDisconnected(reissuedThenEnded, seqBeforeEnd));

        connections.DisconnectSession(reissuedThenEnded);
        Assert.Equal(0, SessionAbortedAtCount(connections));
        Assert.True(connections.IsDisconnected(reissuedThenEnded));
        Assert.False(connections.RegisterConnection(reissuedThenEnded, "late-after-reissue-end", authenticatedAt: seqBeforeEnd));

        // Active sessions keep their abort mark across the validation and handshake window, then drop it once expired.
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var sessionC = Guid.NewGuid();
        var seqBeforeA = connections.CurrentAbortSequence();
        connections.AbortConnections(sessionA);
        var seqAfterA = connections.CurrentAbortSequence();
        var seqBeforeB = connections.CurrentAbortSequence();
        connections.AbortConnections(sessionB);
        var seqBeforeC = connections.CurrentAbortSequence();
        connections.AbortConnections(sessionC);
        Assert.Equal(3, SessionAbortedAtCount(connections));

        // Inside the 10-minute window (past the 30-second handshake timeout), stale handshakes are still refused
        // and fresh post-reissue handshakes are accepted.
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.True(connections.IsDisconnected(sessionA, seqBeforeA));
        Assert.False(connections.RegisterConnection(sessionA, "stale-handshake", authenticatedAt: seqBeforeA));
        Assert.True(connections.RegisterConnection(sessionA, "fresh-handshake", authenticatedAt: seqAfterA));
        Assert.Equal(3, SessionAbortedAtCount(connections));

        // Past the 10-minute retention window:
        // 1. IsDisconnected drops sessionA's expired entry.
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(connections.IsDisconnected(sessionA, seqBeforeA));
        Assert.Equal(2, SessionAbortedAtCount(connections));

        // 2. RegisterConnection drops sessionB's expired entry through IsDisconnectedLocked.
        Assert.True(connections.RegisterConnection(sessionB, "after-expiry", authenticatedAt: seqBeforeB));
        Assert.Equal(1, SessionAbortedAtCount(connections));

        // 3. A later AbortConnections for another session sweeps sessionC's expired entry while recording only the new one.
        var sessionD = Guid.NewGuid();
        connections.AbortConnections(sessionD);
        Assert.Equal(1, SessionAbortedAtCount(connections));
        Assert.False(connections.IsDisconnected(sessionC, seqBeforeC));

        // 4. A later DisconnectSession sweeps sessionD's expired entry without inserting one for the ended session.
        clock.Advance(TimeSpan.FromMinutes(11));
        connections.DisconnectSession(Guid.NewGuid());
        Assert.Equal(0, SessionAbortedAtCount(connections));
    }

    private static int SessionAbortedAtCount(ConnectionTrackingService connections)
    {
        var field = typeof(ConnectionTrackingService).GetField(
            "_sessionAbortedAt",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var map = field!.GetValue(connections) as System.Collections.IDictionary;
        Assert.NotNull(map);
        return map!.Count;
    }

    /// <summary>
    /// A user joins the same download-hub group as an admin, and a guest still joins the guest group.
    /// </summary>
    [Fact]
    public async Task TheDownloadHubPutsAUserInTheSameGroupAsAnAdminAndLeavesAGuestWhereItWas()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var scope = host.Application.Services.CreateScope();

        var admin = await SessionCookieAsync(host, scope, SessionType.Admin);
        var user = await SessionCookieAsync(host, scope, SessionType.User);
        var guest = await SessionCookieAsync(host, scope, SessionType.Guest);

        Assert.Equal(
            new[] { DownloadHub.AuthenticatedUsersGroup, DownloadHub.AdminGroup, "OtherAdminUsers" },
            (await ConnectToDownloadHubAsync(host, scope, admin)).Groups.Joined);
        Assert.Equal(
            new[] { DownloadHub.AuthenticatedUsersGroup, DownloadHub.AdminGroup, "OtherAdminUsers" },
            (await ConnectToDownloadHubAsync(host, scope, user)).Groups.Joined);
        Assert.Equal(
            new[] { DownloadHub.AuthenticatedUsersGroup, DownloadHub.GuestGroup },
            (await ConnectToDownloadHubAsync(host, scope, guest)).Groups.Joined);
    }

    [Fact]
    public async Task OwnerAndSecondaryAccountHoldersJoinSeparateGroupsAndSeeScopedActivityAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var scope = host.Application.Services.CreateScope();
        var sessionService = scope.ServiceProvider.GetRequiredService<SessionService>();
        var dbContexts = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

        var secondaryAccount = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = $"secondary-{Guid.NewGuid():N}",
            PasswordHash = "unused",
            Role = SessionType.Admin,
            IsMainAdmin = false,
            CreatedAtUtc = DateTime.UtcNow
        };
        UserAccount ownerAccount;
        await using (var database = await dbContexts.CreateDbContextAsync())
        {
            ownerAccount = await database.UserAccounts.SingleOrDefaultAsync(account => account.IsMainAdmin)
                ?? new UserAccount
                {
                    Id = Guid.NewGuid(),
                    Username = $"owner-{Guid.NewGuid():N}",
                    PasswordHash = "unused",
                    Role = SessionType.Admin,
                    IsMainAdmin = true,
                    CreatedAtUtc = DateTime.UtcNow
                };
            if (database.Entry(ownerAccount).State == EntityState.Detached)
            {
                database.UserAccounts.Add(ownerAccount);
            }
            database.UserAccounts.Add(secondaryAccount);
            await database.SaveChangesAsync();
        }

        var ownerCreated = await sessionService.CreateAccountSessionAsync(new DefaultHttpContext(), ownerAccount);
        var secondaryCreated = await sessionService.CreateAccountSessionAsync(new DefaultHttpContext(), secondaryAccount);

        var ownerRequest = new DefaultHttpContext();
        ownerRequest.Items["Session"] = await sessionService.ValidateSessionAsync(ownerCreated.RawToken);
        var secondaryRequest = new DefaultHttpContext();
        secondaryRequest.Items["Session"] = await sessionService.ValidateSessionAsync(secondaryCreated.RawToken);

        var ownerConnection = await ConnectToDownloadHubAsync(host, scope, ownerRequest);
        var secondaryConnection = await ConnectToDownloadHubAsync(host, scope, secondaryRequest);

        Assert.Equal(
            new[] { DownloadHub.AuthenticatedUsersGroup, DownloadHub.AdminGroup, "MainAdminUsers" },
            ownerConnection.Groups.Joined);
        Assert.Equal(
            new[] { DownloadHub.AuthenticatedUsersGroup, DownloadHub.AdminGroup, "OtherAdminUsers" },
            secondaryConnection.Groups.Joined);

        var ownerSnapshot = Assert.IsType<ActivitySnapshot>(ownerConnection.Clients.Recorded.Sent.Last());
        var secondarySnapshot = Assert.IsType<ActivitySnapshot>(secondaryConnection.Clients.Recorded.Sent.Last());

        var ownerKey = ownerCreated.Session.Id.ToString();
        var secondaryKey = secondaryCreated.Session.Id.ToString();

        Assert.Contains(ownerSnapshot.Activities, item =>
            item.Domain == ActivityDomains.UserSession && item.Key == ownerKey);
        Assert.Contains(ownerSnapshot.Activities, item =>
            item.Domain == ActivityDomains.UserSession && item.Key == secondaryKey);
        Assert.DoesNotContain(secondarySnapshot.Activities, item =>
            item.Domain == ActivityDomains.UserSession && item.Key == ownerKey);
        Assert.Contains(secondarySnapshot.Activities, item =>
            item.Domain == ActivityDomains.UserSession && item.Key == secondaryKey);
    }

    [Fact]
    public async Task AnAccountHolderJoinsTheAdminGroupAfterItsTokenIsRenewed()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var scope = host.Application.Services.CreateScope();

        var request = await SessionCookieAsync(host, scope, SessionType.Admin);
        var id = request.GetUserSession()!.Id;
        var connection = await ConnectToDownloadHubAsync(host, scope, request);

        await using (var database = await host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var row = await database.UserSessions.SingleAsync(session => session.Id == id);
            row.SessionTokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"))));
            row.PreviousSessionTokenHash = null;
            await database.SaveChangesAsync();
        }

        connection.Groups.Joined.Clear();
        await connection.Hub.JoinAuthenticatedGroupAsync();
        Assert.Contains(DownloadHub.AdminGroup, connection.Groups.Joined);

        await scope.ServiceProvider.GetRequiredService<SessionService>().RevokeSessionAsync(id);
        connection.Groups.Joined.Clear();
        await connection.Hub.JoinAuthenticatedGroupAsync();
        Assert.Empty(connection.Groups.Joined);
    }

    [Fact]
    public async Task AnAccountHolderWhoseAccountIsDisabled_CannotJoinTheAdminGroup()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var scope = host.Application.Services.CreateScope();

        var request = await SessionCookieAsync(host, scope, SessionType.Admin);
        var accountId = request.GetUserSession()!.AccountId;
        var connection = await ConnectToDownloadHubAsync(host, scope, request);

        await using (var database = await host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var account = await database.UserAccounts.SingleAsync(a => a.Id == accountId);
            account.IsDisabled = true;
            await database.SaveChangesAsync();
        }

        connection.Groups.Joined.Clear();
        await connection.Hub.JoinAuthenticatedGroupAsync();
        Assert.Empty(connection.Groups.Joined);
    }

    /// <summary>
    /// The snapshot a newly-connected client is seeded with is the same for a user as for an admin, and
    /// still trimmed for a guest. This is the second thing the download hub decides from the session type
    /// and it is invisible to group membership.
    /// </summary>
    [Fact]
    public async Task TheDownloadHubSeedsAUserWithTheSameActivitySnapshotAsAnAdmin()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var scope = host.Application.Services.CreateScope();

        // A non-download entry is what separates the two snapshots; a guest sees only the download domain.
        await host.Application.Services.GetRequiredService<IActivityRegistry>()
            .ReportAsync(ActivityDomains.Schedule, "hub-access", ActivityAspects.Running, isActive: true);

        var admin = await Seeded(await ConnectToDownloadHubAsync(host, scope, await SessionCookieAsync(host, scope, SessionType.Admin)));
        var user = await Seeded(await ConnectToDownloadHubAsync(host, scope, await SessionCookieAsync(host, scope, SessionType.User)));
        var guest = await Seeded(await ConnectToDownloadHubAsync(host, scope, await SessionCookieAsync(host, scope, SessionType.Guest)));

        // Compared by domain rather than by entry count: every session created here reports its own
        // presence into the same registry, so the counts move between one connection and the next.
        Assert.Contains(ActivityDomains.Schedule, Domains(admin));
        Assert.Equal(Domains(admin), Domains(user));
        Assert.DoesNotContain(ActivityDomains.Schedule, Domains(guest));

        static SortedSet<string> Domains(ActivitySnapshot snapshot)
            => new(snapshot.Activities.Select(entry => entry.Domain), StringComparer.Ordinal);

        static Task<ActivitySnapshot> Seeded(DownloadHubConnection connection) =>
            Task.FromResult(Assert.IsType<ActivitySnapshot>(Assert.Single(connection.Clients.Recorded.Sent)));
    }

    /// <summary>
    /// A caller with no session cookie is still refused by the download hub. That is the API-key caller,
    /// which authenticates on a header the hub never reads.
    /// </summary>
    [Fact]
    public async Task TheDownloadHubStillRefusesACallerWithNoSessionCookie()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var scope = host.Application.Services.CreateScope();
        var connection = await ConnectToDownloadHubAsync(host, scope, new DefaultHttpContext());

        Assert.True(connection.Context.Aborted);
        Assert.Empty(connection.Groups.Joined);
    }

    /// <summary>
    /// A user is admitted to a prefill daemon hub on the same terms as an admin, and every other caller
    /// is admitted or refused exactly as before: a guest needs an unexpired grant, and a caller with no
    /// cookie is refused.
    /// </summary>
    [Fact]
    public async Task ThePrefillDaemonHubAdmitsAUserOnTheSameTermsAsAnAdmin()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using var scope = host.Application.Services.CreateScope();

        var grantedGuest = await SessionCookieAsync(host, scope, SessionType.Guest, GrantSteamPrefill);

        foreach (var (caller, cookie, admitted) in new[]
                 {
                     ("an admin", await SessionCookieAsync(host, scope, SessionType.Admin), true),
                     ("a user", await SessionCookieAsync(host, scope, SessionType.User), true),
                     ("a guest with a grant", grantedGuest, true),
                     ("a guest without a grant", await SessionCookieAsync(host, scope, SessionType.Guest), false),
                     ("a caller with no cookie", new DefaultHttpContext(), false)
                 })
        {
            var connection = await ConnectToSteamDaemonHubAsync(host, scope, cookie);
            Assert.True(admitted != connection.Context.Aborted, $"The Steam daemon hub got {caller} wrong.");
            Assert.Equal(admitted, connection.Context.Items.ContainsKey("SessionId"));
        }
    }

    [Fact]
    public async Task AccountHoldersCanReplayPersistentProgressWithoutGainingTemporaryOrControlAccessAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using var scope = host.Application.Services.CreateScope();

        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var notificationRecorder = (RecordingNotificationProxy)notifications;
        var daemon = new TestableSteamDaemonService(
            NullLogger<SteamDaemonService>.Instance,
            notifications,
            host.Application.Services.GetRequiredService<IConfiguration>(),
            host.Application.Services.GetRequiredService<IPathResolver>(),
            host.Application.Services.GetRequiredService<IStateService>(),
            scope.ServiceProvider.GetRequiredService<PrefillSessionService>(),
            scope.ServiceProvider.GetRequiredService<PrefillCacheService>(),
            host.Application.Services.GetRequiredService<IOptionsMonitor<PrefillNetworkOptions>>());

        var userRequest = await SessionCookieAsync(host, scope, SessionType.User);
        var sessionService = scope.ServiceProvider.GetRequiredService<SessionService>();
        var rawToken = SessionService.TokenFromCookie(userRequest);
        var userSession = await sessionService.ValidateSessionAsync(rawToken!);
        Assert.NotNull(userSession);

        var persistent = new DaemonSession
        {
            Id = "shared-persistent",
            UserId = Guid.NewGuid(),
            IsPersistent = true,
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.Authenticated,
            Client = DispatchProxy.Create<IDaemonClient, NullReturningProxy>()
        };
        var ownedTemporary = new DaemonSession
        {
            Id = "owned-temporary",
            UserId = userSession!.Id,
            IsTemporary = true,
            Status = DaemonSessionStatus.Active,
            Client = DispatchProxy.Create<IDaemonClient, NullReturningProxy>()
        };
        var otherTemporary = new DaemonSession
        {
            Id = "other-temporary",
            UserId = Guid.NewGuid(),
            IsTemporary = true,
            Status = DaemonSessionStatus.Active,
            Client = DispatchProxy.Create<IDaemonClient, NullReturningProxy>()
        };
        var runId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow;
        persistent.Runs[runId] = new DaemonRun
        {
            PrefillRunId = runId,
            SessionId = persistent.Id,
            DaemonInstanceId = "instance",
            Options = new DaemonRunOptions(),
            Snapshot = new DaemonRunSnapshot
            {
                OperationId = runId.ToString(),
                DaemonInstanceId = "instance",
                StartedAt = startedAt,
                UpdatedAt = startedAt,
                State = "downloading"
            },
            LastProgress = new PrefillProgress
            {
                State = "downloading",
                CurrentAppName = "Shared game",
                TotalBytesTransferred = 33_200_000_000
            }
        };
        daemon.InjectSession(persistent);
        daemon.InjectSession(ownedTemporary);
        daemon.InjectSession(otherTemporary);

        var connection = await ConnectToSteamDaemonHubAsync(host, scope, userRequest, daemon);
        await connection.Hub.SubscribeToSessionAsync(persistent.Id);

        Assert.Contains(connection.Context.ConnectionId, persistent.SubscribedConnections);
        Assert.Contains(
            nameof(ISignalRNotificationService.SendToPrefillClientRawAsync),
            notificationRecorder.InvokedMethods);
        await connection.Hub.SubscribeToSessionAsync(ownedTemporary.Id);
        await Assert.ThrowsAsync<HubException>(
            () => connection.Hub.SubscribeToSessionAsync(otherTemporary.Id));
    }

    [Fact]
    public async Task GrantedGuestsCannotSubscribeToPersistentSessionsEvenWhenTheyMatchTheStoredOwnerAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using var scope = host.Application.Services.CreateScope();

        var guestRequest = await SessionCookieAsync(host, scope, SessionType.Guest, GrantSteamPrefill);
        var sessionService = scope.ServiceProvider.GetRequiredService<SessionService>();
        var rawToken = SessionService.TokenFromCookie(guestRequest);
        var guestSession = await sessionService.ValidateSessionAsync(rawToken!);
        Assert.NotNull(guestSession);

        var daemon = new TestableSteamDaemonService(
            NullLogger<SteamDaemonService>.Instance,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            host.Application.Services.GetRequiredService<IConfiguration>(),
            host.Application.Services.GetRequiredService<IPathResolver>(),
            host.Application.Services.GetRequiredService<IStateService>(),
            scope.ServiceProvider.GetRequiredService<PrefillSessionService>(),
            scope.ServiceProvider.GetRequiredService<PrefillCacheService>(),
            host.Application.Services.GetRequiredService<IOptionsMonitor<PrefillNetworkOptions>>());
        daemon.InjectSession(new DaemonSession
        {
            Id = "guest-owned-persistent",
            UserId = guestSession!.Id,
            IsPersistent = true,
            Status = DaemonSessionStatus.Active,
            Client = DispatchProxy.Create<IDaemonClient, NullReturningProxy>()
        });

        var connection = await ConnectToSteamDaemonHubAsync(host, scope, guestRequest, daemon);

        Assert.False(connection.Context.Aborted);
        await Assert.ThrowsAsync<HubException>(
            () => connection.Hub.SubscribeToSessionAsync("guest-owned-persistent"));
    }

    // Pins the ownership check on every hub method a guest with a grant can use to stop a prefill.
    [Theory]
    [InlineData(nameof(SteamDaemonHub.CancelPrefillRunAsync))]
    [InlineData(nameof(SteamDaemonHub.CancelLoginAsync))]
    [InlineData(nameof(SteamDaemonHub.CancelLoginAttemptAsync))]
    [InlineData(nameof(SteamDaemonHub.EndSessionAsync))]
    [InlineData(nameof(SteamDaemonHub.EndReconnectingRunAsync))]
    public async Task AGrantedGuestCannotControlAnotherSessionsPrefill(string method)
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using var scope = host.Application.Services.CreateScope();

        var guestRequest = await SessionCookieAsync(host, scope, SessionType.Guest, GrantSteamPrefill);
        var guestSession = await scope.ServiceProvider.GetRequiredService<SessionService>()
            .ValidateSessionAsync(SessionService.TokenFromCookie(guestRequest)!);
        Assert.NotNull(guestSession);

        var daemon = new TestableSteamDaemonService(
            NullLogger<SteamDaemonService>.Instance,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            host.Application.Services.GetRequiredService<IConfiguration>(),
            host.Application.Services.GetRequiredService<IPathResolver>(),
            host.Application.Services.GetRequiredService<IStateService>(),
            scope.ServiceProvider.GetRequiredService<PrefillSessionService>(),
            scope.ServiceProvider.GetRequiredService<PrefillCacheService>(),
            host.Application.Services.GetRequiredService<IOptionsMonitor<PrefillNetworkOptions>>());
        var runId = Guid.NewGuid();
        foreach (var (sessionId, owner) in new[] { ("another-sessions-prefill", Guid.NewGuid()), ("own-prefill", guestSession!.Id) })
        {
            daemon.InjectSession(new DaemonSession
            {
                Id = sessionId,
                UserId = owner,
                IsTemporary = true,
                Status = DaemonSessionStatus.Active,
                Client = DispatchProxy.Create<IDaemonClient, NullReturningProxy>()
            });
        }

        var connection = await ConnectToSteamDaemonHubAsync(host, scope, guestRequest, daemon);
        Func<string, Task> call = method switch
        {
            nameof(SteamDaemonHub.CancelPrefillRunAsync) => sessionId => connection.Hub.CancelPrefillRunAsync(sessionId, runId),
            nameof(SteamDaemonHub.CancelLoginAsync) => sessionId => connection.Hub.CancelLoginAsync(sessionId),
            nameof(SteamDaemonHub.CancelLoginAttemptAsync) => sessionId => connection.Hub.CancelLoginAttemptAsync(sessionId, null),
            nameof(SteamDaemonHub.EndSessionAsync) => connection.Hub.EndSessionAsync,
            nameof(SteamDaemonHub.EndReconnectingRunAsync) => sessionId => connection.Hub.EndReconnectingRunAsync(sessionId, runId),
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, null)
        };

        var refused = await Assert.ThrowsAsync<HubException>(() => call("another-sessions-prefill"));
        Assert.Equal("Access denied", refused.Message);
        if (method == nameof(SteamDaemonHub.CancelPrefillRunAsync))
        {
            // The own session passes the ownership check, so the cancel reaches the service, which has no such run.
            var missing = await Assert.ThrowsAsync<DaemonCommandException>(() => call("own-prefill"));
            Assert.Equal("operation-not-found", missing.ErrorCode);
        }
        else
        {
            await call("own-prefill");
        }
    }

    /// <summary>
    /// A guest dialog's timeout cancels the attempt it started. The hub passes that attempt to the service, so a cancel
    /// that names an older attempt leaves the newer sign-in running.
    /// </summary>
    [Fact]
    public async Task AStaleAttemptsCancelThroughTheHubLeavesTheNewerSignInRunningAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using var isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using var scope = host.Application.Services.CreateScope();

        var guestRequest = await SessionCookieAsync(host, scope, SessionType.Guest, GrantSteamPrefill);
        var guestSession = await scope.ServiceProvider.GetRequiredService<SessionService>()
            .ValidateSessionAsync(SessionService.TokenFromCookie(guestRequest)!);
        Assert.NotNull(guestSession);

        var daemon = new TestableSteamDaemonService(
            NullLogger<SteamDaemonService>.Instance,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            host.Application.Services.GetRequiredService<IConfiguration>(),
            host.Application.Services.GetRequiredService<IPathResolver>(),
            host.Application.Services.GetRequiredService<IStateService>(),
            scope.ServiceProvider.GetRequiredService<PrefillSessionService>(),
            scope.ServiceProvider.GetRequiredService<PrefillCacheService>(),
            host.Application.Services.GetRequiredService<IOptionsMonitor<PrefillNetworkOptions>>());
        var client = new ScriptedLoginDaemonClient();
        var session = new DaemonSession
        {
            Id = "own-prefill",
            UserId = guestSession!.Id,
            IsTemporary = true,
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.LoggingIn,
            Client = client
        };
        session.LoginAttempt = 5;
        daemon.InjectSession(session);
        var connection = await ConnectToSteamDaemonHubAsync(host, scope, guestRequest, daemon);

        Assert.False(await connection.Hub.CancelLoginAttemptAsync("own-prefill", 4));

        Assert.Equal(0, client.CancelLoginCallCount);
        Assert.Equal(DaemonAuthState.LoggingIn, session.AuthState);
    }

    /// <summary>
    /// SignalR binds a hub call by method name and argument count. A browser still running the version before this
    /// update calls CancelLoginAsync with the session id alone (PrefillPanel.tsx and usePrefillSteamAuth.ts of the
    /// previous bundle), and that call reaches the hub for as long as the tab stays open.
    /// </summary>
    [Fact]
    public void ABrowserFromBeforeTheUpdateCanStillCancelASignIn()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            "{\"type\":1,\"invocationId\":\"1\",\"target\":\"CancelLoginAsync\",\"arguments\":[\"session\"]}\u001e");
        var input = new System.Buffers.ReadOnlySequence<byte>(bytes);

        var parsed = new Microsoft.AspNetCore.SignalR.Protocol.JsonHubProtocol()
            .TryParseMessage(ref input, new SteamDaemonHubParameterTypes(), out var message);

        Assert.True(parsed);
        Assert.IsType<Microsoft.AspNetCore.SignalR.Protocol.InvocationMessage>(message);
    }

    private sealed class SteamDaemonHubParameterTypes : IInvocationBinder
    {
        public IReadOnlyList<Type> GetParameterTypes(string methodName) =>
            typeof(SteamDaemonHub).GetMethod(methodName)!.GetParameters().Select(p => p.ParameterType).ToArray();

        public Type GetReturnType(string invocationId) => throw new NotSupportedException();

        public Type GetStreamItemType(string streamId) => throw new NotSupportedException();
    }

    private static void GrantSteamPrefill(UserSession session)
        => session.SteamPrefillExpiresAtUtc = DateTime.UtcNow.AddHours(1);

    private static async Task<DownloadHubConnection> ConnectToDownloadHubAsync(
        EndpointAuthorizationHost host, IServiceScope scope, HttpContext request)
    {
        var connection = new DownloadHubConnection(request);
        var hub = new DownloadHub(
            host.Application.Services.GetRequiredService<ConnectionTrackingService>(),
            scope.ServiceProvider.GetRequiredService<SessionService>(),
            host.Application.Services.GetRequiredService<IActivityRegistry>(),
            host.Application.Services.GetRequiredService<ILogger<DownloadHub>>())
        {
            Context = connection.Context,
            Groups = connection.Groups,
            Clients = DispatchProxy.Create<IHubCallerClients, CallerRecordingClients>()
        };

        connection.Hub = hub;
        connection.Clients = (CallerRecordingClients)hub.Clients;
        await hub.OnConnectedAsync();
        return connection;
    }

    private static async Task<(SteamDaemonHub Hub, RecordingHubContext Context)> ConnectToSteamDaemonHubAsync(
        EndpointAuthorizationHost host,
        IServiceScope scope,
        HttpContext request,
        SteamDaemonService? daemon = null)
    {
        var context = new RecordingHubContext(request);
        var clients = DispatchProxy.Create<IHubCallerClients, CallerRecordingClients>();
        var hub = new SteamDaemonHub(
            daemon ?? host.Application.Services.GetRequiredService<SteamDaemonService>(),
            scope.ServiceProvider.GetRequiredService<SessionService>(),
            host.Application.Services.GetRequiredService<ILogger<SteamDaemonHub>>())
        {
            Context = context,
            Groups = new RecordingGroups(),
            Clients = clients
        };

        await hub.OnConnectedAsync();
        return (hub, context);
    }

    /// <summary>
    /// A request carrying a stored session of <paramref name="sessionType"/>. Account-holder roles use
    /// the account login path, while guests use the guest path, so hub authorization sees production-shaped rows.
    /// </summary>
    private static async Task<HttpContext> SessionCookieAsync(
        EndpointAuthorizationHost host,
        IServiceScope scope,
        SessionType sessionType,
        Action<UserSession>? alsoSet = null)
    {
        var sessionService = scope.ServiceProvider.GetRequiredService<SessionService>();
        var factory = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        (string RawToken, UserSession Session) created;
        if (sessionType == SessionType.Guest)
        {
            var guest = await sessionService.CreateGuestSessionAsync(new DefaultHttpContext());
            Assert.NotNull(guest);
            created = guest.Value;
        }
        else
        {
            var account = new UserAccount
            {
                Id = Guid.NewGuid(),
                Username = $"hub-{Guid.NewGuid():N}",
                PasswordHash = "unused",
                Role = sessionType,
                CreatedAtUtc = DateTime.UtcNow
            };
            await using (var database = await factory.CreateDbContextAsync())
            {
                database.UserAccounts.Add(account);
                await database.SaveChangesAsync();
            }
            created = await sessionService.CreateAccountSessionAsync(new DefaultHttpContext(), account);
        }

        await using (var database = await factory.CreateDbContextAsync())
        {
            var stored = await database.UserSessions.FirstAsync(s => s.Id == created.Session.Id);
            alsoSet?.Invoke(stored);
            await database.SaveChangesAsync();
        }

        var request = new DefaultHttpContext();
        sessionService.SetSessionCookie(request, created.RawToken, DateTime.UtcNow.AddDays(1));
        request.Request.Headers.Cookie = request.Response.Headers.SetCookie.ToString().Split(';')[0];
        // Publish the validated session on HttpContext.Items as the request authentication handler does for hub handshakes.
        request.Items["Session"] = await sessionService.ValidateSessionAsync(created.RawToken);
        return request;
    }

    private sealed class DownloadHubConnection
    {
        public DownloadHubConnection(HttpContext request) => Context = new RecordingHubContext(request);

        public RecordingHubContext Context { get; }
        public RecordingGroups Groups { get; } = new();
        public DownloadHub Hub { get; set; } = null!;
        public CallerRecordingClients Clients { get; set; } = null!;
    }

    private sealed class RecordingHubContext : HubCallerContext
    {
        private readonly CancellationTokenSource _aborted = new();
        private readonly FeatureCollection _features = new();

        public RecordingHubContext(HttpContext request)
            => _features.Set<IHttpContextFeature>(new HubHttpContext { HttpContext = request });

        public bool Aborted { get; private set; }

        public override string ConnectionId => "account-holder-hub-access";
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features => _features;
        public override CancellationToken ConnectionAborted => _aborted.Token;

        public override void Abort() => Aborted = true;
    }

    /// <summary>What <c>HubCallerContext.GetHttpContext()</c> reads the request off.</summary>
    private sealed class HubHttpContext : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class RecordingGroups : IGroupManager
    {
        public List<string> Joined { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Joined.Add(groupName);
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class RecordingCaller : ISingleClientProxy
    {
        public List<object?> Sent { get; } = [];

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Add(args.FirstOrDefault());
            return Task.CompletedTask;
        }

        public Task<T> InvokeCoreAsync<T>(string method, object?[] args, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// The hub only ever addresses its caller, so every other member falls through to the shared
    /// null-returning stand-in.
    /// </summary>
    private class CallerRecordingClients : NullReturningProxy
    {
        public RecordingCaller Recorded { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_Caller" ? Recorded : base.Invoke(targetMethod, args);
    }

    private class RecordingNotificationProxy : NullReturningProxy
    {
        public List<string> InvokedMethods { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null)
            {
                InvokedMethods.Add(targetMethod.Name);
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
