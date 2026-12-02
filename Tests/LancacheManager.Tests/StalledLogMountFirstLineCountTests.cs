using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// The log positions page counts the lines of a datasource that has never been read. When the listing of that
/// datasource did not answer, the count reads the same stalled mount, so the page must still get its answer
/// within its own 15 s limit.
/// </summary>
public sealed class StalledLogMountFirstLineCountTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task LogPositionsAnswerWhileANeverReadDatasourceIsStalledAsync()
    {
        // No stored position and no stored line total: both datasources are counted on their first read.
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        using var mountAnswers = new ManualResetEventSlim();
        fixture.RustHelper.CountHandler = (logsPath, _) => logsPath == fixture.AlphaLogPath
            ? Task.Run(() =>
            {
                // A count of the stalled folder reads the same mount.
                mountAnswers.Wait();
                return new LogLineCountResult(1, 1, new Dictionary<string, long> { ["access.log"] = 1 });
            })
            : Task.FromResult(new LogLineCountResult(0, 0, new Dictionary<string, long>()));
        var stalledListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);

        var request = Task.Run(() => fixture.Controller.GetLogPositionsAsync(CancellationToken.None));
        bool answered;
        try
        {
            answered = await Task.WhenAny(request, Task.Delay(AnswerWindow)) == request;
        }
        finally
        {
            mountAnswers.Set();
            stalledListing.Join();
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(30)));
        }

        Assert.True(
            answered,
            "the log positions page was still waiting 15 s after it asked, with the log mount stalled under a"
            + " datasource that was never read, so the page shows its timeout instead of the positions");
    }
}
