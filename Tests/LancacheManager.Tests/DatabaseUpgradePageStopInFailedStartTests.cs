using System.Diagnostics;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LancacheManager.Tests;

/// <summary>
/// A stop can reach the upgrade page's host while its start fails for another reason, such as a taken port. The start
/// then ends with that other error, and the stop still ends the database startup and leaves the marker of the
/// unfinished upgrade for the next start.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DatabaseUpgradePageStopInFailedStartTests
{
    [Fact]
    public async Task AStopBesideAnotherStartErrorEndsTheDatabaseStartupAsync()
    {
        using DatabaseUpgradePageTests.PageWorkspace workspace = new();
        using var observer = new EndpointAuthorizationHostDockerTests.BuiltHostObserver(
            workspace.Root,
            services => services.AddSingleton<IHostedService>(page => new DatabaseUpgradePageTests.RecordingHostedService
            {
                OnStart = () =>
                {
                    page.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                    throw new IOException("address already in use");
                }
            }));
        using IDisposable subscription = DiagnosticListener.AllListeners.Subscribe(observer);
        await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();
        bool migrated = false;

        Task<bool> startupTask = page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            cancellationToken =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                migrated = true;
                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);
        bool continued = await startupTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(migrated, "the migration ran after the stop");
        Assert.False(continued, "the app goes on to start after the stop");
        Assert.True(page.StopRequested);
        Assert.False(page.IsRunning);
        Assert.True(File.Exists(workspace.MarkerPath));
    }
}
