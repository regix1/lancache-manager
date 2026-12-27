using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class ClientGroupEventDeleteConcurrencyTests
{
    [Fact]
    public async Task DeletingAClientGroupRemovedJustBeforeTheDelete_ThrowsNotFoundAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long groupId;
        await using (AppDbContext seed = new(database.Options))
        {
            ClientGroup group = new() { Nickname = "Studio", UpdatedAtUtc = DateTime.UtcNow };
            seed.ClientGroups.Add(group);
            await seed.SaveChangesAsync();
            groupId = group.Id;
        }

        bool deletedElsewhere = false;
        async Task RemoveBeforeDeleteAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!deletedElsewhere
                && command.CommandText.Contains("DELETE FROM \"ClientGroups\"", StringComparison.Ordinal))
            {
                deletedElsewhere = true;
                await using AppDbContext other = new(database.Options);
                await other.ClientGroups.Where(g => g.Id == groupId).ExecuteDeleteAsync(cancellationToken);
            }
        }

        DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new CleanupCommandGate
            {
                ReaderStarting = RemoveBeforeDeleteAsync,
                NonQueryStarting = RemoveBeforeDeleteAsync
            })
            .Options;
        await using AppDbContext context = new(interceptedOptions);
        ConcurrentQueue<string> sentEvents = new();
        ISignalRNotificationService notifications = CacheScanGateHarness.CreateProxy<ISignalRNotificationService>((method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync) && args is [string eventName, ..])
            {
                sentEvents.Enqueue(eventName);
            }
            return Task.CompletedTask;
        });
        ClientGroupsController controller = new(
            new ClientGroupsService(context, NullLogger<ClientGroupsService>.Instance),
            notifications,
            NullLogger<ClientGroupsController>.Instance,
            DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());

        NotFoundException thrown = await Assert.ThrowsAsync<NotFoundException>(() => controller.DeleteAsync(groupId));

        Assert.True(deletedElsewhere, "the delete command was never intercepted");
        Assert.Equal("Client group not found", thrown.Message);
        Assert.Equal("errors.clientGroups.notFound", thrown.StageKey);
        Assert.DoesNotContain(SignalREvents.ClientGroupDeleted, sentEvents);
    }

    [Fact]
    public async Task DeletingAClientGroupRemovedBeforeFind_ThrowsNotFoundAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using AppDbContext context = new(database.Options);
        ClientGroupsService service = new(context, NullLogger<ClientGroupsService>.Instance);

        NotFoundException thrown = await Assert.ThrowsAsync<NotFoundException>(() => service.DeleteAsync(999_999));

        Assert.Equal("Client group not found", thrown.Message);
        Assert.Equal("errors.clientGroups.notFound", thrown.StageKey);
    }

    [Fact]
    public async Task DeletingAnEventRemovedJustBeforeTheDelete_ThrowsNotFoundAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long eventId;
        await using (AppDbContext seed = new(database.Options))
        {
            DateTime startUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Event evt = new()
            {
                Name = "LAN",
                StartTimeUtc = startUtc,
                EndTimeUtc = startUtc.AddHours(4),
                ColorIndex = 1,
                CreatedAtUtc = startUtc
            };
            seed.Events.Add(evt);
            await seed.SaveChangesAsync();
            eventId = evt.Id;
        }

        bool deletedElsewhere = false;
        async Task RemoveBeforeDeleteAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!deletedElsewhere
                && command.CommandText.Contains("DELETE FROM \"Events\"", StringComparison.Ordinal))
            {
                deletedElsewhere = true;
                await using AppDbContext other = new(database.Options);
                await other.Events.Where(e => e.Id == eventId).ExecuteDeleteAsync(cancellationToken);
            }
        }

        DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new CleanupCommandGate
            {
                ReaderStarting = RemoveBeforeDeleteAsync,
                NonQueryStarting = RemoveBeforeDeleteAsync
            })
            .Options;
        await using AppDbContext context = new(interceptedOptions);
        ConcurrentQueue<string> sentEvents = new();
        ISignalRNotificationService notifications = CacheScanGateHarness.CreateProxy<ISignalRNotificationService>((method, args) =>
        {
            if (method.Name == nameof(ISignalRNotificationService.NotifyAllAsync) && args is [string eventName, ..])
            {
                sentEvents.Enqueue(eventName);
            }
            return Task.CompletedTask;
        });
        EventsController controller = new(
            new EventsService(context, NullLogger<EventsService>.Instance, DispatchProxy.Create<IStateService, NullReturningProxy>()),
            notifications,
            NullLogger<EventsController>.Instance);

        NotFoundException thrown = await Assert.ThrowsAsync<NotFoundException>(() => controller.DeleteAsync(eventId));

        Assert.True(deletedElsewhere, "the delete command was never intercepted");
        Assert.Equal("Event not found", thrown.Message);
        Assert.DoesNotContain(SignalREvents.EventDeleted, sentEvents);
    }

    [Fact]
    public async Task DeletingAnEventRemovedBeforeFind_ThrowsNotFoundAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using AppDbContext context = new(database.Options);
        EventsService service = new(
            context,
            NullLogger<EventsService>.Instance,
            DispatchProxy.Create<IStateService, NullReturningProxy>());

        NotFoundException thrown = await Assert.ThrowsAsync<NotFoundException>(() => service.DeleteAsync(new Event { Id = 999_999 }));

        Assert.Equal("Event not found", thrown.Message);
    }

    [Fact]
    public async Task DeletingPreferencesRemovedJustBeforeTheDelete_ReturnsFalseWithoutLoggingAnErrorAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Guid sessionId = Guid.NewGuid();
        await using (AppDbContext seed = new(database.Options))
        {
            seed.UserSessions.Add(new UserSession
            {
                Id = sessionId,
                SessionTokenHash = sessionId.ToString("N"),
                SessionType = SessionType.Guest,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                LastSeenAtUtc = DateTime.UtcNow
            });
            seed.UserPreferences.Add(new UserPreferences
            {
                SessionId = sessionId,
                UseUtcTimezone = false,
                UseLocalTimezone = true,
                Use24HourFormat = false,
                UpdatedAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        bool deletedElsewhere = false;
        async Task RemoveBeforeDeleteAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!deletedElsewhere
                && command.CommandText.Contains("DELETE FROM \"UserPreferences\"", StringComparison.Ordinal))
            {
                deletedElsewhere = true;
                await using AppDbContext other = new(database.Options);
                await other.UserPreferences.Where(p => p.SessionId == sessionId).ExecuteDeleteAsync(cancellationToken);
            }
        }

        TestDbContextFactory intercepted = new(new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new CleanupCommandGate
            {
                ReaderStarting = RemoveBeforeDeleteAsync,
                NonQueryStarting = RemoveBeforeDeleteAsync
            })
            .Options);
        CapturingLogger<UserPreferencesService> logger = new();
        UserPreferencesService service = new(logger, intercepted);

        bool deleted = await service.DeletePreferencesAsync(sessionId);

        Assert.True(deletedElsewhere, "the delete command was never intercepted");
        Assert.False(deleted);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }
}
