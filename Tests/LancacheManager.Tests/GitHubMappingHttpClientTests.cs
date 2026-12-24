using System.Net;
using System.Text;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Configuration;

namespace LancacheManager.Tests;

/// <summary>
/// GitHub requests (the depot-map download, the Status Check domain list and its commit history,
/// and update checks) send only HTTPS traffic for GitHub hosts through the configured proxy and
/// leave every other host, and every redirect to another host, on a direct connection. The probes
/// record which endpoint the handler dials and never open a socket.
/// </summary>
public sealed class GitHubMappingHttpClientTests
{
    private const string ProxyHost = "proxy.example.test";
    private const int ProxyPort = 7890;

    private static IConfiguration ProxyConfiguration(string? address) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["GitHubMappings:HttpsProxy"] = address })
        .Build();

    private static readonly IConfiguration _configured = ProxyConfiguration($"http://{ProxyHost}:{ProxyPort}");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyKeyKeepsTheDefaultSystemProxy(string? address)
    {
        using var handler = GitHubMappingHttpClient.CreateHandler(ProxyConfiguration(address));

        Assert.True(handler.UseProxy);
        Assert.Null(handler.Proxy);
    }

    [Theory]
    [InlineData("github.com")]
    [InlineData("api.github.com")]
    [InlineData("codeload.github.com")]
    [InlineData("raw.githubusercontent.com")]
    [InlineData("objects.githubusercontent.com")]
    [InlineData("release-assets.githubusercontent.com")]
    [InlineData("future-assets.githubusercontent.com")]
    [InlineData("GITHUB.COM.")]
    public async Task GitHubHostsOverHttpsGoThroughTheProxy(string host)
    {
        var observed = await FirstConnectionAsync(new Uri("https://" + host + "/"));

        Assert.Equal(ProxyHost, observed.Host);
        Assert.Equal(ProxyPort, observed.Port);
    }

    [Theory]
    [InlineData("xz.pphimalayanrt.com")]
    [InlineData("st.dl.eccdnx.com")]
    [InlineData("dl.steam.clngaa.com")]
    [InlineData("dl1.steam.clngaa.com")]
    [InlineData("cache1.steamcontent.com")]
    [InlineData("api.steampowered.com")]
    [InlineData("store.steampowered.com")]
    [InlineData("lancache-cache")]
    [InlineData("steam-daemon-persistent")]
    [InlineData("127.0.0.1")]
    [InlineData("github.com.attacker.invalid")]
    [InlineData("notgithub.com")]
    [InlineData("notgithubusercontent.com")]
    [InlineData("example.com")]
    public async Task OtherHttpsHostsConnectDirectly(string host)
    {
        var observed = await FirstConnectionAsync(new Uri("https://" + host + "/"));

        Assert.Equal(host, observed.Host);
        Assert.Equal(443, observed.Port);
    }

    [Theory]
    [InlineData("http://github.com/", "github.com", 80)]
    [InlineData("https://github.com:8443/", "github.com", 8443)]
    [InlineData("http://xz.pphimalayanrt.com/", "xz.pphimalayanrt.com", 80)]
    [InlineData("http://lancache-cache/", "lancache-cache", 80)]
    public async Task PlainHttpAndOtherPortsConnectDirectly(string target, string expectedHost, int expectedPort)
    {
        var observed = await FirstConnectionAsync(new Uri(target));

        Assert.Equal(expectedHost, observed.Host);
        Assert.Equal(expectedPort, observed.Port);
    }

    [Fact]
    public void ProxyDecidesEachDestinationOnItsOwn()
    {
        using var handler = GitHubMappingHttpClient.CreateHandler(_configured);
        var proxy = Assert.IsAssignableFrom<IWebProxy>(handler.Proxy);

        Assert.False(proxy.IsBypassed(new Uri("https://release-assets.githubusercontent.com/file")));
        Assert.True(proxy.IsBypassed(new Uri("https://cache1.steamcontent.com/file")));
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com/file", ProxyHost, ProxyPort)]
    [InlineData("https://cache1.steamcontent.com/file", "cache1.steamcontent.com", 443)]
    public async Task RedirectTargetIsDecidedAgain(string location, string expectedHost, int expectedPort)
    {
        var connections = new List<DnsEndPoint>();
        using var handler = GitHubMappingHttpClient.CreateHandler(_configured);
        handler.ConnectCallback = (context, _) =>
        {
            connections.Add(context.DnsEndPoint);
            if (connections.Count == 1)
            {
                var response = "HTTP/1.1 302 Found\r\nLocation: " + location
                    + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                return ValueTask.FromResult<Stream>(new RedirectResponseStream(response));
            }
            return ValueTask.FromException<Stream>(new IOException("Redirect destination recorded; connection not opened"));
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://github.com/redirect"));

        Assert.True(connections.Count >= 2);
        Assert.Equal("github.com", connections[0].Host);
        Assert.Equal(expectedHost, connections[^1].Host);
        Assert.Equal(expectedPort, connections[^1].Port);
    }

    [Theory]
    [InlineData("http://user:pass@proxy:3128", "user", "pass")]
    [InlineData("http://user@proxy:3128", "user", "")]
    [InlineData("http://user:@proxy:3128", "user", "")]
    [InlineData("http://us%40er:p%3Ass@proxy:3128", "us@er", "p:ss")]
    public void ProxyUserAndPasswordBecomeProxyCredentials(string address, string expectedUser, string expectedPassword)
    {
        using var handler = GitHubMappingHttpClient.CreateHandler(ProxyConfiguration(address));
        var proxy = Assert.IsAssignableFrom<IWebProxy>(handler.Proxy);

        var credential = Assert.IsType<NetworkCredential>(proxy.Credentials);
        Assert.Equal(expectedUser, credential.UserName);
        Assert.Equal(expectedPassword, credential.Password);
    }

    [Fact]
    public void ProxyWithoutUserNameHasNoCredentials()
    {
        using var handler = GitHubMappingHttpClient.CreateHandler(_configured);

        Assert.Null(Assert.IsAssignableFrom<IWebProxy>(handler.Proxy).Credentials);
    }

    [Theory]
    [InlineData("socks5://proxy:1080")]
    [InlineData("proxy:3128")]
    [InlineData("not a url")]
    public void NonHttpProxyAddressThrows(string address)
    {
        Assert.Throws<ArgumentException>(() => GitHubMappingHttpClient.CreateHandler(ProxyConfiguration(address)));
    }

    private static async Task<DnsEndPoint> FirstConnectionAsync(Uri target)
    {
        DnsEndPoint? observed = null;
        using var handler = GitHubMappingHttpClient.CreateHandler(_configured);
        handler.ConnectCallback = (context, _) =>
        {
            observed = context.DnsEndPoint;
            return ValueTask.FromException<Stream>(new IOException("Endpoint recorded; connection not opened"));
        };
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(target));

        return Assert.IsType<DnsEndPoint>(observed);
    }

    /// <summary>Answers the first request with a fixed response and discards what the client writes.</summary>
    private sealed class RedirectResponseStream(string response) : Stream
    {
        private readonly MemoryStream _response = new(Encoding.ASCII.GetBytes(response));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _response.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _response.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _response.Dispose();
            base.Dispose(disposing);
        }
    }
}
