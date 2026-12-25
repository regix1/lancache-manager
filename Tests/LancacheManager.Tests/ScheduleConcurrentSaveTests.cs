using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;

namespace LancacheManager.Tests;

[Collection(nameof(GlobalNotificationDisplayModeCollection))]
public sealed class ScheduleConcurrentSaveTests
{
    private static readonly JsonSerializerOptions RestJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly CustomSchedule ScheduleA = new()
    {
        Expression = "0 3 * * *",
        TimeZoneId = "UTC"
    };

    private static readonly CustomSchedule ScheduleB = new()
    {
        Expression = "30 4 * * *",
        TimeZoneId = "UTC"
    };

    [Fact]
    public async Task PrefillRecordRefusesStaleSecondSaveWithoutWritingOrBroadcastingAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];

        ActionResult<ScheduledPrefillConfigDto> first = await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam,
            initial.Id,
            WithName(initial, "One", initial));
        Assert.IsType<OkObjectResult>(first.Result);
        byte[] bytesAfterFirst = File.ReadAllBytes(test.Context.StatePath);
        int broadcastsAfterFirst = test.Broadcast.Calls;
        Assert.Equal(1, broadcastsAfterFirst);

        ActionResult<ScheduledPrefillConfigDto> second = await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam,
            initial.Id,
            WithName(initial, "Two", initial));
        ScheduledPrefillSchedule current = Editor.CurrentOf<ScheduledPrefillSchedule>(second.Result);
        Assert.Equal("One", current.Name);
        Assert.Equal(bytesAfterFirst, File.ReadAllBytes(test.Context.StatePath));
        Assert.Equal(broadcastsAfterFirst, test.Broadcast.Calls);
    }

    [Fact]
    public async Task PrefillTimingRefusesStaleSaveAndKeepsNewerIntervalAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];

        ActionResult<ScheduledPrefillConfigDto> first = await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest
            {
                IntervalHours = 6,
                CustomSchedule = null
            });
        Assert.IsType<OkObjectResult>(first.Result);

        ActionResult<ScheduledPrefillConfigDto> second = await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest
            {
                IntervalHours = initial.IntervalHours,
                CustomSchedule = ScheduleA,
                Expected = new StoredTiming
                {
                    IntervalHours = initial.IntervalHours,
                    CustomSchedule = null
                }
            });
        StoredTiming current = Editor.CurrentOf<StoredTiming>(second.Result);
        Assert.Equal(6, current.IntervalHours);
        Assert.Null(current.CustomSchedule);

        ScheduledPrefillSchedule stored = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];
        Assert.Equal(6, stored.IntervalHours);
        Assert.Null(stored.CustomSchedule);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceCustomScheduleRefusesStaleSecondSaveOnBothBasesAsync(bool useConfigurableBase)
    {
        using var scene = new ServiceScene(useConfigurableBase);
        StoredTiming expected = new() { IntervalHours = scene.DefaultIntervalHours, CustomSchedule = null };

        ActionResult first = await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleA,
                Expected = expected
            });
        Assert.IsType<NoContentResult>(first);
        Assert.Single(scene.Broadcasts.Sent(SignalREvents.SchedulesUpdated));

        ActionResult second = await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleB,
                Expected = expected
            });
        StoredTiming current = Editor.CurrentOf<StoredTiming>(second);
        Assert.Equal(scene.DefaultIntervalHours, current.IntervalHours);
        Assert.Equal(ScheduleA.Expression, current.CustomSchedule?.Expression);
        Assert.Equal(ScheduleA.Expression, scene.RunningCustomSchedule?.Expression);
        Assert.Equal(ScheduleA.Expression, scene.StoredState.GetServiceCustomSchedule(scene.ServiceKey)?.Expression);
        Assert.Single(scene.Broadcasts.Sent(SignalREvents.SchedulesUpdated));
    }

    [Fact]
    public async Task ConcurrentPrefillRecordSavesLandOneAndRefuseTheOtherAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];
        using HeldStateWrite held = new();
        test.State.BeforeWrite = held.Hold;

        Task<ActionResult<ScheduledPrefillConfigDto>> one = Task.Run(() =>
            test.Controller.SetScheduleAsync(PrefillPlatform.Steam, initial.Id, WithName(initial, "One", initial)));
        held.WaitUntilHeld();
        Task<ActionResult<ScheduledPrefillConfigDto>> two = Task.Run(() =>
            test.Controller.SetScheduleAsync(PrefillPlatform.Steam, initial.Id, WithName(initial, "Two", initial)));
        await held.ReleaseAfterAsync(two);

        ActionResult<ScheduledPrefillConfigDto>[] answers = await Task.WhenAll(one, two);
        Assert.Single(answers, answer => answer.Result is OkObjectResult);
        Assert.Single(answers, answer => answer.Result is ConflictObjectResult);
    }

    [Fact]
    public async Task ConcurrentPrefillTimingSavesLandOneAndRefuseTheOtherAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];
        StoredTiming expected = new() { IntervalHours = initial.IntervalHours, CustomSchedule = initial.CustomSchedule };
        using HeldStateWrite held = new();
        test.State.BeforeWrite = held.Hold;

        Task<ActionResult<ScheduledPrefillConfigDto>> one = Task.Run(() =>
            test.Controller.SetTimingAsync(PrefillPlatform.Steam, initial.Id,
                new ScheduledPrefillTimingRequest { IntervalHours = 6, CustomSchedule = ScheduleA, Expected = expected }));
        held.WaitUntilHeld();
        Task<ActionResult<ScheduledPrefillConfigDto>> two = Task.Run(() =>
            test.Controller.SetTimingAsync(PrefillPlatform.Steam, initial.Id,
                new ScheduledPrefillTimingRequest { IntervalHours = 12, CustomSchedule = ScheduleB, Expected = expected }));
        await held.ReleaseAfterAsync(two);

        ActionResult<ScheduledPrefillConfigDto>[] answers = await Task.WhenAll(one, two);
        Assert.Single(answers, answer => answer.Result is OkObjectResult);
        Assert.Single(answers, answer => answer.Result is ConflictObjectResult);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentServiceCustomScheduleSavesLandOneAndRefuseTheOtherAsync(bool useConfigurableBase)
    {
        using HeldStateWrite held = new();
        using var scene = new ServiceScene(useConfigurableBase, (methodName) =>
        {
            if (methodName == nameof(IStateService.SetServiceCustomSchedule))
            {
                held.Hold();
            }
        });
        StoredTiming expected = new() { IntervalHours = scene.DefaultIntervalHours, CustomSchedule = null };

        Task<ActionResult> one = Task.Run(() => scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = ScheduleA, Expected = expected }));
        held.WaitUntilHeld();
        Task<ActionResult> two = Task.Run(() => scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = ScheduleB, Expected = expected }));
        await held.ReleaseAfterAsync(two);

        ActionResult[] answers = await Task.WhenAll(one, two);
        Assert.Single(answers, answer => answer is NoContentResult);
        Assert.Single(answers, answer => answer is ConflictObjectResult);
    }

    [Fact]
    public async Task SequentialSavesUsingReturnedValuesLandOnEveryRouteAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];

        ActionResult<ScheduledPrefillConfigDto> recordFirst = await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam, initial.Id, WithName(initial, "First", initial));
        ScheduledPrefillConfigDto recordFirstConfig =
            Assert.IsType<ScheduledPrefillConfigDto>(Assert.IsType<OkObjectResult>(recordFirst.Result).Value);
        ScheduledPrefillSchedule recordAfterFirst = recordFirstConfig.Steam.Schedules[0];

        ActionResult<ScheduledPrefillConfigDto> recordSecond = await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam, initial.Id, WithName(recordAfterFirst, "Second", recordAfterFirst));
        Assert.IsType<OkObjectResult>(recordSecond.Result);

        ActionResult<ScheduledPrefillConfigDto> timingFirst = await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest
            {
                IntervalHours = 8,
                CustomSchedule = ScheduleA,
                Expected = new StoredTiming
                {
                    IntervalHours = recordAfterFirst.IntervalHours,
                    CustomSchedule = recordAfterFirst.CustomSchedule
                }
            });
        Assert.IsType<OkObjectResult>(timingFirst.Result);

        ActionResult<ScheduledPrefillConfigDto> timingSecond = await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest
            {
                IntervalHours = 12,
                CustomSchedule = null,
                Expected = new StoredTiming { IntervalHours = 8, CustomSchedule = ScheduleA }
            });
        Assert.IsType<OkObjectResult>(timingSecond.Result);

        using var scene = new ServiceScene(useConfigurableBase: true);
        ServiceScheduleInfo opened = Assert.IsType<ServiceScheduleInfo>(scene.Schedules.Get(scene.ServiceKey));
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleA,
                Expected = new StoredTiming
                {
                    IntervalHours = opened.IntervalHours,
                    CustomSchedule = opened.CustomSchedule
                }
            }));

        ServiceScheduleInfo afterFirst = Assert.IsType<ServiceScheduleInfo>(scene.Schedules.Get(scene.ServiceKey));
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleB,
                Expected = new StoredTiming
                {
                    IntervalHours = afterFirst.IntervalHours,
                    CustomSchedule = afterFirst.CustomSchedule
                }
            }));
    }

    [Fact]
    public async Task RestJsonWithoutNullFieldsMatchesStoredVersionAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];
        CustomSchedule noWindow = new() { Expression = "0 3 * * *", TimeZoneId = "UTC" };

        ActionResult<ScheduledPrefillConfigDto> recordSaved = await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new SetScheduledPrefillScheduleRequest
            {
                Id = initial.Id,
                Name = "NoWindow",
                Enabled = initial.Enabled,
                IntervalHours = initial.IntervalHours,
                CustomSchedule = noWindow,
                Preset = ScheduledPrefillPreset.All,
                TopCount = null,
                SelectedAppIds = initial.SelectedAppIds,
                OperatingSystems = initial.OperatingSystems,
                Force = initial.Force,
                MaxConcurrency = initial.MaxConcurrency,
                NotificationMode = initial.NotificationMode,
                NotificationDisplayMode = initial.NotificationDisplayMode
            });
        ScheduledPrefillConfigDto afterRecord =
            Assert.IsType<ScheduledPrefillConfigDto>(Assert.IsType<OkObjectResult>(recordSaved.Result).Value);
        string recordJson = JsonSerializer.Serialize(afterRecord.Steam.Schedules[0], RestJsonOptions);
        ScheduledPrefillSchedule? decodedRecord =
            JsonSerializer.Deserialize<ScheduledPrefillSchedule>(recordJson, RestJsonOptions);
        Assert.NotNull(decodedRecord);
        Assert.Null(decodedRecord.TopCount);

        ActionResult<ScheduledPrefillConfigDto> recordSecond = await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam,
            initial.Id,
            WithName(decodedRecord, "UpdatedAgain", decodedRecord));
        Assert.IsType<OkObjectResult>(recordSecond.Result);

        ActionResult<ScheduledPrefillConfigDto> timingCleared = await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest { IntervalHours = 4, CustomSchedule = null });
        Assert.IsType<OkObjectResult>(timingCleared.Result);
        string timingJson = JsonSerializer.Serialize(
            new StoredTiming { IntervalHours = 4, CustomSchedule = null }, RestJsonOptions);
        Assert.DoesNotContain("customSchedule", timingJson, StringComparison.OrdinalIgnoreCase);
        StoredTiming? decodedTiming = JsonSerializer.Deserialize<StoredTiming>(timingJson, RestJsonOptions);
        Assert.NotNull(decodedTiming);
        Assert.Null(decodedTiming.CustomSchedule);

        ActionResult<ScheduledPrefillConfigDto> timingSecond = await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest
            {
                IntervalHours = 8,
                CustomSchedule = noWindow,
                Expected = decodedTiming
            });
        Assert.IsType<OkObjectResult>(timingSecond.Result);

        using var scene = new ServiceScene(useConfigurableBase: true);
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = noWindow }));
        ServiceScheduleInfo current = Assert.IsType<ServiceScheduleInfo>(scene.Schedules.Get(scene.ServiceKey));
        string serviceJson = JsonSerializer.Serialize(
            new StoredTiming { IntervalHours = current.IntervalHours, CustomSchedule = current.CustomSchedule },
            RestJsonOptions);
        StoredTiming? decodedService = JsonSerializer.Deserialize<StoredTiming>(serviceJson, RestJsonOptions);
        Assert.NotNull(decodedService);

        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleB,
                Expected = decodedService
            }));
    }

    [Fact]
    public async Task SaveWithoutExpectedLandsAfterConcurrentChangeAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];

        Assert.IsType<OkObjectResult>((await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam, initial.Id, WithName(initial, "First", expected: null))).Result);
        Assert.IsType<OkObjectResult>((await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam, initial.Id, WithName(initial, "Second", expected: null))).Result);

        Assert.IsType<OkObjectResult>((await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest { IntervalHours = 6, CustomSchedule = ScheduleA })).Result);
        Assert.IsType<OkObjectResult>((await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest { IntervalHours = 12, CustomSchedule = ScheduleB })).Result);

        using var scene = new ServiceScene(useConfigurableBase: false);
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = ScheduleA }));
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = ScheduleB }));
    }

    [Fact]
    public async Task ExpectedFieldIsNeverWrittenToStateFileAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule initial = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];

        Assert.IsType<OkObjectResult>((await test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam, initial.Id, WithName(initial, "Renamed", initial))).Result);
        Assert.DoesNotContain("expected", await File.ReadAllTextAsync(test.Context.StatePath),
            StringComparison.OrdinalIgnoreCase);

        ScheduledPrefillSchedule afterRecord = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];
        Assert.IsType<OkObjectResult>((await test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            initial.Id,
            new ScheduledPrefillTimingRequest
            {
                IntervalHours = 6,
                CustomSchedule = ScheduleA,
                Expected = new StoredTiming
                {
                    IntervalHours = afterRecord.IntervalHours,
                    CustomSchedule = afterRecord.CustomSchedule
                }
            })).Result);
        Assert.DoesNotContain("expected", await File.ReadAllTextAsync(test.Context.StatePath),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SavingDeletedPrefillRecordWithExpectedThrowsNotFoundAsync()
    {
        using var test = new ScheduledPrefillConfigControllerTests.Harness();
        ScheduledPrefillSchedule first = test.State.GetScheduledPrefillConfig().Steam.Schedules[0];
        SetScheduledPrefillScheduleRequest second =
            ScheduledPrefillConfigControllerTests.Schedule(Guid.NewGuid(), "Second");
        await test.Controller.CreateScheduleAsync(PrefillPlatform.Steam, second);
        await test.Controller.DeleteScheduleAsync(PrefillPlatform.Steam, second.Id);

        await Assert.ThrowsAsync<NotFoundException>(() => test.Controller.SetScheduleAsync(
            PrefillPlatform.Steam, second.Id, WithName(second, "Revived", second)));
        await Assert.ThrowsAsync<NotFoundException>(() => test.Controller.SetTimingAsync(
            PrefillPlatform.Steam,
            second.Id,
            new ScheduledPrefillTimingRequest
            {
                IntervalHours = 4,
                CustomSchedule = null,
                Expected = new StoredTiming { IntervalHours = second.IntervalHours, CustomSchedule = null }
            }));
        Assert.Single(test.State.GetScheduledPrefillConfig().Steam.Schedules);
        Assert.Equal(first.Id, test.State.GetScheduledPrefillConfig().Steam.Schedules[0].Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceOnDefaultIntervalWithoutStoredIntervalAcceptsExpectedDefaultAsync(bool useConfigurableBase)
    {
        using var scene = new ServiceScene(useConfigurableBase);
        Assert.Null(scene.StoredState.GetServiceInterval(scene.ServiceKey));

        ActionResult result = await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleA,
                Expected = new StoredTiming { IntervalHours = scene.DefaultIntervalHours, CustomSchedule = null }
            });
        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task ClearingServiceCustomScheduleWithOldExpectedReturnsConflictAsync()
    {
        using var scene = new ServiceScene(useConfigurableBase: true);
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = ScheduleA }));
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = ScheduleB }));

        ActionResult result = await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = null,
                Expected = new StoredTiming { IntervalHours = scene.DefaultIntervalHours, CustomSchedule = ScheduleA }
            });
        StoredTiming current = Editor.CurrentOf<StoredTiming>(result);
        Assert.Equal(ScheduleB.Expression, current.CustomSchedule?.Expression);
        Assert.Equal(ScheduleB.Expression, scene.RunningCustomSchedule?.Expression);
    }

    [Fact]
    public async Task CustomScheduleWaitsForHeldSetIntervalAndRefusesStaleTimingAsync()
    {
        using HeldStateWrite held = new();
        using var scene = new ServiceScene(useConfigurableBase: true, (methodName) =>
        {
            if (methodName == nameof(IStateService.SetServiceInterval))
            {
                held.Hold();
            }
        });

        Task setInterval = Task.Run(() => scene.Schedules.SetInterval(scene.ServiceKey, 3));
        held.WaitUntilHeld();
        Task<ActionResult> saveCustom = Task.Run(() => scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleA,
                Expected = new StoredTiming { IntervalHours = scene.DefaultIntervalHours, CustomSchedule = null }
            }));
        await held.ReleaseAfterAsync(saveCustom);

        await setInterval;
        StoredTiming current = Editor.CurrentOf<StoredTiming>(await saveCustom);
        Assert.Equal(3, current.IntervalHours);
        Assert.Null(current.CustomSchedule);
    }

    [Fact]
    public async Task CustomScheduleWaitsForHeldResetToDefaultsAndRefusesStaleTimingAsync()
    {
        using HeldStateWrite held = new();
        using var scene = new ServiceScene(useConfigurableBase: true, (methodName) =>
        {
            if (methodName == nameof(IStateService.ClearServiceCustomSchedule))
            {
                held.Hold();
            }
        });
        Assert.IsType<NoContentResult>(await scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest { CustomSchedule = ScheduleA }));

        Task reset = Task.Run(() => scene.Schedules.ResetToDefaults());
        held.WaitUntilHeld();
        Task<ActionResult> saveCustom = Task.Run(() => scene.Controller.SetCustomScheduleAsync(
            scene.ServiceKey,
            new UpdateScheduleCustomScheduleRequest
            {
                CustomSchedule = ScheduleB,
                Expected = new StoredTiming { IntervalHours = scene.DefaultIntervalHours, CustomSchedule = ScheduleA }
            }));
        await held.ReleaseAfterAsync(saveCustom);

        await reset;
        StoredTiming current = Editor.CurrentOf<StoredTiming>(await saveCustom);
        Assert.Equal(scene.DefaultIntervalHours, current.IntervalHours);
        Assert.Null(current.CustomSchedule);
    }

    [Fact]
    public void APrefillScheduleSavedDuringResetToDefaultsStaysAndItsNotificationModeIsReset()
    {
        Action? saveOfAnotherPerson = null;
        using var scene = new ServiceScene(useConfigurableBase: true, (methodName) =>
        {
            // The last moment before the reset writes the prefill schedules.
            if (methodName is nameof(IStateService.SetScheduledPrefillConfig) or nameof(IStateService.UpdateScheduledPrefillConfig))
            {
                saveOfAnotherPerson!();
            }
        });
        bool saved = false;
        saveOfAnotherPerson = () => scene.StoredState.UpdateScheduledPrefillConfig(config =>
        {
            saved = true;
            ScheduledPrefillSchedule before = config.Steam.Schedules[0];
            config.Steam.Schedules[0] = new ScheduledPrefillSchedule
            {
                Id = before.Id,
                Name = "Weekend",
                IntervalHours = 5,
                Preset = before.Preset,
                OperatingSystems = before.OperatingSystems,
                NotificationMode = NotificationMode.Silent
            };
            return config;
        });

        scene.Schedules.ResetToDefaults();

        Assert.True(saved, "the reset wrote no prefill schedules, so this case proves nothing");
        ScheduledPrefillSchedule stored = scene.StoredState.GetScheduledPrefillConfig().Steam.Schedules[0];
        Assert.Equal("Weekend", stored.Name);
        Assert.Equal(5, stored.IntervalHours);
        Assert.Equal(NotificationMode.All, stored.NotificationMode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoRunOnStartupSavesThatOverlapLeaveTheStoredAndTheUsedValueEqualAsync(bool useConfigurableBase)
    {
        using HeldStateWrite held = new();
        using var scene = new ServiceScene(useConfigurableBase, afterStateCall: (methodName) =>
        {
            if (methodName == nameof(IStateService.SetServiceRunOnStartup))
            {
                held.Hold();
            }
        });

        Task first = Task.Run(() => scene.Schedules.SetRunOnStartup(scene.ServiceKey, true));
        held.WaitUntilHeld();
        Task second = Task.Run(() => scene.Schedules.SetRunOnStartup(scene.ServiceKey, false));
        await held.ReleaseAfterAsync(second);
        await Task.WhenAll(first, second);

        Assert.False(scene.StoredState.GetServiceRunOnStartup(scene.ServiceKey));
        Assert.False(scene.Schedules.Get(scene.ServiceKey)!.RunOnStartup);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoNotificationModeSavesThatOverlapLeaveTheStoredAndTheUsedValueEqualAsync(bool useConfigurableBase)
    {
        using HeldStateWrite held = new();
        using var scene = new ServiceScene(useConfigurableBase, afterStateCall: (methodName) =>
        {
            if (methodName == nameof(IStateService.SetServiceNotificationMode))
            {
                held.Hold();
            }
        });

        Task first = Task.Run(() => scene.Schedules.SetNotificationMode(scene.ServiceKey, NotificationMode.Silent));
        held.WaitUntilHeld();
        Task second = Task.Run(() => scene.Schedules.SetNotificationMode(scene.ServiceKey, NotificationMode.Manual));
        await held.ReleaseAfterAsync(second);
        await Task.WhenAll(first, second);

        Assert.Equal(NotificationMode.Manual, scene.StoredState.GetServiceNotificationMode(scene.ServiceKey));
        Assert.Equal(NotificationMode.Manual, scene.Schedules.Get(scene.ServiceKey)!.NotificationMode);
    }

    private static SetScheduledPrefillScheduleRequest WithName(
        ScheduledPrefillSchedule source,
        string name,
        ScheduledPrefillSchedule? expected)
        => new()
        {
            Id = source.Id,
            Name = name,
            Enabled = source.Enabled,
            IntervalHours = source.IntervalHours,
            CustomSchedule = source.CustomSchedule,
            Preset = source.Preset,
            TopCount = source.TopCount,
            SelectedAppIds = source.SelectedAppIds,
            OperatingSystems = source.OperatingSystems,
            Force = source.Force,
            MaxConcurrency = source.MaxConcurrency,
            NotificationMode = source.NotificationMode,
            NotificationDisplayMode = source.NotificationDisplayMode,
            Expected = expected
        };

    private sealed class ServiceScene : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "schedule-concurrent-save-" + Guid.NewGuid().ToString("N"));
        private readonly ScheduledServiceBase _service;

        public ServiceScene(
            bool useConfigurableBase,
            Action<string>? beforeStateCall = null,
            Action<string>? afterStateCall = null)
        {
            Directory.CreateDirectory(_root);
            StoredState = StateTestMethods.CreateStateService(_root);
            IStateService state = beforeStateCall is null && afterStateCall is null
                ? StoredState
                : CacheScanGateHarness.CreateProxy<IStateService>((method, args) =>
                {
                    beforeStateCall?.Invoke(method.Name);
                    object? answer = method.Invoke(StoredState, args);
                    afterStateCall?.Invoke(method.Name);
                    return answer;
                });

            DefaultIntervalHours = 6;
            TimeSpan interval = TimeSpan.FromHours(DefaultIntervalHours);
            ServiceKey = useConfigurableBase ? "concurrentSaveProbe" : "gameDetection";
            _service = useConfigurableBase
                ? new IdleConfigurableService(ServiceKey, interval)
                : new IdleScheduledService(ServiceKey, interval);

            Broadcasts = (RecordingNotificationProxy)(object)DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            Schedules = new ServiceScheduleRegistry(
                new IHostedService[] { _service },
                state,
                (ISignalRNotificationService)(object)Broadcasts,
                ScheduleExecutionTestService.Create());
            ScheduleExecutionTestService.DetachRunEvents(Schedules);
            Controller = new ScheduleController(Schedules, ScheduleExecutionTestService.Create());
        }

        public StateService StoredState { get; }
        public ServiceScheduleRegistry Schedules { get; }
        public ScheduleController Controller { get; }
        public RecordingNotificationProxy Broadcasts { get; }
        public string ServiceKey { get; }
        public double DefaultIntervalHours { get; }
        public CustomSchedule? RunningCustomSchedule => _service.ConfiguredCustomSchedule;

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }
}
