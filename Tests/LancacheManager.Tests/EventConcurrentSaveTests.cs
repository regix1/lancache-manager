using System.Data.Common;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Concurrent saves, timestamp resolution, save/delete serialization, and stalled-push behavior for events.
/// </summary>
public sealed class EventConcurrentSaveTests
{
    private const long StartUnix = 1_767_225_600;
    private const long EndUnix = 1_767_240_000;
    private static readonly DateTime StampBothEditorsRead = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public async Task TwoSavesFromTheSameStampLandOnlyOnceAsync(int starter, bool starterWritesFirst)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long eventId = await SeedEventAsync(database, "LAN", StampBothEditorsRead, updatedAtUtc: null);

        await using AppDbContext firstContext = new(database.Options);
        await using AppDbContext secondContext = new(database.Options);
        EventEditor[] editors = [new EventEditor(firstContext, "Workshop"), new EventEditor(secondContext, "Studio")];

        (EventEditor Editor, IActionResult Answer)[] answers = await Editor.SaveBothAsync(
            editors[starter],
            editors[1 - starter],
            starterWritesFirst,
            editor => editor.Controller.UpdateAsync(eventId, new UpdateEventRequest
            {
                Name = editor.Name,
                StartTime = StartUnix,
                EndTime = EndUnix,
                ExpectedUpdatedAtUtc = StampBothEditorsRead
            }));

        List<(EventEditor Editor, IActionResult Answer)> accepted = answers.Where(a => a.Answer is OkObjectResult).ToList();
        List<(EventEditor Editor, IActionResult Answer)> refused = answers
            .Where(a => a.Answer is ConflictObjectResult { Value: ChangedElsewhereResponse<Event> })
            .ToList();

        Assert.True(
            accepted.Count == 1 && refused.Count == 1,
            $"Two event saves from the same stamp answered {Editor.Describe(answers[0].Answer)} and {Editor.Describe(answers[1].Answer)}; "
            + "expected one 200 and one 409.");

        EventEditor winner = accepted[0].Editor;
        Event current = Editor.CurrentOf<Event>(refused[0].Answer);
        Assert.Equal(winner.Name, current.Name);

        await using AppDbContext assert = new(database.Options);
        Assert.Equal(winner.Name, (await assert.Events.SingleAsync(e => e.Id == eventId)).Name);
    }

    [Fact]
    public async Task TwoSavesAfterCreateMatchStoredMicrosecondStampAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();

        await using AppDbContext createContext = new(database.Options);
        EventsService createService = new(
            createContext,
            NullLogger<EventsService>.Instance,
            DispatchProxy.Create<IStateService, NullReturningProxy>());
        Event created = await createService.CreateAsync(new Event
        {
            Name = "LAN",
            StartTimeUtc = StampBothEditorsRead,
            EndTimeUtc = StampBothEditorsRead.AddHours(4),
            ColorIndex = 1
        });

        Assert.Equal(0L, created.CreatedAtUtc.Ticks % TimeSpan.TicksPerMicrosecond);

        await using AppDbContext firstSaveContext = new(database.Options);
        IActionResult firstAnswer = await Controller(firstSaveContext, notifier).UpdateAsync(created.Id, new UpdateEventRequest
        {
            Name = "LAN 2",
            StartTime = StartUnix,
            EndTime = EndUnix,
            ColorIndex = 2,
            ExpectedUpdatedAtUtc = created.CreatedAtUtc
        });
        Event updated = Assert.IsType<Event>(Assert.IsType<OkObjectResult>(firstAnswer).Value);
        Assert.NotNull(updated.UpdatedAtUtc);
        Assert.Equal(0L, updated.UpdatedAtUtc.Value.Ticks % TimeSpan.TicksPerMicrosecond);

        await using AppDbContext secondSaveContext = new(database.Options);
        IActionResult secondAnswer = await Controller(secondSaveContext, notifier).UpdateAsync(created.Id, new UpdateEventRequest
        {
            Name = "LAN 3",
            StartTime = StartUnix,
            EndTime = EndUnix,
            ColorIndex = 3,
            ExpectedUpdatedAtUtc = updated.UpdatedAtUtc
        });
        Assert.IsType<OkObjectResult>(secondAnswer);
    }

    [Fact]
    public async Task SaveWithoutExpectedStampOverwritesMovedEventAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long eventId = await SeedEventAsync(
            database,
            "LAN",
            StampBothEditorsRead,
            StampBothEditorsRead.AddMinutes(5));

        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        await using AppDbContext context = new(database.Options);
        IActionResult answer = await Controller(context, notifier).UpdateAsync(eventId, new UpdateEventRequest
        {
            Name = "External write",
            StartTime = StartUnix,
            EndTime = EndUnix,
            ColorIndex = 2
        });

        Assert.IsType<OkObjectResult>(answer);
        await using AppDbContext assert = new(database.Options);
        Assert.Equal("External write", (await assert.Events.SingleAsync(e => e.Id == eventId)).Name);
    }

    [Fact]
    public async Task SaveHeldAtUpdateCompletesBeforeDeleteRemovesEventAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long eventId = await SeedEventAsync(database, "LAN", StampBothEditorsRead, updatedAtUtc: null);

        TaskCompletionSource atUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task HoldUpdate(DbCommand command, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("UPDATE \"Events\"", StringComparison.Ordinal))
            {
                atUpdate.TrySetResult();
                return releaseUpdate.Task;
            }

            return Task.CompletedTask;
        }

        DbContextOptions<AppDbContext> saveOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new CleanupCommandGate { ReaderStarting = HoldUpdate, NonQueryStarting = HoldUpdate })
            .Options;
        await using AppDbContext saveContext = new(saveOptions);
        await using AppDbContext deleteContext = new(database.Options);
        EventEditor saveEditor = new(saveContext, "Workshop");
        EventEditor deleteEditor = new(deleteContext, "Delete");
        saveEditor.MayWrite.TrySetResult();
        deleteEditor.MayWrite.TrySetResult();

        Task<IActionResult> saveTask = saveEditor.Controller.UpdateAsync(eventId, new UpdateEventRequest
        {
            Name = "Workshop",
            StartTime = StartUnix,
            EndTime = EndUnix,
            ColorIndex = 2,
            ExpectedUpdatedAtUtc = StampBothEditorsRead
        });
        Task<IActionResult>? deleteTask = null;
        try
        {
            await Task.WhenAny(atUpdate.Task, saveTask, Task.Delay(Bound));
            Assert.True(atUpdate.Task.IsCompleted, "The save never reached its UPDATE \"Events\" command.");

            deleteTask = deleteEditor.Controller.DeleteAsync(eventId);
            bool deleteRead = deleteEditor.Read.Task.IsCompleted;
            IActionResult deleteAnswer;
            IActionResult saveAnswer;
            if (deleteRead)
            {
                deleteAnswer = await deleteTask.WaitAsync(Bound);
                releaseUpdate.TrySetResult();
                saveAnswer = await saveTask.WaitAsync(Bound);
            }
            else
            {
                releaseUpdate.TrySetResult();
                saveAnswer = await saveTask.WaitAsync(Bound);
                deleteAnswer = await deleteTask.WaitAsync(Bound);
            }

            Assert.IsType<OkObjectResult>(saveAnswer);
            Assert.IsType<NoContentResult>(deleteAnswer);
            await using AppDbContext assert = new(database.Options);
            Assert.False(await assert.Events.AnyAsync(e => e.Id == eventId));
        }
        finally
        {
            releaseUpdate.TrySetResult();
            await Record.ExceptionAsync(() => saveTask.WaitAsync(Bound));
            if (deleteTask is not null)
            {
                await Record.ExceptionAsync(() => deleteTask.WaitAsync(Bound));
            }
        }
    }

    [Fact]
    public async Task DeleteHeldAtDeleteRunsBeforeSaveSeesNotFoundAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long eventId = await SeedEventAsync(database, "LAN", StampBothEditorsRead, updatedAtUtc: null);

        TaskCompletionSource atDelete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDelete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task HoldDelete(DbCommand command, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("DELETE FROM \"Events\"", StringComparison.Ordinal))
            {
                atDelete.TrySetResult();
                return releaseDelete.Task;
            }

            return Task.CompletedTask;
        }

        DbContextOptions<AppDbContext> deleteOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new CleanupCommandGate { ReaderStarting = HoldDelete, NonQueryStarting = HoldDelete })
            .Options;
        await using AppDbContext deleteContext = new(deleteOptions);
        await using AppDbContext saveContext = new(database.Options);
        EventEditor deleteEditor = new(deleteContext, "Delete");
        EventEditor saveEditor = new(saveContext, "Workshop");
        deleteEditor.MayWrite.TrySetResult();
        saveEditor.MayWrite.TrySetResult();

        Task<IActionResult> deleteTask = deleteEditor.Controller.DeleteAsync(eventId);
        Task<IActionResult>? saveTask = null;
        try
        {
            await Task.WhenAny(atDelete.Task, deleteTask, Task.Delay(Bound));
            Assert.True(atDelete.Task.IsCompleted, "The delete never reached its DELETE FROM \"Events\" command.");

            saveTask = saveEditor.Controller.UpdateAsync(eventId, new UpdateEventRequest
            {
                Name = "Workshop",
                StartTime = StartUnix,
                EndTime = EndUnix,
                ColorIndex = 2,
                ExpectedUpdatedAtUtc = StampBothEditorsRead
            });
            bool saveRead = saveEditor.Read.Task.IsCompleted;
            Exception? saveError;
            IActionResult deleteAnswer;
            if (saveRead)
            {
                saveError = await Record.ExceptionAsync(() => saveTask.WaitAsync(Bound));
                releaseDelete.TrySetResult();
                deleteAnswer = await deleteTask.WaitAsync(Bound);
            }
            else
            {
                releaseDelete.TrySetResult();
                deleteAnswer = await deleteTask.WaitAsync(Bound);
                saveError = await Record.ExceptionAsync(() => saveTask.WaitAsync(Bound));
            }

            Assert.IsType<NoContentResult>(deleteAnswer);
            Assert.IsType<NotFoundException>(saveError);
        }
        finally
        {
            releaseDelete.TrySetResult();
            await Record.ExceptionAsync(() => deleteTask.WaitAsync(Bound));
            if (saveTask is not null)
            {
                await Record.ExceptionAsync(() => saveTask.WaitAsync(Bound));
            }
        }
    }

    [Fact]
    public async Task WritesAreAnsweredWhileEveryPushIsHeldAndPushesKeepWriteOrderAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long eventAId = await SeedEventAsync(database, "Alpha", StampBothEditorsRead, updatedAtUtc: null);
        long eventBId = await SeedEventAsync(database, "Beta", StampBothEditorsRead, updatedAtUtc: null);

        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
        HeldNotifications held = (HeldNotifications)(object)notifier;
        held.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
        held.HoldsEverySend = true;

        await using AppDbContext contextA = new(database.Options);
        await using AppDbContext contextB = new(database.Options);
        await using AppDbContext contextC = new(database.Options);
        await using AppDbContext contextDeleteB = new(database.Options);

        EventsController createController = Controller(contextC, notifier);
        createController.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        Task<IActionResult> saveA = Controller(contextA, notifier).UpdateAsync(eventAId, new UpdateEventRequest
        {
            Name = "Alpha 2",
            StartTime = StartUnix,
            EndTime = EndUnix,
            ColorIndex = 1
        });
        await Record.ExceptionAsync(() => held.FirstEntered.Task.WaitAsync(Bound));
        Assert.True(held.FirstEntered.Task.IsCompleted, "The first save sent no push, so nothing was held.");

        Task<IActionResult> saveB = Controller(contextB, notifier).UpdateAsync(eventBId, new UpdateEventRequest
        {
            Name = "Beta 2",
            StartTime = StartUnix,
            EndTime = EndUnix,
            ColorIndex = 2
        });
        await Task.WhenAny(saveB, Task.Delay(StallWindow));
        bool saveBAnswered = saveB.IsCompletedSuccessfully;

        Task<IActionResult> createC = createController.CreateAsync(new CreateEventRequest
        {
            Name = "Gamma",
            StartTime = StartUnix,
            EndTime = EndUnix,
            ColorIndex = 3
        });
        await Task.WhenAny(createC, Task.Delay(StallWindow));
        bool createCAnswered = createC.IsCompletedSuccessfully;

        Task<IActionResult> deleteB = Controller(contextDeleteB, notifier).DeleteAsync(eventBId);
        await Task.WhenAny(deleteB, Task.Delay(StallWindow));
        bool deleteBAnswered = deleteB.IsCompletedSuccessfully;

        long? storedGammaId;
        bool alphaUpdatedWhileHeld;
        bool betaDeletedWhileHeld;
        await using (AppDbContext check = new(database.Options))
        {
            Event? beta = await check.Events.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eventBId);
            Event? alpha = await check.Events.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eventAId);
            Event? gamma = await check.Events.AsNoTracking().SingleOrDefaultAsync(e => e.Name == "Gamma");
            alphaUpdatedWhileHeld = alpha?.Name == "Alpha 2";
            betaDeletedWhileHeld = beta is null;
            storedGammaId = gamma?.Id;
        }

        held.ReleaseHeld();
        await Task.WhenAll(saveA, saveB, createC, deleteB).WaitAsync(Bound);

        long eventCId = storedGammaId ?? Assert.IsType<Event>(Assert.IsType<CreatedResult>(await createC).Value).Id;
        string[] expected =
        [
            $"{SignalREvents.EventUpdated}:{eventAId}",
            $"{SignalREvents.EventUpdated}:{eventBId}",
            $"{SignalREvents.EventCreated}:{eventCId}",
            $"{SignalREvents.EventDeleted}:{eventBId}"
        ];
        bool allDelivered = DefaultGuestPreferencesTests.WaitForPushes(() => held.Delivered.Count >= expected.Length);

        Assert.True(
            saveBAnswered && createCAnswered && deleteBAnswered && alphaUpdatedWhileHeld && betaDeletedWhileHeld && storedGammaId is not null,
            $"While pushes were held: saveB={saveBAnswered}, createC={createCAnswered}, deleteB={deleteBAnswered}, "
            + $"alphaStored={alphaUpdatedWhileHeld}, gammaStored={storedGammaId is not null}, betaDeleted={betaDeletedWhileHeld}.");

        string[] actual = held.Delivered.Select(EventKey).Where(key => key is not null).Select(key => key!).ToArray();
        Assert.True(allDelivered, $"Expected {expected.Length} pushes, received [{string.Join(", ", actual)}].");
        Assert.Equal(expected, actual);
    }

    internal static EventsController Controller(AppDbContext context, ISignalRNotificationService notifier)
        => new(
            new EventsService(
                context,
                NullLogger<EventsService>.Instance,
                DispatchProxy.Create<IStateService, NullReturningProxy>()),
            notifier,
            NullLogger<EventsController>.Instance);

    private static async Task<long> SeedEventAsync(
        TestDatabase database,
        string name,
        DateTime createdAtUtc,
        DateTime? updatedAtUtc)
    {
        Event stored = new()
        {
            Name = name,
            StartTimeUtc = StampBothEditorsRead,
            EndTimeUtc = StampBothEditorsRead.AddHours(4),
            ColorIndex = 1,
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc = updatedAtUtc
        };
        await EventWindowLinkTests.SeedAsync(database, stored);
        return stored.Id;
    }

    private static string? EventKey(CapturedEvent sent)
        => sent.EventName switch
        {
            SignalREvents.EventCreated or SignalREvents.EventUpdated when sent.Payload is Event evt
                => $"{sent.EventName}:{evt.Id}",
            SignalREvents.EventDeleted when sent.Payload is long id
                => $"{sent.EventName}:{id}",
            _ => null
        };

    private sealed class EventEditor : Editor
    {
        public EventEditor(AppDbContext context, string name)
        {
            Name = name;
            EventsService service = new(
                context,
                NullLogger<EventsService>.Instance,
                DispatchProxy.Create<IStateService, NullReturningProxy>());
            Controller = new EventsController(
                CacheScanGateHarness.CreateProxy<IEventsService>((method, args) => method.Name switch
                {
                    nameof(IEventsService.GetByIdAsync) => Reading(method, service, args),
                    nameof(IEventsService.UpdateAsync) => HeldAsync(() => (Task<Event>)method.Invoke(service, args)!),
                    _ => method.Invoke(service, args)
                }),
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                NullLogger<EventsController>.Instance);
        }

        public string Name { get; }

        public EventsController Controller { get; }
    }
}
