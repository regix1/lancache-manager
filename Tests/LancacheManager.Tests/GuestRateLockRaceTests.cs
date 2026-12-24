using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Core.Services.UserPreferencesService;

namespace LancacheManager.Tests;

/// <summary>
/// An admin locks one guest's refresh rate and sets it while that guest is saving a rate of its own. When the
/// admin's lock commits after the guest's save read the row, the lock and the admin's rate still stay stored, on
/// the full preferences save and on the single-key route alike.
/// </summary>
public sealed class GuestRateLockRaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "guest-rate-lock-race-" + Guid.NewGuid().ToString("N"));

    public GuestRateLockRaceTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ALockCommittedAfterTheFullSaveReadTheRowKeepsTheAdminsRateAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await SeedGuestAsync(database);
        var locked = new StrongBox<bool>();
        var controller = Controller(LocksAfterTheRowRead(database, sessionId, locked), sessionId);

        Assert.IsType<OkObjectResult>(await controller.SavePreferencesAsync(
            new UserPreferencesDto { RefreshRate = "LIVE", SharpCorners = true }));

        Assert.True(locked.Value, "The admin's lock never committed inside the guest's save, so the test proves nothing");
        await AssertLockKeptAsync(database, sessionId);
    }

    [Fact]
    public async Task ALockCommittedAfterTheSessionRateRouteReadTheRowKeepsTheAdminsRateAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await SeedGuestAsync(database);
        var locked = new StrongBox<bool>();
        var contexts = LocksAfterTheRowRead(database, sessionId, locked);
        var state = StateTestMethods.CreateStateService(_root);
        state.SetGuestRefreshRateLocked(false);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        var app = new ServiceCollection()
            .AddSingleton(new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, contexts))
            .BuildServiceProvider();
        var sessions = new SessionsController(
            new SessionService(contexts, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifications,
                new ConfigurationBuilder().Build()),
            notifications,
            app.GetRequiredService<IServiceScopeFactory>(),
            state)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = app, Items = { ["Session"] = Guest(sessionId) } }
            }
        };

        // The write lost to the lock, so it is refused as the route's own lock check refuses it.
        await Assert.ThrowsAsync<ForbiddenException>(
            () => sessions.UpdateRefreshRateAsync(sessionId, new RefreshRateRequest { RefreshRate = "LIVE" }));

        Assert.True(locked.Value, "The admin's lock never committed inside the guest's rate save, so the test proves nothing");
        await AssertLockKeptAsync(database, sessionId);
    }

    [Fact]
    public async Task ALockCommittedAfterTheSingleKeyRouteReadTheLockKeepsTheAdminsRateAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await SeedGuestAsync(database);
        var controller = Controller(database.Factory, sessionId, () => LockAsync(database, sessionId, CancellationToken.None));

        // The answer is GuestRateSaveThatLosesToTheLockTests' to check; this one checks what stays stored.
        await controller.UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("LIVE"));

        await AssertLockKeptAsync(database, sessionId);
    }

    /// <summary>
    /// Contexts whose first async read of the guest's preferences row commits the admin's lock right after it, so the
    /// lock lands between the guest's read and its write.
    /// </summary>
    private static TestDbContextFactory LocksAfterTheRowRead(TestDatabase database, Guid sessionId, StrongBox<bool> locked)
        => new(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(new CleanupCommandGate
        {
            ReaderFinished = async (command, cancellationToken) =>
            {
                if (locked.Value || !command.CommandText.Contains("FROM \"UserPreferences\"", StringComparison.Ordinal))
                {
                    return;
                }
                locked.Value = true;
                await LockAsync(database, sessionId, cancellationToken);
            }
        }).Options);

    /// <summary>The admin locks the guest's rate and sets it, in one save.</summary>
    internal static async Task LockAsync(TestDatabase database, Guid sessionId, CancellationToken cancellationToken)
    {
        await using var admin = new AppDbContext(database.Options);
        await admin.UserPreferences.Where(row => row.SessionId == sessionId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.RefreshRateLocked, true)
                .SetProperty(row => row.RefreshRate, RefreshRate.Slow), cancellationToken);
    }

    private static async Task AssertLockKeptAsync(TestDatabase database, Guid sessionId)
    {
        await using var read = new AppDbContext(database.Options);
        var stored = await read.UserPreferences.AsNoTracking().SingleAsync(row => row.SessionId == sessionId);
        Assert.True(stored.RefreshRateLocked);
        Assert.Equal(RefreshRate.Slow, stored.RefreshRate);
    }

    internal static async Task<Guid> SeedGuestAsync(TestDatabase database)
    {
        var sessionId = Guid.NewGuid();
        await using var context = database.Factory.CreateDbContext();
        context.UserSessions.Add(Guest(sessionId));
        // The guest may change its own rate until the admin locks it.
        context.UserPreferences.Add(new UserPreferences
        {
            SessionId = sessionId,
            RefreshRate = RefreshRate.Relaxed,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
        return sessionId;
    }

    internal UserPreferencesController Controller(TestDbContextFactory contexts, Guid sessionId, Func<Task>? rateLockRead = null)
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        // Guests may change their rate until the admin locks one of them.
        var state = StateTestMethods.CreateStateService(_root);
        state.SetGuestRefreshRateLocked(false);
        var controller = new UserPreferencesController(
            NullLogger<UserPreferencesController>.Instance,
            new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, contexts),
            notifications,
            new SessionService(
                contexts,
                apiKeyService: null!,
                NullLogger<SessionService>.Instance,
                stateService: null!,
                signalR: notifications,
                new ConfigurationBuilder().Build()),
            state,
            pathResolver: null!)
        {
            RateLockRead = rateLockRead
        };
        var httpContext = new DefaultHttpContext();
        httpContext.Items["Session"] = Guest(sessionId);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    internal static UserSession Guest(Guid sessionId) => new()
    {
        Id = sessionId,
        SessionTokenHash = sessionId.ToString("N"),
        SessionType = SessionType.Guest,
        CreatedAtUtc = DateTime.UtcNow,
        ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
        LastSeenAtUtc = DateTime.UtcNow
    };
}
