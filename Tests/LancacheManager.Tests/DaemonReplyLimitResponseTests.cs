using System.Reflection;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// A daemon that takes a command and never answers runs out the server's own reply limit while the
/// browser is still waiting. Nobody closed the request, so the answer must not be the quiet 499 a
/// closed request gets: the caller is told the server gave up, and the server log says so.
/// </summary>
public sealed class DaemonReplyLimitResponseTests
{
    [Fact]
    public async Task DaemonReplyLimit_WhileTheRequestIsOpen_IsAnsweredAndLogged_NotAQuiet499Async()
    {
        using var endpoint = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(useTcp: true);
        using var client = (DaemonClientBase)endpoint.CreateClient();
        using CancellationTokenSource bound = new();
        bound.CancelAfter(TimeSpan.FromSeconds(30));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task daemon = Task.Run(async () =>
        {
            using System.Net.Sockets.Socket connection = await endpoint.AcceptAsync(bound.Token);
            // The daemon keeps the connection open and never answers the command.
            // TaskCompletionSource.Task takes no token
            await release.Task.WaitAsync(bound.Token);
        }, bound.Token);

        var middlewareLog = new CapturingLogger<GlobalExceptionMiddleware>();
        var middleware = new GlobalExceptionMiddleware(
            async request => await client.SendCommandAsync(
                "set-selected-apps",
                new Dictionary<string, string> { ["appIds"] = "[\"10\"]" },
                timeout: TimeSpan.FromSeconds(1),
                cancellationToken: request.RequestAborted),
            middlewareLog,
            DispatchProxy.Create<IHostEnvironment, NullReturningProxy>());
        var http = new DefaultHttpContext();
        http.Request.Path = "/api/prefill-daemon/sessions/session-1/selected-apps";
        var body = new MemoryStream();
        http.Response.Body = body;

        try
        {
            // GlobalExceptionMiddleware.InvokeAsync takes no token
            await middleware.InvokeAsync(http).WaitAsync(bound.Token);
        }
        finally { release.TrySetResult(); }
        await daemon;

        Assert.False(http.RequestAborted.IsCancellationRequested, "the request must still be open when the limit runs out");
        Assert.True(
            http.Response.StatusCode != StatusCodes.Status499ClientClosedRequest && body.Length > 0,
            $"the daemon's reply limit ran out while the request was open, but the answer was status "
            + $"{http.Response.StatusCode} with a {body.Length}-byte body, the quiet answer a closed request gets");
        Assert.Contains(middlewareLog.Entries, entry => entry.Level >= LogLevel.Warning);
    }
}
