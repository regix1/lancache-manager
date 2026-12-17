using System.Text.Json;
using System.Text.Json.Nodes;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Datasources card reads <c>GET /api/logs/positions</c>. A first-run line count that has not
/// finished when the route's wait budget ends must not come back as the answer a finished count of
/// zero lines gives, since the card then says "No log data yet" and disables Process.
/// </summary>
public sealed class UnfinishedLineCountTests
{
    /// <summary>How long the browser waits for an API answer before it gives up.</summary>
    private static readonly TimeSpan BrowserWait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task GetLogPositions_CountPastTheBudgetDoesNotReadAsZeroLinesAsync()
    {
        using var emptyLogs = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        using var slowLogs = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        emptyLogs.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(0, 1, new Dictionary<string, long>()));
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slowLogs.RustHelper.CountHandler = async (_, cancellationToken) =>
        {
            // TaskCompletionSource.Task takes no token
            await releaseCount.Task.WaitAsync(cancellationToken);
            return new LogLineCountResult(42, 1, new Dictionary<string, long>());
        };

        try
        {
            DatasourceLogPositionResponse emptyRow = Assert.Single(Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(await emptyLogs.Controller.GetLogPositionsAsync(CancellationToken.None)).Value));
            DatasourceLogPositionResponse slowRow = Assert.Single(Assert.IsType<List<DatasourceLogPositionResponse>>(
                Assert.IsType<OkObjectResult>(await slowLogs.Controller.GetLogPositionsAsync(CancellationToken.None)
                    .WaitAsync(BrowserWait)).Value));

            JsonObject emptyAnswer = JsonSerializer.SerializeToNode(emptyRow)!.AsObject();
            JsonObject slowAnswer = JsonSerializer.SerializeToNode(slowRow)!.AsObject();
            emptyAnswer.Remove("logPath");
            slowAnswer.Remove("logPath");

            Assert.False(
                JsonNode.DeepEquals(emptyAnswer, slowAnswer),
                $"The line count of 'alpha' had not finished when GET /api/logs/positions ended its {LogMount.AnswerLimit.TotalSeconds:0} s budget, yet the row it answered ({slowAnswer.ToJsonString()}) is the same answer a datasource whose count finished with 0 lines gets, so the Datasources card shows \"No log data yet\" and disables that datasource's Process button");
        }
        finally
        {
            releaseCount.TrySetResult();
        }
    }
}
