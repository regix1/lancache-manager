using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The presence pass reads the valid sessions from the database and then replaces the registry's presence set with
/// what it read. A sign-out, a delete or a sign-in that commits and reports between that read and the replace is
/// newer than the read, so the replace must not bring back the session that just ended or drop the one that just
/// began: every open page would show it wrong until the next pass a minute later.
/// </summary>
public sealed class SessionPresenceReconcileOrderTests
{
    private enum SessionChange
    {
        Revoke,
        Delete,
        SignIn
    }

    private enum ChangeTime
    {
        BeforeTheRead,
        BetweenTheReadAndTheReplace,
        AfterTheReplace
    }

    [Fact]
    public async Task ASessionChangeReportedAroundAPresencePassStaysTheLastWordAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var account = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = $"presence-{Guid.NewGuid():N}"[..20],
            Role = SessionType.Admin,
            CreatedAtUtc = DateTime.UtcNow,
            PasswordHash = "seeded"
        };
        await using (var seed = database.Factory.CreateDbContext())
        {
            seed.UserAccounts.Add(account);
            await seed.SaveChangesAsync();
        }

        var notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        var wrong = new List<string>();
        var checkedOrders = 0;
        foreach (var change in Enum.GetValues<SessionChange>())
        {
            foreach (var time in Enum.GetValues<ChangeTime>())
            {
                var presence = new ActivityRegistry(notifications, NullLogger<ActivityRegistry>.Instance);
                var sessions = new SessionService(
                    database.Factory,
                    apiKeyService: null!,
                    NullLogger<SessionService>.Instance,
                    stateService: null!,
                    notifications,
                    new ConfigurationBuilder().Build(),
                    activityRegistry: presence);
                Guid? existing = change == SessionChange.SignIn
                    ? null
                    : (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;

                var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var holdTheSessionRead = new CleanupCommandGate
                {
                    ReaderFinished = async (command, cancellationToken) =>
                    {
                        if (!command.CommandText.Contains("\"UserSessions\"", StringComparison.Ordinal))
                        {
                            return;
                        }

                        read.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    }
                };
                var passContexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options)
                    .AddInterceptors(holdTheSessionRead).Options);

                async Task<Guid> ChangeAsync()
                {
                    switch (change)
                    {
                        case SessionChange.Revoke:
                            Assert.True(await sessions.RevokeSessionAsync(existing!.Value, signedOut: true));
                            return existing.Value;
                        case SessionChange.Delete:
                            Assert.True(await sessions.DeleteSessionAsync(existing!.Value));
                            return existing.Value;
                        default:
                            return (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;
                    }
                }

                Guid changed;
                if (time == ChangeTime.BetweenTheReadAndTheReplace)
                {
                    var pass = UserSessionActivityReconciler.ReconcileOnceAsync(passContexts, presence, CancellationToken.None);
                    await read.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    changed = await ChangeAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    release.TrySetResult();
                    await pass.WaitAsync(TimeSpan.FromSeconds(10));
                }
                else
                {
                    release.TrySetResult();
                    changed = time == ChangeTime.BeforeTheRead ? await ChangeAsync() : Guid.Empty;
                    await UserSessionActivityReconciler.ReconcileOnceAsync(passContexts, presence, CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(10));
                    if (time == ChangeTime.AfterTheReplace)
                    {
                        changed = await ChangeAsync();
                    }
                }

                if (!read.Task.IsCompleted)
                {
                    wrong.Add($"{change} {time}: the presence pass never read the sessions, so this order proves nothing");
                    continue;
                }

                checkedOrders++;
                var snapshot = await presence.GetSnapshotAsync();
                var present = snapshot.Activities.Any(item =>
                    item.Domain == ActivityDomains.UserSession
                    && item.Aspect == ActivityAspects.Present
                    && item.Key == changed.ToString());
                var shouldBePresent = change == SessionChange.SignIn;
                if (present != shouldBePresent)
                {
                    wrong.Add(shouldBePresent
                        ? $"{change} {time}: the session signed in and reported itself present, yet after the presence "
                            + "pass it is missing from the presence set, so every page shows it absent until the next pass"
                        : $"{change} {time}: the session ended and reported itself absent, yet after the presence pass it "
                            + "is back in the presence set, so every page shows the ended session as present until the next pass");
                }
            }
        }

        Assert.Equal(9, checkedOrders);
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
