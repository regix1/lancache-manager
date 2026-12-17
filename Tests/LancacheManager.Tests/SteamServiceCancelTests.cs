using LancacheManager.Core.Services.SteamKit2;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class SteamServiceCancelTests
{
    [Fact]
    public async Task StoreLookup_CanceledDuringRequest_ThrowsOperationCanceledExceptionAndSkipsRetryWindow()
    {
        using HeldHandler handler = new();
        using HttpClient httpClient = new(handler);
        using SteamService steam = new(httpClient, NullLogger<SteamService>.Instance);
        using CancellationTokenSource callerCts = new();

        Task<SteamService.GameInfo?> lookup = steam.GetGameInfoAsync(440, callerCts.Token);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await callerCts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Empty(steam.GetRecentlyFailedAppIds());
        }
        finally
        {
            handler.Answer.TrySetCanceled();
        }
    }
}
