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
