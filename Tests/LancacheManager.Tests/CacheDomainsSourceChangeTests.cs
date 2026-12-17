using System.Text.Json;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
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
