using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An older release can run on a database a newer one migrated. It asks for a ban's end date in every read of the ban
/// table, and it reads that table before each new prefill session, for the sign-in name check and for the ban list.
/// The case runs on PostgreSQL through the migrations, because tables built from the model carry today's columns only.
/// </summary>
public sealed class OlderReleaseReadsBansTests
{
    [Fact]
    public async Task AnOlderReleaseStillReadsTheBansOfAnUpgradedDatabaseAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        DbContextOptions<AppDbContext> options = fixture.ScratchOptions();
        await using var context = new AppDbContext(options);
        try
        {
            await context.Database.MigrateAsync();
            var sessions = new PrefillSessionService(
                new TestDbContextFactory(options), NullLogger<PrefillSessionService>.Instance);
            Guid bannedUser = Guid.NewGuid();
            await sessions.BanByUserIdAsync(bannedUser);
            await sessions.BanUserAsync("banned-player");
            await using var older = new OlderReleaseContext(new DbContextOptionsBuilder<OlderReleaseContext>()
                .UseNpgsql(context.Database.GetConnectionString()).Options);

            Exception? refusal = await Record.ExceptionAsync(async () =>
            {
                IQueryable<BanWithEndDate> active = older.BannedPrefillUsers.AsNoTracking()
                    .Where(ban => !ban.IsLifted)
                    .Where(ban => ban.ExpiresAtUtc == null || ban.ExpiresAtUtc > DateTime.UtcNow);
                Guid otherUser = Guid.NewGuid();

                Assert.Null(await active.Where(ban => ban.BannedUserId == otherUser).FirstOrDefaultAsync());
                Assert.NotNull(await active.Where(ban => ban.BannedUserId == bannedUser).FirstOrDefaultAsync());
                Assert.NotNull(await active.Where(ban => ban.Username == "banned-player").FirstOrDefaultAsync());
                Assert.Equal(2, (await active.OrderByDescending(ban => ban.BannedAtUtc).ToListAsync()).Count);
            });

            Assert.True(refusal is null,
                "the older release cannot read the bans, so it starts no prefill session and shows no ban list: "
                + refusal?.GetBaseException().Message);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    // The ban table as the older release maps it: today's columns and the end date.
    private sealed class BanWithEndDate : BannedPrefillUser
    {
        public DateTime? ExpiresAtUtc { get; set; }
    }

    private sealed class OlderReleaseContext(DbContextOptions<OlderReleaseContext> options) : DbContext(options)
    {
        public DbSet<BanWithEndDate> BannedPrefillUsers => Set<BanWithEndDate>();
    }
}
