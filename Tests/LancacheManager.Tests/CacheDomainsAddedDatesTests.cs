using System.Diagnostics;
using System.Net;
using System.Text.Json;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Xunit;

namespace LancacheManager.Tests;

/// <summary>
/// Covers how <see cref="CacheDomainsService.GetAddedDatesAsync"/> dates failing names from the
/// domain list's GitHub history: only names added after the newest commit whose names the DNS server
/// sends to the cache get a date, a line moved inside a file is not new, and a lookup that fails or
/// runs too long gives no date and waits before asking again. The history is the uklans one around
/// the Nintendo, Xbox and Blur additions of 2026-10-30.
/// </summary>
public sealed class CacheDomainsAddedDatesTests : IDisposable
{
    private const string CommitsUrl = "https://api.github.com/repos/uklans/cache-domains/commits";
    private const string ArchiveUrl = "https://github.com/uklans/cache-domains/archive/master.tar.gz";

    private static readonly DateTime _blurAddedUtc = new(2026, 10, 30, 18, 31, 41, DateTimeKind.Utc);
    private static readonly DateTime _nintendoAddedUtc = new(2026, 10, 30, 17, 55, 58, DateTimeKind.Utc);

    private static readonly string[] _nintendoAdded =
    [
        "*.hac.p01.d4c.nintendo.net",
        "*.hac.p01.eshop.nintendo.net",
        "samurai-wup.cdn.nintendo.net",
        "kanzashi-wup.cdn.nintendo.net",
        "*.ctr.shop.nintendo.net",
        "*.cdn.c.shop.nintendowifi.net",
        "*.cdn.t.shop.nintendowifi.net",
        "*.cdn.shop.wii.com"
    ];

    private static readonly string[] _xboxAdded = ["download.xbox.com", "download.xbox.com.edgesuite.net"];

    private const string MovedNintendoName = "ecs-lp1.hac.shop.nintendo.net";
    private const string KnownXboxName = "assets1.xboxlive.com.edgesuite.net";
    private const string OlderFailingName = "epicgames-download1.akamaized.net";

    private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), "cache-domains-dates-" + Guid.NewGuid().ToString("N"));
    private readonly GitHubHandler _handler = new();
    private readonly CacheDomainsTestEnvironment _environment = new();
    private readonly CapturingLogger<CacheDomainsService> _logger = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));

    public CacheDomainsAddedDatesTests()
    {
        _handler.Answers[$"{CommitsUrl}?sha=master"] = JsonSerializer.Serialize(new object[]
        {
            Commit("c300", "2026-11-01T19:58:51Z"),
            Commit("c298", "2026-10-30T18:31:41Z"),
            Commit("c299", "2026-10-30T17:55:58Z"),
            Commit("c296", "2026-10-12T11:05:57Z"),
            Commit("c295", "2025-09-07T07:48:40Z")
        });
        _handler.Answers[$"{CommitsUrl}/c300"] = Files(("windowsupdates.txt", "@@ -1,3 +1,2 @@\n dl.delivery.mp.microsoft.com\n-tlu.dl.delivery.mp.microsoft.com\n"));
        _handler.Answers[$"{CommitsUrl}/c298"] = Files(
            ("blur.txt", "@@ -0,0 +1 @@\n+blur-updates.lanparty.fyi"),
            ("cache_domains.json", "@@ -10,6 +10,11 @@\n+    {\n+      \"name\": \"blur\",\n+      \"domain_files\": [\"blur.txt\"]\n+    },"));
        _handler.Answers[$"{CommitsUrl}/c299"] = Files(
            ("nintendo.txt",
                "@@ -1,11 +1,29 @@\n+# Nintendo Switch 2\n+*.hac.p01.d4c.nintendo.net\n+*.hac.p01.eshop.nintendo.net\n+\n+# Nintendo Switch\n *.hac.lp1.d4c.nintendo.net\n+ecs-lp1.hac.shop.nintendo.net\n+\n *.wup.eshop.nintendo.net\n-ecs-lp1.hac.shop.nintendo.net\n+samurai-wup.cdn.nintendo.net\n+kanzashi-wup.cdn.nintendo.net\n+\n+# Nintendo 3DS\n+*.ctr.shop.nintendo.net\n+*.cdn.c.shop.nintendowifi.net\n+\n+# Nintendo DSi\n+*.cdn.t.shop.nintendowifi.net\n+\n+# Nintendo Wii\n+*.cdn.shop.wii.com\n\\ No newline at end of file"),
            ("xboxlive.txt", "@@ -6,3 +6,7 @@ xbox-mbr.xboxlive.com\n assets1.xboxlive.com.edgesuite.net\n+\n+# Xbox 360 content\n+download.xbox.com\n+download.xbox.com.edgesuite.net\n\\ No newline at end of file"));
        _handler.Answers[$"{CommitsUrl}/c296"] = Files(("xboxlive.txt", "@@ -5,2 +5,3 @@\n xvcf2.xboxlive.com\n+assets1.xboxlive.com.edgesuite.net"));
        _handler.Answers[$"{CommitsUrl}/c295"] = Files(("epicgames.txt", "@@ -1,2 +1,3 @@\n+epicgames-download1.akamaized.net"));
    }

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task NamesAddedAfterTheNewestKnownCommit_GetTheirCommitDate()
    {
        var failing = _nintendoAdded.Concat(_xboxAdded)
            .Append("blur-updates.lanparty.fyi")
            .Append(MovedNintendoName)
            .Append(OlderFailingName)
            .ToList();

        CacheDomainsService service = NewService();
        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(failing, [KnownXboxName, "lancache.steamcontent.com"], service.GetCurrentSource(), CancellationToken.None);

        Assert.Equal(_blurAddedUtc, dates["blur-updates.lanparty.fyi"]);
        foreach (var name in _nintendoAdded.Concat(_xboxAdded))
        {
            Assert.Equal(_nintendoAddedUtc, dates[name]);
        }
        Assert.Equal(11, dates.Count);
        Assert.False(dates.ContainsKey(MovedNintendoName), "a line moved inside nintendo.txt was dated as new");
        Assert.False(dates.ContainsKey(OlderFailingName), "a name older than the newest known commit was dated");
        Assert.DoesNotContain($"{CommitsUrl}/c295", _handler.Requests);
    }

    [Fact]
    public async Task SecondLookup_ReadsEachCommitOnce()
    {
        var service = NewService();
        await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        var firstCount = _handler.Requests.Count;

        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);

        Assert.Equal(_blurAddedUtc, dates["blur-updates.lanparty.fyi"]);
        Assert.Equal(firstCount + 1, _handler.Requests.Count);
    }

    [Fact]
    public async Task NoKnownCommitOnThePage_GivesNoDate()
    {
        CacheDomainsService service = NewService();
        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], ["not-on-the-page.example"], service.GetCurrentSource(), CancellationToken.None);

        Assert.Empty(dates);
    }

    [Fact]
    public async Task NoFetch_MakesNoRequest()
    {
        _environment.NoFetch = "true";

        CacheDomainsService service = NewService();
        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);

        Assert.Empty(dates);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task WhileDockerIsUnread_NoDateIsShownAndNothingIsAskedAsync()
    {
        _environment.UnreadKeys.Add("NOFETCH");

        CacheDomainsService service = NewService();
        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);

        Assert.Empty(dates);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"sha":"bad","commit":null}""")]
    [InlineData("""{"sha":"bad","commit":{"committer":null}}""")]
    [InlineData("""{"sha":"bad","commit":{"committer":{"date":5}}}""")]
    public async Task OneWrongCommitAmongThree_LeavesTheDatesOfTheOtherTwoAsync(string wrongCommit)
    {
        _handler.Answers[$"{CommitsUrl}?sha=master"] = "["
            + JsonSerializer.Serialize(Commit("c298", "2026-10-30T18:31:41Z")) + ","
            + wrongCommit + ","
            + JsonSerializer.Serialize(Commit("c299", "2026-10-30T17:55:58Z")) + ","
            + JsonSerializer.Serialize(Commit("c296", "2026-10-12T11:05:57Z")) + "]";

        CacheDomainsService service = NewService();
        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi", _xboxAdded[0]], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);

        Assert.Equal(_blurAddedUtc, dates["blur-updates.lanparty.fyi"]);
        Assert.Equal(_nintendoAddedUtc, dates[_xboxAdded[0]]);
    }

    [Fact]
    public async Task OneWrongFileInACommit_LeavesTheDatesOfTheOtherFilesAsync()
    {
        _handler.Answers[$"{CommitsUrl}/c298"] = """{"files":[null,{"filename":"blur.txt","patch":"@@ -0,0 +1 @@\n+blur-updates.lanparty.fyi"}]}""";

        CacheDomainsService service = NewService();
        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);

        Assert.Equal(_blurAddedUtc, dates["blur-updates.lanparty.fyi"]);
    }

    [Fact]
    public async Task RateLimitedLookup_GivesNoDateAndWaitsBeforeAskingAgain()
    {
        _handler.Status = HttpStatusCode.Forbidden;
        var service = NewService();

        Dictionary<string, DateTime> first = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        _handler.Status = HttpStatusCode.OK;
        Dictionary<string, DateTime> second = await service.GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task TimedOutLookup_WaitsFiveMinutesBeforeAskingAgainAsync()
    {
        _handler.Hang = true;
        CacheDomainsService service = NewService();

        Dictionary<string, DateTime> first = await service
            .GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(first);

        _handler.Hang = false;
        _clock.UtcNow += TimeSpan.FromMinutes(4);
        Dictionary<string, DateTime> stillWaiting = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Empty(stillWaiting);
        Assert.Single(_handler.Requests);

        _clock.UtcNow += TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1);
        Dictionary<string, DateTime> afterWait = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Equal(_blurAddedUtc, afterWait["blur-updates.lanparty.fyi"]);
    }

    [Fact]
    public async Task ConnectionFailureLookup_WaitsFiveMinutesBeforeAskingAgainAsync()
    {
        _handler.OnRequest = (_, _) => throw new HttpRequestException("connection refused");
        CacheDomainsService service = NewService();

        Dictionary<string, DateTime> first = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Empty(first);

        _handler.OnRequest = null;
        _clock.UtcNow += TimeSpan.FromMinutes(4);
        Dictionary<string, DateTime> stillWaiting = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Empty(stillWaiting);
        Assert.Single(_handler.Requests);

        _clock.UtcNow += TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1);
        Dictionary<string, DateTime> afterWait = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Equal(_blurAddedUtc, afterWait["blur-updates.lanparty.fyi"]);
    }

    [Fact]
    public async Task ServerErrorLookup_WaitsFiveMinutesBeforeAskingAgainAsync()
    {
        _handler.Status = HttpStatusCode.ServiceUnavailable;
        CacheDomainsService service = NewService();

        Dictionary<string, DateTime> first = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Empty(first);

        _handler.Status = HttpStatusCode.OK;
        _clock.UtcNow += TimeSpan.FromMinutes(4);
        Dictionary<string, DateTime> stillWaiting = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Empty(stillWaiting);
        Assert.Single(_handler.Requests);

        _clock.UtcNow += TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1);
        Dictionary<string, DateTime> afterWait = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        Assert.Equal(_blurAddedUtc, afterWait["blur-updates.lanparty.fyi"]);
    }

    [Fact]
    public async Task FailedArchiveFetch_DoesNotSuppressAddedDatesAsync()
    {
        _handler.Status = HttpStatusCode.ServiceUnavailable;
        CacheDomainsService service = NewService();

        (_, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: true, CancellationToken.None);

        _handler.Status = HttpStatusCode.OK;
        Dictionary<string, DateTime> dates = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], source, CancellationToken.None);

        Assert.Equal(_blurAddedUtc, dates["blur-updates.lanparty.fyi"]);
    }

    [Fact]
    public async Task RefreshDuringFailingLookup_AllowsNextCheckToAskGitHubAgainAsync()
    {
        byte[] archiveBytes = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", "lancache.steamcontent.com\n"));

        var commitListHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommitList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int commitListRequests = 0;

        _handler.OnRequest = async (url, cancellationToken) =>
        {
            if (url == ArchiveUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) };
            }

            if (url == $"{CommitsUrl}?sha=master" && Interlocked.Increment(ref commitListRequests) == 1)
            {
                commitListHeld.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await releaseCommitList.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return null;
        };

        CacheDomainsService service = NewService();
        Task<Dictionary<string, DateTime>> firstLookup = service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None);
        await commitListHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        CacheDomainsRefreshOutcome refreshOutcome = await service.RefreshDomainsAsync(CancellationToken.None);
        Assert.True(refreshOutcome.Success);

        releaseCommitList.TrySetResult();
        Dictionary<string, DateTime> firstDates = await firstLookup.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(firstDates);

        Dictionary<string, DateTime> nextDates = await service.GetAddedDatesAsync(
            ["blur-updates.lanparty.fyi"], [KnownXboxName], refreshOutcome.Source, CancellationToken.None);
        Assert.Equal(_blurAddedUtc, nextDates["blur-updates.lanparty.fyi"]);
        Assert.Equal(2, _handler.Requests.Count(url => url == $"{CommitsUrl}?sha=master"));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("connection")]
    [InlineData("503")]
    public async Task StaleAutomaticReloadTransientFailure_RetriesAfterFiveMinutesAsync(string failureMode)
    {
        using var testCancel = new CancellationTokenSource();
        CancellationToken cancellationToken = testCancel.Token;
        byte[] initialArchive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", "lancache.steamcontent.com\n"));
        byte[] refreshedArchive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", "refreshed.steamcontent.com\n"));

        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(initialArchive) })
            : Task.FromResult<HttpResponseMessage?>(null);

        CacheDomainsService service = NewService();
        CacheDomainsList initial = (await service.GetDomainsAsync(forceRefresh: false, cancellationToken)).List;
        Assert.Equal(["lancache.steamcontent.com"], Assert.Single(initial.Services).Domains);
        Assert.Equal(1, _handler.Requests.Count(url => url == ArchiveUrl));

        _clock.UtcNow += TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1);
        _handler.OnRequest = (url, _) =>
        {
            if (url != ArchiveUrl)
            {
                return Task.FromResult<HttpResponseMessage?>(null);
            }

            if (failureMode == "timeout")
            {
                throw new OperationCanceledException("request timed out");
            }

            if (failureMode == "connection")
            {
                throw new HttpRequestException("connection refused");
            }

            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        };

        CacheDomainsList failedReload = (await service.GetDomainsAsync(forceRefresh: false, cancellationToken)).List;
        Assert.Equal(["lancache.steamcontent.com"], Assert.Single(failedReload.Services).Domains);
        Assert.Equal(2, _handler.Requests.Count(url => url == ArchiveUrl));

        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(refreshedArchive) })
            : Task.FromResult<HttpResponseMessage?>(null);

        _clock.UtcNow += TimeSpan.FromMinutes(4);
        CacheDomainsList stillWaiting = (await service.GetDomainsAsync(forceRefresh: false, cancellationToken)).List;
        Assert.Equal(["lancache.steamcontent.com"], Assert.Single(stillWaiting.Services).Domains);
        Assert.Equal(2, _handler.Requests.Count(url => url == ArchiveUrl));

        _clock.UtcNow += TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1);
        CacheDomainsList retried = (await service.GetDomainsAsync(forceRefresh: false, cancellationToken)).List;
        Assert.Equal(["refreshed.steamcontent.com"], Assert.Single(retried.Services).Domains);
        Assert.Equal(3, _handler.Requests.Count(url => url == ArchiveUrl));
        Assert.Null(service.GetCurrentSource().Error);
    }

    [Fact]
    public async Task StaleAutomaticReloadClientError_WaitsTwentyFourHours_WhileRefreshFetchesImmediatelyAsync()
    {
        using var testCancel = new CancellationTokenSource();
        CancellationToken cancellationToken = testCancel.Token;
        byte[] initialArchive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", "lancache.steamcontent.com\n"));
        byte[] refreshedArchive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", "refreshed.steamcontent.com\n"));

        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(initialArchive) })
            : Task.FromResult<HttpResponseMessage?>(null);

        CacheDomainsService service = NewService();
        await service.GetDomainsAsync(forceRefresh: false, cancellationToken);
        Assert.Equal(1, _handler.Requests.Count(url => url == ArchiveUrl));

        _clock.UtcNow += TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1);
        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.Forbidden))
            : Task.FromResult<HttpResponseMessage?>(null);

        await service.GetDomainsAsync(forceRefresh: false, cancellationToken);
        Assert.Equal(2, _handler.Requests.Count(url => url == ArchiveUrl));

        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(refreshedArchive) })
            : Task.FromResult<HttpResponseMessage?>(null);

        _clock.UtcNow += TimeSpan.FromMinutes(10);
        CacheDomainsList stillWaiting = (await service.GetDomainsAsync(forceRefresh: false, cancellationToken)).List;
        Assert.Equal(["lancache.steamcontent.com"], Assert.Single(stillWaiting.Services).Domains);
        Assert.Equal(2, _handler.Requests.Count(url => url == ArchiveUrl));

        CacheDomainsRefreshOutcome refreshOutcome = await service.RefreshDomainsAsync(cancellationToken);
        Assert.True(refreshOutcome.Success);
        Assert.Equal(["refreshed.steamcontent.com"], Assert.Single(refreshOutcome.Domains.Services).Domains);
        Assert.Equal(3, _handler.Requests.Count(url => url == ArchiveUrl));
        Assert.Null(refreshOutcome.Source.Error);
    }

    [Fact]
    public async Task UnansweredLookup_EndsWithinItsBudget()
    {
        _handler.Hang = true;
        var stopwatch = Stopwatch.StartNew();

        CacheDomainsService service = NewService();
        Dictionary<string, DateTime> dates = await service
            .GetAddedDatesAsync(["blur-updates.lanparty.fyi"], [KnownXboxName], service.GetCurrentSource(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(dates);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void ParseAddedEntries_SkipsMovedLinesCommentsAndPatchMarkers()
    {
        var added = CacheDomainsService.ParseAddedEntries(Files(
            ("nintendo.txt", "@@ -1,3 +1,4 @@\n+# Nintendo Wii\n+*.cdn.shop.wii.com # shop\n+moved.example\n-moved.example\n context.example\n\\ No newline at end of file"),
            ("large.txt", null)));

        Assert.Equal(new[] { "*.cdn.shop.wii.com" }, added);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedArchive_PrintsHttpExceptionAndReportsDownloadFailedAsync(bool withContentLength)
    {
        const int maxBytes = 16 * 1024 * 1024;
        byte[] oversized = new byte[maxBytes + 1];
        HttpContent CreateContent() => withContentLength
            ? new ByteArrayContent(oversized)
            : new UnknownLengthStreamContent(oversized);

        using var probeHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = CreateContent() }));
        using var probeClient = new HttpClient(probeHandler) { MaxResponseContentBufferSize = maxBytes };
        using var request = new HttpRequestMessage(HttpMethod.Get, ArchiveUrl);
        HttpRequestException probeEx = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            using HttpResponseMessage response = await probeClient.SendAsync(request, CancellationToken.None);
            _ = await response.Content.ReadAsByteArrayAsync(CancellationToken.None);
        });
        Console.WriteLine($"SIZE_LIMIT_PROBE contentLength={withContentLength} statusCode={(probeEx.StatusCode?.ToString() ?? "null")} httpRequestError={probeEx.HttpRequestError} message={probeEx.Message}");

        using var serviceHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = CreateContent() }));
        CacheDomainsService service = _environment.NewService(_rootDirectory, serviceHandler, _logger, _clock);
        (_, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: true, CancellationToken.None);

        Assert.NotNull(source.Error);
        Assert.Equal("errors.statusCheck.domainsDownloadFailed", source.StageKey);
        Assert.Null(source.Context);
    }

    [Fact]
    public async Task NoFetchWithNoSavedList_SetsDomainsNotSavedStageKeyAsync()
    {
        _environment.NoFetch = "true";
        CacheDomainsService service = NewService();

        (CacheDomainsList list, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: false, CancellationToken.None);

        Assert.Empty(list.Services);
        Assert.NotNull(source.Error);
        Assert.Equal("errors.statusCheck.domainsNotSaved", source.StageKey);
        Assert.Null(source.Context);
    }

    [Fact]
    public async Task NonGitHubRepo_SetsDomainsDownloadFailedStageKeyAsync()
    {
        _environment.Repo = "https://example.invalid/custom/cache-domains.git";
        CacheDomainsService service = NewService();

        (_, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: true, CancellationToken.None);

        Assert.NotNull(source.Error);
        Assert.Equal("errors.statusCheck.domainsDownloadFailed", source.StageKey);
        Assert.Null(source.Context);
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("timeout")]
    public async Task UnansweredArchiveFetch_SetsHostUnreachableWithHostAsync(string mode)
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            throw StubHttpMessageHandler.UnreachableException(mode == "timeout", "github.com"));
        CacheDomainsService service = _environment.NewService(_rootDirectory, handler, _logger, _clock);

        (_, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: true, CancellationToken.None);

        Assert.NotNull(source.Error);
        Assert.Equal("errors.http.hostUnreachable", source.StageKey);
        Assert.NotNull(source.Context);
        Assert.Equal("github.com", source.Context.Host);
    }

    [Fact]
    public async Task RedirectedUnansweredArchiveFetch_NamesRedirectHostAsync()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            request.RequestUri = new Uri("https://codeload.github.com/uklans/cache-domains/legacy.tar.gz/master");
            throw StubHttpMessageHandler.UnreachableException(timeout: false, "codeload.github.com");
        });
        CacheDomainsService service = _environment.NewService(_rootDirectory, handler, _logger, _clock);

        (_, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: true, CancellationToken.None);

        Assert.NotNull(source.Error);
        Assert.Equal("errors.http.hostUnreachable", source.StageKey);
        Assert.NotNull(source.Context);
        Assert.Equal("codeload.github.com", source.Context.Host);
    }

    [Theory]
    [InlineData("404")]
    [InlineData("500")]
    [InlineData("corrupt")]
    [InlineData("missing-manifest")]
    [InlineData("invalid-json")]
    public async Task FailedArchiveDownloadModes_SetDomainsDownloadFailedStageKeyAsync(string mode)
    {
        using var handler = new StubHttpMessageHandler((_, _) => mode switch
        {
            "404" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
            "500" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)),
            "corrupt" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) }),
            "missing-manifest" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CacheDomainsTestEnvironment.Archive(("steam.txt", "lancache.steamcontent.com\n"))) }),
            "invalid-json" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CacheDomainsTestEnvironment.Archive(("cache_domains.json", "{not-json"))) }),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unexpected test mode.")
        });
        CacheDomainsService service = _environment.NewService(_rootDirectory, handler, _logger, _clock);

        (_, DomainsSource source) = await service.GetDomainsAsync(forceRefresh: true, CancellationToken.None);

        Assert.NotNull(source.Error);
        Assert.Equal("errors.statusCheck.domainsDownloadFailed", source.StageKey);
        Assert.Null(source.Context);
    }

    [Fact]
    public async Task FailedArchiveDownloadWithSavedList_ServesSavedListAndKeepsReasonUntilRetryAsync()
    {
        byte[] initialArchive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", "lancache.steamcontent.com\n"));
        byte[] refreshedArchive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
            ("steam.txt", "refreshed.steamcontent.com\n"));

        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(initialArchive) })
            : Task.FromResult<HttpResponseMessage?>(null);
        CacheDomainsService firstService = NewService();
        (CacheDomainsList initialList, DomainsSource initialSource) = await firstService.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
        Assert.Equal(["lancache.steamcontent.com"], Assert.Single(initialList.Services).Domains);
        Assert.Null(initialSource.StageKey);

        // Fresh instance reads from disk when its refresh fails.
        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? throw StubHttpMessageHandler.UnreachableException(timeout: false, "github.com")
            : Task.FromResult<HttpResponseMessage?>(null);
        CacheDomainsService restartedService = NewService();
        (CacheDomainsList diskList, DomainsSource diskSource) = await restartedService.GetDomainsAsync(forceRefresh: true, CancellationToken.None);
        Assert.Equal(["lancache.steamcontent.com"], Assert.Single(diskList.Services).Domains);
        Assert.NotNull(diskSource.Error);
        Assert.Equal("errors.http.hostUnreachable", diskSource.StageKey);
        Assert.NotNull(diskSource.Context);
        Assert.Equal("github.com", diskSource.Context.Host);

        // Re-reading the in-memory saved list before the retry wait expires keeps the reason.
        _clock.UtcNow += TimeSpan.FromMinutes(4);
        (CacheDomainsList retainedList, DomainsSource retainedSource) = await restartedService.GetDomainsAsync(forceRefresh: false, CancellationToken.None);
        Assert.Equal(["lancache.steamcontent.com"], Assert.Single(retainedList.Services).Domains);
        Assert.NotNull(retainedSource.Error);
        Assert.Equal("errors.http.hostUnreachable", retainedSource.StageKey);
        Assert.NotNull(retainedSource.Context);
        Assert.Equal("github.com", retainedSource.Context.Host);

        // A succeeding refresh clears the reason.
        _handler.OnRequest = (url, _) => url == ArchiveUrl
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(refreshedArchive) })
            : Task.FromResult<HttpResponseMessage?>(null);
        (CacheDomainsList refreshedList, DomainsSource refreshedSource) = await restartedService.GetDomainsAsync(forceRefresh: true, CancellationToken.None);
        Assert.Equal(["refreshed.steamcontent.com"], Assert.Single(refreshedList.Services).Domains);
        Assert.Null(refreshedSource.Error);
        Assert.Null(refreshedSource.StageKey);
        Assert.Null(refreshedSource.Context);
    }

    private sealed class UnknownLengthStreamContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    internal static object Commit(string sha, string date) =>
        new { sha, commit = new { committer = new { date } } };

    internal static string Files(params (string Name, string? Patch)[] files) =>
        JsonSerializer.Serialize(new
        {
            files = files.Select(file => file.Patch is null
                ? (object)new { filename = file.Name }
                : new { filename = file.Name, patch = file.Patch })
        });

    private CacheDomainsService NewService() => _environment.NewService(_rootDirectory, _handler, _logger, _clock);

    /// <summary>Answers GitHub API URLs from <see cref="Answers"/> with <see cref="Status"/>, or
    /// holds every request until it is canceled when <see cref="Hang"/> is set, and records each
    /// requested URL.</summary>
    internal sealed class GitHubHandler : HttpMessageHandler
    {
        public Dictionary<string, string> Answers { get; } = new();

        public List<string> Requests { get; } = new();

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public bool Hang { get; set; }

        public Func<string, CancellationToken, Task<HttpResponseMessage?>>? OnRequest { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            lock (Requests)
            {
                Requests.Add(url);
            }

            if (OnRequest != null)
            {
                HttpResponseMessage? customResponse = await OnRequest(url, cancellationToken);
                if (customResponse != null)
                {
                    return customResponse;
                }
            }

            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Status == HttpStatusCode.OK && Answers.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(Status == HttpStatusCode.OK ? HttpStatusCode.NotFound : Status);
        }
    }
}
