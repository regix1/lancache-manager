using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An active ban stored directly on the installation owner's session or account id must not lock
/// the owner out of prefill, while the same ban still refuses another account holder.
/// </summary>
public sealed class OwnerDirectBanExemptionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnActiveBanOnTheOwnersSessionOrAccountDoesNotRefuseTheOwnerAsync(bool onSession)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        DateTime now = DateTime.UtcNow;
        var owner = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = "owner",
            Role = SessionType.Admin,
            IsMainAdmin = true,
            CreatedAtUtc = now,
            PasswordHash = "not-used-here"
        };
        var member = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = "member",
            Role = SessionType.User,
            IsMainAdmin = false,
            CreatedAtUtc = now,
            PasswordHash = "not-used-here"
        };
        var ownerSession = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = Guid.NewGuid().ToString("N"),
            SessionType = SessionType.Admin,
            AccountId = owner.Id,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddHours(1),
            LastSeenAtUtc = now
        };
        var memberSession = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = Guid.NewGuid().ToString("N"),
            SessionType = SessionType.User,
            AccountId = member.Id,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddHours(1),
            LastSeenAtUtc = now
        };

        await using (AppDbContext context = database.Factory.CreateDbContext())
        {
            context.UserAccounts.AddRange(owner, member);
            context.UserSessions.AddRange(ownerSession, memberSession);
            await context.SaveChangesAsync();
        }

        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        await sessions.BanByUserIdAsync(onSession ? ownerSession.Id : owner.Id, "earlier ban");
        await sessions.BanByUserIdAsync(onSession ? memberSession.Id : member.Id, "member ban");

        Assert.False(
            await sessions.IsUserIdBannedAsync(ownerSession.Id),
            "an active ban locked the installation owner out of prefill");
        Assert.True(
            await sessions.IsUserIdBannedAsync(memberSession.Id),
            "an active ban failed to refuse another account holder");
    }
}
