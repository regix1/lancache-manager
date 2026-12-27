using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The installation owner's prefill sessions are hidden from every other account holder's session list, so
/// their pushes (sign-in challenges, sign-in state) are not sent where every account holder listens either:
/// the download hub's admin group, which every account holder joins (DownloadHub.OnConnectedAsync), or all
/// connections.
/// </summary>
public sealed class OwnerPrefillSessionPushTests
{
    [Fact]
    public async Task TheOwnersPrefillSessionPushesDoNotReachEveryAccountHolderAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"owner_session_push_{Guid.NewGuid():N}")
            .Options;
        var owner = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "owner", PasswordHash = "unused", Role = SessionType.Admin,
            IsMainAdmin = true, CreatedAtUtc = DateTime.UtcNow
        };
        var otherHolder = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "second-admin", PasswordHash = "unused", Role = SessionType.Admin,
            CreatedAtUtc = DateTime.UtcNow
        };
        var ownerSignIn = AccountSession(owner);
        var daemonSessionId = Guid.NewGuid().ToString("N")[..16];
        await using (var seed = new AppDbContext(options))
        {
            seed.UserAccounts.AddRange(owner, otherHolder);
            seed.UserSessions.AddRange(ownerSignIn, AccountSession(otherHolder));
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = daemonSessionId,
                CreatedBySessionId = ownerSignIn.Id,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            await seed.SaveChangesAsync();
        }

        var sends = new List<((string Member, IReadOnlyList<string> Names) Target, string EventName)>();
        var hub = CacheDashboardRefreshTests.HubSending((target, eventName, _) =>
        {
            lock (sends)
            {
                sends.Add((target, eventName));
            }

            return Task.CompletedTask;
        });
        var notifications = new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            new ServiceCollection().BuildServiceProvider());
        var (daemon, _, _) = PrefillCacheChangeTests.NewDaemon(options, notifications: notifications);
        // The owner's own temporary session, started from the owner's sign-in.
        var session = new DaemonSession
        {
            Id = daemonSessionId,
            UserId = ownerSignIn.Id,
            Status = DaemonSessionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        daemon.InjectSession(session);

        await daemon.InvokeOnCredentialChallengeAsync(
            session, new CredentialChallenge { ChallengeId = "owner-challenge", CredentialType = "password" });
        session.AuthState = DaemonAuthState.Authenticated;
        await daemon.InvokeNotifyAuthStateChangeAsync(session);

        var sessionEvents = new[] { SignalREvents.CredentialChallenge, SignalREvents.AuthStateChanged, SignalREvents.DaemonSessionUpdated };
        var pushes = sends.Where(send => sessionEvents.Contains(send.EventName)).ToList();
        Assert.Contains(pushes, push => push.EventName == SignalREvents.AuthStateChanged);
        Assert.False(pushes.Any(push => push.EventName == SignalREvents.CredentialChallenge),
            "The owner's challenge went out on the download hub, though the owner's page gets it over the prefill hub");
        var toEveryHolder = pushes
            .Where(push => push.Target.Member is "get_All" or "AllExcept"
                           || push.Target.Names.Contains(DownloadHub.AdminGroup)
                           || push.Target.Names.Contains(DownloadHub.AuthenticatedUsersGroup))
            .Select(push => $"{push.EventName} to {push.Target.Member}({string.Join(", ", push.Target.Names)})")
            .ToList();
        Assert.True(toEveryHolder.Count == 0,
            "The owner's prefill session pushes go where every account holder listens, though the owner's sessions " +
            "are hidden from their session list: " + string.Join("; ", toEveryHolder));
    }

    [Fact]
    public async Task AUserRolePrefillSessionPushesToAdminRoleAndOwnAccountOnlyAsync()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"user_session_push_{Guid.NewGuid():N}")
            .Options;
        var user = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "member", PasswordHash = "unused", Role = SessionType.User,
            IsMainAdmin = false, CreatedAtUtc = DateTime.UtcNow
        };
        UserSession userSignIn = AccountSession(user);
        string daemonSessionId = Guid.NewGuid().ToString("N")[..16];
        await using (var seed = new AppDbContext(options))
        {
            seed.UserAccounts.Add(user);
            seed.UserSessions.Add(userSignIn);
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = daemonSessionId,
                CreatedBySessionId = userSignIn.Id,
                CreatedByAccountId = user.Id,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            await seed.SaveChangesAsync();
        }

        var sends = new List<((string Member, IReadOnlyList<string> Names) Target, string EventName, object? Body)>();
        Microsoft.AspNetCore.SignalR.IHubContext<DownloadHub> hub = CacheDashboardRefreshTests.HubSending((target, eventName, body) =>
        {
            lock (sends)
            {
                sends.Add((target, eventName, body));
            }

            return Task.CompletedTask;
        });
        var notifications = new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            new ServiceCollection().BuildServiceProvider());
        (TestableSteamDaemonService daemon, _, _) = PrefillCacheChangeTests.NewDaemon(options, notifications: notifications);
        var session = new DaemonSession
        {
            Id = daemonSessionId,
            UserId = userSignIn.Id,
            Status = DaemonSessionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        daemon.InjectSession(session);

        session.AuthState = DaemonAuthState.Authenticated;
        await daemon.InvokeNotifyAuthStateChangeAsync(session);

        string accountGroup = DownloadHub.AccountGroup(user.Id);
        foreach (string eventName in new[] { SignalREvents.AuthStateChanged, SignalREvents.DaemonSessionUpdated })
        {
            List<((string Member, IReadOnlyList<string> Names) Target, string EventName, object? Body)> eventSends =
                sends.Where(send => send.EventName == eventName).ToList();
            Assert.NotEmpty(eventSends);
            Assert.Contains(eventSends, send => send.Target.Names.Contains(DownloadHub.AdminRoleGroup));
            Assert.Contains(eventSends, send => send.Target.Names.Contains(accountGroup));
            Assert.DoesNotContain(eventSends, send => send.Target.Names.Contains(DownloadHub.AdminGroup));
            Assert.DoesNotContain(eventSends, send => send.Target.Names.Contains(DownloadHub.UserRoleGroup));
        }
    }

    [Fact]
    public async Task AnAlwaysOnContainerPushHidesAccountNameFromUserRoleGroupAsync()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"persistent_session_push_{Guid.NewGuid():N}")
            .Options;
        var admin = new UserAccount
        {
            Id = Guid.NewGuid(), Username = "admin", PasswordHash = "unused", Role = SessionType.Admin,
            IsMainAdmin = false, CreatedAtUtc = DateTime.UtcNow
        };
        UserSession adminSignIn = AccountSession(admin);
        string daemonSessionId = Guid.NewGuid().ToString("N")[..16];
        await using (var seed = new AppDbContext(options))
        {
            seed.UserAccounts.Add(admin);
            seed.UserSessions.Add(adminSignIn);
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = daemonSessionId,
                CreatedBySessionId = adminSignIn.Id,
                CreatedByAccountId = admin.Id,
                IsPersistent = true,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            await seed.SaveChangesAsync();
        }

        var sends = new List<((string Member, IReadOnlyList<string> Names) Target, string EventName, object? Body)>();
        Microsoft.AspNetCore.SignalR.IHubContext<DownloadHub> hub = CacheDashboardRefreshTests.HubSending((target, eventName, body) =>
        {
            lock (sends)
            {
                sends.Add((target, eventName, body));
            }

            return Task.CompletedTask;
        });
        var notifications = new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            new ServiceCollection().BuildServiceProvider());
        (TestableSteamDaemonService daemon, _, _) = PrefillCacheChangeTests.NewDaemon(options, notifications: notifications);
        var session = new DaemonSession
        {
            Id = daemonSessionId,
            UserId = adminSignIn.Id,
            IsPersistent = true,
            Username = "steam-display",
            AccountUsername = "steam-login",
            Status = DaemonSessionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        daemon.InjectSession(session);

        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon, "NotifyHubAsync", session, SignalREvents.DaemonSessionUpdated, DaemonSessionDto.FromSession(session));

        ((string Member, IReadOnlyList<string> Names) Target, string EventName, object? Body) userSend = Assert.Single(sends, send =>
            send.EventName == SignalREvents.DaemonSessionUpdated && send.Target.Names.Contains(DownloadHub.UserRoleGroup));
        DaemonSessionDto userBody = Assert.IsType<DaemonSessionDto>(userSend.Body);
        Assert.Null(userBody.Username);
        Assert.Null(userBody.AccountUsername);

        ((string Member, IReadOnlyList<string> Names) Target, string EventName, object? Body) adminSend = Assert.Single(sends, send =>
            send.EventName == SignalREvents.DaemonSessionUpdated && send.Target.Names.Contains(DownloadHub.AdminRoleGroup));
        DaemonSessionDto adminBody = Assert.IsType<DaemonSessionDto>(adminSend.Body);
        Assert.Equal("steam-display", adminBody.Username);
        Assert.Equal("steam-login", adminBody.AccountUsername);

        Assert.Equal("steam-display", session.Username);
        Assert.Equal("steam-login", session.AccountUsername);
    }

    private static UserSession AccountSession(UserAccount account) => new()
    {
        Id = Guid.NewGuid(),
        AccountId = account.Id,
        SessionType = account.Role,
        SessionTokenHash = Guid.NewGuid().ToString("N"),
        CreatedAtUtc = DateTime.UtcNow,
        ExpiresAtUtc = DateTime.UtcNow.AddDays(1),
        LastSeenAtUtc = DateTime.UtcNow
    };
}
