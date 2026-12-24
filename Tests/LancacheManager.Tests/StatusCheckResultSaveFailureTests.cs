using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed class StatusCheckResultSaveFailureTests
{
    [Fact]
    public async Task FailedResultSave_FailsSweepAndKeepsPreviousResultShownAsync()
    {
        StatusCheckResult previousResult = new()
        {
            StartedAtUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            CompletedAtUtc = new DateTime(2026, 12, 1, 0, 1, 0, DateTimeKind.Utc),
            DnsServer = "10.0.0.1"
        };
        IStateService state = DispatchProxy.Create<IStateService, StatusCheckTests.KeptResultState>();
        StatusCheckTests.KeptResultState stateRecorder = (StatusCheckTests.KeptResultState)(object)state;
        stateRecorder.Result = previousResult;

        CacheDomainsList list = new()
        {
            Services =
            [
                new CacheDomainService
                {
                    Name = "steam",
                    Description = "Steam",
                    Domains = ["a..example.test"]
                }
            ]
        };
        ICacheDomainsService domains = CacheScanGateHarness.CreateProxy<ICacheDomainsService>((method, _) =>
            method.Name switch
            {
                nameof(ICacheDomainsService.GetDomainsAsync) => Task.FromResult((list, new DomainsSource())),
                nameof(ICacheDomainsService.GetAddedDatesAsync) => Task.FromResult(new Dictionary<string, DateTime>()),
                _ => NullReturningProxy.DefaultFor(method.ReturnType)
            });
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, CacheScanDetectionPhaseTests.RecordingNotifications>();
        CacheScanDetectionPhaseTests.RecordingNotifications recorded =
            (CacheScanDetectionPhaseTests.RecordingNotifications)(object)notifications;

        StatusCheckService service = StatusCheckTests.CreateService(
            new CapturingLogger<StatusCheckService>(),
            domains,
            notifications,
            state);
        Assert.Same(previousResult, service.GetLastResult());

        const string writeFailureMessage = "Injected status check save failure.";
        stateRecorder.WriteFailure = new ServiceUnavailableException(writeFailureMessage);

        Guid? operationId = service.StartSweep();
        Assert.NotNull(operationId);
        object? ended = await recorded.WaitForAsync(SignalREvents.StatusCheckComplete, _ => true);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => !service.IsRunning);

        Assert.NotNull(ended);
        Assert.Equal(false, ended.GetType().GetProperty("success")!.GetValue(ended));
        Assert.Equal("signalr.statusCheck.failed", ended.GetType().GetProperty("stageKey")!.GetValue(ended));
        Assert.Equal(writeFailureMessage, ended.GetType().GetProperty("error")!.GetValue(ended));
        Assert.Equal(1, stateRecorder.Writes);
        Assert.Same(previousResult, service.GetLastResult());
    }
}
