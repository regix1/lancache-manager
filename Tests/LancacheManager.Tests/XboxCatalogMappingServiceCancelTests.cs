using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class XboxCatalogMappingServiceCancelTests
{
    [Fact]
    public async Task RunLoginPollAsync_CanceledWhileWaitingForAuthSessionLock_CompletesCanceled()
    {
        using IntegrationFixture logins = new();
        using XboxScheduledRefreshProgressTests.StubDeviceCodeHandler authHandler = new()
        {
            TokenBody = """{"access_token":"msa-access","refresh_token":"msa-refresh"}""",
            CompleteHarvest = true
        };
        using HttpClient authHttp = new(authHandler);
        using HttpClient apiHttp = new();
        XboxScheduledRefreshProgressTests.RecordingNotifications notifications = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        notifications.OnNotify = eventName =>
        {
            if (eventName == SignalREvents.XboxMappingStarted)
            {
                started.TrySetResult();
            }
        };
        UnifiedOperationTracker tracker = new(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"xbox_cancel_{Guid.NewGuid():N}")
            .Options;
        TestDbContextFactory contexts = new(dbOptions);
        XboxMappingService mappingService = new(
            contexts,
            notifications,
            new XboxApiDirectClient(apiHttp, NullLogger<XboxApiDirectClient>.Instance),
            NullLogger<XboxMappingService>.Instance);
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using XboxCatalogMappingService service = new(
            NullLogger<XboxCatalogMappingService>.Instance,
            services.GetRequiredService<IServiceScopeFactory>(),
            mappingService,
            new XboxAuthClient(authHttp, NullLogger<XboxAuthClient>.Instance),
            logins.Xbox,
            notifications,
            tracker,
            DispatchProxy.Create<IStateService, NullReturningProxy>());

        SemaphoreSlim authSessionLock = (SemaphoreSlim)typeof(XboxCatalogMappingService)
            .GetField("_authSessionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service)!;
        await authSessionLock.WaitAsync();
        try
        {
            XboxDeviceCodeChallenge challenge = await service.StartLoginAsync(null, caller: logins.Owner);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            service.CancelLogin(logins.Owner, challenge.AttemptId);

            await notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(3));
            ScheduledRunCompleteEvent completed = notifications.EventsFor(SignalREvents.XboxMappingComplete)
                .OfType<ScheduledRunCompleteEvent>()
                .First();
            Assert.False(completed.Success);
            Assert.Equal(OperationStatus.Canceled, completed.Status);
            Assert.False(service.IsAuthenticated);
        }
        finally
        {
            authSessionLock.Release();
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (service.GetAuthStatus().LoginInProgress && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }
        }
    }
}
