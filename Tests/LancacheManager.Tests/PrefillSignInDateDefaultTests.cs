using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An older release can run on a database a newer one migrated. Its insert into PrefillSessions names no
/// LastLoginAtUtc, so the column's default decides the sign-in date that every later start of the always-on
/// container counts from. The case runs on PostgreSQL through the migrations, because tables built from the
/// model carry no column default.
/// </summary>
public sealed class PrefillSignInDateDefaultTests
{
    [Fact]
    public async Task ARowSavedWithoutASignInDateLetsTheNextStartAndTheSignInDaysSaveAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        DbContextOptions<AppDbContext> options = fixture.ScratchOptions();
        await using var context = new AppDbContext(options);
        try
        {
            await context.Database.MigrateAsync();
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"PrefillSessions\" (\"SessionId\", \"CreatedBySessionId\", \"ContainerId\", \"ContainerName\", " +
                "\"Platform\", \"Status\", \"IsPersistent\", \"IsAuthenticated\", \"IsPrefilling\", \"CreatedAtUtc\", \"ExpiresAtUtc\") " +
                "VALUES ('older-release', gen_random_uuid(), 'older-container', 'steam-prefill-persistent', " +
                "'Steam', 'Orphaned', true, false, false, now(), now() + interval '30 days')");
            var sessions = new PrefillSessionService(
                new TestDbContextFactory(options), NullLogger<PrefillSessionService>.Instance);

            PrefillSession? saved = await sessions.GetLatestPersistentSessionAsync(PrefillPlatform.Steam);
            Assert.NotNull(saved);
            Exception? startFailure = await Record.ExceptionAsync(() => sessions.CreateSessionAsync(
                "next-start",
                Guid.NewGuid(),
                "next-container",
                "steam-prefill-persistent",
                PrefillDaemonServiceBase.ComputePersistentExpiry(saved.LastLoginAtUtc, 30),
                saved.LastLoginAtUtc));
            Exception? signInDaysFailure = await Record.ExceptionAsync(
                () => sessions.UpdateExpiryAsync(PrefillPlatform.Steam, 45));

            Assert.True(startFailure is null,
                $"the next start did not save its session: {startFailure?.GetBaseException().Message}");
            Assert.True(signInDaysFailure is null,
                $"the sign-in days did not save: {signInDaysFailure?.GetBaseException().Message}");
            List<PrefillSession> rows = await context.PrefillSessions.AsNoTracking().ToListAsync();
            Assert.Equal(["next-start", "older-release"], rows.Select(row => row.SessionId).Order());
            Assert.All(rows, row =>
            {
                Assert.Equal(DateTimeKind.Utc, row.LastLoginAtUtc.Kind);
                Assert.Equal(saved.CreatedAtUtc, row.LastLoginAtUtc, TimeSpan.FromMinutes(1));
                Assert.Equal(row.LastLoginAtUtc.AddDays(45), row.ExpiresAtUtc);
            });
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }
}
