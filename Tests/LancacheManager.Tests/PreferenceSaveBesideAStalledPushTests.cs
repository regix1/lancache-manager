using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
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
/// A push to every window waits on every connection's write, so one window that stopped reading holds every push until
/// the hub drops it. While one session's preference push is held that way, another session's save on any route that
/// stores a preference and announces it must still be stored and answered; once the window is dropped, the held pushes
/// leave in the order their rows were stored.
/// </summary>
public sealed class PreferenceSaveBesideAStalledPushTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(5);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "preference-save-stalled-push-" + Guid.NewGuid().ToString("N"));

    public PreferenceSaveBesideAStalledPushTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AnotherSessionsSaveIsStoredAndAnnouncedWhileOneSessionsPushIsStalledAsync()
    {
        var routes = new[] { "full save", "single key", "clock", "admin save for the session", "session rate" };
        var wrong = new List<string>();
        await using var database = await TestDatabase.CreateAsync();
        foreach (var route in routes)
        {
            var stalledSession = await GuestRateLockRaceTests.SeedGuestAsync(database);
            var otherSession = await GuestRateLockRaceTests.SeedGuestAsync(database);
            var state = CreateStateService(Path.Combine(_root, route));
            state.SetGuestRefreshRateLocked(false);
            var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
            var held = (HeldNotifications)(object)notifier;
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifySessionAsync);
            held.HoldsEverySend = true;
            var preferences = new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory);
            await using var app = new ServiceCollection().AddSingleton(preferences).BuildServiceProvider();
            var before = preferences.GetPreferences(otherSession);
            Assert.NotNull(before);

            // From the first push on, a window that stopped reading holds every push.
            var stalledSave = PreferencesFor(database, notifier, state, GuestRateLockRaceTests.Guest(stalledSession))
                .UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("LIVE"));
            // The save may answer before its push leaves, so the wait is on the push alone.
            await Record.ExceptionAsync(() => held.FirstEntered.Task.WaitAsync(Bound));
            Assert.True(held.FirstEntered.Task.IsCompleted, $"{route}: the first save sent no push, so nothing was stalled");

            var otherGuest = GuestRateLockRaceTests.Guest(otherSession);
            Task otherSave = route switch
            {
                "full save" => PreferencesFor(database, notifier, state, otherGuest)
                    .SavePreferencesAsync(new UserPreferencesDto { RefreshRate = "SLOW" }),
                "single key" => PreferencesFor(database, notifier, state, otherGuest)
                    .UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("SLOW")),
                "clock" => PreferencesFor(database, notifier, state, otherGuest)
                    .UpdateClockPreferencesAsync(new ClockPreferences
                    {
                        UseLocalTimezone = true,
                        Use24HourFormat = !before!.Use24HourFormat
                    }),
                "admin save for the session" => PreferencesFor(database, notifier, state, InstallSettingPushOrderTests.Admin())
                    .SaveForSessionAsync(otherSession, new UserPreferencesDto { RefreshRate = "SLOW" }),
                _ => SessionsFor(database, notifier, state, app, otherGuest)
                    .UpdateRefreshRateAsync(otherSession, new RefreshRateRequest { RefreshRate = "SLOW" })
            };

            // A save answers once its row is stored and its push is queued, so it ends without waiting for the held
            // push, unless it waits behind it.
            await Task.WhenAny(otherSave, Task.Delay(StallWindow));
            var answered = otherSave.IsCompleted;
            var stored = preferences.GetPreferences(otherSession);
            var storedChanged = route == "clock"
                ? stored?.Use24HourFormat != before!.Use24HourFormat
                : stored?.RefreshRate != before!.RefreshRate;

            held.ReleaseHeld();
            await Task.WhenAll(stalledSave, otherSave).WaitAsync(Bound);
            var bothOut = DefaultGuestPreferencesTests.WaitForPushes(
                () => held.Delivered.Any(sent => Names(sent.Payload, otherSession)));
            // True for the first session's push, false for the other's, in the order they left.
            var firstSessionPushes = held.Delivered
                .Where(sent => Names(sent.Payload, stalledSession) || Names(sent.Payload, otherSession))
                .Select(sent => Names(sent.Payload, stalledSession))
                .ToList();
            var firstAt = firstSessionPushes.IndexOf(true);
            var secondAt = firstSessionPushes.IndexOf(false);

            if (!answered || !storedChanged)
            {
                wrong.Add($"{route}: while the push was held the other session's save answered={answered}, row stored={storedChanged}");
            }
            if (!bothOut || firstAt < 0 || secondAt < firstAt)
            {
                wrong.Add($"{route}: after the window was dropped the pushes left as "
                    + $"[{string.Join(", ", firstSessionPushes.Select(first => first ? "first" : "second"))}], "
                    + "not in the order the rows were stored (first, second)");
            }
        }

        Assert.True(wrong.Count == 0,
            "one session's stalled preference push held another session's save: " + string.Join("; ", wrong));
    }

    private static bool Names(object? body, Guid sessionId)
        => body?.GetType().GetProperty("sessionId")?.GetValue(body)?.ToString() == sessionId.ToString();

    internal static UserPreferencesController PreferencesFor(
        TestDatabase database, ISignalRNotificationService notifier, StateService state, UserSession caller)
        => new(
            NullLogger<UserPreferencesController>.Instance,
            new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory),
            notifier,
            new SessionService(database.Factory, apiKeyService: null!, NullLogger<SessionService>.Instance, state,
                notifier, new ConfigurationBuilder().Build()),
            state,
            pathResolver: null!)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(caller, services: null)
        };

    internal static SessionsController SessionsFor(
        TestDatabase database, ISignalRNotificationService notifier, StateService state, ServiceProvider app, UserSession caller)
        => new(
            new SessionService(database.Factory, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifier,
                new ConfigurationBuilder().Build()),
            notifier,
            app.GetRequiredService<IServiceScopeFactory>(),
            state)
        {
            ControllerContext = InstallSettingPushOrderTests.Caller(caller, app)
        };
}
