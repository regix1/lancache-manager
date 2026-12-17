using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Datasources card reads <c>GET /api/logs/positions</c>. On a first run the route counts each
/// datasource's log lines and saves the total. A save that fails (a full disk, a read-only data folder)
/// must not turn the lines the route already counted into a failed request.
/// </summary>
public sealed class LogPositionsFirstRunSaveFailureTests
{
    [Fact]
    public async Task GetLogPositions_AFailedSaveOfTheFirstRunCountStillAnswersTheCountAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(42, 1, new Dictionary<string, long>()));
        var state = (LogsControllerRustFileOperationsTests.WriteFailingStateService)fixture.State;
        state.FailWrites = true;

        IActionResult? answer = null;
        Exception? thrown = await Record.ExceptionAsync(async () =>
            answer = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None));
        state.FailWrites = false;

        Assert.True(
            thrown is null,
            $"GET /api/logs/positions counted 42 lines for 'alpha' on its first run, but saving that count failed and the whole request ended with {thrown?.GetType().Name} ({thrown?.Message}), so the Datasources card cannot load");
        DatasourceLogPositionResponse row = Assert.Single(Assert.IsType<List<DatasourceLogPositionResponse>>(
            Assert.IsType<OkObjectResult>(answer).Value));
        Assert.Equal(42, row.TotalLines);
    }
}
