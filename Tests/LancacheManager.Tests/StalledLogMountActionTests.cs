using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Reset to end and Delete log file each list the datasource's log files on the log mount while the person
/// waits. On a stalled mount that listing blocks; a request the person has left must still end instead of
/// waiting as long as the mount does. The stall is a listing of the same datasource already stuck on the
/// mount, which holds the listing's lock, so the request's own listing waits behind it.
/// </summary>
public sealed class StalledLogMountActionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALeftRequestEndsWhileTheLogMountStaysStalledAsync(bool deleteLogFile)
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.AlphaLogPath, "access.log"), "line\n");
        var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RustHelper.CountHandler = (_, _) =>
        {
            counted.TrySetResult();
            return Task.FromResult(new LogLineCountResult(1, 1, new Dictionary<string, long> { ["access.log"] = 1 }));
        };
        using var mountAnswers = new ManualResetEventSlim();
        var stalledListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);

        using var leave = new CancellationTokenSource();
        var request = Task.Run(() => deleteLogFile
            ? fixture.Controller.DeleteLogFileAsync("alpha", leave.Token)
            : fixture.Controller.ResetDatasourceLogPositionAsync("alpha", request: null, leave.Token));
        if (!deleteLogFile)
        {
            // Reset to end lists the files right after its count, with no wait in between.
            await Task.WhenAny(counted.Task, request);
        }
        leave.Cancel();

        bool ended;
        try
        {
            ended = await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(15))) == request;
        }
        finally
        {
            mountAnswers.Set();
            stalledListing.Join();
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(30)));
        }

        Assert.True(
            ended,
            (deleteLogFile ? "Delete log file" : "Reset to end")
            + " was still waiting on the stalled log mount 15 s after the person left the request, so its button and"
            + " the log locks it holds wait as long as the mount does");
    }

    /// <summary>
    /// The log positions page lists every datasource's log files. With the mount stalled under every
    /// datasource, the page still gets its answer within its own 15 s limit, so the server waits one mount
    /// limit for all of them, not one per datasource.
    /// </summary>
    [Fact]
    public async Task LogPositionsAnswerWithinOneMountLimitWhileEveryDatasourceIsStalledAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        // A stored position means no first-run line count, so the only waits are the two listings.
        fixture.State.SetLogPosition("alpha", 17);
        fixture.State.SetLogPosition("beta", 19);
        using var mountAnswers = new ManualResetEventSlim();
        var stalledListings = new[] { "alpha", "beta" }
            .Select(name => StalledLogMountRouteTests.HoldRefreshLock(
                fixture.Datasources.GetDatasource(name)!,
                mountAnswers))
            .ToList();

        var request = Task.Run(() => fixture.Controller.GetLogPositionsAsync(CancellationToken.None));
        bool answered;
        try
        {
            answered = await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(15))) == request;
        }
        finally
        {
            mountAnswers.Set();
            stalledListings.ForEach(listing => listing.Join());
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(30)));
        }

        Assert.True(
            answered,
            "the log positions page was still waiting 15 s after it asked, with the log mount stalled under both"
            + " datasources, so the page gives up before the server answers");
        var rows = Assert.IsType<List<DatasourceLogPositionResponse>>(
            Assert.IsType<OkObjectResult>(await request).Value);
        Assert.Equal(["alpha", "beta"], rows.Select(row => row.Datasource));
    }
}
