using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Clearing every session deletes the session rows and then marks them absent. A person who signs in after the delete
/// holds a session the clear never touched, and that sign-in has already reported itself present, so marking the
/// cleared sessions absent must leave the new one present on every page.
/// </summary>
public sealed class ClearAllSessionsPresenceTests
{
    [Fact]
    public async Task ASignInReportedAfterTheDeleteStaysPresentAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var account = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = $"clear-all-{Guid.NewGuid():N}"[..20],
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
        var presence = new ActivityRegistry(notifications, NullLogger<ActivityRegistry>.Instance);
        var activity = DispatchProxy.Create<IActivityRegistry, SignInBeforeFirstClearProxy>();
        var hooked = (SignInBeforeFirstClearProxy)(object)activity;
        hooked.Inner = presence;
        var sessions = new SessionService(
            database.Factory,
            apiKeyService: null!,
            NullLogger<SessionService>.Instance,
            stateService: null!,
            notifications,
            new ConfigurationBuilder().Build(),
            activityRegistry: activity);
        var cleared = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;

        // Runs once the clear has deleted the rows, at its first presence change.
        Guid? signedIn = null;
        hooked.BeforeFirstClear = async () =>
            signedIn = (await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account)).Session.Id;
        await using var services = new ServiceCollection().BuildServiceProvider();
        await sessions.ClearAllSessionsAsync(services).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(signedIn.HasValue, "the clear changed no presence after its delete, so this order proves nothing");
        var present = (await presence.GetSnapshotAsync()).Activities
            .Where(item => item.Domain == ActivityDomains.UserSession && item.Aspect == ActivityAspects.Present)
            .Select(item => item.Key)
            .ToHashSet();
        Assert.False(present.Contains(cleared.ToString()), "the cleared session is still present after the clear");
        Assert.True(
            present.Contains(signedIn.Value.ToString()),
            "a session that signed in after the clear deleted the rows, and reported itself present, was wiped from the "
            + "presence set by the clear, so every page shows it absent until the next presence pass");
    }

    /// <summary>
    /// Forwards to <see cref="Inner"/>; the first user-session replace or absent report runs <see cref="BeforeFirstClear"/>
    /// first.
    /// </summary>
    internal class SignInBeforeFirstClearProxy : DispatchProxy
    {
        public IActivityRegistry Inner { get; set; } = null!;
        public Func<Task>? BeforeFirstClear { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var clears = targetMethod?.Name == nameof(IActivityRegistry.ReplaceAsync)
                || (targetMethod?.Name == nameof(IActivityRegistry.ReportAsync) && args is [_, _, _, false, ..]);
            if (clears && Equals(args?[0], ActivityDomains.UserSession) && BeforeFirstClear is { } hook)
            {
                BeforeFirstClear = null;
                return RunAsync(hook, targetMethod!, args);
            }
            return targetMethod!.Invoke(Inner, args);
        }

        private async Task RunAsync(Func<Task> hook, MethodInfo targetMethod, object?[]? args)
        {
            await hook();
            await (Task)targetMethod.Invoke(Inner, args)!;
        }
    }
}
