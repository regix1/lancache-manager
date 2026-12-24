using System.Diagnostics;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LancacheManager.Tests;

/// <summary>
/// The database upgrade page is a web host of its own, and the container's stop signal reaches that host. A stop
/// that arrives while the host starts ends the database startup like a later one: no migration runs and the app does
/// not go on to start. The page starts before the database is read when an earlier upgrade was cut off, and after the
/// pending migrations are read otherwise.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DatabaseUpgradePageStartStopTests
{
    private enum StopMoment
    {
        BeforeThePageListens,
        AfterThePageListens,
        OnceThePageStarted
    }

    [Fact]
    public async Task AStopWhileThePageStartsEndsTheDatabaseStartupAsync()
    {
        var wrong = new List<string>();
        foreach (bool earlierUpgradeCutOff in new[] { true, false })
        {
            foreach (StopMoment moment in Enum.GetValues<StopMoment>())
            {
                using DatabaseUpgradePageTests.PageWorkspace workspace = new(createWebRoot: true);
                if (earlierUpgradeCutOff)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(workspace.MarkerPath)!);
                    await File.WriteAllTextAsync(workspace.MarkerPath, string.Empty, CancellationToken.None);
                }

                bool stopped = false;
                using var observer = new EndpointAuthorizationHostDockerTests.BuiltHostObserver(
                    workspace.Root, services => AddStop(services, moment, () => stopped = true));
                using IDisposable subscription = DiagnosticListener.AllListeners.Subscribe(observer);
                await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
                using CancellationTokenSource hostStop = new();
                bool migrated = false;

                bool continued = await page.RunStartupDatabaseAsync(
                    ["--urls=http://127.0.0.1:0"],
                    TimeSpan.FromSeconds(10),
                    cancellationToken =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return Task.FromResult(true);
                    },
                    cancellationToken =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        migrated = true;
                        return Task.CompletedTask;
                    },
                    () => Task.CompletedTask,
                    () => { },
                    hostStop.Token)
                    // RunStartupDatabaseAsync gets a token this test never cancels; WaitAsync only bounds the test's wait
                    .WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

                string order = $"{moment}, earlier upgrade cut off {earlierUpgradeCutOff}";
                Assert.True(stopped, $"{order}: the stop never reached the page's host, so this case proves nothing");
                if (continued || migrated)
                {
                    wrong.Add($"{order}: the stop was lost (the migration ran {migrated}, the app goes on to start {continued})");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>Stops the page's host at the given moment of its start, as its console lifetime does on a stop signal.</summary>
    private static void AddStop(IServiceCollection services, StopMoment moment, Action onStop)
    {
        ServiceDescriptor stop = ServiceDescriptor.Singleton<IHostedService>(page =>
        {
            IHostApplicationLifetime lifetime = page.GetRequiredService<IHostApplicationLifetime>();
            void Stop()
            {
                onStop();
                lifetime.StopApplication();
            }

            return new DatabaseUpgradePageTests.RecordingHostedService
            {
                OnStart = moment == StopMoment.OnceThePageStarted
                    ? () => lifetime.ApplicationStarted.Register(Stop)
                    : Stop
            };
        });
        // Hosted services start in the order they are listed, the web server among them.
        services.Insert(moment == StopMoment.BeforeThePageListens ? 0 : services.Count, stop);
    }
}
