using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Core.Services.UserPreferencesService;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// Two quick saves of one setting each store the setting and then announce it to every window. Whether the second
/// save runs while the first save's announcement is still on the wire or after it arrived, the last announcement a
/// window receives names what the server now holds. One case per route that stores then announces: the install-wide
/// refresh rate and prefill defaults, a session's rate set from the Users page, the four preference saves, a guest's
/// prefill toggle, and the default prefill grant beside a toggle.
/// </summary>
public sealed class InstallSettingPushOrderTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "install-setting-push-order-" + Guid.NewGuid().ToString("N"));

    public InstallSettingPushOrderTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task TwoQuickRefreshRatePicksLeaveEveryWindowOnTheStoredRateAsync()
    {
        var wrong = new List<string>();
        foreach (var overlapped in new[] { true, false })
        {
            var state = CreateStateService(Path.Combine(_root, $"rate-{overlapped}"));
            var (controller, held) = DefaultGuestPreferencesTests.CreateController<HeldNotifications>(state);
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
            await TwoSavesAsync(held, overlapped,
                () => controller.SetRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "LIVE" }),
                () => controller.SetRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "SLOW" }));

            var shown = Last<string>(held, SignalREvents.SystemRefreshRateChanged, "refreshRate");
            if (shown != state.GetRefreshRate())
            {
                wrong.Add($"{Order(overlapped)}: windows show {shown}, server holds {state.GetRefreshRate()}");
            }
        }

        Assert.True(wrong.Count == 0, "two quick refresh rate picks: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task TwoQuickPrefillDefaultsSavesLeaveEveryPanelOnTheStoredDefaultsAsync()
    {
        var wrong = new List<string>();
        foreach (var overlapped in new[] { true, false })
        {
            var state = CreateStateService(Path.Combine(_root, $"defaults-{overlapped}"));
            var (controller, held) = DefaultGuestPreferencesTests.CreateController<HeldNotifications>(state);
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
            await TwoSavesAsync(held, overlapped,
                () => controller.SetPrefillDefaultsAsync(new SetPrefillDefaultsRequest { MaxConcurrency = "2" }),
                () => controller.SetPrefillDefaultsAsync(new SetPrefillDefaultsRequest { MaxConcurrency = "4" }));

            var shown = Last<string>(held, SignalREvents.PrefillDefaultsChanged, "maxConcurrency");
            if (shown != state.GetDefaultPrefillMaxConcurrency())
            {
                wrong.Add($"{Order(overlapped)}: panels show {shown}, server holds {state.GetDefaultPrefillMaxConcurrency()}");
            }
        }

        Assert.True(wrong.Count == 0, "two quick prefill defaults saves: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task TwoQuickSessionRateSavesLeaveTheSessionsWindowOnTheStoredRateAsync()
    {
        var wrong = new List<string>();
        foreach (var overlapped in new[] { true, false })
        {
            await using var database = await TestDatabase.CreateAsync();
            var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
            var state = CreateStateService(Path.Combine(_root, $"session-rate-{overlapped}"));
            state.SetGuestRefreshRateLocked(false);
            var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
            var preferences = new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory);
            await using var app = new ServiceCollection().AddSingleton(preferences).BuildServiceProvider();
            var controller = new SessionsController(
                new SessionService(database.Factory, apiKeyService: null!, NullLogger<SessionService>.Instance, state, notifier,
                    new ConfigurationBuilder().Build()),
                notifier,
                app.GetRequiredService<IServiceScopeFactory>(),
                state)
            {
                ControllerContext = Caller(GuestRateLockRaceTests.Guest(sessionId), app)
            };
            var held = (HeldNotifications)(object)notifier;
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifySessionAsync);

            await TwoSavesAsync(held, overlapped,
                () => controller.UpdateRefreshRateAsync(sessionId, new RefreshRateRequest { RefreshRate = "LIVE" }),
                () => controller.UpdateRefreshRateAsync(sessionId, new RefreshRateRequest { RefreshRate = "SLOW" }));

            var shown = Last<string>(held, SignalREvents.GuestRefreshRateUpdated, "refreshRate");
            var stored = preferences.GetPreferences(sessionId)?.RefreshRate;
            if (shown != stored)
            {
                wrong.Add($"{Order(overlapped)}: the session's window shows {shown}, server holds {stored}");
            }
        }

        Assert.True(wrong.Count == 0, "two quick rate saves for one session: " + string.Join("; ", wrong));
    }

    [Theory]
    [InlineData("full save")]
    [InlineData("single key")]
    [InlineData("clock")]
    [InlineData("admin save for the session")]
    public async Task TwoQuickPreferenceSavesLeaveEveryWindowOnTheStoredPreferencesAsync(string route)
    {
        var wrong = new List<string>();
        foreach (var overlapped in new[] { true, false })
        {
            await using var database = await TestDatabase.CreateAsync();
            var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
            var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
            var held = (HeldNotifications)(object)notifier;
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifySessionAsync);
            var state = CreateStateService(Path.Combine(_root, $"preferences-{route}-{overlapped}"));
            // Guests may change their own rate until the admin locks it.
            state.SetGuestRefreshRateLocked(false);
            var controller = new UserPreferencesController(
                NullLogger<UserPreferencesController>.Instance,
                new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory),
                notifier,
                new SessionService(database.Factory, apiKeyService: null!, NullLogger<SessionService>.Instance, stateService: null!,
                    notifier, new ConfigurationBuilder().Build()),
                state,
                pathResolver: null!)
            {
                ControllerContext = Caller(
                    route == "admin save for the session" ? Admin() : GuestRateLockRaceTests.Guest(sessionId), services: null)
            };

            Func<string, Task> save = route switch
            {
                "full save" => rate => controller.SavePreferencesAsync(new UserPreferencesDto { RefreshRate = rate }),
                "single key" => rate => controller.UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement(rate)),
                "clock" => rate => controller.UpdateClockPreferencesAsync(new ClockPreferences
                {
                    UseLocalTimezone = true,
                    Use24HourFormat = rate == "LIVE"
                }),
                _ => rate => controller.SaveForSessionAsync(sessionId, new UserPreferencesDto { RefreshRate = rate })
            };
            await TwoSavesAsync(held, overlapped, () => save("LIVE"), () => save("SLOW"));

            var shown = Last<UserPreferencesDto>(held, SignalREvents.UserPreferencesUpdated, "preferences");
            var stored = new UserPreferencesService(NullLogger<UserPreferencesService>.Instance, database.Factory)
                .GetPreferences(sessionId);
            var (shownValue, storedValue) = route == "clock"
                ? (shown.Use24HourFormat.ToString(), stored?.Use24HourFormat.ToString())
                : (shown.RefreshRate, stored?.RefreshRate);
            if (shownValue != storedValue)
            {
                wrong.Add($"{Order(overlapped)}: windows show {shownValue}, server holds {storedValue}");
            }
        }

        Assert.True(wrong.Count == 0, $"two quick preference saves ({route}): " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task TwoQuickGuestPrefillTogglesLeaveTheGuestsWindowOnTheStoredAccessAsync()
    {
        var wrong = new List<string>();
        foreach (var overlapped in new[] { true, false })
        {
            await using var database = await TestDatabase.CreateAsync();
            var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
            var (controller, sessions, held) = GuestAuthController(database, $"toggle-{overlapped}");
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifySessionAsync);

            await TwoSavesAsync(held, overlapped,
                () => controller.ToggleGuestPrefillAsync(sessionId, new GuestPrefillToggleRequest { Enabled = true }),
                () => controller.ToggleGuestPrefillAsync(sessionId, new GuestPrefillToggleRequest { Enabled = false }));

            var shown = LastFor(held, sessionId);
            var stored = await HasSteamAccessAsync(sessions, sessionId);
            if (shown != stored)
            {
                wrong.Add($"{Order(overlapped)}: the guest's window shows prefill {(shown ? "on" : "off")}, "
                    + $"server holds {(stored ? "on" : "off")}");
            }
        }

        Assert.True(wrong.Count == 0, "two quick guest prefill toggles: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task ADefaultPrefillGrantBesideAToggleOffLeavesTheGuestsWindowOnTheStoredAccessAsync()
    {
        var wrong = new List<string>();
        foreach (var overlapped in new[] { true, false })
        {
            await using var database = await TestDatabase.CreateAsync();
            var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
            var (controller, sessions, held) = GuestAuthController(database, $"grant-{overlapped}");
            // The default goes to everybody, the guest's right to that guest.
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
            held.AlsoExpectedMethod = nameof(ISignalRNotificationService.NotifySessionAsync);
            sessions.SetSteamGuestPrefillEnabled(false);

            await TwoSavesAsync(held, overlapped,
                () => controller.SetGuestPrefillConfigAsync(new GuestPrefillConfigRequest { EnabledByDefault = true, DurationHours = 1 }),
                () => controller.ToggleGuestPrefillAsync(sessionId, new GuestPrefillToggleRequest { Enabled = false }));

            var shown = LastFor(held, sessionId);
            Assert.All(held.Delivered, sent => Assert.Equal(
                sent.EventName == SignalREvents.GuestPrefillPermissionChanged
                    ? nameof(ISignalRNotificationService.NotifySessionAsync)
                    : nameof(ISignalRNotificationService.NotifyAllAsync),
                sent.Method));
            var stored = await HasSteamAccessAsync(sessions, sessionId);
            if (shown != stored)
            {
                wrong.Add($"{Order(overlapped)}: the guest's window shows prefill {(shown ? "on" : "off")}, "
                    + $"server holds {(stored ? "on" : "off")}");
            }
        }

        Assert.True(wrong.Count == 0, "a default prefill grant beside a toggle off: " + string.Join("; ", wrong));
    }

    // A window that stopped reading holds the first save's announcement, and every send after it, until it is
    // dropped; then it gets them in the order they were sent. Overlapped: the second save runs while the first
    // announcement waits. Otherwise the first announcement arrives before the second save starts.
    private static async Task TwoSavesAsync(HeldNotifications held, bool overlapped, Func<Task> first, Func<Task> second)
    {
        held.HoldsEverySend = true;
        var firstSave = first();
        await Record.ExceptionAsync(() => held.FirstEntered.Task.WaitAsync(Bound));
        Assert.True(held.FirstEntered.Task.IsCompleted, "the first save sent no announcement, so the order proves nothing");

        if (overlapped)
        {
            var secondSave = second();
            await Task.WhenAny(secondSave, Task.Delay(TimeSpan.FromSeconds(5)));
            held.ReleaseHeld();
            await Task.WhenAll(firstSave, secondSave).WaitAsync(Bound);
            return;
        }

        held.ReleaseHeld();
        await firstSave.WaitAsync(Bound);
        await second().WaitAsync(Bound);
    }

    // Both saves announce; the read waits until both announcements have left.
    private static T Last<T>(HeldNotifications held, string eventName, string field)
    {
        DefaultGuestPreferencesTests.WaitForPushes(() => held.Delivered.Count(sent => sent.EventName == eventName) >= 2);
        return DefaultGuestPreferencesTests.ReadPayload<T>(held.Delivered.Last(sent => sent.EventName == eventName).Payload, field);
    }

    private static bool LastFor(HeldNotifications held, Guid sessionId)
    {
        bool ForSession(CapturedEvent sent) => sent.EventName == SignalREvents.GuestPrefillPermissionChanged
            && DefaultGuestPreferencesTests.ReadPayload<string>(sent.Payload, "sessionId") == sessionId.ToString();
        DefaultGuestPreferencesTests.WaitForPushes(() => held.Delivered.Count(ForSession) >= 2);
        return DefaultGuestPreferencesTests.ReadPayload<bool>(held.Delivered.Last(ForSession).Payload, "enabled");
    }

    private static async Task<bool> HasSteamAccessAsync(SessionService sessions, Guid sessionId)
        => await sessions.GetSessionByIdAsync(sessionId) is { } session
            && SessionService.GetPrefillExpiresAt(session, PrefillPlatform.Steam) is { } expires
            && expires > DateTime.UtcNow;

    private static string Order(bool overlapped) => overlapped ? "second save during the first announcement" : "one after the other";

    internal static UserSession Admin() => new() { Id = Guid.NewGuid(), SessionType = SessionType.Admin };

    internal static ControllerContext Caller(UserSession session, IServiceProvider? services)
    {
        var context = new DefaultHttpContext { RequestServices = services! };
        context.Items["Session"] = session;
        return new ControllerContext { HttpContext = context };
    }

    internal (AuthController Controller, SessionService Sessions, HeldNotifications Held) GuestAuthController(
        TestDatabase database, string name)
    {
        var state = CreateStateService(Path.Combine(_root, name));
        var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        var sessions = new SessionService(database.Factory, apiKeyService: null!, NullLogger<SessionService>.Instance, state,
            notifier, new ConfigurationBuilder().Build());
        var controller = new AuthController(
            sessions,
            NullLogger<AuthController>.Instance,
            database.Factory,
            state,
            notifier,
            apiKeyService: null!,
            new PasswordHasher<UserAccount>(),
            new AccountLockout(NullLogger<AccountLockout>.Instance),
            new IdentityAuditService(database.Factory, NullLogger<IdentityAuditService>.Instance))
        {
            // No prefill container service runs here, so turning a guest off has no prefill to stop.
            ControllerContext = Caller(Admin(), new ServiceCollection().BuildServiceProvider())
        };
        return (controller, sessions, (HeldNotifications)(object)notifier);
    }
}
