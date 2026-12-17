using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// A detection scan asked at boot waits for the startup Blizzard mapping pass. A scan canceled while it waits ends
/// through its own canceled token: nothing timed out, so the log never says the wait timed out or warns at all.
/// Both orders run: the scan canceled before it starts waiting, and canceled while it waits.
/// </summary>
public sealed class BlizzardStartupWaitCancelTests
{
    [Fact]
    public async Task AScanCanceledWhileWaitingForTheBlizzardPassLogsNoTimeoutAsync()
    {
        var wrong = new List<string>();
        foreach (var canceledBeforeTheWait in new[] { true, false })
        {
            var logger = new CapturingLogger<BattleNetMappingStartupResolveService>();
            // The pass itself waits 30 s before it reads anything, so it never reaches the mapping service here.
            var pass = new BattleNetMappingStartupResolveService(null!, logger);
            await pass.StartAsync(CancellationToken.None);
            try
            {
                using var scan = new CancellationTokenSource();
                if (canceledBeforeTheWait) await scan.CancelAsync();
                var wait = pass.WaitForFirstPassAsync(scan.Token);
                if (!canceledBeforeTheWait) await scan.CancelAsync();
                try
                {
                    await wait.WaitAsync(TimeSpan.FromSeconds(30));
                }
                catch (OperationCanceledException) when (scan.Token.IsCancellationRequested)
                {
                    // The scan was canceled; how the wait ends on it is the scan's business.
                }

                var order = canceledBeforeTheWait ? "canceled before the wait" : "canceled during the wait";
                wrong.AddRange(logger.Entries
                    .Where(entry => entry.Level >= LogLevel.Warning)
                    .Select(entry => $"{order}: {entry.Level} \"{entry.Message}\""));
            }
            finally
            {
                await pass.StopAsync(CancellationToken.None);
            }
        }

        Assert.True(wrong.Count == 0,
            "a scan canceled while it waited for the startup Blizzard pass logged a warning though nothing timed out: "
            + string.Join("; ", wrong));
    }
}
