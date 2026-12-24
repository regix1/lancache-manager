using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A position reset or a log delete that cannot count or list the logs is refused with its reason and changes
/// nothing. A log folder that is not there is no failure.
/// </summary>
public sealed class LogCountOrListingFailedTests
{
    private const long SavedLine = 12;
    private const string Stem = "access.log";

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFolderThatFailsAfterTheCountStopsTheResetToTheEndAsync(bool everyDatasource)
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = NewFixture();
        string beta = fixture.BetaLogPath;
        fixture.RustHelper.CountHandler = (path, _) =>
        {
            if (path == beta)
            {
                Directory.Move(beta, beta + ".aside");
                // A link to itself answers every access with an error, root included.
                Directory.CreateSymbolicLink(beta, beta);
            }
            return Task.FromResult(new LogLineCountResult(20, 1, new Dictionary<string, long> { [Stem] = 20 }));
        };

        await AssertRefusedAsync(() => everyDatasource
            ? fixture.Controller.ResetLogPositionAsync(request: null)
            : fixture.Controller.ResetDatasourceLogPositionAsync("beta", request: null));

        Assert.Equal(SavedLine, fixture.State.GetLogSourcePositions("alpha")[Stem]);
        Assert.Equal(SavedLine, fixture.State.GetLogSourcePositions("beta")[Stem]);
        Assert.False(fixture.RepairOwner.IsLogResetRunning);
    }

    [Fact]
    public async Task AMissingLogFolderDoesNotStopTheOtherResetsAsync()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = NewFixture();
        Directory.Delete(fixture.BetaLogPath, recursive: true);

        Assert.IsType<OkObjectResult>(
            await fixture.Controller.ResetLogPositionAsync(new UpdateLogPositionRequest { Position = 0 }));

        Assert.Equal(0, fixture.State.GetLogSourcePositions("alpha")[Stem]);
    }

    [Fact]
    public async Task ALogDeleteWhoseCountFailsNamesTheReasonAndDeletesNothingAsync()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture fixture = NewFixture();
        fixture.RustHelper.CountHandler = (_, _) =>
            throw new RustProcessException("log_service_manager", 1, "count failed", "count-lines");

        await AssertRefusedAsync(() => fixture.Controller.DeleteLogFileAsync("alpha"));

        Assert.Empty(fixture.RustHelper.DeleteRequests);
        Assert.True(File.Exists(Path.Combine(fixture.AlphaLogPath, Stem)));
        Assert.Equal(SavedLine, fixture.State.GetLogSourcePositions("alpha")[Stem]);
    }

    private static async Task AssertRefusedAsync(Func<Task<IActionResult>> send)
    {
        Exception? refusal = await Record.ExceptionAsync(send);
        Assert.Equal("errors.logs.countFailed", Assert.IsType<ServiceUnavailableException>(refusal).StageKey);
    }

    private static LogsControllerRustFileOperationsTests.ControllerFixture NewFixture()
    {
        LogsControllerRustFileOperationsTests.ControllerFixture fixture = new();
        foreach ((string name, string folder) in new[] { ("alpha", fixture.AlphaLogPath), ("beta", fixture.BetaLogPath) })
        {
            File.WriteAllLines(Path.Combine(folder, Stem), Enumerable.Repeat("line", (int)SavedLine));
            fixture.State.SetLogSourcePositions(name, new Dictionary<string, long> { [Stem] = SavedLine });
        }
        return fixture;
    }
}
