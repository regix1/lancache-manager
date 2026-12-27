using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// The Steam download mode an admin stores with the prefill defaults, the cache generation a Steam daemon is handed with
/// its lock, and the guest switch that shows client nicknames.
/// </summary>
public sealed class PrefillModeSettingTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly string _root;

    public PrefillModeSettingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-prefill-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void PrefillDefaultsStartOnTheFullDownload()
    {
        var (controller, _) = CreateController(CreateStateService(_root));

        var defaults = Assert.IsType<PrefillDefaultsResponse>(
            Assert.IsType<OkObjectResult>(controller.GetPrefillDefaults(null).Result).Value);

        Assert.Equal("full", defaults.Mode);
    }

    [Theory]
    [InlineData("incremental")]
    [InlineData("full")]
    public async Task PrefillDefaultsStoreTheModeAndAnnounceItAsync(string mode)
    {
        var stateService = CreateStateService(_root);
        var (controller, notifications) = CreateController(stateService);

        var result = await controller.SetPrefillDefaultsAsync(new SetPrefillDefaultsRequest { Mode = mode });

        var saved = Assert.IsType<PrefillDefaultsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(mode, saved.Mode);
        Assert.Equal(mode, stateService.GetDefaultPrefillMode());
        // The save starts its push before it answers, so the list is complete here.
        var announced = Assert.Single(notifications.Events);
        Assert.Equal(SignalREvents.PrefillDefaultsChanged, announced.EventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);
        Assert.Equal(mode, DefaultGuestPreferencesTests.ReadPayload<string>(announced.Payload, "mode"));
        var read = Assert.IsType<PrefillDefaultsResponse>(
            Assert.IsType<OkObjectResult>(controller.GetPrefillDefaults(null).Result).Value);
        Assert.Equal(mode, read.Mode);
    }

    [Theory]
    [InlineData("Full")]
    [InlineData("delta")]
    [InlineData("")]
    public async Task AnUnknownModeIsRefusedByKeyAndChangesNothingAsync(string mode)
    {
        var stateService = CreateStateService(_root);
        var (controller, notifications) = CreateController(stateService);

        var refusal = await Assert.ThrowsAsync<ValidationException>(() => controller.SetPrefillDefaultsAsync(
            new SetPrefillDefaultsRequest { Mode = mode, MaxConcurrency = "4" }));

        Assert.Equal("errors.prefill.modeUnknown", refusal.StageKey);
        Assert.Equal("full", stateService.GetDefaultPrefillMode());
        Assert.Equal("auto", stateService.GetDefaultPrefillMaxConcurrency());
        Assert.Empty(notifications.Events);
    }

    [Fact]
    public void AnUnknownStoredModeLoadsAsTheFullDownload()
    {
        CreateStateService(_root).UpdateState(state => state.DefaultPrefillMode = "delta");

        Assert.Equal("full", CreateStateService(_root).GetDefaultPrefillMode());
    }

    [Fact]
    public async Task ACacheGenerationBumpStoresAnIdTheDaemonAcceptsAsync()
    {
        var stateService = CreateStateService(_root);
        Assert.Null(stateService.GetCacheGeneration());

        await stateService.BumpCacheGenerationAsync();
        var first = stateService.GetCacheGeneration();
        await stateService.BumpCacheGenerationAsync();
        var second = stateService.GetCacheGeneration();

        Assert.Matches("^[A-Za-z0-9._-]{1,64}$", first);
        Assert.Matches("^[A-Za-z0-9._-]{1,64}$", second);
        Assert.NotEqual(first, second);
        Assert.Equal(second, CreateStateService(_root).GetCacheGeneration());
    }

    [Fact]
    public async Task ABumpWaitsForTheFunctionHoldingTheGenerationAsync()
    {
        var stateService = CreateStateService(_root);
        await stateService.BumpCacheGenerationAsync();
        var before = stateService.GetCacheGeneration();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var held = stateService.RunWithCacheGenerationAsync(async generation =>
        {
            entered.SetResult();
            await release.Task;
            return generation;
        });
        await entered.Task.WaitAsync(Bound);
        var bump = stateService.BumpCacheGenerationAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        Assert.False(bump.IsCompleted, "The bump replaced the generation while a function still held it.");
        Assert.Equal(before, stateService.GetCacheGeneration());
        release.SetResult();
        Assert.Equal(before, await held.WaitAsync(Bound));
        await bump.WaitAsync(Bound);
        Assert.NotEqual(before, stateService.GetCacheGeneration());
    }

    [Fact]
    public void TheGuestNicknameSwitchStartsOff()
    {
        var (controller, _) = CreateController(CreateStateService(_root));

        var defaults = Assert.IsType<DefaultGuestPreferencesResponse>(
            Assert.IsType<OkObjectResult>(controller.GetDefaultGuestPreferences().Result).Value);

        Assert.False(defaults.ShowClientNicknames);
    }

    [Fact]
    public async Task TheGuestNicknameSwitchIsSavedAnnouncedAndRebuildsTheDashboardBatchesAsync()
    {
        var stateService = CreateStateService(_root);
        var (controller, notifications) = CreateController(stateService);
        var batches = DispatchProxy.Create<IDashboardBatchService, RecordingBatches>();
        var recorded = (RecordingBatches)(object)batches;

        var result = await controller.SetDefaultGuestPreferenceAsync(
            "showClientNicknames", new SetBoolPreferenceRequest { Value = true }, batches);

        Assert.IsType<OkObjectResult>(result);
        Assert.True(stateService.GetState().DefaultGuestShowClientNicknames);
        // The save starts its push before it answers, so the list is complete here.
        var announced = Assert.Single(notifications.Events);
        Assert.Equal(SignalREvents.DefaultGuestPreferencesChanged, announced.EventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), announced.Method);
        Assert.Equal("showClientNicknames", DefaultGuestPreferencesTests.ReadPayload<string>(announced.Payload, "key"));
        Assert.Equal(1, recorded.LiveInvalidations);
        var defaults = Assert.IsType<DefaultGuestPreferencesResponse>(
            Assert.IsType<OkObjectResult>(controller.GetDefaultGuestPreferences().Result).Value);
        Assert.True(defaults.ShowClientNicknames);

        // A save that leaves the switch as it was, and a save of another key, leave the cached batches alone.
        await controller.SetDefaultGuestPreferenceAsync(
            "showClientNicknames", new SetBoolPreferenceRequest { Value = true }, batches);
        await controller.SetDefaultGuestPreferenceAsync(
            "sharpCorners", new SetBoolPreferenceRequest { Value = true }, batches);
        Assert.Equal(1, recorded.LiveInvalidations);
    }

    // Whether a run is still active is read in one place, so a change to what ends a run reaches every reader.
    [Fact]
    public void RunActivityIsReadOnlyThroughIsActive()
    {
        var api = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api");

        var readers = Directory.EnumerateFiles(api, "*.cs", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != "DaemonRun.cs")
            .Where(path => File.ReadAllText(path).Contains("TerminalCompletedFlag != 2", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(api, path))
            .ToList();

        Assert.Empty(readers);
    }

    private static (SystemController Controller, RecordingNotifications Notifications) CreateController(StateService stateService)
    {
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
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
        var httpContext = new DefaultHttpContext();
        httpContext.Items["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return (controller, (RecordingNotifications)(object)notifications);
    }

    /// <summary>Counts the live-cache invalidations the controller asks of the Dashboard batch service.</summary>
    private class RecordingBatches : NullReturningProxy
    {
        public int LiveInvalidations { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDashboardBatchService.InvalidateLiveCache))
            {
                LiveInvalidations++;
            }
            return base.Invoke(targetMethod, args);
        }
    }
}
