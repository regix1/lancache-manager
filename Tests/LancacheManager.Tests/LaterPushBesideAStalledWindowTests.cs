using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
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
/// settings, the preferences, the guest prefill settings, the client groups, a session's refresh rate, the guest
/// preferences reset, and the client groups and preferences a database reset clears. Every class that sends through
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
            [typeof(UserPreferencesController)] = [PreferenceSaveAsync],
            [typeof(AuthController)] = [GuestPrefillToggleAsync],
            [typeof(ClientGroupsController)] = [GroupMemberSaveAsync],
            [typeof(SessionsController)] = [SessionRefreshRateAsync, GuestPreferencesResetAsync],
            [typeof(DatabaseService)] = [GroupsResetAsync, PreferencesResetAsync]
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
            () => controller.SetRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "LIVE" }),
            () => controller.SetRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "SLOW" }),
            sent => sent.EventName == SignalREvents.SystemRefreshRateChanged
                && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "refreshRate") == "SLOW");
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
            () => ClientGroupWriteBesideAStalledPushTests.Controller(firstContext, notifier)
                .SetMembersAsync(firstGroupId, new SetMembersRequest { ClientIps = ["10.0.0.1"] }),
            () => ClientGroupWriteBesideAStalledPushTests.Controller(secondContext, notifier)
                .SetMembersAsync(secondGroupId, new SetMembersRequest { ClientIps = ["10.0.0.2"] }),
            sent => sent.EventName == SignalREvents.ClientGroupUpdated
                && (sent.Payload as ClientGroupDto)?.Id == secondGroupId);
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
            () => PreferenceSaveBesideAStalledPushTests.PreferencesFor(database, notifier, state, GuestRateLockRaceTests.Guest(sessionId))
                .UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("LIVE")),
            () => PreferenceSaveBesideAStalledPushTests.SessionsFor(database, notifier, state, app, InstallSettingPushOrderTests.Admin())
                .ResetToDefaultsAsync(),
            sent => sent.EventName == SignalREvents.UserPreferencesReset);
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
    private static async Task<string?> SecondPushProblemAsync(
        HeldNotifications held,
        bool overlapped,
        Func<Task> first,
        Func<Task> second,
        Func<CapturedEvent, bool> isSecondPush)
    {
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

            return DefaultGuestPreferencesTests.WaitForPushes(() => held.Delivered.Any(isSecondPush))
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
