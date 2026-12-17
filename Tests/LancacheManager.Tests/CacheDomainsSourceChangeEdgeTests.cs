using System.Net;
using System.Text.Json;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Xunit;

namespace LancacheManager.Tests;

/// <summary>
/// Covers repository and branch changes across the cache-domains backoff timers, optional
/// <c>source.json</c> persistence, and NOFETCH source labeling.
/// </summary>
public sealed class CacheDomainsSourceChangeEdgeTests : IDisposable
{
    private const string RepoA = "https://github.com/uklans/cache-domains.git";
    private const string BranchA = "master";
    private const string RepoB = "https://github.com/example/other-domains.git";
    private const string BranchB = "main";
    private const string ArchiveUrlA = "https://github.com/uklans/cache-domains/archive/master.tar.gz";
    private const string ArchiveUrlB = "https://github.com/example/other-domains/archive/main.tar.gz";
    private const string CommitsUrlA = "https://api.github.com/repos/uklans/cache-domains/commits";
    private const string CommitsUrlB = "https://api.github.com/repos/example/other-domains/commits";

    private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), "cache-domains-source-edges-" + Guid.NewGuid().ToString("N"));
    private readonly CacheDomainsAddedDatesTests.GitHubHandler _handler = new();
    private readonly CacheDomainsTestEnvironment _environment = new();
    private readonly CapturingLogger<CacheDomainsService> _logger = new();
    private readonly MutableClock _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task FailedFetchBackoffOnOldRepo_DoesNotBlockNewRepoAsync()
    {
        bool failA = false;
        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(url switch
        {
            ArchiveUrlA when !failA => CacheDomainsTestEnvironment.ArchiveResponse("a.steamcontent.com"),
            ArchiveUrlA => new HttpResponseMessage(HttpStatusCode.Forbidden),
            ArchiveUrlB => CacheDomainsTestEnvironment.ArchiveResponse("b.steamcontent.com"),
            _ => null
        });

        CacheDomainsService service = NewService();
        CacheDomainsList initial = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal(["a.steamcontent.com"], Assert.Single(initial.Services).Domains);

        _clock.UtcNow += TimeSpan.FromHours(25);
        failA = true;
        CacheDomainsList failedReload = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal(["a.steamcontent.com"], Assert.Single(failedReload.Services).Domains);
        Assert.NotNull(service.GetCurrentSource().Error);

        _environment.Repo = RepoB;
        _environment.Branch = BranchB;
        CacheDomainsList switched = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal(["b.steamcontent.com"], Assert.Single(switched.Services).Domains);
        DomainsSource source = service.GetCurrentSource();
        Assert.Equal(RepoB, source.RepoUrl);
        Assert.Equal(BranchB, source.Branch);
        Assert.False(source.FromCache);
        Assert.Null(source.Error);
    }

    [Fact]
    public async Task ColdStartHistoryFailureOnOldRepo_DoesNotBlockNewRepoHistoryAsync()
    {
        var addedInBUtc = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(
            url == $"{CommitsUrlA}?sha={BranchA}" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null);
        _handler.Answers[$"{CommitsUrlB}?sha={BranchB}"] = JsonSerializer.Serialize(new[]
        {
            CacheDomainsAddedDatesTests.Commit("b2", "2026-11-20T10:00:00Z"),
            CacheDomainsAddedDatesTests.Commit("b1", "2026-10-01T10:00:00Z")
        });
        _handler.Answers[$"{CommitsUrlB}/b2"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -1 +1,2 @@\n+new.example.net"));
        _handler.Answers[$"{CommitsUrlB}/b1"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -0,0 +1 @@\n+known.example.net"));

        CacheDomainsService service = NewService();
        var sourceA = new DomainsSource { RepoUrl = RepoA, Branch = BranchA };
        var sourceB = new DomainsSource { RepoUrl = RepoB, Branch = BranchB };
        Dictionary<string, DateTime> failed = await service.GetAddedDatesAsync(["new.example.net"], ["known.example.net"], sourceA, CancellationToken.None);
        Assert.Empty(failed);

        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(["new.example.net"], ["known.example.net"], sourceB, CancellationToken.None);
        Assert.Equal(addedInBUtc, dates["new.example.net"]);
    }

    [Fact]
    public async Task MalformedSourceJsonOnDisk_StillLoadsValidManifestWithUnknownSourceAsync()
    {
        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(
            url == ArchiveUrlA ? CacheDomainsTestEnvironment.ArchiveResponse("a.steamcontent.com") : null);

        CacheDomainsService first = NewService();
        await first.GetDomainsAsync(forceRefresh: false, CancellationToken.None);

        string domainsDir = Path.Combine(_rootDirectory, "cache-domains");
        string listDir = Path.Combine(domainsDir, File.ReadAllText(Path.Combine(domainsDir, "current.txt")).Trim());
        File.WriteAllText(Path.Combine(listDir, "source.json"), "{not-valid-json");

        _environment.NoFetch = "true";
        _environment.Repo = RepoB;
        _environment.Branch = BranchB;
        CacheDomainsService restarted = NewService();
        (CacheDomainsList loaded, DomainsSource source) = await restarted.GetDomainsAsync(forceRefresh: false, CancellationToken.None);

        Assert.Equal(["a.steamcontent.com"], Assert.Single(loaded.Services).Domains);
        Assert.Equal(string.Empty, source.RepoUrl);
        Assert.Equal(string.Empty, source.Branch);
        Assert.True(source.FromCache);
        Assert.Null(source.Error);
        Assert.Equal(string.Empty, restarted.GetCurrentSource().RepoUrl);
        Assert.Equal(string.Empty, restarted.GetCurrentSource().Branch);
    }

    [Fact]
    public async Task FreshDiskCopyWithoutSourceJson_FetchesConfiguredRepoOnNextAutomaticLoadAsync()
    {
        string domainsDir = Path.Combine(_rootDirectory, "cache-domains");
        Directory.CreateDirectory(domainsDir);
        string manifestPath = Path.Combine(domainsDir, "cache_domains.json");
        await File.WriteAllTextAsync(
            manifestPath,
            """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}""");
        await File.WriteAllTextAsync(Path.Combine(domainsDir, "steam.txt"), "legacy.steamcontent.com\n");
        File.SetLastWriteTimeUtc(manifestPath, _clock.UtcNow.UtcDateTime - TimeSpan.FromMinutes(10));

        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(
            url == ArchiveUrlA ? CacheDomainsTestEnvironment.ArchiveResponse("fresh.steamcontent.com") : null);

        _environment.NoFetch = "true";
        CacheDomainsService service = NewService();
        (CacheDomainsList primed, DomainsSource primedSource) = await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
        Assert.Equal(["legacy.steamcontent.com"], Assert.Single(primed.Services).Domains);
        Assert.Equal(string.Empty, primedSource.RepoUrl);
        Assert.Equal(string.Empty, primedSource.Branch);
        Assert.Empty(_handler.Requests);

        _environment.NoFetch = null;
        (CacheDomainsList fetched, DomainsSource fetchedSource) = await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
        Assert.Single(_handler.Requests);
        Assert.Equal(ArchiveUrlA, _handler.Requests[0]);
        Assert.Equal(["fresh.steamcontent.com"], Assert.Single(fetched.Services).Domains);
        Assert.Equal(RepoA, fetchedSource.RepoUrl);
        Assert.Equal(BranchA, fetchedSource.Branch);
        Assert.False(fetchedSource.FromCache);
        Assert.Null(fetchedSource.Error);
    }

    [Fact]
    public async Task NofetchWithChangedRepo_KeepsCachedSourceWithNullErrorAsync()
    {
        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(
            url == ArchiveUrlA ? CacheDomainsTestEnvironment.ArchiveResponse("a.steamcontent.com") : null);

        CacheDomainsService service = NewService();
        await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);

        _environment.NoFetch = "true";
        _environment.Repo = RepoB;
        _environment.Branch = BranchB;
        CacheDomainsList held = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal(["a.steamcontent.com"], Assert.Single(held.Services).Domains);
        DomainsSource heldSource = service.GetCurrentSource();
        Assert.Equal(RepoA, heldSource.RepoUrl);
        Assert.Equal(BranchA, heldSource.Branch);
        Assert.True(heldSource.NoFetch);
        Assert.True(heldSource.FromCache);
        Assert.Null(heldSource.Error);

        CacheDomainsService restarted = NewService();
        CacheDomainsList fromDisk = (await restarted.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal(["a.steamcontent.com"], Assert.Single(fromDisk.Services).Domains);
        DomainsSource diskSource = restarted.GetCurrentSource();
        Assert.Equal(RepoA, diskSource.RepoUrl);
        Assert.Equal(BranchA, diskSource.Branch);
        Assert.True(diskSource.NoFetch);
        Assert.True(diskSource.FromCache);
        Assert.Null(diskSource.Error);
    }

    [Fact]
    public async Task SwitchingBackToCachedRepoAfterFailedFetch_ClearsErrorWithoutRefetchingAsync()
    {
        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(url switch
        {
            ArchiveUrlA => CacheDomainsTestEnvironment.ArchiveResponse("a.steamcontent.com"),
            ArchiveUrlB => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => null
        });

        CacheDomainsService service = NewService();
        await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
        Assert.Single(_handler.Requests);

        _environment.Repo = RepoB;
        _environment.Branch = BranchB;
        await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(RepoA, service.GetCurrentSource().RepoUrl);
        Assert.NotNull(service.GetCurrentSource().Error);

        _environment.Repo = RepoA;
        _environment.Branch = BranchA;
        await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(RepoA, service.GetCurrentSource().RepoUrl);
        Assert.Null(service.GetCurrentSource().Error);
    }

    private CacheDomainsService NewService() => _environment.NewService(_rootDirectory, _handler, _logger, _clock);
}
