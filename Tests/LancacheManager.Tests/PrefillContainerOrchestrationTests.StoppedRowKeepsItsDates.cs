using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A persistent row a person's Stop ended (Canceled) lends nothing to a later session and takes no later change:
/// the next persistent create dates its sign-in from itself, and a saved validity leaves the stopped row's date.
/// </summary>
public sealed partial class PrefillContainerOrchestrationTests
{
    [Fact]
    public async Task CreatePersistent_AfterAPersonsStop_DatesItsSignInFromItselfAsync()
    {
        var (options, database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var stoppedId = await SeedActivePersistentRowAsync(sessionService, DateTime.UtcNow.AddDays(20));
        await using (var context = new AppDbContext(options))
        {
            var stopped = await context.PrefillSessions.SingleAsync(row => row.SessionId == stoppedId);
            stopped.LastLoginAtUtc = DateTime.UtcNow.AddDays(-10);
            await context.SaveChangesAsync();
        }
        await sessionService.TerminateSessionAsync(stoppedId, "admin stop");
        using var daemon = new TestSteamDaemon(
            MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), validityDays: 30),
            new RecordingContainerGateway(),
            () => new ScriptedLoginDaemonClient());
        var before = DateTime.UtcNow;

        var created = await daemon.CreateSessionAsync(ScheduledPrefillConstants.DeriveSystemUserId(), isPersistent: true);

        Assert.True(created.LastLoginAt >= before,
            $"The new session carried the stopped session's sign-in time {created.LastLoginAt:O}.");
        Assert.True(created.ExpiresAt >= before.AddDays(30),
            $"The new session's re-login date {created.ExpiresAt:O} counts from the stopped session's sign-in.");
    }

    [Fact]
    public async Task ValiditySave_MovesLiveRowsAndLeavesAStoppedRowsDateAsync()
    {
        var (options, database) = NewDatabase();
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var liveId = await SeedActivePersistentRowAsync(sessionService, DateTime.UtcNow.AddDays(20));
        var stoppedId = await SeedActivePersistentRowAsync(sessionService, DateTime.UtcNow.AddDays(20));
        await sessionService.TerminateSessionAsync(stoppedId, "admin stop");
        var stoppedBefore = (await GetRowAsync(options, stoppedId))!;
        Assert.Equal(PrefillSessionStatus.Canceled, stoppedBefore.Status);
        Assert.NotEqual(stoppedBefore.LastLoginAtUtc.AddDays(7), stoppedBefore.ExpiresAtUtc);

        await sessionService.UpdateExpiryAsync(PrefillPlatform.Steam, 7);

        var live = (await GetRowAsync(options, liveId))!;
        Assert.Equal(live.LastLoginAtUtc.AddDays(7), live.ExpiresAtUtc);
        var stoppedAfter = (await GetRowAsync(options, stoppedId))!;
        Assert.Equal(stoppedBefore.ExpiresAtUtc, stoppedAfter.ExpiresAtUtc);
    }
}
