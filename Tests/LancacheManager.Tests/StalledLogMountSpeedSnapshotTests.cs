using System.Diagnostics;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The dashboard's speed snapshot lists the log folders when its source map is due, and the config route reads
/// the nginx reopen advice beside the log folder's capabilities. A stalled log mount must cost those readers one
/// wait, and a slow reopen check on a healthy mount must not be reported as the log mount.
/// </summary>
public sealed class StalledLogMountSpeedSnapshotTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task TwentySnapshotReadsOnAStalledLogMountWaitOnTheMountOnceAsync()
    {
        using var scene = new StalledLogMountRouteTests.StalledMountScene(datasourceOn: true);
        var sceneType = typeof(StalledLogMountRouteTests.StalledMountScene);
        var tracker = new RustSpeedTrackerService(
            NullLogger<RustSpeedTrackerService>.Instance,
            (IConfiguration)sceneType.GetField("_configuration", Private)!.GetValue(scene)!,
            (IPathResolver)sceneType.GetField("_paths", Private)!.GetValue(scene)!,
            (DatasourceService)sceneType.GetField("_datasources", Private)!.GetValue(scene)!,
            notifications: null!,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            (DatasourceCapabilityService)sceneType.GetField("_capabilities", Private)!.GetValue(scene)!,
            (StateService)sceneType.GetField("_state", Private)!.GetValue(scene)!,
            operationStateService: null!,
            services: null!);
        scene.HoldListing();

        // Each read blocks its thread on the mount, so each gets its own thread: twenty blocked pool threads would
        // delay the mount wait's own timer on a small runner and time the pool's thread injection instead.
        var clock = Stopwatch.StartNew();
        var reads = Enumerable.Range(0, 20)
            .Select(_ => Task.Factory.StartNew(
                () => tracker.GetCurrentSnapshot(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToList();
        var all = Task.WhenAll(reads);
        var answered = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30))) == all;
        var took = clock.Elapsed;
        scene.MountAnswers();

        Assert.True(answered, "20 speed snapshot reads were still waiting on the stalled log mount 30 s after they were sent");
        Assert.True(
            took < TimeSpan.FromSeconds(13),
            $"20 speed snapshot reads on a stalled log mount took {took.TotalSeconds:0.0} s, so each read waited on the"
            + " mount again instead of keeping the sources it last built");
    }

    [Fact]
    public async Task TheConfigRouteAnswersWhileTheReopenCheckWaitsOnItsProbeLockAsync()
    {
        using var scene = new StalledLogMountRouteTests.StalledMountScene(datasourceOn: true);
        var controller = scene.System();
        var nginx = (NginxLogRotationService)typeof(SystemController)
            .GetField("_nginxLogRotationService", Private)!.GetValue(controller)!;
        var probeLock = (SemaphoreSlim)typeof(NginxLogRotationService)
            .GetField("_availabilityProbeLock", Private)!.GetValue(nginx)!;
        TimeSpan held = TimeSpan.FromSeconds(12);
        await probeLock.WaitAsync();
        try
        {
            Stopwatch clock = Stopwatch.StartNew();
            ActionResult<SystemConfigResponse> result = await controller.GetConfigAsync();

            // Cold config reads bound their wait on the background reopen check rather than blocking on the
            // probe lock or misreporting the wait as a stalled log mount.
            Assert.True(clock.Elapsed < held - TimeSpan.FromSeconds(1), $"the config route blocked for {clock.Elapsed.TotalSeconds:0.0} s on the probe lock");
            Assert.Equal(0, probeLock.CurrentCount);
            Assert.IsType<OkObjectResult>(result.Result);
        }
        finally
        {
            probeLock.Release();
        }
    }
}
