using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Docker.DotNet;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LancacheManager.Tests;

/// <summary>
/// The domain list's source names the repository and branch the list came from. After the person
/// points CACHE_DOMAINS_REPO and CACHE_DOMAINS_BRANCH at another list, the list held in memory, the
/// copy saved on disk, and the commit history that dates its names must still name that same source.
/// </summary>
public sealed class CacheDomainsSourceChangeTests : IDisposable
{
    private const string DefaultRepo = "https://github.com/uklans/cache-domains.git";
    private const string DefaultBranch = "master";
    private const string OtherRepo = "https://github.com/example/other-domains.git";
    private const string OtherBranch = "main";
    private const string DefaultArchiveUrl = "https://github.com/uklans/cache-domains/archive/master.tar.gz";
    private const string OtherArchiveUrl = "https://github.com/example/other-domains/archive/main.tar.gz";
    private const string DefaultCommitsUrl = "https://api.github.com/repos/uklans/cache-domains/commits";
    private const string OtherCommitsUrl = "https://api.github.com/repos/example/other-domains/commits";

    private const string DefaultListDomain = "default.steamcontent.com";
    private const string OtherListDomain = "other.steamcontent.com";
    private const string FailingName = "new.example.net";
    private const string KnownName = "known.example.net";

    private static readonly DateTime _addedInDefaultUtc = new(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), "cache-domains-source-change-" + Guid.NewGuid().ToString("N"));
    private readonly CacheDomainsAddedDatesTests.GitHubHandler _handler = new();
    private readonly CacheDomainsTestEnvironment _environment = new();
    private readonly CapturingLogger<CacheDomainsService> _logger = new();
    private bool _otherArchiveAnswers = true;

    public CacheDomainsSourceChangeTests()
    {
        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(url switch
        {
            DefaultArchiveUrl => CacheDomainsTestEnvironment.ArchiveResponse(DefaultListDomain),
            OtherArchiveUrl when _otherArchiveAnswers => CacheDomainsTestEnvironment.ArchiveResponse(OtherListDomain),
            _ => null
        });
        _handler.Answers[$"{DefaultCommitsUrl}?sha={DefaultBranch}"] = JsonSerializer.Serialize(new[]
        {
            CacheDomainsAddedDatesTests.Commit("d2", "2026-11-01T10:00:00Z"),
            CacheDomainsAddedDatesTests.Commit("d1", "2026-10-01T10:00:00Z")
        });
        _handler.Answers[$"{DefaultCommitsUrl}/d2"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -1 +1,2 @@\n+" + FailingName));
        _handler.Answers[$"{DefaultCommitsUrl}/d1"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -0,0 +1 @@\n+" + KnownName));
        _handler.Answers[$"{OtherCommitsUrl}?sha={OtherBranch}"] = JsonSerializer.Serialize(new[]
        {
            CacheDomainsAddedDatesTests.Commit("o2", "2025-05-05T10:00:00Z"),
            CacheDomainsAddedDatesTests.Commit("o1", "2025-04-01T10:00:00Z")
        });
        _handler.Answers[$"{OtherCommitsUrl}/o2"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -1 +1,2 @@\n+" + FailingName));
        _handler.Answers[$"{OtherCommitsUrl}/o1"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -0,0 +1 @@\n+" + KnownName));
    }

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData("held list")]
    [InlineData("saved copy after a restart")]
    [InlineData("added dates")]
    public async Task AfterTheRepoAndBranchChange_TheListIsNeverShownAsTheOtherSourcesAsync(string member)
    {
        CacheDomainsService service = NewService();
        CacheDomainsList first = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal([DefaultListDomain], Assert.Single(first.Services).Domains);

        // The person points the LANCache settings at another list.
        _environment.Repo = OtherRepo;
        _environment.Branch = OtherBranch;

        if (member == "held list")
        {
            CacheDomainsList list = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
            AssertSourceNamesTheList(member, list, service.GetCurrentSource());
        }
        else if (member == "saved copy after a restart")
        {
            _environment.NoFetch = "true";
            CacheDomainsService restarted = NewService();
            CacheDomainsList list = (await restarted.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
            AssertSourceNamesTheList(member, list, restarted.GetCurrentSource());
        }
        else
        {
            // The other list cannot be fetched, so the sweep still checks the list it holds and dates
            // that list's failing names.
            _otherArchiveAnswers = false;
            (CacheDomainsList list, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
            Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(
                [FailingName], [KnownName], source, CancellationToken.None);

            Assert.Equal(DefaultRepo, SourceOf(list));
            Assert.False(
                dates.TryGetValue(FailingName, out DateTime added) && added != _addedInDefaultUtc,
                $"{member}: the held list came from {DefaultRepo}@{DefaultBranch}, but {FailingName} is dated {added:O}"
                + $" from the history of {OtherRepo}@{OtherBranch}, not {_addedInDefaultUtc:O} from the list's own history.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhileDockerIsUnread_TheSavedListStaysAndNothingIsFetchedAsync(bool restarted)
    {
        CacheDomainsService service = await SaveTheOtherListAsync();
        ForgetTheSource("CACHE_DOMAINS_REPO", "CACHE_DOMAINS_BRANCH", "NOFETCH");
        if (restarted)
        {
            service = NewService();
        }

        (CacheDomainsList list, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);

        Assert.Equal([OtherListDomain], Assert.Single(list.Services).Domains);
        Assert.Equal(OtherRepo, source.RepoUrl);
        Assert.Empty(_handler.Requests);
        Assert.Single(_logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("Docker could not be read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CACHE_DOMAINS_REPO")]
    [InlineData("CACHE_DOMAINS_BRANCH")]
    [InlineData("NOFETCH")]
    public async Task RefreshWithOneValueUnread_IsRefusedAndWorksOnceDockerAnswersAsync(string unreadKey)
    {
        CacheDomainsService service = await SaveTheOtherListAsync();
        ForgetTheSource(unreadKey);

        CacheDomainsRefreshOutcome refused = await service.RefreshDomainsAsync(CancellationToken.None);

        Assert.False(refused.Success);
        Assert.Equal("errors.prefill.dockerUnavailable", refused.BlockedStageKey);
        Assert.Equal([OtherListDomain], Assert.Single(refused.Domains.Services).Domains);
        Assert.Empty(_handler.Requests);
        Assert.Equal(["NOFETCH"], _environment.RereadKeys);

        _environment.UnreadKeys.Clear();
        _environment.Repo = OtherRepo;
        _environment.Branch = OtherBranch;
        CacheDomainsRefreshOutcome refreshed = await service.RefreshDomainsAsync(CancellationToken.None);

        Assert.True(refreshed.Success);
        Assert.Equal([OtherArchiveUrl], _handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhileDockerIsUnreadWithoutASavedList_TheListIsFetchedAsync(bool refresh)
    {
        ForgetTheSource("CACHE_DOMAINS_REPO", "CACHE_DOMAINS_BRANCH", "NOFETCH");
        CacheDomainsService service = NewService();

        if (refresh)
        {
            Assert.True((await service.RefreshDomainsAsync(CancellationToken.None)).Success);
        }

        CacheDomainsList list = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal(DefaultRepo, SourceOf(list));
        Assert.Contains(DefaultArchiveUrl, _handler.Requests);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(OtherRepo, false)]
    public async Task WhileTheDnsContainerIsUnread_TheCacheContainersRepoIsNotTakenAsync(string? envFileRepo, bool unread)
    {
        await SaveTheOtherListAsync();
        await using LancacheEnvironmentSourceCancelTests.FakeDockerEngine docker =
            await LancacheEnvironmentSourceCancelTests.FakeDockerEngine.StartAsync();
        docker.Answer = true;
        docker.ContainersListJson =
            """[{"Id":"cache1","Names":["/lancache"],"Image":"lancachenet/monolithic:latest","State":"running"},{"Id":"dns1","Names":["/lancache-dns"],"Image":"lancachenet/lancache-dns:latest","State":"running"}]""";
        docker.InspectJson = id => id == "cache1"
            ? "{\"Id\":\"cache1\",\"Config\":{\"Env\":[\"CACHE_DOMAINS_REPO=" + DefaultRepo + "\"]}}"
            : "this reply is not JSON";
        using DockerClient dockerClient = new DockerClientConfiguration(docker.Address).CreateClient();
        LancacheEnvironmentSource source = NewDockerSource(dockerClient, envFileRepo);

        EnvValueResult repo = await source.GetValueAsync("CACHE_DOMAINS_REPO", CancellationToken.None);
        CacheDomainsService service = _environment.NewService(_rootDirectory, _handler, _logger, source: source);
        CacheDomainsList list = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;

        Assert.Equal(envFileRepo, repo.Value);
        Assert.Equal(unread, repo.DockerUnread);
        Assert.Equal([OtherListDomain], Assert.Single(list.Services).Domains);
        Assert.DoesNotContain(DefaultArchiveUrl, _handler.Requests);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(SocketError.AccessDenied, false)]
    [InlineData(SocketError.ConnectionRefused, true)]
    public async Task OnlyADockerThatShouldAnswer_CountsAsUnreadAsync(SocketError? connectError, bool unread)
    {
        await SaveTheOtherListAsync();
        using StubHttpMessageHandler noConnection = new((_, _) => throw new HttpRequestException(
            "Connection failed", new SocketException((int)connectError.GetValueOrDefault())));
        using HttpClient dockerHttp = new(noConnection);
        using DockerClient dockerClient = new DockerClientConfiguration(new Uri("http://docker.invalid")).CreateClient();
        typeof(DockerClient)
            .GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(dockerClient, dockerHttp);
        LancacheEnvironmentSource source = NewDockerSource(connectError is null ? null : dockerClient, envFileRepo: null);

        EnvValueResult repo = await source.GetValueAsync("CACHE_DOMAINS_REPO", CancellationToken.None);
        CacheDomainsService service = _environment.NewService(_rootDirectory, _handler, _logger, source: source);
        CacheDomainsList list = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;

        Assert.Equal(unread, repo.DockerUnread);
        Assert.Equal(unread ? OtherRepo : DefaultRepo, SourceOf(list));
    }

    /// <summary>Fetches the list of the other source, so it is held in memory and saved on disk, then forgets the requests.</summary>
    private async Task<CacheDomainsService> SaveTheOtherListAsync()
    {
        _environment.Repo = OtherRepo;
        _environment.Branch = OtherBranch;
        CacheDomainsService service = NewService();
        CacheDomainsList list = (await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
        Assert.Equal([OtherListDomain], Assert.Single(list.Services).Domains);
        _handler.Requests.Clear();
        return service;
    }

    /// <summary>Docker no longer names the source, and these keys are the ones it was not read for.</summary>
    private void ForgetTheSource(params string[] unreadKeys)
    {
        _environment.Repo = null;
        _environment.Branch = null;
        _environment.UnreadKeys.UnionWith(unreadKeys);
    }

    private static LancacheEnvironmentSource NewDockerSource(DockerClient? dockerClient, string? envFileRepo)
    {
        // The other branch stands in the .env file beside the repository, so both name one source.
        ILancacheEnvFileReader envFile = CacheScanGateHarness.CreateProxy<ILancacheEnvFileReader>((method, args) =>
            method.Name == nameof(ILancacheEnvFileReader.TryGetValue) && envFileRepo is not null
                ? args![0] switch { "CACHE_DOMAINS_REPO" => envFileRepo, "CACHE_DOMAINS_BRANCH" => OtherBranch, "NOFETCH" => "false", _ => null }
                : null);
        return LancacheEnvironmentSourceCancelTests.NewSource(dockerClient, envFile);
    }

    private CacheDomainsService NewService() => _environment.NewService(_rootDirectory, _handler, _logger);

    /// <summary>The repository whose list <paramref name="list"/> is, told by the one domain each
    /// archive serves, or null when the list holds neither.</summary>
    private static string? SourceOf(CacheDomainsList list)
    {
        List<string> domains = list.Services.SelectMany(service => service.Domains).ToList();
        return domains.Contains(DefaultListDomain) ? DefaultRepo
            : domains.Contains(OtherListDomain) ? OtherRepo
            : null;
    }

    private static void AssertSourceNamesTheList(string member, CacheDomainsList list, DomainsSource source)
    {
        string? listRepo = SourceOf(list);
        string? listBranch = listRepo == DefaultRepo ? DefaultBranch : listRepo == OtherRepo ? OtherBranch : null;
        Assert.True(
            listRepo is null || (source.RepoUrl == listRepo && source.Branch == listBranch),
            $"{member}: the list from {listRepo}@{listBranch} is shown as {source.RepoUrl}@{source.Branch}"
            + $" (fromCache {source.FromCache}, error '{source.Error}').");
    }
}
