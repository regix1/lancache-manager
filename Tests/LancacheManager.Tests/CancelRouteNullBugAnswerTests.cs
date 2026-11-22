using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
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
/// A cancel or force kill that hits a null bug in its own path did not stop the operation. The answer must not be a
/// success: the operation still runs, and a 200 tells the browser the stop went through, so the card keeps running
/// with no error shown. Both stop routes run on a live operation whose tracker throws NullReferenceException when
/// asked to stop it.
/// </summary>
public sealed class CancelRouteNullBugAnswerTests
{
    [Fact]
    public async Task AStopThatHitsANullBugIsNotAnsweredAsASuccessAsync()
    {
        var routes = new (string Name, Func<OperationsController, Guid, Task<IActionResult?>> Call)[]
        {
            ("cancel", async (controller, id) => (await controller.CancelOperation(id)).Result),
            ("force-kill", async (controller, id) => (await controller.ForceKillAsync(id)).Result)
        };
        var wrong = new List<string>();
        foreach (var (name, call) in routes)
        {
            var inner = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
            var tracker = DispatchProxy.Create<IUnifiedOperationTracker, StopThrowsNullBug>();
            ((StopThrowsNullBug)(object)tracker).Inner = inner;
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
            var operation = inner.RegisterOperation(OperationType.CorruptionRemoval, "Corruption Removal (steam)",
                new CancellationTokenSource());

            IActionResult? answer;
            try
            {
                answer = await call(controller, operation);
            }
            catch (NullReferenceException)
            {
                // The bug reaches the error answer the server gives any unexpected failure.
                continue;
            }

            if (answer is OkObjectResult)
                wrong.Add($"{name}: answered 200 while the operation still reads {inner.GetOperation(operation)?.Status}");
        }

        Assert.True(wrong.Count == 0,
            "a stop that hit a null bug was answered as a success, so the card keeps running with no error: "
            + string.Join("; ", wrong));
    }

    /// <summary>Forwards every call to the real tracker, except that stopping an operation hits a null bug.</summary>
    public class StopThrowsNullBug : DispatchProxy
    {
        public IUnifiedOperationTracker Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name is nameof(IUnifiedOperationTracker.CancelOperation)
                or nameof(IUnifiedOperationTracker.ForceKillOperation)
                ? throw new NullReferenceException()
                : targetMethod.Invoke(Inner, args);
    }
}
