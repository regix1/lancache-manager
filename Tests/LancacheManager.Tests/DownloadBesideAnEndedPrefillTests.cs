using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using static LancacheManager.Tests.CanceledPrefillLiveSpeedTests;

namespace LancacheManager.Tests;

/// <summary>
/// A person's download can share its address and service with a hidden prefill, for example on the cache's own
/// machine. A download that began before the prefill ended and still goes on a minute later is not the prefill's:
/// it shows in the active downloads and counts in the live speed.
/// </summary>
public sealed class DownloadBesideAnEndedPrefillTests
{
    private const long OwnDepot = 200;

    [Fact]
    public async Task ADownloadThatOutlivesAHiddenPrefillShowsAfterItsEndAsync()
    {
        var wrong = new List<string>();
        foreach ((string began, TimeSpan beforeTheEnd) in new[]
                 {
                     ("before the prefill started", TimeSpan.FromMinutes(20)),
                     ("while the prefill ran", TimeSpan.FromMinutes(1))
                 })
        {
            foreach (PrefillState ending in new[] { PrefillState.Completed, PrefillState.Canceled })
            {
                foreach (TimeSpan afterTheEnd in new[] { TimeSpan.FromMinutes(1), TimeSpan.FromHours(1) })
                {
                    DateTime lastRequestUtc = EndedAtUtc + afterTheEnd;
                    DownloadSpeedSnapshot shown = await ShownAsync(
                        ending, lastRequestUtc.AddSeconds(1), [Row(OwnDepot, EndedAtUtc - beforeTheEnd, lastRequestUtc)]);
                    if (!shown.GameSpeeds.Select(game => game.DepotId).SequenceEqual([OwnDepot]) || shown.TotalBytesPerSecond != 100)
                    {
                        wrong.Add($"a person's download that began {began} and still goes on {afterTheEnd.TotalMinutes:0} minute(s) "
                            + $"after the prefill ended as {ending}: {shown.GameSpeeds.Count} active downloads and "
                            + $"{shown.TotalBytesPerSecond:0} bytes per second instead of 1 and 100");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
