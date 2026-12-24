using LancacheManager.Core.Services.SteamKit2;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class SteamKit2ServiceWaitCancelTests
{
    [Fact]
    public async Task WaitWithTimeoutAsync_CancelsSourceWithCallerTokenWhenCanceledAsync()
    {
        using var harness = new SteamKit2ServiceMappingCancelTests.ServiceHarness(
            NullLogger<SteamKit2Service>.Instance);
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();

        Task waitTask = (Task)SteamSessionPolicyTests.Invoke(
            harness.Service, "WaitWithTimeoutAsync", source, TimeSpan.FromSeconds(30), cancel.Token, "Steam connect")!;
        await cancel.CancelAsync();

        OperationCanceledException waitCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
        Assert.Equal(cancel.Token, waitCanceled.CancellationToken);

        OperationCanceledException sourceCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.Task);
        Assert.Equal(cancel.Token, sourceCanceled.CancellationToken);
    }

    [Fact]
    public async Task WaitWithTimeoutAsync_TimesOutAndCancelsSourceWhenCallerNotCanceledAsync()
    {
        using var harness = new SteamKit2ServiceMappingCancelTests.ServiceHarness(
            NullLogger<SteamKit2Service>.Instance);
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();

        Task waitTask = (Task)SteamSessionPolicyTests.Invoke(
            harness.Service, "WaitWithTimeoutAsync", source, TimeSpan.FromMilliseconds(50), cancel.Token, "Steam connect")!;

        await Assert.ThrowsAsync<TimeoutException>(() => waitTask);
        Assert.True(source.Task.IsCanceled);
    }
}
