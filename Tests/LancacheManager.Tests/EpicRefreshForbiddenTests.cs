using System.Net;
using System.Text;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Middleware;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public class EpicRefreshForbiddenTests
{
    [Fact]
    public async Task RefreshTokenAsync_TreatsForbiddenInvalidRefreshTokenAsRejected()
    {
        List<string> failures = [];

        await CheckRejectedAsync(
            HttpStatusCode.Forbidden,
            """{"errorCode":"errors.com.epicgames.account.auth_token.invalid_refresh_token","errorMessage":"Invalid refresh token"}""",
            failures);
        await CheckNotRejectedAsync(
            HttpStatusCode.Forbidden,
            """{"errorCode":"errors.com.epicgames.common.throttled","errorMessage":"Blocked"}""",
            failures);
        await CheckRejectedAsync(HttpStatusCode.BadRequest, "{}", failures);
        await CheckRejectedAsync(HttpStatusCode.Unauthorized, "{}", failures);

        Assert.True(
            failures.Count == 0,
            "EpicApiDirectClient.RefreshTokenAsync mishandled HTTP refusal statuses: " + string.Join("; ", failures));
    }

    private static async Task CheckRejectedAsync(HttpStatusCode status, string body, List<string> failures)
    {
        using FixedStatusHandler handler = new FixedStatusHandler(status, body);
        using HttpClient http = new HttpClient(handler);
        EpicApiDirectClient client = new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance);

        Exception? exception = await Record.ExceptionAsync(
            () => client.RefreshTokenAsync("saved-refresh-token", CancellationToken.None));
        if (exception is not ValidationException validation || validation.StageKey != "errors.epic.refreshRejected")
        {
            failures.Add($"HTTP {(int)status} with {body}: threw {exception?.GetType().Name ?? "nothing"}");
        }
    }

    private static async Task CheckNotRejectedAsync(HttpStatusCode status, string body, List<string> failures)
    {
        using FixedStatusHandler handler = new FixedStatusHandler(status, body);
        using HttpClient http = new HttpClient(handler);
        EpicApiDirectClient client = new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance);

        Exception? exception = await Record.ExceptionAsync(
            () => client.RefreshTokenAsync("saved-refresh-token", CancellationToken.None));
        if (exception is not HttpRequestException)
        {
            failures.Add($"HTTP {(int)status} with {body}: expected HttpRequestException, threw {exception?.GetType().Name ?? "nothing"}");
        }
    }

    private sealed class FixedStatusHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}
