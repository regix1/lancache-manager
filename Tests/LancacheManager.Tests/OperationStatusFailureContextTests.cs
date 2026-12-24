using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A failed operation whose FailureReason carries template values must include those values on
/// GET /api/operations/{id}, so a page that missed the live completion event still renders the
/// specific folder or value named by the error key.
/// </summary>
public sealed class OperationStatusFailureContextTests
{
    [Fact]
    public async Task AFailedLogProcessingRunWithFailureReasonAnswersItsContextAsync()
    {
        UnifiedOperationTracker tracker = OperationWaitingBlockerTests.CreateTracker();
        OperationsController controller = OperationWaitingBlockerTests.CreateController(tracker);
        using CancellationTokenSource operationCts = new();
        Guid id = tracker.RegisterOperation(
            OperationType.LogProcessing,
            "Log Processing",
            operationCts);

        tracker.CompleteOperation(
            id,
            success: false,
            error: "errors.logs.mountNotAnswering",
            onCompleting: operation =>
            {
                operation.FailedDatasource = "alpha";
                operation.FailureReason = new RunWarning(
                    "errors.logs.mountNotAnswering",
                    new Dictionary<string, object?> { ["path"] = "/logs/nas" });
            });

        ActionResult<OperationStatusResponse> result = await controller.GetOperationStatus(id);
        OkObjectResult ok = Assert.IsType<OkObjectResult>(result.Result);
        OperationStatusResponse status = Assert.IsType<OperationStatusResponse>(ok.Value);
        Assert.Equal(OperationStatus.Failed, status.Status);
        Assert.Equal("errors.logs.mountNotAnswering", status.Error);
        Assert.Equal("alpha", status.FailedDatasource);

        JsonElement wire = JsonSerializer.SerializeToElement(status);
        JsonProperty? contextProperty = wire.EnumerateObject()
            .Cast<JsonProperty?>()
            .FirstOrDefault(property => string.Equals(property!.Value.Name, "context", StringComparison.OrdinalIgnoreCase));
        Assert.True(contextProperty.HasValue, "GET /api/operations/{id} omitted the failure reason context");
        Assert.Equal(JsonValueKind.Object, contextProperty.Value.Value.ValueKind);

        JsonProperty? pathProperty = contextProperty.Value.Value.EnumerateObject()
            .Cast<JsonProperty?>()
            .FirstOrDefault(property => string.Equals(property!.Value.Name, "path", StringComparison.OrdinalIgnoreCase));
        Assert.True(pathProperty.HasValue, "the failure reason context omitted path");
        Assert.Equal("/logs/nas", pathProperty.Value.Value.GetString());
    }
}
