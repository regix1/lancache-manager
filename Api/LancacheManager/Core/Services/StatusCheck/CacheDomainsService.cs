// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using CachedDomains = System.Tuple<LancacheManager.Models.CacheDomainsList, LancacheManager.Models.DomainsSource>;

namespace LancacheManager.Core.Services.StatusCheck;

/// <summary>
/// Acquires the uklans/cache-domains service/domain list: downloads the branch archive tarball
/// from GitHub in a SINGLE request (a raw.githubusercontent.com request per file gets the burst
/// 429-rate-limited - observed live as 15 of 26 services "none resolving" because their domain
/// files never arrived), tolerantly parses the 4 manifest shapes the ecosystem uses (design ported
/// from the monolithic fork's Go parser, extended to keep the actual domain strings - the fork
/// only kept counts), and persists the extracted files under
/// <see cref="IPathResolver.GetDataDirectory"/>/cache-domains/ so a restart or a NOFETCH deployment
/// can still serve a domain list.
/// </summary>
public sealed class CacheDomainsService : ICacheDomainsService
{
    // THE hardcoded-default site: CACHE_DOMAINS_REPO / CACHE_DOMAINS_BRANCH / NOFETCH each fall back
    // to these independently when absent from the lancache .env file.
    private const string DefaultRepoUrl = "https://github.com/uklans/cache-domains.git";
    private const string DefaultBranch = "master";
    private const bool DefaultNoFetch = false;

    private static readonly TimeSpan _staleAfter = TimeSpan.FromHours(24);

    private readonly ILogger<CacheDomainsService> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly ILancacheEnvFileReader _envReader;
    private readonly ILancacheEnvironmentSource _environmentSource;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISignalRNotificationService _notifications;
    private readonly TimeProvider _clock;
    private readonly string _domainsDirectory;

    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private CachedDomains? _cachedSnapshot;
    // Absolute UTC time and target repo/branch when an automatic load may ask GitHub again after a
    // failed fetch: 5 minutes after a transient failure (timeout, connection error with no HTTP
    // status, or 5xx) and 24 hours after any other failure; a user's Refresh still fetches at once.
    private RetryWait? _fetchRetryWait;

    // The commit-history lookup that dates newly listed names. GitHub answers anonymous API requests
    // 60 times an hour per address and a commit never changes, so each commit's added lines are read
    // once. A transient failure (budget timeout, connection failure with no HTTP status, or 5xx)
    // waits 5 minutes before asking again (at most 12 retries an hour, staying under the 60/hour
    // anonymous limit because read commits stay in _commitAdditions); a rate-limit, other 4xx, or
    // unreadable JSON waits 24 hours. A user's Refresh clears the wait and invalidates any in-flight
    // failure. The environment reads and the GitHub requests each get their own short budget, because
    // the sweep waits on the lookup before its heartbeat and a slow environment read must not shorten
    // GitHub's.
    private static readonly TimeSpan _historyBudget = TimeSpan.FromSeconds(5);
    // 5 minutes bounds worst-case retries to 12/hour, leaving headroom under GitHub's 60/hour limit.
    private static readonly TimeSpan _historyTransientRetryAfter = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, HashSet<string>> _commitAdditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _historyFailureLock = new();
    // Absolute UTC time and target repo/branch when the next commit-history lookup may ask GitHub again; cleared by Refresh.
    private RetryWait? _historyRetryWait;
    private long _historyRefreshGeneration;

    public CacheDomainsService(
        ILogger<CacheDomainsService> logger,
        IPathResolver pathResolver,
        ILancacheEnvFileReader envReader,
        ILancacheEnvironmentSource environmentSource,
        IHttpClientFactory httpClientFactory,
        ISignalRNotificationService notifications)
        : this(logger, pathResolver, envReader, environmentSource, httpClientFactory, notifications, TimeProvider.System)
    {
    }

    internal CacheDomainsService(
        ILogger<CacheDomainsService> logger,
        IPathResolver pathResolver,
        ILancacheEnvFileReader envReader,
        ILancacheEnvironmentSource environmentSource,
        IHttpClientFactory httpClients,
        ISignalRNotificationService notifications,
        TimeProvider clock)
    {
        _logger = logger;
        _pathResolver = pathResolver;
        _envReader = envReader;
        _environmentSource = environmentSource;
        _httpClientFactory = httpClients;
        _notifications = notifications;
        _clock = clock;
        _domainsDirectory = Path.Combine(_pathResolver.GetDataDirectory(), "cache-domains");
    }

    public Task<(CacheDomainsList List, DomainsSource Source)> GetDomainsAsync(bool forceRefresh, CancellationToken cancellationToken) =>
        LoadAsync(forceRefresh, cancellationToken);

    public async Task<CacheDomainsRefreshOutcome> RefreshDomainsAsync(CancellationToken cancellationToken)
    {
        // Only the first read asks Docker again after a failed one, so a silent Docker is waited for once.
        EnvValueResult noFetchResult = await _environmentSource.GetValueAsync("NOFETCH", rereadAfterFailure: true, cancellationToken);
        EnvValueResult repoResult = await _environmentSource.GetValueAsync("CACHE_DOMAINS_REPO", cancellationToken);
        EnvValueResult branchResult = await _environmentSource.GetValueAsync("CACHE_DOMAINS_BRANCH", cancellationToken);
        bool sourceUnread = noFetchResult.DockerUnread || repoResult.DockerUnread || branchResult.DockerUnread;
        if (sourceUnread && (_cachedSnapshot?.Item2.FetchedAtUtc is not null || LoadFromDisk() is not null))
        {
            (CacheDomainsList savedList, DomainsSource savedSource) = await LoadAsync(forceRefresh: false, cancellationToken);
            return new CacheDomainsRefreshOutcome
            {
                Success = false,
                BlockedReason = "Docker could not be read, so the source of the domain list is unknown; the saved list was kept.",
                BlockedStageKey = "errors.prefill.dockerUnavailable",
                Domains = savedList,
                Source = savedSource
            };
        }

        bool noFetch = EnvValueParsing.ParseBool(noFetchResult.Value) ?? DefaultNoFetch;
        if (noFetch)
        {
            // Never touch the network while NOFETCH is set - serve whatever is currently cached
            // (disk copy or empty) and let the controller turn this into a 409.
            var (list, source) = await LoadAsync(forceRefresh: false, cancellationToken);
            return new CacheDomainsRefreshOutcome
            {
                Success = false,
                BlockedReason = "NOFETCH is enabled in the LANCache .env file; refresh is disabled. Set NOFETCH=false (or remove it) to allow fetching an updated domain list.",
                BlockedStageKey = "errors.statusCheck.nofetchEnabled",
                Domains = list,
                Source = source
            };
        }

        ClearHistoryFailure();
        var (refreshedList, refreshedSource) = await LoadAsync(forceRefresh: true, cancellationToken);
        return new CacheDomainsRefreshOutcome { Success = true, Domains = refreshedList, Source = refreshedSource };
    }

    public DomainsSource GetCurrentSource()
    {
        // Sync convenience path for a cold-start GET before anything has ever triggered LoadAsync -
        // deliberately file-tier-only (no Docker round trip on a plain status read); once LoadAsync
        // has run at least once (sweep, dropdown fetch, or refresh), _cachedSnapshot (tiered, via
        // LoadAsync) is returned instead and this branch is never hit again.
        CachedDomains? cached = _cachedSnapshot;
        if (cached != null)
        {
            return cached.Item2;
        }

        var repoFromFile = _envReader.TryGetValue("CACHE_DOMAINS_REPO");
        var branchFromFile = _envReader.TryGetValue("CACHE_DOMAINS_BRANCH");
        var noFetchFromFile = _envReader.TryGetValue("NOFETCH");

        return new DomainsSource
        {
            RepoUrl = FirstNonEmpty(repoFromFile, DefaultRepoUrl),
            Branch = FirstNonEmpty(branchFromFile, DefaultBranch),
            EnvFilePath = _envReader.ResolvedPath,
            NoFetch = EnvValueParsing.ParseBool(noFetchFromFile) ?? DefaultNoFetch,
            EnvSource = repoFromFile != null || branchFromFile != null || noFetchFromFile != null ? "envFile" : "defaults",
            FromCache = false
        };
    }

    public async Task<Dictionary<string, DateTime>> GetAddedDatesAsync(
        IReadOnlyCollection<string> failingEntries,
        IReadOnlyCollection<string> knownEntries,
        DomainsSource source,
        CancellationToken cancellationToken)
    {
        var noDates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        if (failingEntries.Count == 0 || knownEntries.Count == 0 ||
            string.IsNullOrWhiteSpace(source.RepoUrl) || string.IsNullOrWhiteSpace(source.Branch))
        {
            return noDates;
        }

        string repoUrl = source.RepoUrl;
        string branch = source.Branch;
        long refreshGeneration = Interlocked.Read(ref _historyRefreshGeneration);

        if (Volatile.Read(ref _historyRetryWait)?.IsActive(_clock.GetUtcNow().UtcDateTime, repoUrl, branch) == true)
        {
            return noDates;
        }

        if (TryParseGitHubRepo(repoUrl) is not { } repo)
        {
            return noDates;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_historyBudget);
        // A lookup that never reached GitHub has no GitHub failure to wait out.
        bool askedGitHub = false;
        try
        {
            EnvValueResult noFetchResult = await _environmentSource.GetValueAsync("NOFETCH", budget.Token);
            if (noFetchResult.DockerUnread || (EnvValueParsing.ParseBool(noFetchResult.Value) ?? DefaultNoFetch))
            {
                return noDates;
            }

            var failing = new HashSet<string>(failingEntries, StringComparer.OrdinalIgnoreCase);
            var known = new HashSet<string>(knownEntries, StringComparer.OrdinalIgnoreCase);
            string commitsUrl = $"https://api.github.com/repos/{repo.Owner}/{repo.Repo}/commits";

            using HttpClient httpClient = _httpClientFactory.CreateClient(GitHubMappingHttpClient.ClientName);
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LancacheManager/1.0");
            httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            // One page of history, newest first. The walk stops at the first commit that added a name
            // the DNS server sends to the cache: that commit is on its list, so no older commit can
            // explain a failing name, and names added in that same commit stay undated.
            using var gitHubBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            gitHubBudget.CancelAfter(_historyBudget);
            askedGitHub = true;
            List<(string Sha, DateTime CommittedAtUtc)> commits = ParseCommitList(await httpClient.GetStringAsync(
                $"{commitsUrl}?sha={Uri.EscapeDataString(branch)}", gitHubBudget.Token));
            var dates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (var (sha, committedAtUtc) in commits)
            {
                if (!_commitAdditions.TryGetValue(sha, out HashSet<string>? added))
                {
                    added = ParseAddedEntries(await httpClient.GetStringAsync($"{commitsUrl}/{sha}", gitHubBudget.Token));
                    _commitAdditions[sha] = added;
                }

                if (added.Overlaps(known))
                {
                    return dates;
                }

                foreach (string entry in added.Where(failing.Contains))
                {
                    dates.TryAdd(entry, committedAtUtc);
                }
            }

            // The page ended before any commit the DNS server is shown to know, so nothing is proven.
            return noDates;
        }
        // Same failure set as the archive fetch; the budget running out counts as a failure, the
        // caller's own cancel propagates.
        catch (Exception ex) when ((ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            || ex is HttpRequestException or JsonException)
        {
            if (askedGitHub)
            {
                lock (_historyFailureLock)
                {
                    if (Interlocked.Read(ref _historyRefreshGeneration) == refreshGeneration)
                    {
                        Volatile.Write(
                            ref _historyRetryWait,
                            new RetryWait(_clock.GetUtcNow().UtcDateTime + RetryWaitForFailure(ex), repoUrl, branch));
                    }
                }
            }

            _logger.LogWarning(ex, "Status Check: failed to read the commit history of the domain list");
            return noDates;
        }
    }

    private static TimeSpan RetryWaitForFailure(Exception ex)
    {
        bool transientFailure = ex is OperationCanceledException
            || (ex is HttpRequestException httpEx && (httpEx.StatusCode is null || (int)httpEx.StatusCode >= 500));
        return transientFailure ? _historyTransientRetryAfter : _staleAfter;
    }

    /// <summary>Reads a GitHub commits list (newest first) into each commit's sha and commit time.
    /// Entries without either are skipped.</summary>
    internal static List<(string Sha, DateTime CommittedAtUtc)> ParseCommitList(string json)
    {
        var commits = new List<(string, DateTime)>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return commits;
        }

        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object &&
                entry.TryGetProperty("sha", out JsonElement sha) && sha.ValueKind == JsonValueKind.String &&
                entry.TryGetProperty("commit", out JsonElement commit) && commit.ValueKind == JsonValueKind.Object &&
                commit.TryGetProperty("committer", out JsonElement committer) && committer.ValueKind == JsonValueKind.Object &&
                committer.TryGetProperty("date", out JsonElement date) && date.ValueKind == JsonValueKind.String &&
                date.TryGetDateTime(out DateTime committedAtUtc))
            {
                commits.Add((sha.GetString()!, committedAtUtc));
            }
        }
        return commits;
    }

    /// <summary>Reads one GitHub commit's file patches into the list entries it added: per file, the
    /// lines it adds minus the lines it removes, so a line moved inside a file is not new. Each line
    /// is cleaned by <see cref="ParseDomainFile"/>'s rules. A file GitHub sends without a patch (a
    /// very large diff) adds nothing.</summary>
    internal static HashSet<string> ParseAddedEntries(string json)
    {
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return added;
        }

        foreach (var file in files.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.Object ||
                !file.TryGetProperty("patch", out JsonElement patch) || patch.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var lines = patch.GetString()!.Split('\n');
            var removed = ParseDomainFile(string.Join('\n', lines.Where(line => line.StartsWith('-')).Select(line => line[1..])));
            added.UnionWith(ParseDomainFile(string.Join('\n', lines.Where(line => line.StartsWith('+')).Select(line => line[1..])))
                .Except(removed, StringComparer.OrdinalIgnoreCase));
        }
        return added;
    }

    private async Task<(CacheDomainsList List, DomainsSource Source)> LoadAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        EnvValueResult repoResult = await _environmentSource.GetValueAsync("CACHE_DOMAINS_REPO", cancellationToken);
        EnvValueResult branchResult = await _environmentSource.GetValueAsync("CACHE_DOMAINS_BRANCH", cancellationToken);
        EnvValueResult noFetchResult = await _environmentSource.GetValueAsync("NOFETCH", cancellationToken);

        var repoUrl = FirstNonEmpty(repoResult.Value, DefaultRepoUrl);
        var branch = FirstNonEmpty(branchResult.Value, DefaultBranch);
        var noFetch = EnvValueParsing.ParseBool(noFetchResult.Value) ?? DefaultNoFetch;
        bool sourceUnread = repoResult.DockerUnread || branchResult.DockerUnread || noFetchResult.DockerUnread;
        var envSource = DetermineEnvSource(repoResult, branchResult, noFetchResult);
        // Contract v1.2: envFilePath is null when Docker inspect supplied any of the 3 variables.
        var envFilePath = envSource == "dockerInspect" ? null : _envReader.ResolvedPath;

        // A load that already has a list answers with it rather than queueing behind a running
        // fetch, which can hang for the client's 30 s timeout.
        CachedDomains? current = _cachedSnapshot;
        if (forceRefresh || current == null)
        {
            await _refreshLock.WaitAsync(cancellationToken);
        }
        else if (!await _refreshLock.WaitAsync(0, cancellationToken))
        {
            CachedDomains held = _cachedSnapshot ?? current;
            return (held.Item1, held.Item2);
        }

        try
        {
            current = _cachedSnapshot;
            CacheDomainsList? cachedList = current?.Item1;
            DomainsSource? cachedSource = current?.Item2;
            DateTime utcNow = _clock.GetUtcNow().UtcDateTime;
            bool hasHeldList = cachedList != null && cachedSource?.FetchedAtUtc is not null;
            bool sourceChanged = hasHeldList &&
                                 !SameRepoAndBranch(cachedSource!.RepoUrl, cachedSource.Branch, repoUrl, branch);
            bool isStale = cachedSource?.FetchedAtUtc is null ||
                           sourceChanged ||
                           utcNow - cachedSource.FetchedAtUtc.Value > _staleAfter;

            // A held list with no fetch time is the empty list from a failed first start, so it
            // keeps retrying on every load.
            bool recentFailure = cachedSource?.FetchedAtUtc is not null &&
                                 _fetchRetryWait?.IsActive(utcNow, repoUrl, branch) == true;

            // The repository, the branch or NOFETCH is unknown while Docker is unread, so a fetch could replace the
            // saved list with one from another source.
            (CacheDomainsList List, string? RepoUrl, string? Branch, DateTime FetchedAtUtc)? disk =
                sourceUnread && !hasHeldList ? LoadFromDisk() : null;
            bool keepSavedList = sourceUnread && (hasHeldList || disk is not null);
            if (keepSavedList)
            {
                _logger.LogWarning("Status Check: Docker could not be read, so the source of the domain list is unknown; keeping the saved list");
            }

            bool attemptFetch = !keepSavedList && !noFetch && (forceRefresh || cachedList == null || (isStale && !recentFailure));

            if (attemptFetch)
            {
                (CacheDomainsList? fetched, TimeSpan retryAfter, DomainsFailureReason? failureReason) = await TryFetchFromGitHubAsync(repoUrl, branch, cancellationToken);
                if (fetched == null)
                {
                    _fetchRetryWait = new RetryWait(_clock.GetUtcNow().UtcDateTime + retryAfter, repoUrl, branch, failureReason);
                }
                else
                {
                    _fetchRetryWait = null;
                    if (sourceChanged)
                    {
                        ClearHistoryFailure();
                    }

                    var freshSource = new DomainsSource
                    {
                        RepoUrl = repoUrl,
                        Branch = branch,
                        EnvFilePath = envFilePath,
                        EnvSource = envSource,
                        NoFetch = noFetch,
                        FetchedAtUtc = _clock.GetUtcNow().UtcDateTime,
                        FromCache = false
                    };
                    _cachedSnapshot = Tuple.Create(fetched, freshSource);

                    _notifications.NotifyAllFireAndForget(SignalREvents.CacheDomainsRefreshed, new { domainsSource = freshSource });
                    return (fetched, freshSource);
                }
            }

            // A held list with no fetch time is the empty fallback, so the disk is read again: a saved list that
            // could not be read once is not hidden until a restart.
            if (cachedList == null || cachedSource?.FetchedAtUtc is null)
            {
                disk ??= LoadFromDisk();
                if (disk is { } saved)
                {
                    bool showDiskFailure = !noFetch && (attemptFetch || recentFailure);
                    DomainsFailureReason? diskFailure = showDiskFailure ? _fetchRetryWait?.FailureReason : null;
                    var diskSource = new DomainsSource
                    {
                        RepoUrl = saved.RepoUrl ?? string.Empty,
                        Branch = saved.Branch ?? string.Empty,
                        EnvFilePath = envFilePath,
                        EnvSource = envSource,
                        NoFetch = noFetch,
                        FetchedAtUtc = saved.FetchedAtUtc,
                        FromCache = true,
                        Error = showDiskFailure
                            ? "Fetch failed; serving the last known domain list."
                            : null,
                        StageKey = diskFailure?.StageKey,
                        Context = diskFailure?.Context
                    };
                    _cachedSnapshot = Tuple.Create(saved.List, diskSource);
                    return (saved.List, diskSource);
                }

                DomainsFailureReason? emptyFailure = !noFetch ? _fetchRetryWait?.FailureReason : null;
                var emptyList = new CacheDomainsList();
                var emptySource = new DomainsSource
                {
                    RepoUrl = repoUrl,
                    Branch = branch,
                    EnvFilePath = envFilePath,
                    EnvSource = envSource,
                    NoFetch = noFetch,
                    FetchedAtUtc = null,
                    FromCache = false,
                    Error = noFetch
                        ? "NOFETCH is enabled and no cached cache-domains list exists on disk yet."
                        : "Unable to fetch the cache-domains list and no cached copy exists on disk.",
                    StageKey = noFetch ? "errors.statusCheck.domainsNotSaved" : emptyFailure?.StageKey,
                    Context = noFetch ? null : emptyFailure?.Context
                };
                _cachedSnapshot = Tuple.Create(emptyList, emptySource);
                return (emptyList, emptySource);
            }

            // Serving the in-memory cache (fetch skipped by NOFETCH/freshness, or fetch failed).
            bool showRetainedFailure = !noFetch && (attemptFetch || recentFailure);
            DomainsFailureReason? retainedFailure = showRetainedFailure ? _fetchRetryWait?.FailureReason : null;
            var retainedSource = new DomainsSource
            {
                RepoUrl = cachedSource.RepoUrl,
                Branch = cachedSource.Branch,
                EnvFilePath = envFilePath,
                EnvSource = envSource,
                NoFetch = noFetch,
                FetchedAtUtc = cachedSource.FetchedAtUtc,
                FromCache = true,
                Error = showRetainedFailure
                    ? "Fetch failed; serving the last known domain list."
                    : null,
                StageKey = retainedFailure?.StageKey,
                Context = retainedFailure?.Context
            };
            _cachedSnapshot = Tuple.Create(cachedList, retainedSource);
            return (cachedList, retainedSource);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>Reports the highest-priority tier that actually supplied a value among the 3
    /// domains-source variables (contract amendment v1.2): "dockerInspect" if any came from Docker,
    /// else "envFile" if any came from the .env file, else "defaults" (all 3 fell through to
    /// hardcoded consts).</summary>
    internal static string DetermineEnvSource(params EnvValueResult[] results)
    {
        if (results.Any(r => r.Value != null && r.Source == EnvValueSource.DockerInspect))
        {
            return "dockerInspect";
        }
        if (results.Any(r => r.Value != null && r.Source == EnvValueSource.EnvFile))
        {
            return "envFile";
        }
        return "defaults";
    }

    private async Task<(CacheDomainsList? List, TimeSpan RetryAfter, DomainsFailureReason? FailureReason)> TryFetchFromGitHubAsync(string repoUrl, string branch, CancellationToken cancellationToken)
    {
        string? archiveUrl = TryConvertToArchiveUrl(repoUrl, branch);
        if (archiveUrl == null)
        {
            _logger.LogWarning("Status Check: CACHE_DOMAINS_REPO '{RepoUrl}' is not a recognizable GitHub URL; skipping fetch", repoUrl);
            return (null, _staleAfter, _downloadFailedReason);
        }

        // Declared outside try so the catch can read the final redirect host from RequestUri.
        using var request = new HttpRequestMessage(HttpMethod.Get, archiveUrl);
        try
        {
            using HttpClient httpClient = _httpClientFactory.CreateClient(GitHubMappingHttpClient.ClientName);
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LancacheManager/1.0");
            httpClient.Timeout = TimeSpan.FromSeconds(30);
            httpClient.MaxResponseContentBufferSize = MaxArchiveBytes;

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            byte[] archiveBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            Dictionary<string, string> files = ExtractArchiveFiles(new MemoryStream(archiveBytes));

            if (!files.TryGetValue("cache_domains.json", out string? manifestJson))
            {
                _logger.LogWarning("Status Check: archive from {RepoUrl}@{Branch} contained no cache_domains.json", repoUrl, branch);
                return (null, _staleAfter, _downloadFailedReason);
            }

            List<(string Name, string Description, List<string> DomainFiles)> services = ParseCacheDomainsJson(manifestJson);
            if (services.Count == 0)
            {
                _logger.LogWarning("Status Check: cache_domains.json from {RepoUrl}@{Branch} had no recognizable service entries", repoUrl, branch);
                return (null, _staleAfter, _downloadFailedReason);
            }

            var result = new CacheDomainsList();
            var referencedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var emptiedServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, description, fileNames) in services)
            {
                var domains = new List<string>();
                bool fileMissing = false;
                foreach (var file in fileNames)
                {
                    var fileName = SanitizeFileName(file);
                    if (files.TryGetValue(fileName, out var fileContent))
                    {
                        domains.AddRange(ParseDomainFile(fileContent));
                        referencedFiles[fileName] = fileContent;
                    }
                    else
                    {
                        fileMissing = true;
                        _logger.LogWarning("Status Check: domain file {File} for service {Service} is missing from the {RepoUrl}@{Branch} archive", file, name, repoUrl, branch);
                    }
                }

                if (fileMissing && domains.Count == 0)
                {
                    emptiedServices.Add(name);
                }

                // De-dup case-insensitively (within a file and across a service's multiple domain
                // files), preserving first-seen order - duplicate hostnames otherwise inflate
                // TotalCount and collide as React keys.
                result.Services.Add(new CacheDomainService
                {
                    Name = name,
                    Description = description,
                    Domains = DedupeDomainsPreservingOrder(domains)
                });
            }

            if (result.Services.All(s => s.Domains.Count == 0))
            {
                // A manifest whose files all failed to materialize is a broken fetch, not a valid
                // list - serving it would cache an all-"none resolving" sweep for 24 hours. Fall
                // through to the disk copy instead.
                _logger.LogWarning("Status Check: archive from {RepoUrl}@{Branch} yielded no domains for any service; ignoring it", repoUrl, branch);
                return (null, _staleAfter, _downloadFailedReason);
            }

            if (emptiedServices.Count > 0)
            {
                CachedDomains? held = _cachedSnapshot;
                CacheDomainsList? previous = held?.Item2.FetchedAtUtc is not null
                    && SameRepoAndBranch(held.Item2.RepoUrl, held.Item2.Branch, repoUrl, branch) ? held.Item1 : null;
                if (previous == null && LoadFromDisk() is { } saved && SameRepoAndBranch(saved.RepoUrl, saved.Branch, repoUrl, branch))
                {
                    previous = saved.List;
                }

                CacheDomainService? emptied = previous?.Services.Find(s => s.Domains.Count > 0 && emptiedServices.Contains(s.Name));
                if (emptied != null)
                {
                    _logger.LogWarning("Status Check: archive from {RepoUrl}@{Branch} lacks the domain file of service {Service}, which the saved list has names for; keeping the saved list", repoUrl, branch, emptied.Name);
                    return (null, _staleAfter, _downloadFailedReason);
                }
            }

            // Persist only after the archive proved usable, so a bad fetch can never clobber a
            // good disk copy.
            // Written without the caller's token: a cancel between these writes would leave the new
            // manifest naming domain files that were never written, and a restart serves that copy.
            // The whole list goes into a new folder, and one rename of current.txt switches a restart
            // to it, so a restart reads the whole old list or the whole new one, never a mix. Either
            // way the fetched list is still served from memory.
            EnsureDomainsDirectory();
            var listFolderName = "list-" + Guid.NewGuid().ToString("N");
            var listFolder = Path.Combine(_domainsDirectory, listFolderName);
            var pointerPath = Path.Combine(_domainsDirectory, "current.txt");
            var switched = false;
            try
            {
                Directory.CreateDirectory(listFolder);
                foreach (var (fileName, fileContent) in referencedFiles)
                {
                    await File.WriteAllTextAsync(Path.Combine(listFolder, fileName), fileContent, CancellationToken.None);
                }
                await File.WriteAllTextAsync(Path.Combine(listFolder, "cache_domains.json"), manifestJson, CancellationToken.None);
                string sourceJson = JsonSerializer.Serialize(new { repoUrl, branch });
                await File.WriteAllTextAsync(Path.Combine(listFolder, "source.json"), sourceJson, CancellationToken.None);
                await AtomicFile.ReplaceFileAsync(pointerPath, listFolderName);
                switched = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Status Check: failed to save the cache-domains list to {Path}", _domainsDirectory);
                try
                {
                    Directory.Delete(listFolder, recursive: true);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(cleanupEx, "Status Check: failed to delete the unused list folder {Path}", listFolder);
                }
            }

            _logger.LogInformation(
                "Status Check: fetched cache-domains archive from {RepoUrl}@{Branch} ({ServiceCount} services, {DomainCount} domains)",
                repoUrl, branch, result.Services.Count, result.Services.Sum(s => s.Domains.Count));

            if (switched)
            {
                // Older list folders, the flat layout from earlier versions and leftovers of a crashed
                // save are no longer read, so a failure to clear them leaves the new list good.
                try
                {
                    foreach (string entry in Directory.EnumerateFileSystemEntries(_domainsDirectory))
                    {
                        if (entry == pointerPath || entry == listFolder)
                        {
                            continue;
                        }
                        try
                        {
                            if (Directory.Exists(entry))
                            {
                                Directory.Delete(entry, recursive: true);
                            }
                            else
                            {
                                File.Delete(entry);
                            }
                        }
                        catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                        {
                            _logger.LogWarning(cleanupEx, "Status Check: failed to delete the old cache-domains entry {Path}", entry);
                        }
                    }
                }
                catch (Exception listEx) when (listEx is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(listEx, "Status Check: failed to list the old cache-domains entries in {Path}", _domainsDirectory);
                }
            }

            return (result, TimeSpan.Zero, null);
        }
        // InvalidData/EndOfStream/Format cover a corrupt or truncated tarball (GZipStream and
        // TarReader throw all three) - a bad archive must degrade to the disk copy, never fail
        // the sweep. The caller's own cancel is not a failed fetch, so it propagates; the client timeout
        // still counts as one. Oversized archives report ConfigurationLimitExceeded with no status
        // code, which means the host did answer and the download failed.
        catch (Exception ex) when ((ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            || ex is HttpRequestException or InvalidDataException or EndOfStreamException or FormatException)
        {
            _logger.LogWarning(ex, "Status Check: failed to fetch cache-domains archive from {RepoUrl}@{Branch}", repoUrl, branch);
            bool hostUnreachable = (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                || ex is HttpRequestException
                {
                    StatusCode: null,
                    HttpRequestError: not HttpRequestError.ConfigurationLimitExceeded
                };
            DomainsFailureReason reason = hostUnreachable
                ? new DomainsFailureReason(
                    HttpClientExtensions.HostUnreachableStageKey,
                    new DomainsSourceContext(request.RequestUri!.Host))
                : _downloadFailedReason;
            return (null, RetryWaitForFailure(ex), reason);
        }
        // JsonElement throws InvalidOperationException when a value has another type than the one asked for.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Status Check: cache_domains.json from {RepoUrl}@{Branch} was not valid JSON or held a value of the wrong type", repoUrl, branch);
            return (null, _staleAfter, _downloadFailedReason);
        }
    }

    private static readonly DomainsFailureReason _downloadFailedReason = new("errors.statusCheck.domainsDownloadFailed");

    // The uklans archive is ~12 KB; these bounds only exist so a misconfigured CACHE_DOMAINS_REPO
    // pointing at a huge repository can't balloon memory.
    private const long MaxArchiveBytes = 16 * 1024 * 1024;
    private const long MaxArchiveEntryBytes = 4 * 1024 * 1024;

    /// <summary>Extracts the manifest/domain files from a gzipped GitHub branch tarball into a
    /// base-filename -&gt; content map (archive paths carry a <c>{repo}-{branch}/</c> prefix, and
    /// <see cref="SanitizeFileName"/> already keys the disk cache by base name). Only .json/.txt
    /// entries are kept - the repo's scripts are irrelevant here.</summary>
    internal static Dictionary<string, string> ExtractArchiveFiles(Stream archiveStream)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var gzip = new GZipStream(archiveStream, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                entry.DataStream == null ||
                entry.Length > MaxArchiveEntryBytes)
            {
                continue;
            }

            var name = Path.GetFileName(entry.Name);
            if (name.Length == 0 ||
                (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                 !name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            using var streamReader = new StreamReader(entry.DataStream);
            files[name] = streamReader.ReadToEnd();
        }
        return files;
    }

    private (CacheDomainsList List, string? RepoUrl, string? Branch, DateTime FetchedAtUtc)? LoadFromDisk()
    {
        string manifestPath = Path.Combine(_domainsDirectory, "cache_domains.json");
        try
        {
            string listFolder = ListFolder();
            manifestPath = Path.Combine(listFolder, "cache_domains.json");
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            string manifestJson = File.ReadAllText(manifestPath);
            List<(string Name, string Description, List<string> DomainFiles)> services = ParseCacheDomainsJson(manifestJson);
            var result = new CacheDomainsList();

            foreach (var (name, description, files) in services)
            {
                var domains = new List<string>();
                foreach (var file in files)
                {
                    string filePath = Path.Combine(listFolder, SanitizeFileName(file));
                    if (File.Exists(filePath))
                    {
                        domains.AddRange(ParseDomainFile(File.ReadAllText(filePath)));
                    }
                }
                result.Services.Add(new CacheDomainService
                {
                    Name = name,
                    Description = description,
                    Domains = DedupeDomainsPreservingOrder(domains)
                });
            }

            if (result.Services.All(s => s.Domains.Count == 0))
            {
                // Same guard as the fetch path: a manifest with no readable domain files would
                // drive an all-"none resolving" sweep. Better to report no list at all.
                _logger.LogWarning("Status Check: cached cache-domains list at {Path} has no domains for any service; ignoring it", _domainsDirectory);
                return null;
            }

            string? diskRepoUrl = null;
            string? diskBranch = null;
            string sourcePath = Path.Combine(listFolder, "source.json");
            if (File.Exists(sourcePath))
            {
                try
                {
                    using JsonDocument sourceDoc = JsonDocument.Parse(File.ReadAllText(sourcePath));
                    if (sourceDoc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (sourceDoc.RootElement.TryGetProperty("repoUrl", out JsonElement repoEl)
                            && repoEl.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(repoEl.GetString()))
                        {
                            diskRepoUrl = repoEl.GetString();
                        }
                        if (sourceDoc.RootElement.TryGetProperty("branch", out JsonElement branchEl)
                            && branchEl.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(branchEl.GetString()))
                        {
                            diskBranch = branchEl.GetString();
                        }
                    }
                }
                // A refused read is left to the outer catch, so this load holds nothing and the next one reads again.
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Status Check: failed to read saved cache-domains source at {Path}; treating saved list source as unknown", sourcePath);
                }
            }

            return (result, diskRepoUrl, diskBranch, File.GetLastWriteTimeUtc(manifestPath));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Status Check: failed to load cached cache-domains list from disk at {Path}", manifestPath);
            return null;
        }
    }

    private void ClearHistoryFailure()
    {
        lock (_historyFailureLock)
        {
            Interlocked.Increment(ref _historyRefreshGeneration);
            Volatile.Write(ref _historyRetryWait, null);
        }
    }

    private static bool SameRepoAndBranch(string? leftRepoUrl, string? leftBranch, string rightRepoUrl, string rightBranch) =>
        string.Equals(leftRepoUrl?.Trim(), rightRepoUrl.Trim(), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(leftBranch?.Trim(), rightBranch.Trim(), StringComparison.Ordinal);

    private sealed record DomainsFailureReason(string StageKey, DomainsSourceContext? Context = null);

    private sealed record RetryWait(DateTime RetryAtUtc, string RepoUrl, string Branch, DomainsFailureReason? FailureReason = null)
    {
        public bool IsActive(DateTime utcNow, string repoUrl, string branch) =>
            utcNow < RetryAtUtc && SameRepoAndBranch(RepoUrl, Branch, repoUrl, branch);
    }

    /// <summary>The folder current.txt names, or cache-domains itself when current.txt is absent:
    /// installs from earlier versions and NOFETCH installs hold only the flat layout.</summary>
    private string ListFolder()
    {
        var pointerPath = Path.Combine(_domainsDirectory, "current.txt");
        return File.Exists(pointerPath)
            ? Path.Combine(_domainsDirectory, SanitizeFileName(File.ReadAllText(pointerPath).Trim()))
            : _domainsDirectory;
    }

    private void EnsureDomainsDirectory()
    {
        try
        {
            if (!Directory.Exists(_domainsDirectory))
            {
                Directory.CreateDirectory(_domainsDirectory);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Status Check: failed to create cache-domains directory at {Path}", _domainsDirectory);
        }
    }

    private static string SanitizeFileName(string file) => Path.GetFileName(file);

    private static string FirstNonEmpty(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    /// <summary>
    /// Converts a GitHub repo URL (https://github.com/owner/repo.git, https://github.com/owner/repo,
    /// or git@github.com:owner/repo.git) into the branch archive tarball URL - ONE request for the
    /// whole repo, where per-file raw.githubusercontent.com requests get burst-rate-limited (429).
    /// Returns <c>null</c> for anything that isn't a recognizable GitHub URL.
    /// </summary>
    internal static string? TryConvertToArchiveUrl(string repoUrl, string branch)
    {
        if (string.IsNullOrWhiteSpace(branch) || TryParseGitHubRepo(repoUrl) is not { } repo)
        {
            return null;
        }

        // The bare-ref archive form (not refs/heads/) so CACHE_DOMAINS_BRANCH may also name a tag,
        // a commit SHA, or a slashed branch, matching what the raw-file URLs this replaced accepted.
        return $"https://github.com/{repo.Owner}/{repo.Repo}/archive/{branch}.tar.gz";
    }

    /// <summary>The owner and repository of a GitHub repo URL in any of the forms
    /// <see cref="TryConvertToArchiveUrl"/> accepts; <c>null</c> for anything else.</summary>
    internal static (string Owner, string Repo)? TryParseGitHubRepo(string repoUrl)
    {
        if (string.IsNullOrWhiteSpace(repoUrl))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            repoUrl.Trim(),
            @"github\.com[:/]+(?<owner>[^/]+)/(?<repo>[^/]+?)(\.git)?/?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (!match.Success)
        {
            return null;
        }

        var owner = match.Groups["owner"].Value;
        var repo = match.Groups["repo"].Value;
        if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(repo))
        {
            return null;
        }

        return (owner, repo);
    }

    /// <summary>
    /// Tolerantly parses the 4 shapes the cache-domains ecosystem uses (design ported from the
    /// monolithic fork's Go parser at <c>admin/backend/services/domains.go</c>, format 1 is
    /// canonical/upstream):
    /// <list type="number">
    /// <item>{ "cache_domains": [ { "name", "description", "domain_files": [...] }, ... ] }</item>
    /// <item>{ "cache_domains": { "service": { "domain_files": [...] } } }</item>
    /// <item>{ "service": { "domain_files": [...] } } (no wrapper key)</item>
    /// <item>{ "service": ["file1.txt", "file2.txt"] } (bare array)</item>
    /// </list>
    /// Unlike the Go original, this keeps the individual domain_files list per service (the caller
    /// then reads each file for the actual domain strings - this parser never opens .txt files).
    /// </summary>
    internal static List<(string Name, string Description, List<string> DomainFiles)> ParseCacheDomainsJson(string json)
    {
        var results = new List<(string, string, List<string>)>();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return results;
        }

        if (root.TryGetProperty("cache_domains", out var cacheDomainsEl))
        {
            if (cacheDomainsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in cacheDomainsEl.EnumerateArray())
                {
                    var name = entry.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }
                    var description = entry.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                    var files = ExtractDomainFiles(entry);
                    results.Add((name, description, files));
                }
                return results;
            }

            if (cacheDomainsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in cacheDomainsEl.EnumerateObject())
                {
                    results.Add(ParseServiceObject(prop.Name, prop.Value));
                }
                return results;
            }
        }

        foreach (var prop in root.EnumerateObject())
        {
            results.Add(ParseServiceObject(prop.Name, prop.Value));
        }

        return results;
    }

    private static (string Name, string Description, List<string> DomainFiles) ParseServiceObject(string name, JsonElement value)
    {
        var description = string.Empty;
        List<string> files;

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("description", out var d))
            {
                description = d.GetString() ?? string.Empty;
            }
            files = ExtractDomainFiles(value);
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            // Format 4: bare array of filenames.
            files = new List<string>();
            foreach (var f in value.EnumerateArray())
            {
                var s = f.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    files.Add(s);
                }
            }
        }
        else
        {
            files = new List<string>();
        }

        return (name, description, files);
    }

    private static List<string> ExtractDomainFiles(JsonElement serviceElement)
    {
        var files = new List<string>();
        if (serviceElement.TryGetProperty("domain_files", out var df) && df.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in df.EnumerateArray())
            {
                var s = f.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    files.Add(s);
                }
            }
        }
        return files;
    }

    /// <summary>
    /// Parses a cache-domains <c>.txt</c> file: one hostname per line, blank lines and lines
    /// starting with <c>#</c> skipped, wildcard entries (leading <c>*</c>) kept verbatim - the
    /// sweep does the <c>*.x.y -&gt; status-check.x.y</c> substitution, not this parser. A trailing
    /// inline comment is also stripped, mirroring <see cref="LancacheEnvFileReader.ParseEnvLines"/>'s
    /// rule for unquoted values: a <c>#</c> preceded by whitespace starts a comment.
    /// </summary>
    internal static List<string> ParseDomainFile(string content)
    {
        var domains = new List<string>();
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            for (var i = 1; i < line.Length; i++)
            {
                if (line[i] == '#' && char.IsWhiteSpace(line[i - 1]))
                {
                    line = line[..i].TrimEnd();
                    break;
                }
            }

            if (line.Length == 0)
            {
                continue;
            }

            domains.Add(line);
        }
        return domains;
    }

    /// <summary>De-dups a service's accumulated domain list (already merged across all of its
    /// domain_files) case-insensitively, preserving first-seen order.</summary>
    internal static List<string> DedupeDomainsPreservingOrder(IEnumerable<string> domains) =>
        domains.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
