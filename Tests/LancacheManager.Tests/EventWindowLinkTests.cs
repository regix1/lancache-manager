using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An event lists the downloads whose time overlaps its start and end. These tests drive the event routes the way
/// the events page and a person editing an event reach them, and read the event's downloads back through the same
/// route the events page reads.
/// </summary>
public sealed class EventWindowLinkTests
{
    private const long EventId = 7;

    [Fact]
    public async Task ShorteningAnEventListsOnlyTheDownloadsInsideItsNewDatesAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var now = DateTime.UtcNow;
        await SeedAsync(
            database,
            NewEvent(now.AddHours(-4), now.AddHours(2), createdAtUtc: now.AddHours(-4)),
            ActiveInWindowFilterTests.Row(1, "before-new-start", now.AddHours(-3.5), now.AddHours(-3.4)),
            ActiveInWindowFilterTests.Row(2, "inside-early", now.AddHours(-1.5), now.AddHours(-1.4)),
            ActiveInWindowFilterTests.Row(3, "inside-late", now.AddHours(-1), now.AddHours(-0.9)));

        await using var app = new EventsApp(database);
        await app.UpdateWindowAsync(now.AddHours(-2), now.AddHours(2));
        var listed = await app.LinkedDownloadIdsAsync();

        Assert.True(
            listed.SequenceEqual(new[] { 2L, 3L }),
            "after the event was shortened to start two hours ago, it listed downloads "
                + $"[{string.Join(", ", listed)}], expected [2, 3]: the download from before the new start must "
                + "leave the list");
    }

    // Each case puts download 1 inside an event's dates by a different path and reads the event's downloads.
    [Fact]
    public async Task AnEventListsEveryDownloadInsideItsDatesAndNothingElseAsync()
    {
        var now = DateTime.UtcNow;
        var cases = new (string Name, Func<TestDatabase, EventsApp, Task> Arrange)[]
        {
            ("a download first saved after the event ended",
                async (database, _) =>
                {
                    await SeedAsync(database, NewEvent(now.AddHours(-5), now.AddHours(-3), createdAtUtc: now.AddHours(-6)));
                    await SeedAsync(database, ActiveInWindowFilterTests.Row(1, "late-ingest", now.AddHours(-4), now.AddHours(-3.9)));
                }),
            ("an event created after its dates had passed",
                async (database, _) => await SeedAsync(
                    database,
                    NewEvent(now.AddHours(-5), now.AddHours(-3), createdAtUtc: now.AddHours(-1)),
                    ActiveInWindowFilterTests.Row(1, "before-creation", now.AddHours(-4), now.AddHours(-3.9)))),
            ("an event widened by an edit to cover an earlier download",
                async (database, app) =>
                {
                    await SeedAsync(
                        database,
                        NewEvent(now.AddHours(-1), now.AddHours(1), createdAtUtc: now.AddHours(-1)),
                        ActiveInWindowFilterTests.Row(1, "earlier", now.AddHours(-3), now.AddHours(-2.9)));
                    await app.UpdateWindowAsync(now.AddHours(-4), now.AddHours(1));
                }),
            ("downloads before the start and after the end",
                async (database, _) => await SeedAsync(
                    database,
                    NewEvent(now.AddHours(-5), now.AddHours(-3), createdAtUtc: now.AddHours(-6)),
                    ActiveInWindowFilterTests.Row(1, "inside", now.AddHours(-4), now.AddHours(-3.9)),
                    ActiveInWindowFilterTests.Row(2, "before-start", now.AddHours(-6), now.AddHours(-5.5)),
                    ActiveInWindowFilterTests.Row(3, "after-end", now.AddHours(-2.5), now.AddHours(-2))))
        };
        Assert.NotEmpty(cases);

        var wrong = new List<string>();
        foreach (var (name, arrange) in cases)
        {
            await using var database = await TestDatabase.CreateAsync();
            await using var app = new EventsApp(database);
            await arrange(database, app);
            var listed = await app.LinkedDownloadIdsAsync();
            if (!listed.SequenceEqual(new[] { 1L }))
            {
                wrong.Add($"{name}: the event listed [{string.Join(", ", listed)}], expected [1]");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static Event NewEvent(DateTime startUtc, DateTime endUtc, DateTime createdAtUtc) => new()
    {
        Id = EventId,
        Name = "LAN Party",
        StartTimeUtc = startUtc,
        EndTimeUtc = endUtc,
        CreatedAtUtc = createdAtUtc,
        ColorIndex = 1
    };

    internal static async Task SeedAsync(TestDatabase database, params object[] rows)
    {
        await using var seed = new AppDbContext(database.Options);
        seed.AddRange(rows);
        await seed.SaveChangesAsync();
    }

    /// <summary>
    /// The event routes, each call in its own request scope with its own database context, as the app serves them.
    /// </summary>
    private sealed class EventsApp : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public EventsApp(TestDatabase database)
        {
            var registrations = new ServiceCollection();
            registrations.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
            registrations.AddScoped(_ => new AppDbContext(database.Options));
            registrations.AddSingleton<IDbContextFactory<AppDbContext>>(database.Factory);
            registrations.AddSingleton(ActiveInWindowFilterTests.SeparatedPrefillState());
            registrations.AddSingleton<ISignalRNotificationService>(new ScheduledRunReporterTests.CapturingNotificationService());
            registrations.AddScoped<IEventsService, EventsService>();
            _services = registrations.BuildServiceProvider();
        }

        public Task UpdateWindowAsync(DateTime startUtc, DateTime endUtc) => WithControllerAsync(async controller =>
        {
            var reply = await controller.UpdateAsync(EventId, new UpdateEventRequest
            {
                Name = "LAN Party",
                StartTime = new DateTimeOffset(startUtc, TimeSpan.Zero).ToUnixTimeSeconds(),
                EndTime = new DateTimeOffset(endUtc, TimeSpan.Zero).ToUnixTimeSeconds(),
                ColorIndex = 1
            });
            Assert.IsType<OkObjectResult>(reply);
        });

        public async Task<List<long>> LinkedDownloadIdsAsync()
        {
            var ids = new List<long>();
            await WithControllerAsync(async controller =>
            {
                var reply = await controller.GetDownloadsAsync(EventId);
                var downloads = Assert.IsType<List<Download>>(Assert.IsType<OkObjectResult>(reply.Result).Value);
                ids.AddRange(downloads.Select(download => download.Id).Order());
            });
            return ids;
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        private async Task WithControllerAsync(Func<EventsController, Task> call)
        {
            await using var scope = _services.CreateAsyncScope();
            await call(ActivatorUtilities.CreateInstance<EventsController>(scope.ServiceProvider));
        }
    }
}
