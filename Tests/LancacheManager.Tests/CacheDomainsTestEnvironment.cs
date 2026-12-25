using System.Net;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;

namespace LancacheManager.Tests;

/// <summary>Supplies NOFETCH, CACHE_DOMAINS_REPO and CACHE_DOMAINS_BRANCH as the test sets them;
/// unset, the service uses its default GitHub repository and branch. A read of <see cref="SlowKey"/>
/// waits until the reader gives up on it and then fails; a read of <see cref="LateKey"/> waits as
/// long and then answers. Shared by the CacheDomainsService test classes.</summary>
internal sealed class CacheDomainsTestEnvironment : ILancacheEnvironmentSource
{
    public string? NoFetch { get; set; }

    public string? Repo { get; set; }

    public string? Branch { get; set; }

    public string? SlowKey { get; set; }

    public string? LateKey { get; set; }

    /// <summary>The keys Docker was not read for; one that has a value stands in the .env file and is known.</summary>
    public HashSet<string> UnreadKeys { get; } = [];

    /// <summary>The keys that were read with the order to ask Docker again after a failed read.</summary>
    public List<string> RereadKeys { get; } = [];

    public Task<EnvValueResult> GetValueAsync(string key, bool rereadAfterFailure, CancellationToken cancellationToken)
    {
        if (rereadAfterFailure)
        {
            RereadKeys.Add(key);
        }

        return GetValueAsync(key, cancellationToken);
    }

    public async Task<EnvValueResult> GetValueAsync(string key, CancellationToken cancellationToken)
    {
        if (key == SlowKey)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (key == LateKey)
        {
            var readerGaveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (cancellationToken.Register(() => readerGaveUp.TrySetResult()))
            {
                await readerGaveUp.Task;
            }
        }

        string? value = key switch
        {
            "NOFETCH" => NoFetch,
            "CACHE_DOMAINS_REPO" => Repo,
            "CACHE_DOMAINS_BRANCH" => Branch,
            _ => null
        };
        return new EnvValueResult
        {
            Value = value,
            Source = EnvValueSource.EnvFile,
            DockerUnread = value is null && UnreadKeys.Contains(key)
        };
    }

    /// <summary>A service that keeps its data under <paramref name="rootDirectory"/>, reads this
    /// environment, or <paramref name="source"/> when the test gives one, and sends every request to
    /// <paramref name="handler"/>.</summary>
    public CacheDomainsService NewService(
        string rootDirectory,
        HttpMessageHandler handler,
        CapturingLogger<CacheDomainsService> logger,
        TimeProvider? clock = null,
        ILancacheEnvironmentSource? source = null)
    {
        IPathResolver paths = CacheScanGateHarness.CreateProxy<IPathResolver>((method, _) =>
            method.Name == nameof(IPathResolver.GetDataDirectory) ? rootDirectory : null);

        return new CacheDomainsService(
            logger,
            paths,
            DispatchProxy.Create<ILancacheEnvFileReader, NullReturningProxy>(),
            source ?? this,
            new SingleHandlerHttpClients(handler),
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            clock ?? TimeProvider.System);
    }

    /// <summary>Builds a gzipped tarball as GitHub serves a branch, with every file under a
    /// "{repo}-{branch}/" folder.</summary>
    internal static byte[] Archive(params (string Name, string Content)[] files)
    {
        using var archive = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(archive, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
        using (var writer = new System.Formats.Tar.TarWriter(gzip))
        {
            foreach ((string name, string content) in files)
            {
                writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "cache-domains-master/" + name)
                {
                    DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content))
                });
            }
        }

        return archive.ToArray();
    }

    /// <summary>Wraps a one-service Steam archive in an HTTP 200 response.</summary>
    internal static HttpResponseMessage ArchiveResponse(string steamDomain) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", steamDomain + "\n")))
    };
}
