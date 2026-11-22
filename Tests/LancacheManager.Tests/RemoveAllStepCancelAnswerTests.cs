using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Remove all runs one step per service, and each service's card carries its own step. An X on a service's
/// card stops the run whether it lands while that service runs or just after it ended, before the next service
/// starts. Either way the answer must not tell the browser the run already finished: that answer makes the
/// browser drop the card, and the run's canceled summary then turns up on a new card.
/// </summary>
public sealed class RemoveAllStepCancelAnswerTests
{
    [Fact]
    public async Task AnXOnARemoveAllStepIsNeverAnsweredAsAlreadyFinishedWhileTheRunStopsAsync()
    {
        var wrong = new List<string>();
        foreach (var xLandsAfterTheStepEnded in new[] { false, true })
        {
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
            var controller = new OperationsController(
                tracker,
                new OperationCancellationService(tracker, new ProcessManager(NullLogger<ProcessManager>.Instance),
                    OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance),
                OperationConflictTestServices.Owner)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        RequestServices = new ServiceCollection()
                            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                            .BuildServiceProvider()
                    }
                }
            };
            var step = tracker.RegisterOperation(OperationType.CorruptionRemoval, "Corruption Removal (steam)",
                new CancellationTokenSource());
            tracker.ExpectNextStep(step);

            if (xLandsAfterTheStepEnded)
                tracker.CompleteOperation(step, success: true);
            var answer = Assert.IsType<OperationCancelResponse>(
                Assert.IsType<OkObjectResult>((await controller.CancelOperation(step)).Result).Value);
            if (!xLandsAfterTheStepEnded)
                tracker.CompleteOperation(step, success: false, canceled: true);

            var label = xLandsAfterTheStepEnded ? "X after the service ended" : "X while the service ran";
            if (xLandsAfterTheStepEnded)
            {
                var next = tracker.RegisterOperation(OperationType.CorruptionRemoval, "Corruption Removal (epic)",
                    new CancellationTokenSource());
                Assert.True(tracker.HandOffStep(step, next),
                    $"{label}: the cancel was not kept for the next service, so the test proves nothing");
            }
            if (answer.AlreadyFinished)
                wrong.Add($"{label}: the answer says the run already finished, so the browser drops the card while the run stops");
        }
        Assert.Empty(wrong);
    }
}
