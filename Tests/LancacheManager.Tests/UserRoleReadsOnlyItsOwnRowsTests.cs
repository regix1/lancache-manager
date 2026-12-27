using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using LancacheManager.Security;
using static LancacheManager.Core.Services.UserPreferencesService;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A user-role caller reads only its own account, sessions, preferences and prefill rows, receives
/// an empty bans list, sees always-on prefill containers without the game account name, and gets
/// 404 when naming another caller's rows (including ended ones) by id.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class UserRoleReadsOnlyItsOwnRowsTests
{
    private const string PersistentAccountName = "secret-steam-account";

    [Fact]
    public async Task UserRoleReadsOnlyItsOwnRowsAndSeesAlwaysOnWithoutAccountNameAsync()
    {
        using EndpointAuthorizationHost host = new();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);

        using HttpClient adminClient = await host.CreateAdminClientAsync();
        using HttpClient secondAdminClient = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.Admin);
        using HttpClient userClient = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.User);
        using HttpClient secondUserClient = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.User);

        Guid userSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(userClient);
        Guid secondUserSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(secondUserClient);
        Guid adminSessionId = await AccountHolderRouteAccessTests.SessionIdAsync(adminClient);

        UserSession userSession;
        UserSession secondUserSession;
        UserSession adminSession;
        UserSession ownerSession;
        UserSession guestSession;
        UserSession endedUserSession;
        UserSession endedSecondUserSession;
        UserAccount ownerAccount;
        using (IServiceScope scope = host.Application.Services.CreateScope())
        {
            IDbContextFactory<AppDbContext> contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            SessionService sessions = scope.ServiceProvider.GetRequiredService<SessionService>();

            (string RawToken, UserSession Session)? guestCreated = await sessions.CreateGuestSessionAsync(new DefaultHttpContext());
            Assert.NotNull(guestCreated);
            guestSession = guestCreated.Value.Session;

            await using AppDbContext context = await contexts.CreateDbContextAsync();
            userSession = await context.UserSessions.SingleAsync(s => s.Id == userSessionId);
            secondUserSession = await context.UserSessions.SingleAsync(s => s.Id == secondUserSessionId);
            adminSession = await context.UserSessions.SingleAsync(s => s.Id == adminSessionId);

            UserAccount? existingOwner = await context.UserAccounts.SingleOrDefaultAsync(a => a.IsMainAdmin);
            if (existingOwner is null)
            {
                existingOwner = AccountHolderRouteAccessTests.NewAccount();
                existingOwner.Role = SessionType.Admin;
                existingOwner.IsMainAdmin = true;
                context.UserAccounts.Add(existingOwner);
                await context.SaveChangesAsync();
            }
            ownerAccount = existingOwner;

            DateTime now = DateTime.UtcNow;
            ownerSession = new UserSession
            {
                Id = Guid.NewGuid(),
                SessionTokenHash = Guid.NewGuid().ToString("N"),
                SessionType = SessionType.Admin,
                AccountId = ownerAccount.Id,
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                ExpiresAtUtc = now.AddDays(1)
            };
            endedUserSession = new UserSession
            {
                Id = Guid.NewGuid(),
                SessionTokenHash = Guid.NewGuid().ToString("N"),
                SessionType = SessionType.User,
                AccountId = userSession.AccountId,
                CreatedAtUtc = now.AddDays(-2),
                LastSeenAtUtc = now.AddDays(-1),
                ExpiresAtUtc = now.AddDays(1),
                IsRevoked = true,
                RevokedAtUtc = now.AddHours(-1)
            };
            endedSecondUserSession = new UserSession
            {
                Id = Guid.NewGuid(),
                SessionTokenHash = Guid.NewGuid().ToString("N"),
                SessionType = SessionType.User,
                AccountId = secondUserSession.AccountId,
                CreatedAtUtc = now.AddDays(-2),
                LastSeenAtUtc = now.AddDays(-1),
                ExpiresAtUtc = now.AddDays(1),
                IsRevoked = true,
                RevokedAtUtc = now.AddHours(-1)
            };
            context.UserSessions.AddRange(ownerSession, endedUserSession, endedSecondUserSession);

            context.BannedPrefillUsers.Add(new BannedPrefillUser
            {
                Username = "banned-user",
                BannedBySessionId = adminSessionId.ToString(),
                BannedBy = "admin",
                BannedAtUtc = now
            });
            await context.SaveChangesAsync();

            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                userSession,
                "user-prefill-active");
            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                userSession,
                "user-prefill-ended",
                status: PrefillSessionStatus.Cleaned);
            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                secondUserSession,
                "other-prefill-active");
            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                secondUserSession,
                "other-prefill-ended",
                status: PrefillSessionStatus.Cleaned);
            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                guestSession,
                "guest-prefill-active");
            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                ownerSession,
                "owner-prefill-active");
        }

        IDaemonClient dummyClient = DispatchProxy.Create<IDaemonClient, NullReturningProxy>();
        DaemonSession userLiveNoRow = DaemonSessionSignInRoutesTests.InjectSession(host, "steam", userSession.Id, isPersistent: false, dummyClient);
        DaemonSession otherLive = DaemonSessionSignInRoutesTests.InjectSession(host, "steam", secondUserSession.Id, isPersistent: false, dummyClient);
        DaemonSession guestLive = DaemonSessionSignInRoutesTests.InjectSession(host, "steam", guestSession.Id, isPersistent: false, dummyClient);
        DaemonSession ownerLive = DaemonSessionSignInRoutesTests.InjectSession(host, "steam", ownerSession.Id, isPersistent: false, dummyClient);
        DaemonSession persistentLive = DaemonSessionSignInRoutesTests.InjectSession(host, "steam", ScheduledPrefillConstants.DeriveSystemUserId(), isPersistent: true, dummyClient);
        persistentLive.AccountUsername = PersistentAccountName;
        persistentLive.Username = PersistentAccountName;
        using (IServiceScope seedScope = host.Application.Services.CreateScope())
        {
            IDbContextFactory<AppDbContext> contexts = seedScope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                ownerSession,
                persistentLive.Id,
                isPersistent: true,
                accountUsername: PersistentAccountName);
            await MainAdminSessionProtectionTests.SeedPrefillSessionAsync(
                contexts,
                ownerSession,
                ownerLive.Id);
        }

        // 1. Accounts list and single
        List<AccountResponse>? userAccounts = await userClient.GetFromJsonAsync<List<AccountResponse>>("/api/accounts");
        Assert.NotNull(userAccounts);
        Assert.Equal([userSession.AccountId!.Value], userAccounts.Select(a => a.Id));
        Assert.Equal(HttpStatusCode.OK, (await userClient.GetAsync($"/api/accounts/{userSession.AccountId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await userClient.GetAsync($"/api/accounts/{secondUserSession.AccountId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await userClient.GetAsync($"/api/accounts/{ownerAccount.Id}")).StatusCode);

        // 2. Sessions (active and history)
        SessionListResponse? userSessions = await userClient.GetFromJsonAsync<SessionListResponse>("/api/sessions");
        Assert.NotNull(userSessions);
        Assert.Equal([userSession.Id], userSessions.Sessions.Select(s => s.Id));
        Assert.Equal([endedUserSession.Id], userSessions.HistorySessions.Select(s => s.Id));

        // 3. Preferences by session (own, active foreign, ended foreign, guest, owner)
        Assert.Equal(HttpStatusCode.OK, (await userClient.GetAsync($"/api/user-preferences/session/{userSession.Id}")).StatusCode);
        foreach (Guid foreignSessionId in new[] { secondUserSession.Id, endedSecondUserSession.Id, guestSession.Id, ownerSession.Id })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.GetAsync($"/api/user-preferences/session/{foreignSessionId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.PutAsJsonAsync($"/api/user-preferences/session/{foreignSessionId}", new UserPreferencesDto())).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.PatchAsJsonAsync($"/api/user-preferences/session/{foreignSessionId}/sharpCorners", true)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.PatchAsJsonAsync($"/api/sessions/{foreignSessionId}/refresh-rate", new RefreshRateRequest { RefreshRate = "30s" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.PatchAsync($"/api/sessions/{foreignSessionId}/revoke", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.DeleteAsync($"/api/sessions/{foreignSessionId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.PostAsJsonAsync($"/api/auth/guest/prefill/toggle/{foreignSessionId}?service=steam", new GuestPrefillToggleRequest { Enabled = true })).StatusCode);
        }

        // 4. Prefill sessions list (user vs admin)
        PrefillSessionsResponse? userPrefill = await userClient.GetFromJsonAsync<PrefillSessionsResponse>("/api/prefill-admin/sessions");
        Assert.NotNull(userPrefill);
        string[] userPrefillIds = userPrefill.Sessions.Select(s => s.SessionId).ToArray();
        Assert.Contains(persistentLive.Id, userPrefillIds);
        Assert.Contains("user-prefill-active", userPrefillIds);
        Assert.Contains("user-prefill-ended", userPrefillIds);
        Assert.DoesNotContain("other-prefill-active", userPrefillIds);
        Assert.DoesNotContain("other-prefill-ended", userPrefillIds);
        Assert.DoesNotContain("guest-prefill-active", userPrefillIds);
        Assert.DoesNotContain("owner-prefill-active", userPrefillIds);
        PrefillSessionDto userPersistentRow = userPrefill.Sessions.Single(s => s.SessionId == persistentLive.Id);
        Assert.True(userPersistentRow.IsPersistent);
        Assert.Null(userPersistentRow.Username);
        Assert.Null(userPersistentRow.AccountUsername);

        PrefillSessionsResponse? adminPrefill = await secondAdminClient.GetFromJsonAsync<PrefillSessionsResponse>("/api/prefill-admin/sessions");
        Assert.NotNull(adminPrefill);
        PrefillSessionDto adminPersistentRow = adminPrefill.Sessions.Single(s => s.SessionId == persistentLive.Id);
        Assert.Equal(PersistentAccountName, adminPersistentRow.Username);
        Assert.Equal(PersistentAccountName, adminPersistentRow.AccountUsername);

        // 5. Prefill active sessions (user vs admin)
        List<DaemonSessionDto>? userActive = await userClient.GetFromJsonAsync<List<DaemonSessionDto>>("/api/prefill-admin/sessions/active");
        Assert.NotNull(userActive);
        string[] userActiveIds = userActive.Select(s => s.Id).ToArray();
        Assert.Contains(persistentLive.Id, userActiveIds);
        Assert.Contains(userLiveNoRow.Id, userActiveIds);
        Assert.DoesNotContain(otherLive.Id, userActiveIds);
        Assert.DoesNotContain(guestLive.Id, userActiveIds);
        Assert.DoesNotContain(ownerLive.Id, userActiveIds);
        DaemonSessionDto userPersistentLive = userActive.Single(s => s.Id == persistentLive.Id);
        Assert.True(userPersistentLive.IsPersistent);
        Assert.Null(userPersistentLive.Username);
        Assert.Null(userPersistentLive.AccountUsername);
        // Live copy must not mutate the underlying in-memory session.
        Assert.Equal(PersistentAccountName, persistentLive.AccountUsername);
        Assert.Equal(PersistentAccountName, persistentLive.Username);

        List<DaemonSessionDto>? adminActive = await secondAdminClient.GetFromJsonAsync<List<DaemonSessionDto>>("/api/prefill-admin/sessions/active");
        Assert.NotNull(adminActive);
        DaemonSessionDto adminPersistentLive = adminActive.Single(s => s.Id == persistentLive.Id);
        Assert.Equal(PersistentAccountName, adminPersistentLive.Username);
        Assert.Equal(PersistentAccountName, adminPersistentLive.AccountUsername);
        Assert.Contains(otherLive.Id, adminActive.Select(s => s.Id));
        Assert.Contains(guestLive.Id, adminActive.Select(s => s.Id));
        Assert.DoesNotContain(ownerLive.Id, adminActive.Select(s => s.Id));

        // 6. Prefill history by session id
        Assert.Equal(HttpStatusCode.OK, (await userClient.GetAsync("/api/prefill-admin/sessions/user-prefill-active/history")).StatusCode);
        foreach (string foreignPrefillId in new[] { "other-prefill-active", "other-prefill-ended", "guest-prefill-active", "owner-prefill-active", otherLive.Id, guestLive.Id, ownerLive.Id })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await userClient.GetAsync($"/api/prefill-admin/sessions/{foreignPrefillId}/history")).StatusCode);
        }

        // 7. Bans list (user gets empty; admin sees the ban)
        List<BannedPrefillUserDto>? userBans = await userClient.GetFromJsonAsync<List<BannedPrefillUserDto>>("/api/prefill-admin/bans");
        List<BannedPrefillUserDto>? userAllBans = await userClient.GetFromJsonAsync<List<BannedPrefillUserDto>>("/api/prefill-admin/bans?includeLifted=true");
        List<BannedPrefillUserDto>? adminBans = await adminClient.GetFromJsonAsync<List<BannedPrefillUserDto>>("/api/prefill-admin/bans");
        Assert.NotNull(userBans);
        Assert.NotNull(userAllBans);
        Assert.NotNull(adminBans);
        Assert.Empty(userBans);
        Assert.Empty(userAllBans);
        Assert.Contains(adminBans, ban => ban.Username == "banned-user");
    }
}
