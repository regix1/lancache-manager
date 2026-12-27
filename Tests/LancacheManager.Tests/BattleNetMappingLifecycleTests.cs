using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class BattleNetMappingLifecycleTests
{
    [Fact]
    public async Task ResolveDownloads_EmitsCanonicalLifecycleOnlyWhenCandidatesExistAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"battle-net-lifecycle-{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "blizzard",
                ClientIp = "127.0.0.1",
                LastUrl = "/tpr/wow/data/aa/bb/hash",
            });
            await seed.SaveChangesAsync();
        }

        var notifications = new RecordingNotifications();
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var service = new BattleNetMappingService(
            new TestDbContextFactory(options),
            notifications,
            tracker,
            NullLogger<BattleNetMappingService>.Instance);

        var notice = new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled);
        var resolved = await service.ResolveDownloadsAsync(notice);
        await notifications.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, resolved);
        var started = Assert.Single(notifications.Payloads<ScheduledRunStartedEvent>(
            SignalREvents.BattleNetMappingStarted));
        var progress = notifications.Payloads<ScheduledRunProgressEvent>(
            SignalREvents.BattleNetMappingProgress);
        var complete = Assert.Single(notifications.Payloads<ScheduledRunCompleteEvent>(
            SignalREvents.BattleNetMappingComplete));

        Assert.NotEmpty(progress);
        Assert.All(progress, item => Assert.Equal(started.OperationId, item.OperationId));
        Assert.Equal(started.OperationId, complete.OperationId);
        Assert.Same(notice, tracker.GetOperation(started.OperationId)!.Notice);
        Assert.True(complete.Success);
        Assert.Equal(OperationStatus.Completed, complete.Status);
        Assert.Contains(
            notifications.Events,
            item => item.EventName == SignalREvents.DownloadsRefresh);
        Assert.Empty(tracker.GetActiveOperations(OperationType.BattleNetMapping));

        var lifecycleCount = notifications.Events.Count(item =>
            item.EventName is SignalREvents.BattleNetMappingStarted
                or SignalREvents.BattleNetMappingProgress
                or SignalREvents.BattleNetMappingComplete);
        Assert.Equal(0, await service.ResolveDownloadsAsync(notice));
        Assert.Equal(
            lifecycleCount,
            notifications.Events.Count(item =>
                item.EventName is SignalREvents.BattleNetMappingStarted
                    or SignalREvents.BattleNetMappingProgress
                    or SignalREvents.BattleNetMappingComplete));
    }

    /// <summary>
    /// A cache-domains setup can name the Blizzard service `battlenet`; its unnamed downloads are
    /// named the same way as a `blizzard` service's.
    /// </summary>
    [Fact]
    public async Task ResolveDownloads_NamesADownloadOfABattlenetNamedServiceAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"battle-net-named-service-{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "battlenet",
                ClientIp = "127.0.0.1",
                LastUrl = "/tpr/wow/data/aa/bb/hash",
            });
            await seed.SaveChangesAsync();
        }

        var notifications = new RecordingNotifications();
        var service = new BattleNetMappingService(
            new TestDbContextFactory(options),
            notifications,
            new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance),
            NullLogger<BattleNetMappingService>.Instance);

        var resolved = await service.ResolveDownloadsAsync(
            new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled));

        Assert.Equal(1, resolved);
        await notifications.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using var check = new AppDbContext(options);
        Assert.Equal("World of Warcraft", (await check.Downloads.SingleAsync()).GameName);
    }

    [Fact]
    public async Task ResolveDownloads_UnmatchedCandidatesCreateNoOperationAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"battle-net-unmatched-{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "blizzard",
                ClientIp = "127.0.0.1",
                LastUrl = "/tpr/not-a-catalog-product/data/aa/bb/hash",
            });
            await seed.SaveChangesAsync();
        }

        var notifications = new RecordingNotifications();
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var service = new BattleNetMappingService(
            new TestDbContextFactory(options),
            notifications,
            tracker,
            NullLogger<BattleNetMappingService>.Instance);

        var notice = new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled);
        Assert.Equal(0, await service.ResolveDownloadsAsync(notice));
        Assert.Equal(0, await service.ResolveDownloadsAsync(notice));
        Assert.DoesNotContain(
            notifications.Events,
            item => item.EventName is SignalREvents.BattleNetMappingStarted
                or SignalREvents.BattleNetMappingProgress
                or SignalREvents.BattleNetMappingComplete);
        Assert.Empty(tracker.GetActiveOperations(OperationType.BattleNetMapping));
    }

    private sealed record CapturedEvent(string EventName, object? Payload);

    private sealed class RecordingNotifications : ISignalRNotificationService
    {
        private readonly object _sync = new();
        private readonly List<CapturedEvent> _events = [];

        public TaskCompletionSource Terminal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<CapturedEvent> Events
        {
            get
            {
                lock (_sync)
                {
                    return _events.ToList();
                }
            }
        }

        public List<T> Payloads<T>(string eventName)
        {
            lock (_sync)
            {
                return _events
                    .Where(item => item.EventName == eventName && item.Payload is T)
                    .Select(item => (T)item.Payload!)
                    .ToList();
            }
        }

        public Task NotifyAllAsync(string eventName, object? data = null)
        {
            lock (_sync)
            {
                _events.Add(new CapturedEvent(eventName, data));
            }

            if (eventName == SignalREvents.BattleNetMappingComplete)
            {
                Terminal.TrySetResult();
            }

            return Task.CompletedTask;
        }

        public void NotifyAllFireAndForget(string eventName, object? data = null) =>
            _ = NotifyAllAsync(eventName, data);

        public Task NotifyOperationFailedAsync(string eventName, IOperationComplete failedEvent) =>
            NotifyAllAsync(eventName, failedEvent);

        public Task SendToPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToEpicPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToBattleNetPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToRiotPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToXboxPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyAdminAsync(string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyAdminAsync(string eventName, object? body, bool mainAdminOnly) => Task.CompletedTask;
        public Task NotifySessionAsync(string eventName, object? body, SessionAudience audience) => Task.CompletedTask;
        public Task NotifyGuestAsync(string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyGroupAsync(string groupName, string eventName, object? data = null) => Task.CompletedTask;
    }
}
