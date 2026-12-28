using System.Diagnostics;
using System.Net;
using System.Text;
using LancacheManager.Core.Services.Xbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A single unreachable-host error, timeout, 5xx reply, or unusable 200 body during device-code
/// polling must not end an Xbox sign-in whose device code is still waiting for approval.
/// </summary>
public sealed class XboxAuthPollTransientFailureTests
{
    [Theory]
    [InlineData("unreachable")]
    [InlineData("timeout")]
    [InlineData("server-error")]
    [InlineData("html-200")]
    [InlineData("empty-body")]
    [InlineData("null-body")]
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
                    "html-200" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("<html><body>Portal</body></html>", Encoding.UTF8, "text/html")
                    }),
                    "empty-body" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(string.Empty, Encoding.UTF8, "application/json")
                    }),
                    "null-body" => Task.FromResult(StubHttpMessageHandler.JsonResponse("null")),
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
        Stopwatch elapsed = Stopwatch.StartNew();
        XboxMsaTokenResponse token = await client.PollForTokenAsync(
            deviceCode,
            DateTime.UtcNow.AddSeconds(25),
            limit.Token);
        elapsed.Stop();

        Assert.Equal(2, calls);
        Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(5.5),
            $"poll retried after {elapsed.Elapsed.TotalSeconds:F2}s instead of using the longer pause");
        Assert.Equal("ACCESS", token.AccessToken);
        Assert.Equal("REFRESH", token.RefreshToken);
    }
}
