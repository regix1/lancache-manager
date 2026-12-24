using System.Collections.Concurrent;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An open page shows the metrics authentication switch as the last push told it. Two admins saving the switch at
/// the same moment must leave every page on the value the server enforces, whichever save is overtaken and wherever.
/// </summary>
public sealed class MetricsSecuritySaveOrderTests
{
    [Fact]
    public async Task TwoSavesTogetherLeaveOpenPagesOnTheEnforcedSwitchAsync()
    {
        var wrong = new List<string>();
        foreach (string heldAt in new[] { "before its store", "after its store", "at its push" })
        {
            foreach (bool first in new[] { true, false })
            {
                (bool enforced, bool shown) = await SaveTogetherAsync(heldAt, first);
                if (enforced != shown)
                {
                    wrong.Add($"the save of {first} was held {heldAt} while {!first} was saved:"
                        + $" the server enforces {enforced}, the pages show {shown}");
                }
            }
        }

        Assert.True(wrong.Count == 0,
            "open pages show the opposite of what the server enforces:\n" + string.Join("\n", wrong));
    }

    private static async Task<(bool Enforced, bool Shown)> SaveTogetherAsync(string heldAt, bool first)
    {
        using HeldStateWrite held = new();
        var stores = new ConcurrentQueue<bool?>();
        var pushes = new ConcurrentQueue<bool>();
        void Reach(string step)
        {
            if (step == heldAt) held.Hold();
        }

        IStateService state = CacheScanGateHarness.CreateProxy<IStateService>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IStateService.SetRequireAuthForMetrics):
                    Reach("before its store");
                    stores.Enqueue((bool?)args![0]);
                    Reach("after its store");
                    return null;
                case nameof(IStateService.GetRequireAuthForMetrics):
                    return stores.LastOrDefault();
                default:
                    throw new NotSupportedException(method.Name);
            }
        });
        ISignalRNotificationService notifications = CacheScanGateHarness.CreateProxy<ISignalRNotificationService>((_, args) =>
        {
            Assert.Equal(SignalREvents.MetricsSecurityUpdated, args![0]);
            Reach("at its push");
            pushes.Enqueue(JsonSerializer.SerializeToElement(args[1]).GetProperty("requiresAuthentication").GetBoolean());
            return Task.CompletedTask;
        });

        // Each request gets a controller of its own.
        MetricsController Controller() => new(
            new ConfigurationBuilder().Build(),
            metricsService: null!,
            state,
            notifications,
            NullLogger<MetricsController>.Instance);
        Task<ActionResult<MetricsSecurityResponse>> SaveAsync(bool enabled) => Task.Run(() =>
            Controller().SetSecurityAsync(new SetSecurityRequest { Enabled = enabled }));

        Task<ActionResult<MetricsSecurityResponse>> one = SaveAsync(first);
        held.WaitUntilHeld();
        Task<ActionResult<MetricsSecurityResponse>> two = SaveAsync(!first);
        // The second save may have to wait for the held one, so it only gets a bounded head start.
        await held.ReleaseAfterAsync(two);
        await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, pushes.Count);
        MetricsSecurityResponse reloaded = Assert.IsType<MetricsSecurityResponse>(
            Assert.IsType<OkObjectResult>(Controller().GetSecurity().Result).Value);
        return (reloaded.RequiresAuthentication, pushes.Last());
    }
}
