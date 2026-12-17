using System.Net.Sockets;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// A daemon that refuses to clear its temporary cache answers Success=false with no result body.
/// The client raises that refusal with the key of its code, so the page shows why nothing was cleared
/// instead of a quiet result it reads as done. A daemon that names no code still raises a failure.
/// </summary>
public sealed class DaemonClearCacheRefusalTests
{
    [Theory]
    [InlineData("clear-cache", "cache-in-use", "errors.prefill.cacheInUse")]
    [InlineData("clear-cache", "prefill-active", "errors.prefill.prefillActive")]
    [InlineData("clear-cache", "clear-failed", "errors.prefill.clearFailed")]
    [InlineData("clear-cache", null, "errors.prefill.requestFailed")]
    public async Task ARefusedCacheCommandRaisesTheKeyOfItsCodeAsync(string command, string? errorCode,
        string stageKey)
    {
        using var endpoint = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(true);
        using var client = endpoint.CreateClient();
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var daemon = Task.Run(async () =>
        {
            using var connection = await endpoint.AcceptAsync(timeout.Token);
            using var stream = new NetworkStream(connection, ownsSocket: false);
            var request = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream, timeout.Token);
            await DaemonClientConnectionLifecycleTests.WriteResponseAsync(stream, request.GetProperty("id").GetString()!,
                false, null, "App details or manifests are in use; try clearing the cache again when they finish.",
                timeout.Token, errorCode: errorCode);
            // TaskCompletionSource.Task takes no token
            await release.Task.WaitAsync(timeout.Token);
            return request.GetProperty("type").GetString();
        }, timeout.Token);

        DaemonCommandException refusal;
        try
        {
            refusal = await Assert.ThrowsAsync<DaemonCommandException>(() => client.ClearCacheAsync(timeout.Token));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(command, await daemon);
        Assert.Equal(stageKey, refusal.StageKey);
        Assert.Equal(errorCode, refusal.ErrorCode);
    }
}
