using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Caller cancellation in GeoIpService, PublicIpLookupService, and DaemonClientBase.WaitForChallengeAsync
/// must propagate as OperationCanceledException instead of returning null as a negative lookup result.
/// </summary>
public sealed class CallerCancellationPropagationTests
{
    [Fact]
    public async Task GeoIpLookupCallerCancelThrowsOperationCanceledExceptionAsync()
    {
        using HeldHandler handler = new();
        using MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
        GeoIpService service = new(
            new SingleHandlerHttpClients(handler),
            cache,
            NullLogger<GeoIpService>.Instance);

        using CancellationTokenSource caller = new();
        Task<GeoIpLookup?> lookup = service.LookupAsync("93.184.216.34", caller.Token);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
    }

    [Fact]
    public async Task GeoIpLookupOwnedTimeoutStillReturnsNullAsync()
    {
        using HeldHandler handler = new();
        using MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
        GeoIpService service = new(
            new SingleHandlerHttpClients(handler),
            cache,
            NullLogger<GeoIpService>.Instance);

        using CancellationTokenSource uncanceled = new();
        GeoIpLookup? result = await service.LookupAsync("93.184.216.34", uncanceled.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(result);
    }

    [Fact]
    public async Task PublicIpLookupCallerCancelThrowsWithoutWarningLogAsync()
    {
        using HeldHandler handler = new();
        using MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
        CapturingLogger<PublicIpLookupService> logger = new();
        PublicIpLookupService service = new(
            new SingleHandlerHttpClients(handler),
            cache,
            logger);

        using CancellationTokenSource caller = new();
        Task<string?> lookup = service.ResolveAsync(caller.Token);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task DaemonWaitForChallengeCallerCancelThrowsWhileOwnedTimeoutReturnsNullAsync()
    {
        using SocketDaemonClient client = new("/nonexistent.sock", "secret", null)
        {
            SignInLostStageKey = "errors.steam.signInLost"
        };

        using CancellationTokenSource uncanceled = new();
        CredentialChallenge? timedOut = await client
            .WaitForChallengeAsync(TimeSpan.FromMilliseconds(50), uncanceled.Token)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(timedOut);

        using CancellationTokenSource caller = new();
        Task<CredentialChallenge?> waiting = client.WaitForChallengeAsync(TimeSpan.FromSeconds(5), caller.Token);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }
}
