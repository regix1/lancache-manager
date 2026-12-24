using System.Globalization;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class LongScheduleWaitAndIntervalLimitTests
{
    private static readonly TimeSpan MaxSingleTaskDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private static readonly TimeSpan SettleWindow = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task LongScheduleWaitAndStoredIntervals_KeepBothLoopsRunningAsync()
    {
        var failures = new List<string>();
        int targetMonth = DateTime.UtcNow.AddMonths(3).Month;
        CustomSchedule distantSchedule = new()
        {
            Expression = $"0 0 1 {targetMonth} *",
            TimeZoneId = "UTC"
        };
        Assert.Null(ScheduleTiming.Validate(distantSchedule));

        double[] storedIntervals = [1500d, 70_000_000d, 300_000_000d];
        foreach (string loopKind in new[] { "scheduled", "configurable" })
        {
            await AssertServiceStaysAliveAsync(
                failures,
                $"{loopKind}/custom-schedule",
                loopKind,
                state => state.SetServiceCustomSchedule(
                    loopKind == "scheduled"
                        ? "gameDetection"
                        : nameof(ConfigurableScheduledServiceCustomScheduleTests.CustomScheduleProbeService),
                    distantSchedule),
                expectWaitBeyondTaskDelayLimit: true);

            foreach (double intervalHours in storedIntervals)
            {
                await AssertServiceStaysAliveAsync(
                    failures,
                    $"{loopKind}/stored-interval-{intervalHours}",
                    loopKind,
                    state => state.SetServiceInterval(
                        loopKind == "scheduled"
                            ? "gameDetection"
                            : nameof(ConfigurableScheduledServiceCustomScheduleTests.CustomScheduleProbeService),
                        intervalHours),
                    expectWaitBeyondTaskDelayLimit: intervalHours == 1500d);
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task OversizedInterval_ReturnsBadRequestNamingLimitOnAllRoutesAsync()
    {
        using var fixture = new IntegrationFixture();
        string root = Path.Combine(Path.GetTempPath(), "oversized-interval-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AuthCredentialFormatTests.TempDirPathResolver paths = new(root);
            ApiKeyService keys = new(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            SecureStateEncryptionService encryption = new(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))),
                keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            EpicAuthStorageService epicStorage = new(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
            UnifiedOperationTracker tracker = new(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            using ServiceProvider scopeServices = new ServiceCollection().BuildServiceProvider();
            using HttpClient http = new();
            EpicApiDirectClient epicClient = new(http, NullLogger<EpicApiDirectClient>.Instance);
            StateService state = StateTestMethods.CreateStateService(root);

            using GameDetectionService detection = new(
                detectionService: null!,
                state,
                pathResolver: null!,
                scopeFactory: null!,
                cacheReconciliationService: null!,
                operationQueue: null!,
                NullLogger<GameDetectionService>.Instance,
                new ConfigurationBuilder().Build());
            using SteamKit2Service mapping = new(
                NullLogger<SteamKit2Service>.Instance,
                scopeFactory: null!,
                steamService: null!,
                picsDataService: null!,
                state,
                httpClientFactory: null!,
                notifications: null!,
                steamWebApiService: null!,
                fixture.Storage,
                operationTracker: null!,
                prefillCache: null!);
            using EpicMappingService epic = new(
                NullLogger<EpicMappingService>.Instance,
                epicClient,
                epicStorage,
                notifications,
                new ThrowingDbContextFactory(),
                tracker,
                scopeServices.GetRequiredService<IServiceScopeFactory>(),
                state);

            ServiceScheduleRegistry schedules = new(
                [detection, mapping, epic],
                state,
                notifications,
                ScheduleExecutionTestService.Create());
            ScheduleController scheduleController = new(schedules, ScheduleExecutionTestService.Create());
            EpicGameMappingController epicController = new(
                epic,
                schedules,
                NullLogger<EpicGameMappingController>.Instance);
            DepotsController depotsController = new(
                mapping,
                picsDataService: null!,
                state,
                NullLogger<DepotsController>.Instance,
                conflictChecker: null!,
                operationQueue: null!);

            string limitText = ((int)ScheduledPrefillConfigFactory.MaxIntervalHours).ToString(CultureInfo.InvariantCulture);
            var failures = new List<string>();
            foreach (double intervalHours in new[] { 300_000_000d, 70_000_000d })
            {
                await AssertIntervalRouteRejectsAsync(
                    failures,
                    $"PUT /api/system/schedules/gameDetection ({intervalHours})",
                    () => scheduleController.SetIntervalAsync(
                        detection.ServiceKey,
                        new UpdateScheduleIntervalRequest { IntervalHours = intervalHours }),
                    schedules,
                    state,
                    detection.ServiceKey,
                    intervalHours,
                    limitText);

                await AssertIntervalRouteRejectsAsync(
                    failures,
                    $"PUT /api/system/schedules/depotMapping ({intervalHours})",
                    () => scheduleController.SetIntervalAsync(
                        mapping.ScheduleServiceKey,
                        new UpdateScheduleIntervalRequest { IntervalHours = intervalHours }),
                    schedules,
                    state,
                    mapping.ScheduleServiceKey,
                    intervalHours,
                    limitText);

                await AssertIntervalRouteRejectsAsync(
                    failures,
                    $"PUT /api/epic/game-mappings/schedule/interval ({intervalHours})",
                    () => epicController.UpdateScheduleIntervalAsync(intervalHours),
                    schedules,
                    state,
                    epic.ScheduleServiceKey,
                    intervalHours,
                    limitText);

                await AssertIntervalRouteRejectsAsync(
                    failures,
                    $"PUT /api/depots/rebuild/config/interval ({intervalHours})",
                    () => depotsController.SetCrawlIntervalAsync(intervalHours, schedules),
                    schedules,
                    state,
                    mapping.ScheduleServiceKey,
                    intervalHours,
                    limitText);
            }

            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertServiceStaysAliveAsync(
        List<string> failures,
        string label,
        string loopKind,
        Action<StateService> seed,
        bool expectWaitBeyondTaskDelayLimit)
    {
        string root = Path.Combine(Path.GetTempPath(), "long-schedule-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        ScheduledServiceBase? service = null;
        try
        {
            StateService state = StateTestMethods.CreateStateService(root);
            seed(state);

            if (loopKind == "scheduled")
            {
                service = new ConfigurableScheduledServiceCustomScheduleTests.OtherBaseProbeService(
                    TimeSpan.FromHours(6),
                    state);
            }
            else
            {
                service = new ConfigurableScheduledServiceCustomScheduleTests.CustomScheduleProbeService(
                    TimeSpan.FromHours(6),
                    state);
            }

            await service.StartAsync(CancellationToken.None);
            if (service is ConfigurableScheduledServiceCustomScheduleTests.CustomScheduleProbeService configurable)
            {
                await configurable.FirstRun.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Task execution = service.ExecuteTask!;
            _ = await Task.WhenAny(execution, Task.Delay(SettleWindow));

            if (execution.IsFaulted)
            {
                Exception rootException = execution.Exception!.GetBaseException();
                failures.Add($"{label}: loop faulted with {rootException.GetType().Name}: {rootException.Message}");
                return;
            }

            if (execution.IsCompleted)
            {
                failures.Add($"{label}: loop ended unexpectedly with status {execution.Status}");
                return;
            }

            if (expectWaitBeyondTaskDelayLimit)
            {
                if (service.NextRunUtc is not { } nextRun)
                {
                    failures.Add($"{label}: NextRunUtc was null instead of more than 49.7 days ahead");
                }
                else if (nextRun - DateTime.UtcNow <= MaxSingleTaskDelay)
                {
                    failures.Add($"{label}: NextRunUtc {nextRun:O} was not more than 49.7 days ahead");
                }
            }
        }
        catch (Exception ex)
        {
            failures.Add($"{label}: startup threw {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (service is not null)
            {
                await service.StopAsync(CancellationToken.None);
                service.Dispose();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertIntervalRouteRejectsAsync(
        List<string> failures,
        string label,
        Func<Task<int>> invokeAsync,
        ServiceScheduleRegistry schedules,
        StateService state,
        string serviceKey,
        double requestedInterval,
        string limitText)
    {
        double beforeRunning = schedules.Get(serviceKey)!.IntervalHours;
        DefaultHttpContext context = new();
        var body = new MemoryStream();
        context.Response.Body = body;

        var middleware = new GlobalExceptionMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = await invokeAsync();
            },
            NullLogger<GlobalExceptionMiddleware>.Instance,
            new HostingEnvironment { EnvironmentName = Environments.Production });
        await middleware.InvokeAsync(context);

        if (context.Response.StatusCode != StatusCodes.Status400BadRequest)
        {
            string rawBody = System.Text.Encoding.UTF8.GetString(body.ToArray());
            failures.Add($"{label}: expected 400 naming {limitText}, got {context.Response.StatusCode}: {rawBody}");
        }
        else
        {
            using JsonDocument document = JsonDocument.Parse(body.ToArray());
            string? error = document.RootElement.TryGetProperty("error", out JsonElement errorElement)
                ? errorElement.GetString()
                : null;
            if (error is null || !error.Replace(",", string.Empty, StringComparison.Ordinal).Contains(limitText, StringComparison.Ordinal))
            {
                failures.Add($"{label}: 400 response did not name limit {limitText}: {error}");
            }
        }

        if (state.GetServiceInterval(serviceKey) == requestedInterval)
        {
            failures.Add($"{label}: stored invalid interval {requestedInterval}");
        }

        double afterRunning = schedules.Get(serviceKey)!.IntervalHours;
        if (afterRunning != beforeRunning)
        {
            failures.Add($"{label}: running interval changed from {beforeRunning} to {afterRunning}");
        }
    }

    private static Task AssertIntervalRouteRejectsAsync(
        List<string> failures,
        string label,
        Func<Task<ActionResult>> invokeAsync,
        ServiceScheduleRegistry schedules,
        StateService state,
        string serviceKey,
        double requestedInterval,
        string limitText)
        => AssertIntervalRouteRejectsAsync(
            failures,
            label,
            async () =>
            {
                ActionResult action = await invokeAsync();
                return action is IStatusCodeActionResult statusResult && statusResult.StatusCode.HasValue
                    ? statusResult.StatusCode.Value
                    : StatusCodes.Status200OK;
            },
            schedules,
            state,
            serviceKey,
            requestedInterval,
            limitText);

    private static Task AssertIntervalRouteRejectsAsync<TResponse>(
        List<string> failures,
        string label,
        Func<Task<ActionResult<TResponse>>> invokeAsync,
        ServiceScheduleRegistry schedules,
        StateService state,
        string serviceKey,
        double requestedInterval,
        string limitText)
        => AssertIntervalRouteRejectsAsync(
            failures,
            label,
            async () =>
            {
                ActionResult<TResponse> action = await invokeAsync();
                return action.Result is IStatusCodeActionResult statusResult && statusResult.StatusCode.HasValue
                    ? statusResult.StatusCode.Value
                    : StatusCodes.Status200OK;
            },
            schedules,
            state,
            serviceKey,
            requestedInterval,
            limitText);
}
