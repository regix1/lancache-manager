using System.Reflection;
using System.Text.Json;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log file delete whose state save fails after the files are gone tells the person on an amber card what was
/// not saved. That warning must reach the person on every answer the delete gives, and must name what failed.
/// </summary>
public sealed class LogFileDeletePositionWarningTests
{
    private const string PositionsNotSaved = "common.notifications.warnings.logFilePositionsNotSaved";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    // logrotate runs during the delete: it drops its oldest rotation, shifts the others and moves the chosen
    // access.log aside, so the unlink by path removes the new access.log nginx opened. The chosen file is kept,
    // and the delete answers a conflict that says so. The positions of the lost rotation cannot be saved.
    [Fact]
    public async Task AKeptChosenFileAnswerStillNamesThePositionsItCouldNotSaveAsync()
    {
        LogsControllerRustFileOperationsTests.ReopenWaitingNginx? nginx = null;
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(
            paths => nginx = new LogsControllerRustFileOperationsTests.ReopenWaitingNginx(paths));
        var oldest = Path.Combine(fixture.AlphaLogPath, "access.log.2");
        var rotated = Path.Combine(fixture.AlphaLogPath, "access.log.1");
        var current = Path.Combine(fixture.AlphaLogPath, "access.log");
        await File.WriteAllTextAsync(oldest, string.Concat(Enumerable.Repeat("x\n", 2)));
        await File.WriteAllTextAsync(rotated, string.Concat(Enumerable.Repeat("x\n", 4)));
        await File.WriteAllTextAsync(current, string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 9 });
        nginx!.ReleaseReopen.SetResult();
        var state = (LogsControllerRustFileOperationsTests.WriteFailingStateService)fixture.State;
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            File.AppendAllText(current, "x\n");
            File.Delete(oldest);
            File.Move(rotated, oldest);
            File.Move(current, rotated);
            File.WriteAllText(current, "x\n");
            File.Delete(path);
            state.FailWrites = true;
            return Task.FromResult(new LogFileDeletionResult(2));
        };

        var reply = await ReplyAsync(fixture);
        state.FailWrites = false;

        var keys = RotationKeptAccountsNoticeTests.TranslatedKeysIn(reply).ToList();
        Assert.True(keys.Contains("errors.logs.fileMovedDuringDelete"),
            $"the delete did not answer that the chosen file was kept ({reply}), so this case proves nothing");
        Assert.True(keys.Contains(PositionsNotSaved),
            "a log delete that kept the chosen file, and whose log positions could not be saved, answered "
            + $"{reply}, which does not tell the person the positions were not saved");
    }

    // The positions save goes through and only the line total that follows it fails.
    [Fact]
    public async Task ADeleteWhosePositionsWereSavedDoesNotSayTheyWereNotAsync()
    {
        LogsControllerRustFileOperationsTests.ReopenWaitingNginx? nginx = null;
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(
            paths => nginx = new LogsControllerRustFileOperationsTests.ReopenWaitingNginx(paths));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log.1"),
            string.Concat(Enumerable.Repeat("x\n", 4)));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("x\n", 3)));
        fixture.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { ["access.log"] = 7 });
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(7, 2, new Dictionary<string, long> { ["access.log"] = 7 })
            {
                FileLineCounts = new Dictionary<string, long> { ["access.log.1"] = 4, ["access.log"] = 3 }
            });
        nginx!.ReleaseReopen.SetResult();
        var state = (LogsControllerRustFileOperationsTests.WriteFailingStateService)fixture.State;
        fixture.RustHelper.DeleteHandler = (path, _) =>
        {
            File.Delete(path);
            state.FailWrites = true;
            state.WritesBeforeFailure = 1;
            return Task.FromResult(new LogFileDeletionResult(0));
        };

        var reply = await ReplyAsync(fixture);
        state.FailWrites = false;

        Assert.True(fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log") == 4,
            $"the positions left by the delete were not saved ({reply}), so this case proves nothing");
        var warning = reply.TryGetProperty("warningStageKey", out var key) ? key.GetString() : null;
        Assert.True(warning is not null && warning != PositionsNotSaved,
            $"a log delete that saved its log positions and then failed to save the line total warned {warning ?? "nothing"}, "
            + "instead of naming the total that was not saved");
    }

    // What the browser receives: the route's answer, or the error handler's answer to what the route threw.
    private static async Task<JsonElement> ReplyAsync(LogsControllerRustFileOperationsTests.ControllerFixture fixture)
    {
        IActionResult? answered = null;
        var refused = await Record.ExceptionAsync(async () =>
            answered = await fixture.Controller.DeleteLogFileAsync("alpha").WaitAsync(Wait));
        if (refused is null)
        {
            return JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(answered).Value, JsonSerializerOptions.Web);
        }

        var request = new DefaultHttpContext();
        request.Response.Body = new MemoryStream();
        await new GlobalExceptionMiddleware(
            _ => throw refused,
            NullLogger<GlobalExceptionMiddleware>.Instance,
            DispatchProxy.Create<IHostEnvironment, NullReturningProxy>()).InvokeAsync(request);
        request.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(request.Response.Body);
        return body.RootElement.Clone();
    }
}
