using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The session list and the owned-games read forward the request token, so a browser that goes away
/// stops them instead of finishing a read nobody will see.
/// </summary>
public sealed class SessionsControllerCancelTests : IDisposable
{
    private static readonly DbContextOptions<AppDbContext> Unreachable = new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Port=1;Database=cancel_test;Username=u;Password=p;Timeout=1")
        .Options;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-session-cancel-{Guid.NewGuid():N}");

    // The sessions come from a live database; only the username lookup goes to port 1, where nothing
    // listens. A lookup that ignores the token tries to connect and fails with a connection error.
    [Fact]
    public async Task ACanceledSessionListStopsAtTheUsernameLookupAsync()
    {
        Directory.CreateDirectory(_root);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        StateService state = StateTestMethods.CreateStateService(Path.Combine(_root, "state"));
        state.UpdateState(current =>
        {
            current.Access.Mode = AccountMode.Password;
            current.Access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var sessions = new SessionService(
            database.Factory,
            apiKeyService: null!,
            NullLogger<SessionService>.Instance,
            state,
            notifications,
            new ConfigurationBuilder().Build());
        var owner = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = "owner",
            Role = SessionType.Admin,
            IsMainAdmin = true,
            CreatedAtUtc = DateTime.UtcNow,
            PasswordHash = "seeded"
        };
        await using (AppDbContext seed = await database.Factory.CreateDbContextAsync())
        {
            seed.UserAccounts.Add(owner);
            await seed.SaveChangesAsync();
        }
        (_, UserSession ownerSession) = await sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        await using ServiceProvider app = new ServiceCollection()
            .AddSingleton<IDbContextFactory<AppDbContext>>(new TestDbContextFactory(Unreachable))
            .BuildServiceProvider();
        var controller = new SessionsController(
            sessions, notifications, app.GetRequiredService<IServiceScopeFactory>(), stateService: null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = app, Items = { ["Session"] = ownerSession } }
            }
        };
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetAllAsync(cancellationToken: canceled.Token));
    }

    // Nothing listens on port 1: the list's first reads, the active page's count and rows, fail with a
    // connection error when they ignore the token and end in OperationCanceledException when they observe it.
    [Fact]
    public async Task ACanceledSessionListStopsBeforeItsFirstQueryAsync()
    {
        Directory.CreateDirectory(_root);
        StateService state = StateTestMethods.CreateStateService(Path.Combine(_root, "state"));
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var sessions = new SessionService(
            new TestDbContextFactory(Unreachable),
            apiKeyService: null!,
            NullLogger<SessionService>.Instance,
            state,
            notifications,
            new ConfigurationBuilder().Build());
        await using ServiceProvider app = new ServiceCollection().BuildServiceProvider();
        var controller = new SessionsController(
            sessions, notifications, app.GetRequiredService<IServiceScopeFactory>(), stateService: null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = app,
                    Items = { ["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin } }
                }
            }
        };
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetAllAsync(cancellationToken: canceled.Token));
    }

    // The daemon client answers with a list unless the token it was handed is canceled.
    [Fact]
    public async Task ACanceledOwnedGamesReadStopsAtTheDaemonAsync()
    {
        (TestableSteamDaemonService daemon, DaemonSession session, _) = PrefillCacheChangeTests.NewDaemon(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"owned_games_cancel_{Guid.NewGuid():N}")
                .Options);
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy>();
        ((PersistentLoginSessionPinningTests.RecordingDaemonClientProxy)client).GamesWithToken = cancellationToken =>
            cancellationToken.IsCancellationRequested
                ? Task.FromCanceled<List<OwnedGame>>(cancellationToken)
                : Task.FromResult(new List<OwnedGame>());
        session.Client = client;
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        var controller = new PrefillCacheStatusTests.GuestCacheStatusController(daemon)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestAborted = canceled.Token }
            }
        };
        controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = session.UserId,
            SessionType = SessionType.Admin
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetOwnedGamesAsync(session.Id, canceled.Token));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
