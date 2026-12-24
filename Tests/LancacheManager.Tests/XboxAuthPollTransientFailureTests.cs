using System.Net;
using LancacheManager.Core.Services.Xbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A single unreachable-host error, timeout, or 5xx reply during device-code polling must not end
/// an Xbox sign-in whose device code is still waiting for approval.
/// </summary>
public sealed class XboxAuthPollTransientFailureTests
{
    [Theory]
    [InlineData("unreachable")]
    [InlineData("timeout")]
    [InlineData("server-error")]
    public async Task PollForTokenAsync_ContinuesAfterOneTransientFailureAsync(string failureKind)
    {
        int calls = 0;
        using HttpClient http = new(new StubHttpMessageHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return failureKind switch
                {
                    "unreachable" => throw StubHttpMessageHandler.UnreachableException(timeout: false, "login.live.com"),
                    "timeout" => throw StubHttpMessageHandler.UnreachableException(timeout: true, "login.live.com"),
                    "server-error" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
                    _ => throw new ArgumentOutOfRangeException(nameof(failureKind), failureKind, null)
                };
            }

            return Task.FromResult(StubHttpMessageHandler.JsonResponse("""
                { "token_type": "bearer", "expires_in": 3600, "access_token": "ACCESS", "refresh_token": "REFRESH" }
                """));
        }));

        XboxAuthClient client = new(http, NullLogger<XboxAuthClient>.Instance);
        XboxDeviceCodeResponse deviceCode = new()
        {
            DeviceCode = "DEV",
            Interval = 1,
            ExpiresIn = 25
        };

        using CancellationTokenSource limit = new();
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        XboxMsaTokenResponse token = await client.PollForTokenAsync(
            deviceCode,
            DateTime.UtcNow.AddSeconds(25),
            limit.Token);

        Assert.Equal(2, calls);
        Assert.Equal("ACCESS", token.AccessToken);
        Assert.Equal("REFRESH", token.RefreshToken);
    }
}
