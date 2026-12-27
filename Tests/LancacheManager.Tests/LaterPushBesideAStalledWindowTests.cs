using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Core.Services.UserPreferencesService;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// A push to every window used to wait on the slowest one, so a window that stopped reading (a sleeping laptop, a
/// dropped Wi-Fi) holds that push until the hub drops it, up to ten minutes. The pushes of one setting leave in the
/// order their saves were stored, but a later save's push must still reach the windows that keep reading while an
/// earlier push of the same setting is held that way. One case per push the server orders this way: the default guest
/// settings, the preferences, the guest prefill settings, the client groups, the events, a session's refresh rate,
/// the guest preferences reset, the client groups and preferences a database reset clears, the Epic and Xbox logins
/// deleted with their account, and a session's last request and its end. Every class that sends through
/// <c>PushOrder.Send</c> has its cases here (<see cref="PushOrderSenderCoverageTests"/>).
/// </summary>
// The database reset cases run a reset, so this class shares the collection of the other reset tests.
[Collection(nameof(DatabaseResetCollection))]
public sealed class LaterPushBesideAStalledWindowTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "later-push-stalled-window-" + Guid.NewGuid().ToString("N"));

    public LaterPushBesideAStalledWindowTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ALaterSavesPushReachesTheReadingWindowsWhileOneWindowHoldsAnEarlierPushAsync()
    {
        var members = new Dictionary<Type, Func<bool, Task<string?>>[]>
        {
            [typeof(SystemController)] = [DefaultGuestRateAsync],
            [typeof(ThemeController)] = [DefaultGuestThemeAsync],
            [typeof(UserPreferencesController)] = [PreferenceSaveAsync],
            [typeof(AuthController)] = [GuestPrefillToggleAsync],
            [typeof(ClientGroupsController)] = [GroupMemberSaveAsync],
            [typeof(EventsController)] = [EventSaveAsync],
            [typeof(SessionsController)] = [SessionRefreshRateAsync, GuestPreferencesResetAsync],
            [typeof(DatabaseService)] = [GroupsResetAsync, PreferencesResetAsync],
            [typeof(MetricsController)] = [MetricsGameLimitAsync, MetricsSecurityAsync],
            [typeof(StatusCheckService)] = [StatusCheckResolverModeAsync],
            [typeof(SteamKit2Service)] = [DepotCrawlModeAsync],
            [typeof(EpicMappingService)] = [EpicLoginDeleteAsync],
            [typeof(XboxCatalogMappingService)] = [XboxLoginDeleteAsync],
            [typeof(SessionService)] = [SessionLastSeenAsync, SessionEndAsync]
        };
        Assert.NotEmpty(members);

        var wrong = new List<string>();
        foreach (var (owner, checks) in members)
        {
            foreach (var check in checks)
            {
                foreach (var overlapped in new[] { true, false })
                {
                    if (await check(overlapped) is { } problem)
                    {
                        var order = overlapped ? "second save while the first save's push is held" : "one after the other";
                        wrong.Add($"{owner.Name}.{check.Method.Name}, {order}: {problem}");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private Task<string?> DefaultGuestRateAsync(bool overlapped)
    {
        var state = CreateStateService(Path.Combine(_root, $"rate-{overlapped}"));
        var (controller, held) = DefaultGuestPreferencesTests.CreateController<HeldNotifications>(state);
        return SecondPushProblemAsync(held, overlapped,
            nameof(ISignalRNotificationService.NotifyAllAsync),
            () => controller.SetRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "LIVE" }),
            () => controller.SetRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "SLOW" }),
            sent => sent.EventName == SignalREvents.SystemRefreshRateChanged
                && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "refreshRate") == "SLOW");
    }

    private async Task<string?> DefaultGuestThemeAsync(bool overlapped)
    {
        using ThemeControllerCancelTests themes = new();
        StateService state = CreateStateService(Path.Combine(_root, $"theme-{overlapped}"));
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        ThemeController controller = themes.Themes(state, notifier);
        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAllAsync),
            () => controller.SetDefaultGuestThemeAsync(new ThemePreferenceRequest { ThemeId = "light-default" }),
            () => controller.SetDefaultGuestThemeAsync(new ThemePreferenceRequest { ThemeId = "graphite" }),
            sent => sent.EventName == SignalREvents.DefaultGuestThemeChanged
                && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "newThemeId") == "graphite");
    }

    private async Task<string?> PreferenceSaveAsync(bool overlapped)
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        var state = CreateStateService(Path.Combine(_root, $"preferences-{overlapped}"));
        // Guests may change their own rate until the admin locks it.
        state.SetGuestRefreshRateLocked(false);
        var controller = PreferenceSaveBesideAStalledPushTests.PreferencesFor(
            database, notifier, state, GuestRateLockRaceTests.Guest(sessionId));

        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifySessionAsync),
            () => controller.UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("LIVE")),
            () => controller.UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("SLOW")),
            sent => sent.EventName == SignalREvents.UserPreferencesUpdated
                && DefaultGuestPreferencesTests.ReadPayload<UserPreferencesDto>(sent.Payload, "preferences").RefreshRate == "SLOW");
    }

    private async Task<string?> GuestPrefillToggleAsync(bool overlapped)
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        using var host = new InstallSettingPushOrderTests();
        var (controller, _, held) = host.GuestAuthController(database, $"toggle-{overlapped}");

        return await SecondPushProblemAsync(held, overlapped,
            nameof(ISignalRNotificationService.NotifySessionAsync),
            () => controller.ToggleGuestPrefillAsync(sessionId, new GuestPrefillToggleRequest { Enabled = true }),
            () => controller.ToggleGuestPrefillAsync(sessionId, new GuestPrefillToggleRequest { Enabled = false }),
            sent => sent.EventName == SignalREvents.GuestPrefillPermissionChanged
                && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "sessionId") == sessionId.ToString()
                && !DefaultGuestPreferencesTests.ReadPayload<bool>(sent.Payload, "enabled"));
    }

    private static async Task<string?> GroupMemberSaveAsync(bool overlapped)
    {
        await using var database = await TestDatabase.CreateAsync();
        long firstGroupId;
        long secondGroupId;
        await using (var seed = new AppDbContext(database.Options))
        {
            var firstGroup = new ClientGroup { Nickname = "Lab", UpdatedAtUtc = DateTime.UtcNow };
            var secondGroup = new ClientGroup { Nickname = "Studio", UpdatedAtUtc = DateTime.UtcNow };
            seed.ClientGroups.AddRange(firstGroup, secondGroup);
            await seed.SaveChangesAsync();
            firstGroupId = firstGroup.Id;
            secondGroupId = secondGroup.Id;
        }

        var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        await using var firstContext = new AppDbContext(database.Options);
        await using var secondContext = new AppDbContext(database.Options);
        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAllAsync),
            () => ClientGroupWriteBesideAStalledPushTests.Controller(firstContext, notifier)
                .SetMembersAsync(firstGroupId, new SetMembersRequest { ClientIps = ["10.0.0.1"] }),
            () => ClientGroupWriteBesideAStalledPushTests.Controller(secondContext, notifier)
                .SetMembersAsync(secondGroupId, new SetMembersRequest { ClientIps = ["10.0.0.2"] }),
            sent => sent.EventName == SignalREvents.ClientGroupUpdated
                && sent.Payload as long? == secondGroupId);
    }

    private static async Task<string?> EventSaveAsync(bool overlapped)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long firstEventId;
        long secondEventId;
        await using (AppDbContext seed = new(database.Options))
        {
            DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Event firstEvent = new() { Name = "Alpha", StartTimeUtc = start, EndTimeUtc = start.AddHours(4), CreatedAtUtc = start };
            Event secondEvent = new() { Name = "Beta", StartTimeUtc = start, EndTimeUtc = start.AddHours(4), CreatedAtUtc = start };
            seed.Events.AddRange(firstEvent, secondEvent);
            await seed.SaveChangesAsync();
            firstEventId = firstEvent.Id;
            secondEventId = secondEvent.Id;
        }

        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        await using AppDbContext firstContext = new(database.Options);
        await using AppDbContext secondContext = new(database.Options);
        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAllAsync),
            () => EventConcurrentSaveTests.Controller(firstContext, notifier)
                .UpdateAsync(firstEventId, new UpdateEventRequest { Name = "Alpha 2", StartTime = 1_767_225_600, EndTime = 1_767_240_000 }),
            () => EventConcurrentSaveTests.Controller(secondContext, notifier)
                .UpdateAsync(secondEventId, new UpdateEventRequest { Name = "Beta 2", StartTime = 1_767_225_600, EndTime = 1_767_240_000 }),
            sent => sent.EventName == SignalREvents.EventUpdated
                && (sent.Payload as Event)?.Id == secondEventId);
    }

    private async Task<string?> SessionRefreshRateAsync(bool overlapped)
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        var state = CreateStateService(Path.Combine(_root, $"session-rate-{overlapped}"));
        state.SetGuestRefreshRateLocked(false);
        await using var app = PreferencesApp(database);
        var guest = GuestRateLockRaceTests.Guest(sessionId);

        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifySessionAsync),
            () => PreferenceSaveBesideAStalledPushTests.SessionsFor(database, notifier, state, app, guest)
                .UpdateRefreshRateAsync(sessionId, new RefreshRateRequest { RefreshRate = "LIVE" }),
            () => PreferenceSaveBesideAStalledPushTests.SessionsFor(database, notifier, state, app, guest)
                .UpdateRefreshRateAsync(sessionId, new RefreshRateRequest { RefreshRate = "SLOW" }),
            sent => sent.EventName == SignalREvents.GuestRefreshRateUpdated
                && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "refreshRate") == "SLOW");
    }

    private async Task<string?> GuestPreferencesResetAsync(bool overlapped)
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        var state = CreateStateService(Path.Combine(_root, $"guest-reset-{overlapped}"));
        state.SetGuestRefreshRateLocked(false);
        await using var app = PreferencesApp(database);

        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAllAsync),
            () => PreferenceSaveBesideAStalledPushTests.PreferencesFor(database, notifier, state, GuestRateLockRaceTests.Guest(sessionId))
                .UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("LIVE")),
            () => PreferenceSaveBesideAStalledPushTests.SessionsFor(database, notifier, state, app, InstallSettingPushOrderTests.Admin())
                .ResetToDefaultsAsync(),
            sent => sent.EventName == SignalREvents.UserPreferencesReset,
            firstMethod: nameof(ISignalRNotificationService.NotifySessionAsync));
    }

    private static async Task<string?> GroupsResetAsync(bool overlapped)
    {
        await using var database = await TestDatabase.CreateAsync();
        long groupId;
        await using (var seed = new AppDbContext(database.Options))
        {
            var group = new ClientGroup { Nickname = "Lab", UpdatedAtUtc = DateTime.UtcNow };
            seed.ClientGroups.Add(group);
            await seed.SaveChangesAsync();
            groupId = group.Id;
        }

        await using var context = new AppDbContext(database.Options);
        return await ResetPushProblemAsync(database, overlapped, SignalREvents.ClientGroupUpdated,
            notifier => ClientGroupWriteBesideAStalledPushTests.Controller(context, notifier)
                .SetMembersAsync(groupId, new SetMembersRequest { ClientIps = ["10.0.0.1"] }),
            "ClientGroups", SignalREvents.ClientGroupsCleared);
    }

    private async Task<string?> PreferencesResetAsync(bool overlapped)
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        var state = CreateStateService(Path.Combine(_root, $"preferences-reset-{overlapped}"));
        state.SetGuestRefreshRateLocked(false);

        return await ResetPushProblemAsync(database, overlapped, SignalREvents.UserPreferencesUpdated,
            notifier => PreferenceSaveBesideAStalledPushTests.PreferencesFor(database, notifier, state, GuestRateLockRaceTests.Guest(sessionId))
                .UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("LIVE")),
            "UserPreferences", SignalREvents.UserPreferencesReset);
    }

    private async Task<string?> MetricsGameLimitAsync(bool overlapped)
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();
        using LancacheMetricsService metrics = CacheScanGateHarness.NewMetrics();
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        StateService state = CreateStateService(Path.Combine(_root, $"metrics-{overlapped}"));
        var controller = new MetricsController(
            configuration, metrics, state, notifier, NullLogger<MetricsController>.Instance);

        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAdminAsync),
            () =>
            {
                controller.SetGameLimit(new SetGameLimitRequest { GameLimit = 100 });
                return Task.CompletedTask;
            },
            () =>
            {
                controller.SetGameLimit(new SetGameLimitRequest { GameLimit = 200 });
                return Task.CompletedTask;
            },
            sent => sent.EventName == SignalREvents.MetricsSettingsChanged);
    }

    private Task<string?> MetricsSecurityAsync(bool overlapped)
    {
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        StateService state = CreateStateService(Path.Combine(_root, $"metrics-security-{overlapped}"));
        var controller = new MetricsController(
            new ConfigurationBuilder().Build(), metricsService: null!, state, notifier,
            NullLogger<MetricsController>.Instance);

        return SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAllAsync),
            () => controller.SetSecurityAsync(new SetSecurityRequest { Enabled = true }),
            () => controller.SetSecurityAsync(new SetSecurityRequest { Enabled = false }),
            sent => sent.EventName == SignalREvents.MetricsSecurityUpdated
                && !DefaultGuestPreferencesTests.ReadPayload<bool>(sent.Payload, "requiresAuthentication"));
    }

    private Task<string?> StatusCheckResolverModeAsync(bool overlapped)
    {
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        StateService state = CreateStateService(Path.Combine(_root, $"status-check-{overlapped}"));
        StatusCheckService service = StatusCheckTests.CreateService(
            new CapturingLogger<StatusCheckService>(), notifications: notifier, state: state);

        return SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAdminAsync),
            () =>
            {
                service.SetResolverMode(StatusCheckResolverModes.Bridge);
                return Task.CompletedTask;
            },
            () =>
            {
                service.SetResolverMode(StatusCheckResolverModes.Host);
                return Task.CompletedTask;
            },
            sent => sent.EventName == SignalREvents.StatusCheckResolverModeChanged
                && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "resolverMode") == StatusCheckResolverModes.Host);
    }

    private Task<string?> DepotCrawlModeAsync(bool overlapped)
    {
        using var fixture = new IntegrationFixture();
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        using var service = new SteamKit2Service(
            NullLogger<SteamKit2Service>.Instance,
            scopeFactory: null!,
            steamService: null!,
            picsDataService: null!,
            fixture.State,
            httpClientFactory: null!,
            notifier,
            steamWebApiService: null!,
            fixture.Storage,
            operationTracker: null!,
            prefillCache: null!);

        return SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAdminAsync),
            () =>
            {
                service.CrawlIncrementalMode = true;
                return Task.CompletedTask;
            },
            () =>
            {
                service.CrawlIncrementalMode = "hybrid";
                return Task.CompletedTask;
            },
            sent => sent.EventName == SignalREvents.DepotCrawlModeChanged);
    }

    private static async Task<string?> EpicLoginDeleteAsync(bool overlapped)
    {
        using IntegrationFixture fixture = new();
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        using SignedOutProcesses processes = new(database: null!, notifications: notifier);
        processes.EpicOver(fixture.Epic);

        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAdminAsync),
            DeleteLoginAsync,
            DeleteLoginAsync,
            sent => sent.EventName == SignalREvents.EpicAuthStatusChanged);

        Task DeleteLoginAsync()
        {
            fixture.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = fixture.Owner.AccountId, RefreshToken = "epic-token" });
            return fixture.Epic.ClearAccountLoginsAsync(new HashSet<Guid> { fixture.Owner.AccountId!.Value }, CancellationToken.None);
        }
    }

    private static async Task<string?> XboxLoginDeleteAsync(bool overlapped)
    {
        using IntegrationFixture fixture = new();
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        using SignedOutProcesses processes = new(database: null!, notifications: notifier);
        processes.XboxOver(fixture.Xbox);

        return await SecondPushProblemAsync((HeldNotifications)(object)notifier, overlapped,
            nameof(ISignalRNotificationService.NotifyAdminAsync),
            DeleteLoginAsync,
            DeleteLoginAsync,
            sent => sent.EventName == SignalREvents.XboxAuthStatusChanged);

        Task DeleteLoginAsync()
        {
            fixture.Xbox.SaveAuthData(new XboxAuthData { OwnerAccountId = fixture.Owner.AccountId, RefreshToken = "xbox-token" });
            return fixture.Xbox.ClearAccountLoginsAsync(new HashSet<Guid> { fixture.Owner.AccountId!.Value }, CancellationToken.None);
        }
    }

    private static async Task<string?> SessionLastSeenAsync(bool overlapped)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserSession first = GuestRateLockRaceTests.Guest(Guid.NewGuid());
        UserSession second = GuestRateLockRaceTests.Guest(Guid.NewGuid());
        // One session's last request is stored and sent at most once a minute.
        first.LastSeenAtUtc = second.LastSeenAtUtc = DateTime.UtcNow.AddMinutes(-2);
        await using (AppDbContext seed = new(database.Options))
        {
            seed.UserSessions.AddRange(first, second);
            await seed.SaveChangesAsync();
        }

        using var host = new InstallSettingPushOrderTests();
        (_, SessionService sessions, HeldNotifications held) = host.GuestAuthController(database, $"last-seen-{overlapped}");
        return await SecondPushProblemAsync(held, overlapped,
            nameof(ISignalRNotificationService.NotifySessionAsync),
            () => sessions.UpdateLastSeenAsync(first),
            () => sessions.UpdateLastSeenAsync(second),
            sent => sent.EventName == SignalREvents.SessionLastSeenUpdated
                && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "sessionId") == second.Id.ToString());
    }

    private static async Task<string?> SessionEndAsync(bool overlapped)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Guid first = await GuestRateLockRaceTests.SeedGuestAsync(database);
        Guid second = await GuestRateLockRaceTests.SeedGuestAsync(database);
        using var host = new InstallSettingPushOrderTests();
        (_, SessionService sessions, HeldNotifications held) = host.GuestAuthController(database, $"session-end-{overlapped}");
        return await SecondPushProblemAsync(held, overlapped,
            nameof(ISignalRNotificationService.NotifyGroupAsync),
            () => sessions.RevokeSessionAsync(first),
            () => sessions.RevokeSessionAsync(second),
            // A send to one group names the group first and the event after it.
            sent => sent.EventName == DownloadHub.SessionGroup(second)
                && sent.Payload as string == SignalREvents.UserSessionRevoked);
    }

    private static ServiceProvider PreferencesApp(TestDatabase database) => new ServiceCollection()
        .AddSingleton(new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory))
        .BuildServiceProvider();

    // A database reset also sends a started event that is not a push to all windows in order, which the held stand-in
    // refuses, so these cases run on the shipped notification service over a hub whose stopped window holds the first
    // save's push. Overlapped: the reset runs while that push is held, and its push must reach the reading windows
    // before the window is dropped. Otherwise the window is dropped before the reset starts.
    private static async Task<string?> ResetPushProblemAsync(
        TestDatabase database,
        bool overlapped,
        string firstEvent,
        Func<ISignalRNotificationService, Task> first,
        string table,
        string resetEvent)
    {
        var delivered = new List<string>();
        var stalledWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = CacheDashboardRefreshTests.HubSending((name, _) =>
        {
            if (name == firstEvent && firstEntered.TrySetResult())
            {
                return stalledWindow.Task;
            }

            lock (delivered)
            {
                delivered.Add(name);
            }

            return Task.CompletedTask;
        });
        await using var notifierApp = new ServiceCollection()
            .AddSingleton(DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>())
            .BuildServiceProvider();
        var notifier = new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            notifierApp);
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, tracker, operationId) = DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifier);

        var firstSave = first(notifier);
        Task? reset = null;
        try
        {
            // A save may answer before its push leaves, so the wait is on the push alone.
            await Record.ExceptionAsync(() => firstEntered.Task.WaitAsync(Bound));
            if (!firstEntered.Task.IsCompleted)
            {
                return "the first save sent no push, so nothing was held";
            }

            if (!overlapped)
            {
                stalledWindow.TrySetResult();
                await firstSave.WaitAsync(Bound);
            }

            reset = DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, [table], CancellationToken.None);
            await Record.ExceptionAsync(() => reset.WaitAsync(Bound));
            if (!reset.IsCompleted)
            {
                return "the reset did not end while the stopped window held the first save's push";
            }

            if (tracker.GetOperation(operationId)?.Status != OperationStatus.Completed)
            {
                return $"the reset ended {tracker.GetOperation(operationId)?.Status}, so this order proves nothing";
            }

            return DefaultGuestPreferencesTests.WaitForPushes(() =>
                {
                    lock (delivered)
                    {
                        return delivered.Contains(resetEvent);
                    }
                })
                ? null
                : $"the reset of {table} ended, but its {resetEvent} push reached no reading window while the stopped "
                    + "window still held the first save's push, so every open page keeps the rows the reset removed";
        }
        finally
        {
            // The stopped window is dropped, so the held push and every push queued behind it leave.
            stalledWindow.TrySetResult();
            await Record.ExceptionAsync(() => firstSave.WaitAsync(Bound));
            if (reset is not null)
            {
                await Record.ExceptionAsync(() => reset.WaitAsync(Bound));
            }
        }
    }

    // The first save's push is held by one window that stopped reading; every later send reaches the reading windows
    // at once. Overlapped: the second save runs while the first push is held, and its push must reach the reading
    // windows before that window is dropped. Otherwise the window is dropped before the second save starts.
    // `firstMethod` names the first save's send when it is another one than the second save's.
    private static async Task<string?> SecondPushProblemAsync(
        HeldNotifications held,
        bool overlapped,
        string expectedMethod,
        Func<Task> first,
        Func<Task> second,
        Func<CapturedEvent, bool> isSecondPush,
        string? firstMethod = null)
    {
        held.ExpectedMethod = expectedMethod;
        held.AlsoExpectedMethod = firstMethod;
        var firstSave = first();
        Task? secondSave = null;
        try
        {
            // A save may answer before its push leaves, so the wait is on the push alone.
            await Record.ExceptionAsync(() => held.FirstEntered.Task.WaitAsync(Bound));
            if (!held.FirstEntered.Task.IsCompleted)
            {
                return "the first save sent no push, so nothing was held";
            }

            if (!overlapped)
            {
                held.ReleaseFirst.TrySetResult();
                await firstSave.WaitAsync(Bound);
            }

            secondSave = second();
            await Record.ExceptionAsync(() => secondSave.WaitAsync(Bound));
            if (!secondSave.IsCompletedSuccessfully)
            {
                return "the second save was not answered";
            }

            bool arrived = DefaultGuestPreferencesTests.WaitForPushes(() => held.Delivered.Any(isSecondPush));
            // The second save's push, delivered last: the first save can be of another kind.
            List<string> methods = held.Delivered.Select(sent => sent.Method).ToList();
            if (methods.Count > 0 && methods[^1] != expectedMethod)
            {
                return $"expected notification method {expectedMethod}, got [{string.Join(", ", methods)}]";
            }

            return arrived
                ? null
                : "the second save was stored and answered, but its push reached no reading window while the "
                    + "stopped window still held the first save's push, so every open page keeps the old value";
        }
        finally
        {
            // The stopped window is dropped, so the held push and every push queued behind it leave.
            held.ReleaseFirst.TrySetResult();
            await Record.ExceptionAsync(() => firstSave.WaitAsync(Bound));
            if (secondSave is not null)
            {
                await Record.ExceptionAsync(() => secondSave.WaitAsync(Bound));
            }
        }
    }
}
