using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // Ending a guest's prefill while its account row is read must leave the stored end time untouched and send no update.
    [Fact]
    public async Task MoveGuestEndAsync_SessionEndsDuringGuestRead_LeavesEndUnchangedAndSendsNoUpdateAsync()
    {
        bool armed = false;
        int fired = 0;
        int updatesAfterStop = 0;
        TestSteamDaemon? daemon = null;
        DaemonSession? session = null;
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, EventRecordingNotificationsProxy>();
        var recorder = (EventRecordingNotificationsProxy)(object)notifications;
        var gate = new CleanupCommandGate
        {
            ReaderStarting = async (command, _) =>
            {
                if (armed && daemon is not null && session is not null
                    && command.CommandText.Contains("\"UserSessions\"", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref fired, 1) == 0)
                {
                    await daemon.TerminateSessionAsync(session.Id, "stop");
                    updatesAfterStop = recorder.Arguments.Count(args => args.Contains(SignalREvents.DaemonSessionUpdated));
                }
            }
        };
        await using TestDatabase testDatabase = await TestDatabase.CreateAsync();
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>(testDatabase.Options)
            .AddInterceptors(gate)
            .Options;
        var database = new TestDbContextFactory(options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var gateway = new RecordingContainerGateway();
        StateService state = StateTestMethods.CreateStateService(NewTempRoot());
        state.SetGuestPrefillDurationHours(3);
        using TestSteamDaemon createdDaemon = new(
            MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true), notifications: notifications)
                with { StateService = state },
            gateway);
        daemon = createdDaemon;
        DateTime now = DateTime.UtcNow;
        Guid guestId = await SeedGuestAsync(database, row =>
        {
            row.ExpiresAtUtc = now.AddHours(2);
            row.SteamPrefillExpiresAtUtc = now.AddMinutes(30);
        });
        session = await daemon.CreateSessionAsync(guestId, sessionType: SessionType.Guest, isPersistent: false);
        DateTime sessionEndBefore = session.ExpiresAt;
        DateTime originalEnd = (await GetRowAsync(testDatabase.Options, session.Id))!.ExpiresAtUtc;
        await using (AppDbContext context = await database.CreateDbContextAsync())
        {
            UserSession guest = await context.UserSessions.SingleAsync(row => row.Id == guestId);
            guest.SteamPrefillExpiresAtUtc = now.AddHours(2);
            await context.SaveChangesAsync();
        }

        armed = true;
        await daemon.MoveGuestEndAsync(guestId).WaitAsync(TestTimeout);

        Assert.Equal(1, fired);
        Assert.Equal(originalEnd, (await GetRowAsync(testDatabase.Options, session.Id))!.ExpiresAtUtc);
        Assert.Equal(sessionEndBefore, session.ExpiresAt);
        Assert.Equal(updatesAfterStop, recorder.Arguments.Count(args => args.Contains(SignalREvents.DaemonSessionUpdated)));
    }
}
