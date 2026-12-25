using System.Net;
using System.Text.Json;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// Checks the update-check workflow, Dockerfile, registration, and service behavior without calling GitHub.
/// </summary>
public sealed class UpdateCheckServiceTests
{
    private static readonly DateTimeOffset _startUtc = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
    [Fact]
    public void DevWorkflowPassesChannelAndCommit()
    {
        string workflow = ReadRepoFile(".github", "workflows", "docker-build-dev.yml");

        Assert.Contains("CHANNEL=dev", workflow, StringComparison.Ordinal);
        Assert.Contains("COMMIT=${{ github.sha }}", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void DevWorkflowSerializesBuildsWithoutCanceling()
    {
        string workflow = ReadRepoFile(".github", "workflows", "docker-build-dev.yml");
        int jobsStart = workflow.IndexOf("\njobs:", StringComparison.Ordinal);
        Assert.True(jobsStart > 0, "Dev workflow has no jobs section.");
        string header = workflow[..jobsStart];

        int concurrencyStart = header.IndexOf("\nconcurrency:", StringComparison.Ordinal);
        Assert.True(concurrencyStart >= 0, "Dev workflow has no top-level concurrency block.");
        string concurrencyBlock = header[concurrencyStart..];

        Assert.Contains("group:", concurrencyBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("${{", concurrencyBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("cancel-in-progress", concurrencyBlock, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docker-build-release.yml")]
    [InlineData("docker-build-branch.yml")]
    public void PublishingWorkflowQueuesEveryBuildWithoutCanceling(string fileName)
    {
        string workflow = ReadRepoFile(".github", "workflows", fileName);
        int jobsStart = workflow.IndexOf("\njobs:", StringComparison.Ordinal);
        Assert.True(jobsStart > 0, $"{fileName} has no jobs section.");
        string header = workflow[..jobsStart];

        int concurrencyStart = header.IndexOf("\nconcurrency:", StringComparison.Ordinal);
        Assert.True(concurrencyStart >= 0, $"{fileName} has no top-level concurrency block.");
        string concurrencyBlock = header[concurrencyStart..];

        Assert.Contains("group:", concurrencyBlock, StringComparison.Ordinal);
        Assert.Contains("queue: max", concurrencyBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("${{", concurrencyBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("cancel-in-progress", concurrencyBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseWorkflowBuildsTheReleaseThatStartedIt()
    {
        string workflow = ReadRepoFile(".github", "workflows", "docker-build-release.yml");
        string createRelease = ReadRepoFile(".github", "workflows", "create-release.yml");

        Assert.Contains("\nrun-name: v${{ inputs.version }}", createRelease, StringComparison.Ordinal);
        Assert.Contains("RUN_TITLE: ${{ github.event.workflow_run.display_title }}", workflow, StringComparison.Ordinal);

        // A re-run of the failed jobs keeps the outputs of the jobs that passed, so each job that writes
        // `latest` and `release` asks for the newest release itself.
        int manifestStart = workflow.IndexOf("\n  create-manifest:", StringComparison.Ordinal);
        int buildStart = workflow.IndexOf("\n  build-and-push:", StringComparison.Ordinal);
        foreach (string job in new[] { workflow[buildStart..manifestStart], workflow[manifestStart..] })
        {
            Assert.Contains("NEWEST=$(gh release view ", job, StringComparison.Ordinal);
            foreach (string tag in new[] { "latest", "release" })
            {
                Assert.Contains(
                    $"type=raw,value={tag}${{{{ steps.variant.outputs.tag_suffix }}}},enable=${{{{ steps.version.outputs.newest }}}}\n",
                    job,
                    StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void ReleaseWorkflowPassesChannelAndCheckedOutCommit()
    {
        string workflow = ReadRepoFile(".github", "workflows", "docker-build-release.yml");

        Assert.Contains("git rev-parse HEAD", workflow, StringComparison.Ordinal);
        Assert.Contains("CHANNEL=latest", workflow, StringComparison.Ordinal);
        Assert.Contains("COMMIT=${{ steps.commit.outputs.COMMIT }}", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseWorkflowCheckTriggerFailsWhenReleaseDidNotSucceed()
    {
        string workflow = ReadRepoFile(".github", "workflows", "docker-build-release.yml");
        int stepStart = workflow.IndexOf("id: check", StringComparison.Ordinal);
        Assert.True(stepStart >= 0, "Release workflow has no check step.");
        int elseStart = workflow.IndexOf("else", stepStart, StringComparison.Ordinal);
        Assert.True(elseStart >= 0, "Release workflow check step has no else branch.");
        int fiEnd = workflow.IndexOf("\n          fi", elseStart, StringComparison.Ordinal);
        Assert.True(fiEnd > elseStart, "Release workflow check step has no closing fi.");

        string elseBranch = workflow[elseStart..fiEnd];
        Assert.Contains("exit 1", elseBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("should-run=false", elseBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerfileSetsChannelAndCommitAfterLastRun()
    {
        string dockerfile = ReadRepoFile("Dockerfile");
        int lastRun = dockerfile.LastIndexOf("\nRUN ", StringComparison.Ordinal);
        int healthCheck = dockerfile.IndexOf("\nHEALTHCHECK ", StringComparison.Ordinal);
        Assert.True(lastRun >= 0 && healthCheck > lastRun, "Dockerfile layout changed unexpectedly.");

        string tail = dockerfile[lastRun..healthCheck];
        Assert.Contains("ARG CHANNEL", tail, StringComparison.Ordinal);
        Assert.Contains("ARG COMMIT", tail, StringComparison.Ordinal);
        Assert.Contains("ENV LANCACHE_MANAGER_CHANNEL=${CHANNEL}", tail, StringComparison.Ordinal);
        Assert.Contains("ENV LANCACHE_MANAGER_COMMIT=${COMMIT}", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramRegistersUpdateCheckBeforeUpgradePageAndServesStoredSnapshot()
    {
        string program = ReadRepoFile("Api", "LancacheManager", "Program.cs");
        int updateCheck = program.IndexOf(
            "AddDatabaseBackedHostedService<UpdateCheckService>(databaseAvailable)",
            StringComparison.Ordinal);
        int upgradePage = program.IndexOf(
            "AddSingletonHostedService<DatabaseUpgradePage>()",
            StringComparison.Ordinal);
        Assert.True(updateCheck >= 0, "Program.cs does not register UpdateCheckService through AddDatabaseBackedHostedService.");
        Assert.True(upgradePage > updateCheck, "UpdateCheckService must be registered before DatabaseUpgradePage.");

        int routeStart = program.IndexOf("app.MapGet(\"/api/version\"", StringComparison.Ordinal);
        Assert.True(routeStart >= 0, "Program.cs does not map /api/version.");
        int routeEnd = program.IndexOf(".AllowAnonymous();", routeStart, StringComparison.Ordinal);
        Assert.True(routeEnd > routeStart, "/api/version must remain AllowAnonymous.");
        string route = program[routeStart..(routeEnd + ".AllowAnonymous();".Length)];

        Assert.Contains("UpdateCheckService", route, StringComparison.Ordinal);
        Assert.Contains(".Current", route, StringComparison.Ordinal);
        Assert.DoesNotContain("await", route, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpClient", route, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReleaseCurrentDoesNotRequestRunsOrReportUpdateAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(("v1.10.7", false, _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Equal([UpdateCheckService.ReleasesUrl], handler.Requests);
        Assert.Equal("1.10.7", service.Current.Version);
        Assert.Equal("latest", service.Current.Channel);
        Assert.Equal("release-sha", service.Current.Commit);
        Assert.Null(service.Current.NewerVersion);
        Assert.Null(service.Current.NewerCommit);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReleaseOlderOnGitHubDoesNotRequestRunsOrReportUpdateAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(("v1.10.6", false, _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Single(handler.Requests);
        Assert.Null(service.Current.NewerVersion);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReleaseOutdatedWithRunAfterPublishReportsVersionWithoutVAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(
            ("v1.10.8", false, _startUtc.AddMinutes(-10)),
            ("v1.10.7", false, _startUtc.AddDays(-1)));
        handler.Answers[UpdateCheckService.ReleaseRunsUrl] = WorkflowRunsJson(("branch-head", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Equal([UpdateCheckService.ReleasesUrl, UpdateCheckService.ReleaseRunsUrl], handler.Requests);
        Assert.Equal("1.10.7", service.Current.Version);
        Assert.Equal("latest", service.Current.Channel);
        Assert.Equal("release-sha", service.Current.Commit);
        Assert.Equal("1.10.8", service.Current.NewerVersion);
        Assert.Null(service.Current.NewerCommit);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReleaseOutdatedWithoutRunAfterPublishReportsNoUpdateAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(
            ("v1.10.8", false, _startUtc.AddMinutes(5)),
            ("v1.10.7", false, _startUtc.AddDays(-1)));
        handler.Answers[UpdateCheckService.ReleaseRunsUrl] = WorkflowRunsJson(("branch-head", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Null(service.Current.NewerVersion);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReleaseReportsNewestBuiltVersionWhenHigherReleaseLacksRunAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(
            ("v1.10.9", false, _startUtc.AddMinutes(10)),
            ("v1.10.8", false, _startUtc.AddMinutes(-5)),
            ("v1.10.7", false, _startUtc.AddDays(-1)));
        handler.Answers[UpdateCheckService.ReleaseRunsUrl] = WorkflowRunsJson(("branch-head", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Equal("1.10.8", service.Current.NewerVersion);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReleaseSkipsPrereleaseAndNonVersionTagsAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(
            ("v1.10.9", true, _startUtc),
            ("nightly", false, _startUtc),
            ("v1.10.9-rc1", false, _startUtc),
            ("v1.10.7", false, _startUtc.AddDays(-1)));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Single(handler.Requests);
        Assert.Null(service.Current.NewerVersion);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReleaseSecondRequestFailureKeepsPreviousAnswerAndLogsOneWarningAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(("v1.10.8", false, _startUtc.AddMinutes(-5)));
        handler.Answers[UpdateCheckService.ReleaseRunsUrl] = WorkflowRunsJson(("branch-head", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        Assert.True(await service.CheckOnceAsync(CancellationToken.None));
        LancacheManager.Models.VersionResponse previous = service.Current;
        Assert.Equal("1.10.8", previous.NewerVersion);

        handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(
            url == UpdateCheckService.ReleaseRunsUrl ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null);

        bool secondSucceeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.False(secondSucceeded);
        Assert.Same(previous, service.Current);
        Assert.Equal("1.10.8", service.Current.NewerVersion);
        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    [Fact]
    public async Task ReleaseRunsWithoutSuccessEntryFailsAndKeepsPreviousAnswerAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(("v1.10.8", false, _startUtc.AddMinutes(-5)));
        handler.Answers[UpdateCheckService.ReleaseRunsUrl] = WorkflowRunsJson(("branch-head", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        Assert.True(await service.CheckOnceAsync(CancellationToken.None));
        LancacheManager.Models.VersionResponse previous = service.Current;

        handler.Answers[UpdateCheckService.ReleaseRunsUrl] = WorkflowRunsJson();

        bool secondSucceeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.False(secondSucceeded);
        Assert.Same(previous, service.Current);
        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    [Fact]
    public async Task DevOutdatedReportsNewestSuccessfulCommitAcrossAllBranchesAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.DevRunsUrl] = WorkflowRunsJson(
            ("commit-c", null, _startUtc.AddMinutes(5)),
            ("commit-b", "success", _startUtc),
            ("commit-a", "success", _startUtc.AddHours(-1)));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "dev", "commit-a");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        string requestedUrl = Assert.Single(handler.Requests);
        Assert.Equal(UpdateCheckService.DevRunsUrl, requestedUrl);
        Assert.DoesNotContain("branch=", requestedUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Null(service.Current.NewerVersion);
        Assert.Equal("commit-b", service.Current.NewerCommit);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task DevCurrentCommitReportsNoUpdateAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.DevRunsUrl] = WorkflowRunsJson(
            ("commit-b", "success", _startUtc),
            ("commit-a", "success", _startUtc.AddHours(-1)));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "dev", "commit-b");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Null(service.Current.NewerCommit);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task DevCommitNewerThanLastSuccessfulRunReportsNoUpdateAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.DevRunsUrl] = WorkflowRunsJson(
            ("commit-c", null, _startUtc.AddMinutes(5)),
            ("commit-b", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "dev", "commit-c");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.True(succeeded);
        Assert.Null(service.Current.NewerCommit);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task DevRunsWithoutSuccessFailsAndLogsOneWarningAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.DevRunsUrl] = WorkflowRunsJson(
            ("commit-c", null, _startUtc.AddMinutes(5)),
            ("commit-b", "failure", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "dev", "commit-a");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.False(succeeded);
        Assert.Equal("1.10.7", service.Current.Version);
        Assert.Equal("dev", service.Current.Channel);
        Assert.Equal("commit-a", service.Current.Commit);
        Assert.Null(service.Current.NewerCommit);
        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    [Fact]
    public async Task GitHubTimeoutFailsAndLogsOneWarningAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler { Hang = true };
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "dev", "commit-a");

        bool succeeded = await service
            .CheckOnceAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(succeeded);
        Assert.Equal("1.10.7", service.Current.Version);
        Assert.Equal("dev", service.Current.Channel);
        Assert.Equal("commit-a", service.Current.Commit);
        Assert.Null(service.Current.NewerCommit);
        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    [Fact]
    public async Task GitHubForbiddenFailsKeepsLastAnswerAndLogsOneWarningAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.ReleasesUrl] = ReleasesJson(("v1.10.8", false, _startUtc.AddMinutes(-5)));
        handler.Answers[UpdateCheckService.ReleaseRunsUrl] = WorkflowRunsJson(("branch-head", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "latest", "release-sha");

        Assert.True(await service.CheckOnceAsync(CancellationToken.None));
        LancacheManager.Models.VersionResponse previous = service.Current;

        handler.Status = HttpStatusCode.Forbidden;
        bool failed = await service.CheckOnceAsync(CancellationToken.None);

        Assert.False(failed);
        Assert.Same(previous, service.Current);
        Assert.Equal("1.10.7", service.Current.Version);
        Assert.Equal("latest", service.Current.Channel);
        Assert.Equal("release-sha", service.Current.Commit);
        Assert.Equal("1.10.8", service.Current.NewerVersion);
        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    [Fact]
    public async Task MalformedJsonFailsAndLogsOneWarningAsync()
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.DevRunsUrl] = "{invalid";
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "dev", "commit-a");

        bool succeeded = await service.CheckOnceAsync(CancellationToken.None);

        Assert.False(succeeded);
        Assert.Null(service.Current.NewerCommit);
        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingOrEmptyChannelSendsNoRequestAsync(string? channel)
    {
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", channel, "");

        await service.StartAsync(CancellationToken.None);
        Assert.NotNull(service.ExecuteTask);
        await service.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Equal("1.10.7", service.Current.Version);
        Assert.Null(service.Current.Channel);
        Assert.Null(service.Current.Commit);
        Assert.Null(service.Current.NewerVersion);
        Assert.Null(service.Current.NewerCommit);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task UpdateCheckSendsNoInstallDetailsToGitHubAsync()
    {
        string version = "9.8.7";
        string commit = "sentinel-commit-0123456789";
        var seenHeaders = new List<string>();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            string url = request.RequestUri!.ToString();
            Assert.DoesNotContain(version, url, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(commit, url, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("latest", url, StringComparison.OrdinalIgnoreCase);
            seenHeaders.Add(request.Headers.ToString());
            string body = url == UpdateCheckService.ReleasesUrl
                ? ReleasesJson(("v9.8.8", false, _startUtc.AddMinutes(-5)))
                : WorkflowRunsJson(("branch-head", "success", _startUtc));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        });
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, version, "latest", commit);

        Assert.True(await service.CheckOnceAsync(CancellationToken.None));
        Assert.Equal(2, seenHeaders.Count);
        foreach (string headers in seenHeaders)
        {
            Assert.DoesNotContain(version, headers, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(commit, headers, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("latest", headers, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ExecuteAsyncChecksImmediatelyThenWaitsSixHoursOnSuccessAndOneHourOnFailureAsync()
    {
        var clock = new CacheStatusClock(_startUtc);
        var handler = new CacheDomainsAddedDatesTests.GitHubHandler();
        handler.Answers[UpdateCheckService.DevRunsUrl] = WorkflowRunsJson(("commit-b", "success", _startUtc));
        var logger = new CapturingLogger<UpdateCheckService>();
        UpdateCheckService service = NewService(handler, logger, "1.10.7", "dev", "commit-a", clock);

        await service.StartAsync(CancellationToken.None);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => { lock (handler.Requests) { return handler.Requests.Count >= 1; } });
        await clock.WaitForActiveTimersAsync(1);
        Assert.Equal("commit-b", service.Current.NewerCommit);

        clock.Advance(TimeSpan.FromHours(5) + TimeSpan.FromMinutes(59));
        await Task.Delay(50, CancellationToken.None);
        Assert.Single(handler.Requests);

        handler.Status = HttpStatusCode.Forbidden;
        clock.Advance(TimeSpan.FromMinutes(1));
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => { lock (handler.Requests) { return handler.Requests.Count >= 2; } });
        await clock.WaitForActiveTimersAsync(1);
        Assert.Equal("commit-b", service.Current.NewerCommit);

        clock.Advance(TimeSpan.FromMinutes(59));
        await Task.Delay(50, CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);

        handler.Status = HttpStatusCode.OK;
        handler.Answers[UpdateCheckService.DevRunsUrl] = WorkflowRunsJson(("commit-a", "success", _startUtc.AddHours(7)));
        clock.Advance(TimeSpan.FromMinutes(1));
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => { lock (handler.Requests) { return handler.Requests.Count >= 3; } });
        await clock.WaitForActiveTimersAsync(1);
        Assert.Null(service.Current.NewerCommit);

        await service.StopAsync(CancellationToken.None);
        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    private static UpdateCheckService NewService(
        HttpMessageHandler handler,
        CapturingLogger<UpdateCheckService> logger,
        string version,
        string? channel,
        string? commit,
        TimeProvider? clock = null) =>
        new(new SingleHandlerHttpClients(handler), logger, clock ?? TimeProvider.System, version, channel, commit);

    private static string ReleasesJson(params (string TagName, bool Prerelease, DateTimeOffset PublishedAt)[] releases) =>
        JsonSerializer.Serialize(releases.Select(release => new
        {
            tag_name = release.TagName,
            prerelease = release.Prerelease,
            published_at = release.PublishedAt
        }));

    private static string WorkflowRunsJson(params (string HeadSha, string? Conclusion, DateTimeOffset CreatedAt)[] runs) =>
        JsonSerializer.Serialize(new
        {
            workflow_runs = runs.Select(run => new
            {
                head_sha = run.HeadSha,
                conclusion = run.Conclusion,
                created_at = run.CreatedAt
            })
        });

    private static string ReadRepoFile(params string[] segments) =>
        File.ReadAllText(Path.Combine([EndpointAuthorizationHost.FindRepositoryRoot(), .. segments]));
}
