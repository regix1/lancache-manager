using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two admins saving the same guest prefill defaults at once. Every open Guest Configuration screen
/// takes the pushed values as they arrive, so the last push it receives must carry the value the
/// server holds once both saves are done, whichever save started first.
/// </summary>
public sealed class GuestPrefillConfigOrderTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly string _root;
    private readonly ApiKeyService _apiKeyService;
    internal readonly OperationRepairTests.FailingStateService _stateService;
    private readonly IConfiguration _configuration;

    public GuestPrefillConfigOrderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"lcm-guest-prefill-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);

        var pathResolver = new AuthCredentialFormatTests.TempDirPathResolver(_root);
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:ApiKeyPath"] = Path.Combine(_root, "api_key.txt"),
                ["Security:EnableAuthentication"] = "true"
            })
            .Build();
        _apiKeyService = new ApiKeyService(NullLogger<ApiKeyService>.Instance, _configuration, pathResolver);
        var encryption = new SecureStateEncryptionService(
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dp-keys"))),
            _apiKeyService,
            NullLogger<SecureStateEncryptionService>.Instance);
        _stateService = new OperationRepairTests.FailingStateService(
            NullLogger<StateService>.Instance,
            pathResolver,
            encryption,
            new SteamAuthStorageService(
                NullLogger<SteamAuthStorageService>.Instance, pathResolver, encryption));
    }

    /// <summary>
    /// Admin A turns Steam guest prefill on and its grant pass is still running when admin B turns it
    /// off. The screens must end on off, the value stored last. A window that stopped reading holds every
    /// send, the grant push and both config pushes, until it is dropped, then gets them in the order they
    /// were sent.
    /// </summary>
    [Fact]
    public async Task SteamSaveOverlappingAGrantPass_LastPushCarriesTheStoredValue()
    {
        await using var database = await TestDatabase.CreateAsync();
        await SeedEligibleGuestAsync(database);
        _stateService.SetGuestPrefillEnabledByDefault(false);

        var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        var held = (HeldNotifications)(object)notifier;
        // The default goes to everybody, the guest's right to that guest.
        held.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
        held.AlsoExpectedMethod = nameof(ISignalRNotificationService.NotifySessionAsync);
        held.HoldsEverySend = true;
        var controller = NewController(database, notifier);

        // Released whatever happens, so no held send is left waiting.
        try
        {
            Task<ActionResult<SetGuestPrefillConfigResponse>> first =
                SaveDefaultAsync(controller, PrefillPlatform.Steam, enabled: true, hours: 1);
            await WaitUntilHeldAsync(held.FirstEntered.Task, first);

            Task<ActionResult<SetGuestPrefillConfigResponse>> second =
                SaveDefaultAsync(controller, PrefillPlatform.Steam, enabled: false, hours: 3);
            await Task.WhenAll(first, second).WaitAsync(Bound);
        }
        finally
        {
            held.ReleaseHeld();
        }

        var stored = Assert.IsType<GuestPrefillConfigResponse>(
            Assert.IsType<OkObjectResult>(controller.GetGuestPrefillConfig().Result).Value);
        Assert.False(stored.EnabledByDefault);
        Assert.Equal(3, stored.DurationHours);

        var pushes = held.Delivered.Where(push => push.EventName == SignalREvents.GuestPrefillConfigChanged).ToList();
        Assert.All(pushes, push => Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), push.Method));
        Assert.Equal(new[] { true, false },
            pushes.Select(push => DefaultGuestPreferencesTests.ReadPayload<bool>(push.Payload, "enabledByDefault")));
        var lastPush = pushes.Last();
        Assert.Equal(stored.EnabledByDefault,
            DefaultGuestPreferencesTests.ReadPayload<bool>(lastPush.Payload, "enabledByDefault"));
        Assert.Equal(stored.DurationHours,
            DefaultGuestPreferencesTests.ReadPayload<int>(lastPush.Payload, "durationHours"));
    }

    /// <summary>
    /// The Epic route already builds its push from the store, but a push built before the other
    /// admin's save can still reach the screens after that save's push. The screens must end on off.
    /// A window that stopped reading holds both pushes until it is dropped, then gets them in the order
    /// they were sent.
    /// </summary>
    [Fact]
    public async Task EpicSaveWhosePushIsInFlight_LastPushCarriesTheStoredValue()
    {
        await using var database = await TestDatabase.CreateAsync();
        _stateService.SetEpicGuestPrefillEnabledByDefault(false);

        var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        var held = (HeldNotifications)(object)notifier;
        held.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
        held.HoldsEverySend = true;
        var controller = NewController(database, notifier);

        // Released whatever happens, so no held send is left waiting.
        try
        {
            Task<ActionResult<SetGuestPrefillConfigResponse>> first =
                SaveDefaultAsync(controller, PrefillPlatform.Epic, enabled: true, hours: 1);
            await WaitUntilHeldAsync(held.FirstEntered.Task, first);

            Task<ActionResult<SetGuestPrefillConfigResponse>> second =
                SaveDefaultAsync(controller, PrefillPlatform.Epic, enabled: false, hours: 3);
            await Task.WhenAll(first, second).WaitAsync(Bound);
        }
        finally
        {
            held.ReleaseHeld();
        }

        Assert.False(_stateService.GetEpicGuestPrefillEnabledByDefault());
        var pushes = held.Delivered.Where(push => push.EventName == SignalREvents.EpicGuestPrefillConfigChanged).ToList();
        Assert.Equal(new[] { true, false },
            pushes.Select(push => DefaultGuestPreferencesTests.ReadPayload<bool>(push.Payload, "enabledByDefault")));
        var lastPush = pushes.Last();
        Assert.False(DefaultGuestPreferencesTests.ReadPayload<bool>(lastPush.Payload, "enabledByDefault"));
        Assert.Equal(_stateService.GetEpicGuestPrefillDurationHours(),
            DefaultGuestPreferencesTests.ReadPayload<int>(lastPush.Payload, "durationHours"));
    }

    /// <summary>
    /// The database refuses the grant while a service is turned on. The default must stay off, because a save that
    /// finds it on already grants nobody: saving again would then leave the running guests without the right.
    /// </summary>
    [Theory]
    [InlineData(PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.BattleNet)]
    [InlineData(PrefillPlatform.Riot)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task AFailedGrantStoresNothing_AndSavingAgainGivesTheRunningGuestTheRightAsync(PrefillPlatform service)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedEligibleGuestAsync(database);
        var saves = new GuestGrantSaves();
        AuthController controller = NewController(database, saves);
        await SaveDefaultAsync(controller, service, enabled: false, hours: 2);

        saves.Refused = service;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => SaveDefaultAsync(controller, service, enabled: true, hours: 3));
        Assert.Equal((false, 2), StoredDefault(service));

        saves.Refused = null;
        ActionResult<SetGuestPrefillConfigResponse> again = await SaveDefaultAsync(controller, service, enabled: true, hours: 3);
        Assert.IsType<OkObjectResult>(again.Result);
        Assert.Equal((true, 3), StoredDefault(service));
        Assert.Equal((1, 1), await GuestsWithTheRightAsync(database, service));
    }

    /// <summary>
    /// A guest signs in after the running guests got their right and before the default is stored, so the sign-in
    /// still reads the old default.
    /// </summary>
    [Theory]
    [InlineData(PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.BattleNet)]
    [InlineData(PrefillPlatform.Riot)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task AGuestWhoSignsInDuringTheSaveHasTheRightTooAsync(PrefillPlatform service)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedEligibleGuestAsync(database);
        var saves = new GuestGrantSaves();
        AuthController controller = NewController(database, saves);
        await SaveDefaultAsync(controller, service, enabled: false, hours: 2);

        saves.AfterFirstGrant = async () =>
        {
            Assert.False(StoredDefault(service).Enabled, "the default was stored before the running guests got their right");
            await SeedEligibleGuestAsync(database);
        };
        await SaveDefaultAsync(controller, service, enabled: true, hours: 3);

        Assert.Equal((2, 2), await GuestsWithTheRightAsync(database, service));
    }

    /// <summary>One request turns on Steam and Battle.net, and the Battle.net grant fails.</summary>
    [Fact]
    public async Task AFailedSecondServiceStoresNeitherAndAnnouncesNoRightAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedEligibleGuestAsync(database);
        var saves = new GuestGrantSaves();
        var notifier = new ScheduledRunReporterTests.CapturingNotificationService();
        AuthController controller = NewController(database, saves, notifier);
        await SaveDefaultAsync(controller, PrefillPlatform.Steam, enabled: false, hours: 2);
        await SaveDefaultAsync(controller, PrefillPlatform.BattleNet, enabled: false, hours: 2);

        saves.Refused = PrefillPlatform.BattleNet;
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SetGuestPrefillConfigAsync(
            new GuestPrefillConfigRequest
            {
                EnabledByDefault = true,
                DurationHours = 3,
                BattleNetEnabledByDefault = true,
                BattleNetDurationHours = 3
            }));

        Assert.Equal((false, 2), StoredDefault(PrefillPlatform.Steam));
        Assert.Equal((false, 2), StoredDefault(PrefillPlatform.BattleNet));
        Assert.Equal((0, 1), await GuestsWithTheRightAsync(database, PrefillPlatform.Steam));
        Assert.DoesNotContain(notifier.Events, push => push.EventName == SignalREvents.GuestPrefillPermissionChanged);
    }

    /// <summary>The grant after the store fails: the default is stored already, so the save still answers well.</summary>
    [Fact]
    public async Task AFailedGrantAfterTheStoreDoesNotRefuseTheSaveAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await SeedEligibleGuestAsync(database);
        var saves = new GuestGrantSaves();
        AuthController controller = NewController(database, saves);
        await SaveDefaultAsync(controller, PrefillPlatform.Epic, enabled: false, hours: 2);

        saves.AfterFirstGrant = async () =>
        {
            await SeedEligibleGuestAsync(database);
            saves.Refused = PrefillPlatform.Epic;
        };
        ActionResult<SetGuestPrefillConfigResponse> saved =
            await SaveDefaultAsync(controller, PrefillPlatform.Epic, enabled: true, hours: 3);

        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.Equal((true, 3), StoredDefault(PrefillPlatform.Epic));
        Assert.Equal((1, 2), await GuestsWithTheRightAsync(database, PrefillPlatform.Epic));
    }

    internal static Task<ActionResult<SetGuestPrefillConfigResponse>> SaveDefaultAsync(
        AuthController controller, PrefillPlatform service, bool enabled, int hours) => service switch
        {
            PrefillPlatform.Steam => controller.SetGuestPrefillConfigAsync(
                new GuestPrefillConfigRequest { EnabledByDefault = enabled, DurationHours = hours }),
            PrefillPlatform.Epic => controller.SetEpicPrefillConfigAsync(
                new EpicGuestPrefillConfigRequest { EnabledByDefault = enabled, DurationHours = hours }),
            PrefillPlatform.BattleNet => controller.SetBattleNetPrefillConfigAsync(
                new BattleNetGuestPrefillConfigRequest { EnabledByDefault = enabled, DurationHours = hours }),
            PrefillPlatform.Riot => controller.SetRiotPrefillConfigAsync(
                new RiotGuestPrefillConfigRequest { EnabledByDefault = enabled, DurationHours = hours }),
            PrefillPlatform.Xbox => controller.SetXboxPrefillConfigAsync(
                new XboxGuestPrefillConfigRequest { EnabledByDefault = enabled, DurationHours = hours }),
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        };

    internal (bool Enabled, int Hours) StoredDefault(PrefillPlatform service) => service switch
    {
        PrefillPlatform.Steam => (_stateService.GetGuestPrefillEnabledByDefault(), _stateService.GetGuestPrefillDurationHours()),
        PrefillPlatform.Epic => (_stateService.GetEpicGuestPrefillEnabledByDefault(), _stateService.GetEpicGuestPrefillDurationHours()),
        PrefillPlatform.BattleNet => (_stateService.GetBattleNetGuestPrefillEnabledByDefault(), _stateService.GetBattleNetGuestPrefillDurationHours()),
        PrefillPlatform.Riot => (_stateService.GetRiotGuestPrefillEnabledByDefault(), _stateService.GetRiotGuestPrefillDurationHours()),
        PrefillPlatform.Xbox => (_stateService.GetXboxGuestPrefillEnabledByDefault(), _stateService.GetXboxGuestPrefillDurationHours()),
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    private static async Task<(int WithTheRight, int All)> GuestsWithTheRightAsync(TestDatabase database, PrefillPlatform service)
    {
        await using AppDbContext context = database.Factory.CreateDbContext();
        List<UserSession> guests = await context.UserSessions.ToListAsync();
        return (guests.Count(guest => SessionService.GetPrefillExpiresAt(guest, service) > DateTime.UtcNow), guests.Count);
    }

    /// <summary>Refuses a save that gives a guest the right for one service, or runs a step after the first such save.</summary>
    internal sealed class GuestGrantSaves : SaveChangesInterceptor
    {
        public PrefillPlatform? Refused { get; set; }

        public Func<Task>? AfterFirstGrant { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Refused is { } service
                && saving.Context!.ChangeTracker.Entries<UserSession>().Any(entry =>
                    entry.State == EntityState.Modified
                    && SessionService.GetPrefillExpiresAt(entry.Entity, service) is not null))
            {
                throw new InvalidOperationException("the grant was refused");
            }
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData saved, int result, CancellationToken cancellationToken = default)
        {
            Func<Task>? step = AfterFirstGrant;
            AfterFirstGrant = null;
            if (step is not null)
            {
                await step();
            }
            return result;
        }
    }

    internal AuthController NewController(
        TestDatabase database, GuestGrantSaves saves, ISignalRNotificationService? notifier = null)
        => NewController(
            database,
            notifier ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(database.Options).AddInterceptors(saves).Options));

    private AuthController NewController(
        TestDatabase database, ISignalRNotificationService notifier, TestDbContextFactory? sessionContexts = null)
    {
        var controller = new AuthController(
            new SessionService(
                sessionContexts ?? database.Factory,
                _apiKeyService,
                NullLogger<SessionService>.Instance,
                _stateService,
                notifier,
                _configuration),
            NullLogger<AuthController>.Instance,
            database.Factory,
            _stateService,
            notifier,
            _apiKeyService,
            new PasswordHasher<UserAccount>(),
            new AccountLockout(NullLogger<AccountLockout>.Instance),
            new IdentityAuditService(database.Factory, NullLogger<IdentityAuditService>.Instance));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = new DaemonLookup() }
        };
        return controller;
    }

    /// <summary>
    /// Waits for the first save's held send to begin; a save that failed rethrows its own failure here.
    /// </summary>
    private static async Task WaitUntilHeldAsync<T>(Task heldSend, Task<T> save)
    {
        await Task.WhenAny(heldSend, save).WaitAsync(Bound);
        if (save.IsCompleted)
        {
            await save;
        }

        await Record.ExceptionAsync(() => heldSend.WaitAsync(Bound));
        Assert.True(heldSend.IsCompleted, "the first save queued no held event, so the order proves nothing");
    }

    private static async Task SeedEligibleGuestAsync(TestDatabase database)
    {
        await using var context = database.Factory.CreateDbContext();
        var now = DateTime.UtcNow;
        context.UserSessions.Add(new UserSession
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = Guid.NewGuid().ToString("N"),
            SessionType = SessionType.Guest,
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            ExpiresAtUtc = now.AddHours(1)
        });
        await context.SaveChangesAsync();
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
