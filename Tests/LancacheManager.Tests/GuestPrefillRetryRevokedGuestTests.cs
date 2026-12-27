using System.Data.Common;
using LancacheManager.Controllers;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A guest revoked after a rolled-back grant attempt is neither counted nor announced after a retry or fallback
/// grant commits, while a guest whose grant commit landed before its answer was lost is still counted and announced.
/// </summary>
public sealed class GuestPrefillRetryRevokedGuestTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-guest-prefill-retry-{Guid.NewGuid():N}");

    public GuestPrefillRetryRevokedGuestTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task FirstCommitFailsAndGuestIsRevokedBeforeRetry_CountsZeroAndAnnouncesNoGuestAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Guid guestId = await SeedGuestAsync(database);
        StateService state = StateTestMethods.CreateStateService(_root);
        state.SetGuestPrefillEnabledByDefault(false);

        var interceptor = new FailFirstCommitAndRevoke(database.Factory, guestId, () => state.GetGuestPrefillEnabledByDefault());
        var notifier = new ScheduledRunReporterTests.CapturingNotificationService();
        var logger = new CapturingLogger<AuthController>();
        AuthController controller = CreateController(database, state, notifier, logger, retryOnFailure: true, interceptor, interceptor.Commands);

        ActionResult<SetGuestPrefillConfigResponse> saved =
            await GuestPrefillConfigOrderTests.SaveDefaultAsync(controller, PrefillPlatform.Steam, enabled: true, hours: 3);

        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.Equal(1, interceptor.FailedCommits);
        Assert.True(interceptor.StoreRanBeforeFailure);
        Assert.True(interceptor.GuestRevokedBeforeNextRead);
        await using AppDbContext read = await database.Factory.CreateDbContextAsync();
        UserSession stored = await read.UserSessions.AsNoTracking().SingleAsync(session => session.Id == guestId);
        Assert.True(stored.IsRevoked);
        Assert.Null(stored.SteamPrefillExpiresAtUtc);
        Assert.True(DefaultGuestPreferencesTests.WaitForPushes(() =>
            notifier.Events.Any(push => push.EventName == SignalREvents.GuestPrefillConfigChanged)));
        Assert.DoesNotContain(notifier.Events, push =>
            push.EventName == SignalREvents.GuestPrefillPermissionChanged
            && DefaultGuestPreferencesTests.ReadPayload<string>(push.Payload, "sessionId") == guestId.ToString());
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("existing sessions unchanged", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("granted to 1 Steam", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FirstCallFailsAfterStoreAndGuestIsRevokedBeforeLateCall_CountsZeroAndAnnouncesNoGuestAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Guid guestId = await SeedGuestAsync(database);
        StateService state = StateTestMethods.CreateStateService(_root);
        state.SetGuestPrefillEnabledByDefault(false);

        var interceptor = new FailFirstCommitAndRevoke(database.Factory, guestId, () => state.GetGuestPrefillEnabledByDefault());
        var notifier = new ScheduledRunReporterTests.CapturingNotificationService();
        var logger = new CapturingLogger<AuthController>();
        AuthController controller = CreateController(database, state, notifier, logger, retryOnFailure: false, interceptor, interceptor.Commands);

        ActionResult<SetGuestPrefillConfigResponse> saved =
            await GuestPrefillConfigOrderTests.SaveDefaultAsync(controller, PrefillPlatform.Steam, enabled: true, hours: 3);

        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.Equal(1, interceptor.FailedCommits);
        Assert.True(interceptor.StoreRanBeforeFailure);
        Assert.True(interceptor.GuestRevokedBeforeNextRead);
        await using AppDbContext read = await database.Factory.CreateDbContextAsync();
        UserSession stored = await read.UserSessions.AsNoTracking().SingleAsync(session => session.Id == guestId);
        Assert.True(stored.IsRevoked);
        Assert.Null(stored.SteamPrefillExpiresAtUtc);
        Assert.True(DefaultGuestPreferencesTests.WaitForPushes(() =>
            notifier.Events.Any(push => push.EventName == SignalREvents.GuestPrefillConfigChanged)));
        Assert.DoesNotContain(notifier.Events, push =>
            push.EventName == SignalREvents.GuestPrefillPermissionChanged
            && DefaultGuestPreferencesTests.ReadPayload<string>(push.Payload, "sessionId") == guestId.ToString());
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("existing sessions unchanged", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("granted to 1 Steam", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitLandedButThrew_StillAnnouncesGrantedGuestAsync(bool exhaustFirstCall)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Guid guestId = await SeedGuestAsync(database);
        StateService state = StateTestMethods.CreateStateService(_root);
        state.SetGuestPrefillEnabledByDefault(false);

        var lost = new PrefillRunHistoryTests.LostCommitAnswer();
        var notifier = new ScheduledRunReporterTests.CapturingNotificationService();
        var logger = new CapturingLogger<AuthController>();
        AuthController controller = CreateController(database, state, notifier, logger, retryOnFailure: !exhaustFirstCall, lost);

        ActionResult<SetGuestPrefillConfigResponse> saved =
            await GuestPrefillConfigOrderTests.SaveDefaultAsync(controller, PrefillPlatform.Steam, enabled: true, hours: 3);

        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.True(lost.Lost);
        Assert.True(DefaultGuestPreferencesTests.WaitForPushes(() =>
            notifier.Events.Any(push => push.EventName == SignalREvents.GuestPrefillPermissionChanged
                && DefaultGuestPreferencesTests.ReadPayload<string>(push.Payload, "sessionId") == guestId.ToString()
                && DefaultGuestPreferencesTests.ReadPayload<string>(push.Payload, "service") == "steam"
                && DefaultGuestPreferencesTests.ReadPayload<bool>(push.Payload, "enabled"))));
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("granted to 1 Steam", StringComparison.Ordinal));

        await using AppDbContext read = await database.Factory.CreateDbContextAsync();
        UserSession stored = await read.UserSessions.AsNoTracking().SingleAsync(session => session.Id == guestId);
        Assert.True(stored.SteamPrefillExpiresAtUtc > DateTime.UtcNow);
    }

    private AuthController CreateController(
        TestDatabase database,
        StateService state,
        ScheduledRunReporterTests.CapturingNotificationService notifier,
        CapturingLogger<AuthController> logger,
        bool retryOnFailure,
        params IInterceptor[] interceptors)
    {
        IConfiguration configuration = StateTestMethods.Configuration(_root, authenticationEnabled: true);
        ApiKeyService apiKeyService = StateTestMethods.NewApiKeyService(configuration);
        var options = new DbContextOptionsBuilder<AppDbContext>();
        if (retryOnFailure)
        {
            options.UseNpgsql(
                database.ConnectionString,
                npgsql => npgsql.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(1), null));
        }
        else
        {
            options.UseNpgsql(database.ConnectionString);
        }
        options.AddInterceptors(interceptors);

        var sessionContexts = new TestDbContextFactory(options.Options);
        var controller = new AuthController(
            new SessionService(
                sessionContexts,
                apiKeyService,
                NullLogger<SessionService>.Instance,
                state,
                notifier,
                configuration),
            logger,
            database.Factory,
            state,
            notifier,
            apiKeyService,
            new PasswordHasher<UserAccount>(),
            new AccountLockout(NullLogger<AccountLockout>.Instance),
            new IdentityAuditService(database.Factory, NullLogger<IdentityAuditService>.Instance));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = new DaemonLookup() }
        };
        return controller;
    }

    private static async Task<Guid> SeedGuestAsync(TestDatabase database)
    {
        UserSession guest = GuestRateLockRaceTests.Guest(Guid.NewGuid());
        guest.ExpiresAtUtc = DateTime.UtcNow.AddHours(5);
        await EventWindowLinkTests.SeedAsync(database, guest);
        return guest.Id;
    }

    /// <summary>
    /// Aborts the first commit before it lands, then revokes the guest right before the retry or fallback query
    /// reads eligible sessions (after the aborted transaction has released its row lock).
    /// </summary>
    private sealed class FailFirstCommitAndRevoke : DbTransactionInterceptor
    {
        private readonly IDbContextFactory<AppDbContext> _contexts;
        private readonly Guid _guestId;
        private readonly Func<bool> _isDefaultStored;

        public FailFirstCommitAndRevoke(
            IDbContextFactory<AppDbContext> contexts,
            Guid guestId,
            Func<bool> isDefaultStored)
        {
            _contexts = contexts;
            _guestId = guestId;
            _isDefaultStored = isDefaultStored;
            Commands = new CleanupCommandGate
            {
                ReaderStarting = async (DbCommand command, CancellationToken cancellationToken) =>
                {
                    if (FailedCommits == 1
                        && !GuestRevokedBeforeNextRead
                        && command.CommandText.Contains("\"UserSessions\"", StringComparison.Ordinal))
                    {
                        GuestRevokedBeforeNextRead = true;
                        await using AppDbContext context = await _contexts.CreateDbContextAsync(cancellationToken);
                        await context.UserSessions
                            .Where(session => session.Id == _guestId)
                            .ExecuteUpdateAsync(update => update.SetProperty(session => session.IsRevoked, true), cancellationToken);
                    }
                }
            };
        }

        public CleanupCommandGate Commands { get; }

        public int FailedCommits { get; private set; }

        public bool StoreRanBeforeFailure { get; private set; }

        public bool GuestRevokedBeforeNextRead { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData commit,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (FailedCommits > 0)
            {
                return ValueTask.FromResult(result);
            }

            FailedCommits++;
            StoreRanBeforeFailure = _isDefaultStored();
            throw GuestRightsFollowTheSettingsTests.Lost();
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp directory that will not delete is not worth failing a test over.
        }
    }
}
