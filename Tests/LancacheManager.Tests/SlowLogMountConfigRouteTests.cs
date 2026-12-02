using System.Diagnostics;
using System.Reflection;
using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

/// <summary>
/// The config route reads the log mount more than once for a datasource: its capabilities, then the nginx reopen
/// advice. The app's start gives up on the route after 15 s. A mount that answers the first listing slowly, under
/// the 10 s limit of one read, and then stalls must still let the route answer within those 15 s.
/// </summary>
public sealed class SlowLogMountConfigRouteTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    /// <summary>How long the first listing takes to answer: under the 10 s limit of one read.</summary>
    private static readonly TimeSpan SlowAnswer = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task TheConfigRouteAnswersWhenTheMountAnswersSlowlyAndThenStallsAsync()
    {
        using var scene = new StalledLogMountRouteTests.StalledMountScene(datasourceOn: true);
        var datasource = scene.Datasource;
        using var firstAnswers = new ManualResetEventSlim();
        var slowListing = StalledLogMountRouteTests.HoldRefreshLock(datasource, firstAnswers);

        var clock = Stopwatch.StartNew();
        var request = Task.Run(() => scene.System().GetConfigAsync());
        bool answered;
        try
        {
            await Task.WhenAny(request, Task.Delay(SlowAnswer));
            // The listing already waiting keeps the lock it waits on; every later listing waits on a new lock that
            // a second stuck listing holds, so the mount answers the first listing and stalls on the next one.
            typeof(ResolvedDatasource)
                .GetField("_refreshLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(datasource, new object());
            scene.HoldListing();
            firstAnswers.Set();
            slowListing.Join();

            var left = AnswerWindow - clock.Elapsed;
            answered = await Task.WhenAny(request, Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero)) == request;
        }
        finally
        {
            firstAnswers.Set();
            scene.MountAnswers();
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(30)));
        }

        Assert.True(
            answered,
            $"the config route was still waiting {AnswerWindow.TotalSeconds:0} s after it was sent, with the log mount"
            + $" answering its first listing after {SlowAnswer.TotalSeconds:0} s and then stalling, so the app's start"
            + " shows a timeout instead of the mount's reason");
    }
}
