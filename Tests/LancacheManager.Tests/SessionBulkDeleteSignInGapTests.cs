using System.Data.Common;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Clearing every session and the User sessions reset each read the session ids and then delete every row. A
/// sign-in can commit at any point beside that: before the read, between the read and the delete, or after the
/// delete. Whatever the order, a session whose row the delete removed must show absent and be named to the
/// windows, and one whose row survived must stay present.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class SessionBulkDeleteSignInGapTests
{
    public enum SignInMoment
    {
        BeforeTheRead,
        BetweenTheReadAndTheDelete,
        AfterTheDelete
    }

    [Fact]
    public async Task ClearAllSessions_EverySignInOrder_LeavesASessionPresentOnlyWhileItsRowExistsAsync()
    {
        var broken = new List<string>();
        foreach (var moment in Enum.GetValues<SignInMoment>())
        {
            await using var database = await TestDatabase.CreateAsync();
            var account = await SeedAccountAsync(database);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            var presence = new ActivityRegistry(notifications, NullLogger<ActivityRegistry>.Instance);
            SessionService? sessions = null;
            Guid? signedIn = null;
            var gate = SignInGate(moment, async () =>
                signedIn = (await sessions!.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id);
            sessions = new SessionService(
                new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(gate.Commands).Options),
                apiKeyService: null!,
                NullLogger<SessionService>.Instance,
                stateService: null!,
                notifications,
                new ConfigurationBuilder().Build(),
                activityRegistry: presence);
            await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account);
            if (moment == SignInMoment.BeforeTheRead)
                await gate.SignInAsync();

            await using var services = new ServiceCollection().BuildServiceProvider();
            await sessions.ClearAllSessionsAsync(services).WaitAsync(TimeSpan.FromSeconds(30));

            broken.AddRange(await MismatchesAsync(database, presence, moment, signedIn, namedToWindows: null));
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    [Fact]
    public async Task UserSessionsReset_EverySignInOrder_LeavesASessionPresentOnlyWhileItsRowExistsAsync()
    {
        var broken = new List<string>();
        foreach (var moment in Enum.GetValues<SignInMoment>())
        {
            await using var database = await TestDatabase.CreateAsync();
            var account = await SeedAccountAsync(database);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var sent = (RecordingNotificationProxy)(object)notifications;
            var presence = new ActivityRegistry(notifications, NullLogger<ActivityRegistry>.Instance);
            var sessions = new SessionService(
                database.Factory,
                apiKeyService: null!,
                NullLogger<SessionService>.Instance,
                stateService: null!,
                notifications,
                new ConfigurationBuilder().Build(),
                activityRegistry: presence);
            Guid? signedIn = null;
            var gate = SignInGate(moment, async () =>
                signedIn = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id);
            await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account);
            if (moment == SignInMoment.BeforeTheRead)
                await gate.SignInAsync();

            await using var serviceContext = await database.Factory.CreateDbContextAsync();
            await using var app = new ServiceCollection()
                .AddSingleton(new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance))
                .AddSingleton<IActivityRegistry>(presence)
                .BuildServiceProvider();
            var (service, tracker, operationId) = DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications, gate.Commands);
            await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["UserSessions"], CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
            var cleared = sent.Invocations
                .Where(call => call.Method == nameof(ISignalRNotificationService.NotifyAllAsync)
                    && Equals(call.Args[0], SignalREvents.UserSessionsCleared))
                .Select(call => call.Args[1])
                .LastOrDefault();
            var named = (cleared?.GetType().GetProperty("sessionIds")?.GetValue(cleared) as IEnumerable<string>)?.ToHashSet()
                ?? [];
            broken.AddRange(await MismatchesAsync(database, presence, moment, signedIn, named));
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    private static async Task<UserAccount> SeedAccountAsync(TestDatabase database)
    {
        var account = AccountResetTests.Account(Guid.NewGuid(), role: SessionType.Admin);
        await using var seed = database.Factory.CreateDbContext();
        seed.UserAccounts.Add(account);
        await seed.SaveChangesAsync();
        return account;
    }

    /// <summary>
    /// Runs the sign-in once, just before or just after the delete of every session row, as the moment says. The
    /// before-the-read moment is run by the test itself, ahead of the delete.
    /// </summary>
    private static SignInHook SignInGate(SignInMoment moment, Func<Task> signIn)
    {
        var ran = 0;
        async Task RunOnceAsync(DbCommand command, SignInMoment at)
        {
            if (moment == at && IsSessionsDelete(command) && Interlocked.Exchange(ref ran, 1) == 0)
                await signIn();
        }

        return new SignInHook(
            // A delete that returns the rows it removed runs as a reader, one that only counts them as a plain command.
            new CleanupCommandGate
            {
                NonQueryStarting = (command, _) => RunOnceAsync(command, SignInMoment.BetweenTheReadAndTheDelete),
                NonQueryFinished = (command, _) => RunOnceAsync(command, SignInMoment.AfterTheDelete),
                ReaderStarting = (command, _) => RunOnceAsync(command, SignInMoment.BetweenTheReadAndTheDelete),
                ReaderFinished = (command, _) => RunOnceAsync(command, SignInMoment.AfterTheDelete)
            },
            signIn);
    }

    private static bool IsSessionsDelete(DbCommand command)
        => command.CommandText.Contains("DELETE FROM \"UserSessions\"", StringComparison.Ordinal);

    private static async Task<IEnumerable<string>> MismatchesAsync(
        TestDatabase database,
        ActivityRegistry presence,
        SignInMoment moment,
        Guid? signedIn,
        HashSet<string>? namedToWindows)
    {
        if (signedIn is not { } session)
            return [$"{moment}: the sign-in never ran, so this order proves nothing"];

        bool rowKept;
        await using (var read = await database.Factory.CreateDbContextAsync())
            rowKept = await read.UserSessions.AnyAsync(row => row.Id == session);
        var present = (await presence.GetSnapshotAsync()).Activities.Any(item =>
            item.Domain == ActivityDomains.UserSession
            && item.Aspect == ActivityAspects.Present
            && item.Key == session.ToString());

        var mismatches = new List<string>();
        if (present != rowKept)
        {
            mismatches.Add(rowKept
                ? $"{moment}: the session that signed in kept its row but shows absent"
                : $"{moment}: the delete removed the row of the session that signed in, but it still shows present");
        }
        if (namedToWindows is not null && namedToWindows.Contains(session.ToString()) == rowKept)
        {
            mismatches.Add(rowKept
                ? $"{moment}: UserSessionsCleared names the session that signed in although its row was kept"
                : $"{moment}: the delete removed the row of the session that signed in, but UserSessionsCleared does not name it");
        }

        return mismatches;
    }

    private sealed record SignInHook(CleanupCommandGate Commands, Func<Task> SignInAsync);
}
