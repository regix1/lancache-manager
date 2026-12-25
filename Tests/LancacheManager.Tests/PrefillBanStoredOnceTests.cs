using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A lifted ban no longer keeps the user out, so it must not stop a new ban either.
/// A ban that still runs is not stored a second time.
/// </summary>
public sealed class PrefillBanStoredOnceTests
{
    private const string Username = "banned-player";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AUserWhoseBanWasLiftedCanBeBannedAgainAndARunningBanIsStoredOnceAsync(bool byUsername)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        Guid userId = Guid.NewGuid();

        Task<BannedPrefillUser> BanAsync(string reason) => byUsername
            ? sessions.BanUserAsync(Username, reason)
            : sessions.BanByUserIdAsync(userId, reason);
        Task<bool> IsRefusedAsync() => byUsername
            ? sessions.IsUsernameBannedAsync(Username)
            : sessions.IsUserIdBannedAsync(userId);

        BannedPrefillUser first = await BanAsync("first ban");
        await sessions.LiftBanAsync(first.Id);
        Assert.False(await IsRefusedAsync(), "a lifted ban still refuses the user");

        await BanAsync("second ban");

        Assert.True(await IsRefusedAsync(), "the user still gets in after the second ban");
        BannedPrefillUser active = Assert.Single(await sessions.GetActiveBansAsync());
        Assert.Equal("second ban", active.BanReason);
        Assert.Equal(byUsername ? Username : null, active.Username);
        Assert.Equal(byUsername ? null : userId, active.BannedUserId);

        await BanAsync("third ban");

        Assert.Equal(2, (await sessions.GetAllBansAsync()).Count);
        Assert.Equal(active.Id, Assert.Single(await sessions.GetActiveBansAsync()).Id);
    }

    public enum BanKey
    {
        Name,
        SessionWithTheName,
        SessionId
    }

    /// <summary>
    /// Two admins ban the same person at the same moment. Each key that refuses the person holds one active row: a name
    /// and a session id refuse in different places, so a ban by each keeps both.
    /// </summary>
    [Theory]
    [InlineData(BanKey.Name, BanKey.Name, 1)]
    [InlineData(BanKey.SessionId, BanKey.SessionId, 1)]
    [InlineData(BanKey.Name, BanKey.SessionWithTheName, 1)]
    [InlineData(BanKey.Name, BanKey.SessionId, 2)]
    public async Task TwoBansAtTheSameTimeLeaveOneActiveRowForEachKeyAsync(BanKey first, BanKey second, int activeRows)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Guid userId = Guid.NewGuid();
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = "session-1",
                CreatedBySessionId = Guid.NewGuid(),
                AccountUsername = Username,
                Status = PrefillSessionStatus.Active,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                LastLoginAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        // Each ban waits after its look for an active ban until the other one has looked too. A ban that lets no
        // other one look before it is saved waits out the limit and goes on.
        int reads = 0;
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new CleanupCommandGate
        {
            ReaderFinished = async (command, cancellationToken) =>
            {
                if (!command.CommandText.Contains("FROM \"BannedPrefillUsers\"", StringComparison.Ordinal)) return;
                if (Interlocked.Increment(ref reads) == 2) bothRead.TrySetResult();
                await Task.WhenAny(bothRead.Task, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
            }
        };
        var sessions = new PrefillSessionService(
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(gate).Options),
            NullLogger<PrefillSessionService>.Instance);
        async Task BanAsync(BanKey key)
        {
            if (key == BanKey.Name) await sessions.BanUserAsync(Username, "same moment");
            else if (key == BanKey.SessionWithTheName) Assert.NotNull(await sessions.BanUserBySessionAsync("session-1", "same moment"));
            else await sessions.BanByUserIdAsync(userId, "same moment");
        }

        await Task.WhenAll(Task.Run(() => BanAsync(first)), Task.Run(() => BanAsync(second))).WaitAsync(TimeSpan.FromSeconds(30));

        await using AppDbContext stored = database.Factory.CreateDbContext();
        List<BannedPrefillUser> active = await stored.BannedPrefillUsers.Where(ban => !ban.IsLifted).ToListAsync();
        Assert.Equal(activeRows, active.Count);
        Assert.Equal(activeRows, active.Select(ban => (ban.Username, ban.BannedUserId)).Distinct().Count());
    }
}
