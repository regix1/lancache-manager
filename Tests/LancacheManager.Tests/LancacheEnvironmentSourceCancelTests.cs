using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A Status Check sweep canceled while the environment source reads Docker must end canceled and
/// must leave nothing cached, so the next lookup in the same minute still reads the containers.
/// </summary>
public class LancacheEnvironmentSourceCancelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task CanceledDockerRead_EndsCanceled_AndTheNextLookupStillReadsDocker()
    {
        await using var docker = await FakeDockerEngine.StartAsync();
        LancacheEnvironmentSource source = NewSource(new DockerClientConfiguration(docker.Address).CreateClient());

        using var cts = new CancellationTokenSource();
        var canceledRead = source.GetValueAsync("DISABLE_STEAM", cts.Token);
        var first = await Task.WhenAny(docker.FirstRequestHeld, canceledRead, Task.Delay(Bound));
        Assert.True(
            first == docker.FirstRequestHeld,
            $"the read must be waiting on Docker before the cancel (engine read: {docker.Received}; read {canceledRead.Status}: {canceledRead.Exception})");
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRead.WaitAsync(Bound));

        docker.Answer = true;
        var nextRead = source.GetValueAsync("DISABLE_STEAM", CancellationToken.None);
        Assert.True(
            await Task.WhenAny(nextRead, Task.Delay(Bound)) == nextRead,
            $"the next lookup must end (engine read: {docker.Received})");
        var next = await nextRead;

        Assert.True(next.Value == "true", $"the next lookup must read Docker (engine read: {docker.Received})");
        Assert.Equal(EnvValueSource.DockerInspect, next.Source);
    }

    /// <summary>An environment source that reads Docker through the given client; its .env file is empty unless one is given.</summary>
    internal static LancacheEnvironmentSource NewSource(DockerClient? dockerClient, ILancacheEnvFileReader? envFile = null)
    {
        var source = new LancacheEnvironmentSource(
            NullLogger<LancacheEnvironmentSource>.Instance,
            envFile ?? DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>());
        typeof(LancacheEnvironmentSource)
            .GetField("_dockerClient", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(source, dockerClient);
        return source;
    }

    /// <summary>
    /// A Docker Engine API on a loopback port. Until <see cref="Answer"/> is set it holds each
    /// request open without a reply; after that it lists one lancache-dns container and its env.
    /// </summary>
    internal sealed class FakeDockerEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TaskCompletionSource _firstRequestHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _received = new();
        private int _failuresServed;

        private FakeDockerEngine(WebApplication app)
        {
            _app = app;
            _app.Run(ServeAsync);
        }

        public static async Task<FakeDockerEngine> StartAsync()
        {
            var host = WebApplication.CreateSlimBuilder();
            host.Logging.ClearProviders();
            host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var engine = new FakeDockerEngine(host.Build());
            await engine._app.StartAsync();
            return engine;
        }

        public Uri Address => new(_app.Urls.First());

        public Task FirstRequestHeld => _firstRequestHeld.Task;

        public volatile bool Answer;

        public int FailFirstRequests { get; set; }

        public string ContainersListJson { get; set; } =
            """[{"Id":"dns1","Names":["/lancache-dns"],"Image":"lancachenet/lancache-dns:latest","State":"running"}]""";

        public Func<string, string> InspectJson { get; set; } =
            _ => """{"Id":"dns1","Config":{"Env":["DISABLE_STEAM=true"]}}""";

        /// <summary>The path of every request the engine received, for a failure message.</summary>
        public string Received => string.Join(", ", _received);

        public IReadOnlyList<string> Requests => _received.ToArray();

        private async Task ServeAsync(HttpContext context)
        {
            var path = context.Request.Path.Value!;
            _received.Enqueue(path);
            if (!Answer)
            {
                _firstRequestHeld.TrySetResult();
                // The Docker call stays in flight until its caller gives up.
                try
                {
                    await Task.Delay(Timeout.Infinite, context.RequestAborted);
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    // The caller canceled; the request ends with no reply.
                }
                return;
            }

            if (Interlocked.Increment(ref _failuresServed) <= FailFirstRequests)
            {
                byte[] errorBody = Encoding.UTF8.GetBytes("""{"message":"transient docker failure"}""");
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength = errorBody.Length;
                await context.Response.Body.WriteAsync(errorBody);
                return;
            }

            string responseJson;
            if (path.EndsWith("/containers/json", StringComparison.Ordinal))
            {
                responseJson = ContainersListJson;
            }
            else
            {
                string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                string containerId = segments.Length >= 2 ? segments[^2] : string.Empty;
                responseJson = InspectJson(containerId);
            }
            byte[] body = Encoding.UTF8.GetBytes(responseJson);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
