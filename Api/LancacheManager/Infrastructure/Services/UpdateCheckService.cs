// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Checks GitHub periodically for a newer release or dev image so <c>/api/version</c> returns a
/// stored snapshot without waiting on GitHub. Uses a plain <see cref="BackgroundService"/> so it
/// does not appear as a user-configurable card on the Schedules page.
/// </summary>
public sealed class UpdateCheckService : BackgroundService
{
    internal const string LatestChannel = "latest";
    internal const string DevChannel = "dev";
    internal const string ReleasesUrl = "https://api.github.com/repos/regix1/lancache-manager/releases?per_page=10";
    internal const string ReleaseRunsUrl = "https://api.github.com/repos/regix1/lancache-manager/actions/workflows/docker-build-release.yml/runs?status=success&per_page=1";
    internal const string DevRunsUrl = "https://api.github.com/repos/regix1/lancache-manager/actions/workflows/docker-build-dev.yml/runs?per_page=30";
    internal static readonly TimeSpan SuccessInterval = TimeSpan.FromHours(6);
    internal static readonly TimeSpan FailureInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan _requestBudget = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClients;
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly TimeProvider _clock;
    private LancacheManager.Models.VersionResponse _current;

    public UpdateCheckService(
        IHttpClientFactory httpClients,
        ILogger<UpdateCheckService> logger,
        TimeProvider clock)
        : this(
            httpClients,
            logger,
            clock,
            Environment.GetEnvironmentVariable("LANCACHE_MANAGER_VERSION") ?? "dev",
            Environment.GetEnvironmentVariable("LANCACHE_MANAGER_CHANNEL"),
            Environment.GetEnvironmentVariable("LANCACHE_MANAGER_COMMIT"))
    {
    }

    internal UpdateCheckService(
        IHttpClientFactory httpClients,
        ILogger<UpdateCheckService> logger,
        TimeProvider clock,
        string version,
        string? channel,
        string? commit)
    {
        _httpClients = httpClients;
        _logger = logger;
        _clock = clock;
        _current = new LancacheManager.Models.VersionResponse
        {
            Version = version,
            Channel = Normalize(channel),
            Commit = Normalize(commit)
        };
    }

    public LancacheManager.Models.VersionResponse Current => Volatile.Read(ref _current);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? channel = Current.Channel;
        if (!IsSupportedChannel(channel))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            bool succeeded;
            try
            {
                succeeded = await CheckOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Update check failed for channel {Channel}", channel);
                succeeded = false;
            }

            TimeSpan delay = succeeded ? SuccessInterval : FailureInterval;
            try
            {
                await Task.Delay(delay, _clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task<bool> CheckOnceAsync(CancellationToken cancellationToken)
    {
        LancacheManager.Models.VersionResponse current = Current;
        string? channel = current.Channel;
        if (!IsSupportedChannel(channel))
        {
            return true;
        }

        using HttpClient httpClient = _httpClients.CreateClient(GitHubMappingHttpClient.ClientName);
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LancacheManager/1.0");
        httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_requestBudget);

        try
        {
            return string.Equals(channel, LatestChannel, StringComparison.OrdinalIgnoreCase)
                ? await CheckReleaseAsync(httpClient, current, budget.Token)
                : await CheckDevAsync(httpClient, current, budget.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when ((ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            || ex is HttpRequestException or JsonException)
        {
            _logger.LogWarning(ex, "Update check failed for channel {Channel}", channel);
            return false;
        }
    }

    private async Task<bool> CheckReleaseAsync(
        HttpClient httpClient,
        LancacheManager.Models.VersionResponse current,
        CancellationToken cancellationToken)
    {
        if (!TryParseReleaseVersion(current.Version, out Version? installedVersion, out _))
        {
            _logger.LogWarning("Update check skipped because version {Version} is not a valid version number", current.Version);
            return false;
        }

        string releasesJson = await httpClient.GetStringAsync(ReleasesUrl, cancellationToken);
        List<GitHubRelease> releases = JsonSerializer.Deserialize<List<GitHubRelease>>(releasesJson)
            ?? throw new JsonException("GitHub releases response was null.");

        var newerCandidates = new List<(Version Version, string Text, DateTimeOffset PublishedAt)>();
        foreach (GitHubRelease release in releases)
        {
            if (release.Prerelease || release.PublishedAt is null)
            {
                continue;
            }

            if (TryParseReleaseVersion(release.TagName, out Version? candidateVersion, out string candidateText)
                && candidateVersion > installedVersion)
            {
                newerCandidates.Add((candidateVersion, candidateText, release.PublishedAt.Value));
            }
        }

        if (newerCandidates.Count == 0)
        {
            ReplaceCurrent(current, newerVersion: null, newerCommit: null);
            return true;
        }

        // A release is published before its container image finishes building, so confirm the
        // latest successful release workflow started at or after the release was published.
        string runsJson = await httpClient.GetStringAsync(ReleaseRunsUrl, cancellationToken);
        GitHubWorkflowRunsResponse runsResponse = JsonSerializer.Deserialize<GitHubWorkflowRunsResponse>(runsJson)
            ?? throw new JsonException("GitHub release workflow runs response was null.");
        List<GitHubWorkflowRun> runs = runsResponse.WorkflowRuns
            ?? throw new JsonException("GitHub release workflow runs list was missing.");

        GitHubWorkflowRun? latestSuccessfulRun = runs.FirstOrDefault(run =>
            string.Equals(run.Conclusion, "success", StringComparison.Ordinal) && run.CreatedAt is not null);
        if (latestSuccessfulRun is null)
        {
            _logger.LogWarning("Update check found no successful release image workflow run");
            return false;
        }

        DateTimeOffset latestBuiltAt = latestSuccessfulRun.CreatedAt!.Value;
        (Version Version, string Text, DateTimeOffset PublishedAt)? newestBuilt = null;
        foreach ((Version Version, string Text, DateTimeOffset PublishedAt) candidate in newerCandidates)
        {
            if (candidate.PublishedAt <= latestBuiltAt
                && (newestBuilt is null || candidate.Version > newestBuilt.Value.Version))
            {
                newestBuilt = candidate;
            }
        }

        ReplaceCurrent(current, newestBuilt?.Text, newerCommit: null);
        return true;
    }

    private async Task<bool> CheckDevAsync(
        HttpClient httpClient,
        LancacheManager.Models.VersionResponse current,
        CancellationToken cancellationToken)
    {
        string runsJson = await httpClient.GetStringAsync(DevRunsUrl, cancellationToken);
        GitHubWorkflowRunsResponse runsResponse = JsonSerializer.Deserialize<GitHubWorkflowRunsResponse>(runsJson)
            ?? throw new JsonException("GitHub dev workflow runs response was null.");
        List<GitHubWorkflowRun> runs = runsResponse.WorkflowRuns
            ?? throw new JsonException("GitHub dev workflow runs list was missing.");

        int latestSuccessIndex = -1;
        for (int index = 0; index < runs.Count; index++)
        {
            if (string.Equals(runs[index].Conclusion, "success", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(runs[index].HeadSha))
            {
                latestSuccessIndex = index;
                break;
            }
        }

        if (latestSuccessIndex < 0)
        {
            _logger.LogWarning("Update check found no successful dev image workflow run");
            return false;
        }

        // An image is pushed before its workflow finishes, so any run at or newer than the latest
        // successful run matching this commit means the installed image is not behind.
        bool currentBuildAtOrNewer = false;
        if (current.Commit is not null)
        {
            for (int index = 0; index <= latestSuccessIndex; index++)
            {
                if (string.Equals(runs[index].HeadSha, current.Commit, StringComparison.OrdinalIgnoreCase))
                {
                    currentBuildAtOrNewer = true;
                    break;
                }
            }
        }

        ReplaceCurrent(
            current,
            newerVersion: null,
            newerCommit: currentBuildAtOrNewer ? null : runs[latestSuccessIndex].HeadSha);
        return true;
    }

    private void ReplaceCurrent(
        LancacheManager.Models.VersionResponse current,
        string? newerVersion,
        string? newerCommit)
    {
        Volatile.Write(ref _current, new LancacheManager.Models.VersionResponse
        {
            Version = current.Version,
            Channel = current.Channel,
            Commit = current.Commit,
            NewerVersion = newerVersion,
            NewerCommit = newerCommit
        });
    }

    private static bool IsSupportedChannel(string? channel) =>
        string.Equals(channel, LatestChannel, StringComparison.OrdinalIgnoreCase)
        || string.Equals(channel, DevChannel, StringComparison.OrdinalIgnoreCase);

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseReleaseVersion(string? raw, [NotNullWhen(true)] out Version? parsed, out string normalized)
    {
        parsed = null;
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        normalized = trimmed.StartsWith('v') || trimmed.StartsWith('V')
            ? trimmed[1..]
            : trimmed;
        return Version.TryParse(normalized, out parsed);
    }
}
