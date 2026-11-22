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
/// A person clicks X twice on a multi-step run's card after one step has ended and before the next step has
/// registered. The first X is kept for the next step; the second finds it still kept. Both answers keep the
/// card, because an "already finished" answer makes the browser drop it, and the next step still starts canceled.
/// </summary>
public sealed class SecondCancelBeforeNextStepTests
{
    [Fact]
    public async Task ASecondXBeforeTheNextStepRegisters_KeepsTheCardAndTheCancel()
    {
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
        var step = tracker.RegisterOperation(OperationType.CorruptionRemoval, "Corruption Removal", new CancellationTokenSource());
        tracker.ExpectNextStep(step);
        tracker.CompleteOperation(step, success: true);
        var controller = new OperationsController(tracker,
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

        foreach (var click in new[] { "first", "second" })
        {
            var response = Assert.IsType<OperationCancelResponse>(
                Assert.IsType<OkObjectResult>((await controller.CancelOperation(step)).Result).Value);
            Assert.False(response.AlreadyFinished, $"The {click} X answered already finished, so the browser drops the card");
        }

        // The next step reads the kept cancel when it registers.
        Assert.True(tracker.HandOffStep(step, null));
    }
}
