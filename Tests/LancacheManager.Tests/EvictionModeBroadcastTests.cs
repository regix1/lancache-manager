using System.Runtime.CompilerServices;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Every open page applies the evicted-data mode the last eviction-settings broadcast carries. Two saves of different
/// modes at once must leave that last broadcast carrying the mode that is stored, or the pages show one mode while
/// the server applies the other until the next reload.
/// </summary>
public sealed class EvictionModeBroadcastTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eviction-mode-broadcast-" + Guid.NewGuid().ToString("N"));

    public EvictionModeBroadcastTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task TheLastModeBroadcastOfTwoSavesAtOnceCarriesTheStoredModeAsync()
    {
        var state = StateTestMethods.CreateStateService(_root);
        var sentModes = new List<string>();
        var firstModeSendStarted = new TaskCompletionSource();
        var releaseFirstModeSend = new TaskCompletionSource();
        var firstModeSend = 1;
        // The first save's mode broadcast is held on the wire while the second save runs.
        var notifications = CacheScanGateHarness.CreateProxy<ISignalRNotificationService>((method, args) =>
        {
            if (method.Name != nameof(ISignalRNotificationService.NotifyAllAsync)
                || (string)args![0]! != SignalREvents.EvictionSettingsChanged)
            {
                return Task.CompletedTask;
            }
            var mode = JsonSerializer.SerializeToElement(args[1]).GetProperty("evictedDataMode").GetString()!;
            if (Interlocked.Exchange(ref firstModeSend, 0) == 1)
            {
                firstModeSendStarted.SetResult();
                return releaseFirstModeSend.Task.ContinueWith(_ => { lock (sentModes) sentModes.Add(mode); }, TaskScheduler.Default);
            }
            lock (sentModes) sentModes.Add(mode);
            return Task.CompletedTask;
        });
        StatsController Controller()
        {
            var controller = (StatsController)RuntimeHelpers.GetUninitializedObject(typeof(StatsController));
            CacheScanGateHarness.SetField(controller, "_stateRepository", state);
            CacheScanGateHarness.SetField(controller, "_notifications", notifications);
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            return controller;
        }
        Task<ActionResult<EvictionSettingsResponse>> SaveAsync(EvictedDataMode mode) => Task.Run(() =>
            Controller().UpdateEvictionSettingsAsync(new UpdateEvictionSettingsRequest { EvictedDataMode = mode.ToWireString() }));

        var first = SaveAsync(EvictedDataMode.Show);
        await firstModeSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = SaveAsync(EvictedDataMode.Hide);
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(500)));
        releaseFirstModeSend.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, sentModes.Count);
        Assert.Equal(state.GetEvictedDataMode(), sentModes[^1]);
    }
}
