using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LancacheManager.Tests;

/// <summary>Hands out one HttpClient per requested name, all backed by the same handler.</summary>
internal sealed class SingleHandlerHttpClients : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;

    public SingleHandlerHttpClients(HttpMessageHandler handler)
    {
        _handler = handler;
    }

    public HttpClient CreateClient(string name)
    {
        // Only a running banner pass asks for this client.
        if (name == "SteamImages") GameImageFetchFollowUpPassTests.MarkLastLineAhead();
        return new HttpClient(_handler, disposeHandler: false);
    }
}

/// <summary>
/// Takes every request and answers only when the test sets <see cref="Answer"/>, or when the request
/// itself is canceled. <see cref="Entered"/> completes once the first request arrives.
/// </summary>
internal sealed class HeldHandler : HttpMessageHandler
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<HttpResponseMessage> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        // TaskCompletionSource.Task takes no token
        return await Answer.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>Answers every request by calling <paramref name="send"/>.</summary>
internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) => send(request, cancellationToken);

    internal static Exception UnreachableException(bool timeout, string host) =>
        timeout
            ? new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
                new TimeoutException())
            : new HttpRequestException(
                HttpRequestError.NameResolutionError,
                $"Name or service not known ({host})",
                new SocketException((int)SocketError.TryAgain));

    internal static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    internal static string SentRefreshToken(string body) =>
        body.Split('&').Single(part => part.StartsWith("refresh_token=", StringComparison.Ordinal))["refresh_token=".Length..];
}
