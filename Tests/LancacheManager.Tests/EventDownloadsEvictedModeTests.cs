using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// With evicted data set to Hide, the settings page promises the evicted downloads are hidden from all pages. The
/// Downloads page and the event compare chart leave them out, so the list an event opens to on the Events page must
/// leave them out too.
/// </summary>
public sealed class EventDownloadsEvictedModeTests
{
    [Fact]
    public async Task AnEventsDownloadListLeavesOutEvictedDownloadsWhenEvictedDownloadsAreHiddenAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var context = database.Factory.CreateDbContext();
        var now = DateTime.UtcNow;
        context.Events.Add(new Event
        {
            Id = 4,
            Name = "LAN Party",
            StartTimeUtc = now.AddHours(-1),
            EndTimeUtc = now.AddHours(1),
            CreatedAtUtc = now.AddHours(-1),
            ColorIndex = 1
        });
        var evicted = ActiveInWindowFilterTests.Row(70, "10.0.0.7", now.AddMinutes(-20), now.AddMinutes(-10));
        evicted.IsEvicted = true;
        context.Downloads.AddRange(evicted, ActiveInWindowFilterTests.Row(71, "10.0.0.8", now.AddMinutes(-20), now.AddMinutes(-10)));
        await context.SaveChangesAsync();
        var state = DispatchProxy.Create<IStateService, RetroFilterRuleTests.StoredSettingsProxy>();
        ((RetroFilterRuleTests.StoredSettingsProxy)(object)state).EvictedMode = EvictedDataMode.Hide.ToWireString();
        var service = new EventsService(context, NullLogger<EventsService>.Instance, state);

        var listed = (await service.GetEventDownloadsAsync(4)).Select(download => download.Id).ToList();

        Assert.True(listed.Contains(71), "the event's list left out its download that is still cached, so this case proves nothing");
        Assert.True(
            !listed.Contains(70),
            "with evicted data set to Hide, the event's download list on the Events page still shows the evicted download, "
            + "while the Downloads page and the compare chart leave it out");
    }
}
