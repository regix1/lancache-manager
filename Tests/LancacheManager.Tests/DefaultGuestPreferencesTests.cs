using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Core.Services.UserPreferencesService;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// Covers the clock an admin picks for guests. The three fields hold one choice between them, so they are
/// written and announced together: sent one at a time they cross each other, and a guest session created
/// between two of them copies a clock nobody chose.
/// </summary>
public sealed class DefaultGuestPreferencesTests : IDisposable
{
    private readonly string _root;

    public DefaultGuestPreferencesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-default-guest-clock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // D-1: one request carries the whole clock, and all three fields land.
    [Fact]
    public async Task ClockRequest_StoresAllThreeFields()
    {
        var stateService = CreateStateService(_root);
        var (controller, _) = CreateController<RecordingNotifications>(stateService);

        var result = await controller.SetDefaultGuestClockAsync(new ClockPreferences
        {
            UseUtcTimezone = false,
            UseLocalTimezone = true,
            Use24HourFormat = false
        });

        Assert.IsType<OkObjectResult>(result);

        var state = stateService.GetState();
        Assert.False(state.DefaultGuestUseUtcTimezone);
        Assert.True(state.DefaultGuestUseLocalTimezone);
        Assert.False(state.DefaultGuestUse24HourFormat);
    }

    // D-2: UTC is a clock of its own, so choosing it settles the other two rather than leaving whatever was
    // there. Nothing an admin can send may leave the three describing no option at all.
    [Fact]
    public async Task ChoosingUtc_SettlesTheOtherTwoBeforeAnythingIsStored()
    {
        var stateService = CreateStateService(_root);
        stateService.UpdateState(state =>
        {
            state.DefaultGuestUseLocalTimezone = true;
            state.DefaultGuestUse24HourFormat = false;
        });

        var (controller, _) = CreateController<RecordingNotifications>(stateService);

        await controller.SetDefaultGuestClockAsync(new ClockPreferences
        {
            UseUtcTimezone = true,
            UseLocalTimezone = true,
            Use24HourFormat = false
        });

        var state = stateService.GetState();
        Assert.True(state.DefaultGuestUseUtcTimezone);
        Assert.False(state.DefaultGuestUseLocalTimezone);
        Assert.True(state.DefaultGuestUse24HourFormat);
    }

    // D-3: one change, one announcement, carrying the clock that was replaced as well as the new one. A
    // listener holding a guest needs both to decide whether that guest still followed the default, and
    // three announcements is what made the answer depend on which listener ran first.
    [Fact]
    public async Task ClockChange_AnnouncesItselfOnceWithBothClocks()
    {
        var stateService = CreateStateService(_root);
        stateService.UpdateState(state =>
        {
            state.DefaultGuestUseUtcTimezone = false;
            state.DefaultGuestUseLocalTimezone = true;
            state.DefaultGuestUse24HourFormat = false;
        });

        var (controller, notifications) = CreateController<RecordingNotifications>(stateService);

        await controller.SetDefaultGuestClockAsync(new ClockPreferences { UseUtcTimezone = true });

        // The save starts its push before it answers, so the list is complete here.
        var announced = Assert.Single(notifications.Events);
        Assert.Equal(SignalREvents.DefaultGuestPreferencesChanged, announced.EventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);

        Assert.Equal("clock",ReadPayload<string>(announced.Payload, "key"));

        var clock = ReadPayload<ClockPreferences>(announced.Payload, "clock");
        Assert.True(clock.UseUtcTimezone);
        Assert.False(clock.UseLocalTimezone);
        Assert.True(clock.Use24HourFormat);

        var previousClock = ReadPayload<ClockPreferences>(announced.Payload, "previousClock");
        Assert.False(previousClock.UseUtcTimezone);
        Assert.True(previousClock.UseLocalTimezone);
        Assert.False(previousClock.Use24HourFormat);
    }

    // D-4: the single-field route can only ever carry one of the three, which is how a half-applied clock
    // became visible and durable. Two admins changing the clock at once cannot reach it any more.
    [Theory]
    [InlineData("useUtcTimezone")]
    [InlineData("useLocalTimezone")]
    [InlineData("use24HourFormat")]
    public async Task SingleFieldRoute_NoLongerAcceptsAClockField(string key)
    {
        var (controller, _) = CreateController<RecordingNotifications>(CreateStateService(_root));

        var result = await controller.SetDefaultGuestPreferenceAsync(
            key, new SetBoolPreferenceRequest { Value = true },
            DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());

        Assert.IsType<BadRequestObjectResult>(result);
    }

    // D-5: the fields that genuinely stand alone still go through the single-field route unchanged.
    [Theory]
    [InlineData("sharpCorners")]
    [InlineData("disableTooltips")]
    [InlineData("showDatasourceLabels")]
    public async Task SingleFieldRoute_StillAcceptsTheStandaloneFields(string key)
    {
        var (controller, notifications) = CreateController<RecordingNotifications>(CreateStateService(_root));

        var result = await controller.SetDefaultGuestPreferenceAsync(
            key, new SetBoolPreferenceRequest { Value = true },
            DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());

        Assert.IsType<OkObjectResult>(result);
        var announced = Assert.Single(notifications.Events);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);
        Assert.Equal(key,ReadPayload<string>(announced.Payload, "key"));
    }

    [Theory]
    [InlineData("sharpCorners", false, true)]
    [InlineData("sharpCorners", true, true)]
    [InlineData("disableTooltips", true, false)]
    [InlineData("showDatasourceLabels", true, true)]
    [InlineData("showClientNicknames", false, false)]
    [InlineData("showClientNicknames", false, true)]
    public async Task SingleFieldRoute_AnnouncesPreviousValueBesideNewValueAsync(
        string key,
        bool initial,
        bool next)
    {
        StateService stateService = CreateStateService(_root);
        stateService.UpdateState(state =>
        {
            switch (key)
            {
                case "sharpCorners":
                    state.DefaultGuestSharpCorners = initial;
                    break;
                case "disableTooltips":
                    state.DefaultGuestDisableTooltips = initial;
                    break;
                case "showDatasourceLabels":
                    state.DefaultGuestShowDatasourceLabels = initial;
                    break;
                case "showClientNicknames":
                    state.DefaultGuestShowClientNicknames = initial;
                    break;
            }
        });

        (SystemController controller, RecordingNotifications notifications) =
            CreateController<RecordingNotifications>(stateService);

        IActionResult result = await controller.SetDefaultGuestPreferenceAsync(
            key, new SetBoolPreferenceRequest { Value = next },
            DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());

        Assert.IsType<OkObjectResult>(result);
        CapturedEvent announced = Assert.Single(notifications.Events);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);
        Assert.Equal(key, ReadPayload<string>(announced.Payload, "key"));
        Assert.Equal(next, ReadPayload<bool>(announced.Payload, "value"));
        Assert.Equal(initial, ReadPayload<bool>(announced.Payload, "previousValue"));
    }

    // Two admins saving the same field together: the second save's announcement may not overtake the
    // first's, or every screen ends on the value the server no longer holds. A window that stopped reading
    // holds every send until it is dropped, then gets them in the order they were sent.
    [Fact]
    public async Task TwoPreferenceSavesTogether_AnnounceInTheOrderTheyWereStored()
    {
        var stateService = CreateStateService(_root);
        var (controller, notifications) = CreateController<HeldNotifications>(stateService);
        notifications.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
        notifications.HoldsEverySend = true;

        var first = controller.SetDefaultGuestPreferenceAsync(
            "sharpCorners", new SetBoolPreferenceRequest { Value = true },
            DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());
        await Task.WhenAny(notifications.FirstEntered.Task, first).WaitAsync(TimeSpan.FromSeconds(10));
        if (first.IsFaulted) await first;
        await notifications.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = controller.SetDefaultGuestPreferenceAsync(
            "sharpCorners", new SetBoolPreferenceRequest { Value = false },
            DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        notifications.ReleaseHeld();

        var delivered = notifications.Delivered.Select(e => ReadPayload<bool>(e.Payload, "value")).ToList();
        Assert.Equal(new[] { true, false }, delivered);
        Assert.Equal(stateService.GetState().DefaultGuestSharpCorners, delivered[^1]);
    }

    [Fact]
    public async Task TwoGuestRefreshRateSavesTogether_AnnounceInTheOrderTheyWereStored()
    {
        var stateService = CreateStateService(_root);
        var (controller, notifications) = CreateController<HeldNotifications>(stateService);
        notifications.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
        notifications.HoldsEverySend = true;

        var first = controller.SetDefaultGuestRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "LIVE" });
        await Task.WhenAny(notifications.FirstEntered.Task, first).WaitAsync(TimeSpan.FromSeconds(10));
        if (first.IsFaulted) await first;
        await notifications.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = controller.SetDefaultGuestRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "SLOW" });
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        notifications.ReleaseHeld();

        var delivered = notifications.Delivered.Select(e => ReadPayload<string>(e.Payload, "refreshRate")).ToList();
        Assert.Equal(new[] { "LIVE", "SLOW" }, delivered);
        Assert.Equal(stateService.GetDefaultGuestRefreshRate(), delivered[^1]);
    }

    // The install-wide rate route shares this controller. Its push names the save the window sent, so that
    // window can tell its own announcement from another admin's.
    [Fact]
    public async Task InstallWideRateSave_AnnouncesTheSaveIdItWasSentWith()
    {
        var (controller, notifications) = CreateController<RecordingNotifications>(CreateStateService(_root));

        await controller.SetRefreshRateAsync(new SetRefreshRateRequest { RefreshRate = "live", SaveId = "window-a-2" });

        var announced = Assert.Single(notifications.Events);
        Assert.Equal(SignalREvents.SystemRefreshRateChanged, announced.EventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);
        Assert.Equal("LIVE", ReadPayload<string>(announced.Payload, "refreshRate"));
        Assert.Equal("window-a-2", ReadPayload<string>(announced.Payload, "saveId"));
    }

    /// <summary>
    /// A held send may be delivered after the step that released it returns. Waits, a bounded time, until the pushes
    /// a check reads have been delivered; the check that follows still fails when one is missing.
    /// </summary>
    internal static bool WaitForPushes(Func<bool> sent) => SpinWait.SpinUntil(sent, TimeSpan.FromSeconds(5));

    internal static T ReadPayload<T>(object? payload, string name)
    {
        Assert.NotNull(payload);
        var property = payload!.GetType().GetProperty(name)
            ?? throw new InvalidOperationException($"The announced payload carries no {name}.");
        return Assert.IsType<T>(property.GetValue(payload));
    }

    internal static (SystemController Controller, TNotifications Notifications) CreateController<TNotifications>(
        StateService stateService) where TNotifications : DispatchProxy
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, TNotifications>();
        var controller = new SystemController(
            stateService,
            new ConfigurationBuilder().Build(),
            NullLogger<SystemController>.Instance,
            pathResolver: null!,
            cacheClearingService: null!,
            steamKit2Service: null!,
            datasourceService: null!,
            notifications,
            userPreferencesService: null!,
            capabilityService: null!,
            nginxLogRotationService: null!,
            cacheManagementService: null!,
            dbContextFactory: null!,
            claimWindow: null!);

        // The guest-default routes refuse a user-role account, so they read the caller's session.
        var httpContext = new DefaultHttpContext();
        httpContext.Items["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return (controller, (TNotifications)(object)notifications);
    }

    /// <summary>
    /// Records the broadcasts the controller sends. Built as a proxy rather than an implementation because
    /// the notification interface carries a member per hub and none of the rest is exercised here.
    /// </summary>
}

/// <summary>
/// Holds the first broadcast on the wire until the test releases it, and records each broadcast when it
/// finishes sending, so the recorded order is the order clients receive them in.
/// </summary>
internal class HeldNotifications : DispatchProxy
{
    private readonly List<CapturedEvent> _delivered = new();
    private readonly List<(CapturedEvent Sent, TaskCompletionSource Sending)> _held = new();
    private int _sends;

    /// <summary>The one send the code under test may use. Any other fails the test.</summary>
    public string ExpectedMethod { get; set; } = nameof(ISignalRNotificationService.NotifyAllAsync);

    /// <summary>
    /// A second send, for a test whose saves use two. Such a test also checks which of the two each event used.
    /// </summary>
    public string? AlsoExpectedMethod { get; set; }

    public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// When set, every broadcast is held, not only the first, the way one window that stopped reading holds every
    /// send to all connections, until <see cref="ReleaseHeld"/> delivers them in the order they were sent.
    /// </summary>
    public bool HoldsEverySend { get; set; }

    public IReadOnlyList<CapturedEvent> Delivered
    {
        get
        {
            lock (_delivered) return _delivered.ToList();
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        string method = targetMethod!.Name;
        Assert.True(
            method == ExpectedMethod || method == AlsoExpectedMethod,
            $"expected notification method {ExpectedMethod}{(AlsoExpectedMethod is null ? "" : $" or {AlsoExpectedMethod}")}, got {method}");
        var sent = new CapturedEvent(method, Assert.IsType<string>(args![0]), args[1]);
        if (HoldsEverySend)
        {
            lock (_delivered)
            {
                if (!ReleaseFirst.Task.IsCompleted)
                {
                    var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _held.Add((sent, sending));
                    FirstEntered.TrySetResult();
                    return sending.Task;
                }

                _delivered.Add(sent);
                return Task.CompletedTask;
            }
        }

        if (Interlocked.Increment(ref _sends) == 1)
        {
            FirstEntered.SetResult();
            return DeliverWhenReleasedAsync(sent);
        }

        Deliver(sent);
        return Task.CompletedTask;
    }

    /// <summary>The stopped window is dropped: the held broadcasts go out in the order they were sent.</summary>
    public void ReleaseHeld()
    {
        List<TaskCompletionSource> sending;
        lock (_delivered)
        {
            ReleaseFirst.TrySetResult();
            _delivered.AddRange(_held.Select(held => held.Sent));
            sending = _held.Select(held => held.Sending).ToList();
            _held.Clear();
        }

        sending.ForEach(held => held.TrySetResult());
    }

    private async Task DeliverWhenReleasedAsync(CapturedEvent sent)
    {
        await ReleaseFirst.Task;
        Deliver(sent);
    }

    private void Deliver(CapturedEvent sent)
    {
        lock (_delivered) _delivered.Add(sent);
    }
}
