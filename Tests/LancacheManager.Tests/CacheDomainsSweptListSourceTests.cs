using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LancacheManager.Tests;

/// <summary>
/// A Status Check sweep checks one cache-domains list and dates its failing names from the commit
/// history of the repository that list came from. The list on screen, the list swept and the history
/// that dates it must all name the same source: a list whose source is not on record is never shown
/// or dated as the repository configured now, and a repository change while a sweep runs never
/// dates one repository's list from another's history.
/// </summary>
public sealed class CacheDomainsSweptListSourceTests : IDisposable
{
    private const string DefaultRepo = "https://github.com/uklans/cache-domains.git";
    private const string DefaultBranch = "master";
    private const string OtherRepo = "https://github.com/example/other-domains.git";
    private const string OtherBranch = "main";
    private const string DefaultArchiveUrl = "https://github.com/uklans/cache-domains/archive/master.tar.gz";
    private const string OtherArchiveUrl = "https://github.com/example/other-domains/archive/main.tar.gz";
    private const string DefaultCommitsUrl = "https://api.github.com/repos/uklans/cache-domains/commits";
    private const string OtherCommitsUrl = "https://api.github.com/repos/example/other-domains/commits";

    // IP literals, so the system resolver answers each one at once without a network lookup. The
    // cache answers at CacheIp, so KnownName resolves to the cache and each failing name does not.
    private const string CacheIp = "203.0.113.5";
    private const string KnownName = CacheIp;
    private const string FailingInDefault = "198.51.100.7";
    private const string FailingInOther = "198.51.100.8";

    private const string SteamManifest = """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}""";

    private static readonly DateTime _addedInDefaultUtc = new(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime _addedInOtherUtc = new(2025, 5, 5, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>Every order of the sweep and the repository change, the sweep started before it finishes.</summary>
    private static readonly string[][] _sweepOrders =
    [
        ["install the other list", "start the sweep", "finish the sweep"],
        ["start the sweep", "install the other list", "finish the sweep"],
        ["start the sweep", "finish the sweep", "install the other list"]
    ];

    private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), "cache-domains-swept-source-" + Guid.NewGuid().ToString("N"));
    private readonly CacheDomainsAddedDatesTests.GitHubHandler _handler = new();
    private bool _otherArchiveAnswers = true;

    public CacheDomainsSweptListSourceTests()
    {
        _handler.OnRequest = (url, _) => Task.FromResult<HttpResponseMessage?>(url switch
        {
            DefaultArchiveUrl => CacheDomainsTestEnvironment.ArchiveResponse($"{KnownName}\n{FailingInDefault}"),
            OtherArchiveUrl when _otherArchiveAnswers => CacheDomainsTestEnvironment.ArchiveResponse($"{KnownName}\n{FailingInOther}"),
            _ => null
        });
        _handler.Answers[$"{DefaultCommitsUrl}?sha={DefaultBranch}"] = JsonSerializer.Serialize(new[]
        {
            CacheDomainsAddedDatesTests.Commit("d2", "2026-11-01T10:00:00Z"),
            CacheDomainsAddedDatesTests.Commit("d1", "2026-10-01T10:00:00Z")
        });
        _handler.Answers[$"{DefaultCommitsUrl}/d2"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -1 +1,2 @@\n+" + FailingInDefault));
        _handler.Answers[$"{DefaultCommitsUrl}/d1"] = CacheDomainsAddedDatesTests.Files(("steam.txt", "@@ -0,0 +1 @@\n+" + KnownName));
        // The other repository added the default list's failing name too, on a date of its own.
        _handler.Answers[$"{OtherCommitsUrl}?sha={OtherBranch}"] = JsonSerializer.Serialize(new[]
        {
            CacheDomainsAddedDatesTests.Commit("o2", "2025-05-05T10:00:00Z"),
            CacheDomainsAddedDatesTests.Commit("o1", "2025-04-01T10:00:00Z")
        });
        _handler.Answers[$"{OtherCommitsUrl}/o2"] = CacheDomainsAddedDatesTests.Files(
            ("steam.txt", "@@ -1 +1,3 @@\n+" + FailingInDefault + "\n+" + FailingInOther));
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
    [InlineData("no source record", "NOFETCH", "shown source")]
    [InlineData("no source record", "a failed fetch", "shown source")]
    [InlineData("no source record", "a failed fetch", "swept dates")]
    [InlineData("an unreadable source record", "NOFETCH", "shown source")]
    [InlineData("an unreadable source record", "a failed fetch", "swept dates")]
    public async Task AListSavedWithoutItsSource_IsNeverShownOrDatedAsTheConfiguredRepoAsync(string record, string fetch, string member)
    {
        // The earlier version saved the default repository's list in the flat layout, with no record
        // of where it came from.
        string domainsDirectory = Path.Combine(_rootDirectory, "cache-domains");
        Directory.CreateDirectory(domainsDirectory);
        await File.WriteAllTextAsync(Path.Combine(domainsDirectory, "cache_domains.json"), SteamManifest);
        await File.WriteAllTextAsync(Path.Combine(domainsDirectory, "steam.txt"), $"{KnownName}\n{FailingInDefault}\n");
        if (record == "an unreadable source record")
        {
            await File.WriteAllTextAsync(Path.Combine(domainsDirectory, "source.json"), "{not-valid-json");
        }

        // Before the upgrade the person pointed the LANCache settings at another repository, whose
        // list this start cannot get.
        var environment = new CacheDomainsTestEnvironment
        {
            Repo = OtherRepo,
            Branch = OtherBranch,
            NoFetch = fetch == "NOFETCH" ? "true" : null
        };
        _otherArchiveAnswers = false;
        CacheDomainsService domains = environment.NewService(_rootDirectory, _handler, new CapturingLogger<CacheDomainsService>());

        if (member == "shown source")
        {
            for (int load = 1; load <= 2; load++)
            {
                CacheDomainsList list = (await domains.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
                DomainsSource source = domains.GetCurrentSource();
                bool savedListServed = list.Services.SelectMany(service => service.Domains).Contains(FailingInDefault);
                Assert.False(
                    savedListServed && source.RepoUrl == OtherRepo && source.Branch == OtherBranch,
                    $"{record}, {fetch}, load {load}: the list saved from {DefaultRepo}@{DefaultBranch} is shown as"
                    + $" {source.RepoUrl}@{source.Branch}, the repository configured now (fromCache {source.FromCache}).");
            }
        }
        else
        {
            var sweep = new HeldSweep(environment, domains);
            await sweep.StartAsync();
            StatusCheckResult result = await sweep.FinishAsync();
            DomainCheckResult failing = Assert.Single(result.Services.SelectMany(service => service.Domains), domain => domain.Status == "mismatched");
            Assert.Equal(FailingInDefault, failing.OriginalEntry);
            Assert.False(
                failing.AddedToListAtUtc == _addedInOtherUtc,
                $"{record}, {fetch}: the sweep checked the list saved from {DefaultRepo}@{DefaultBranch}, but {FailingInDefault}"
                + $" is dated {failing.AddedToListAtUtc:O} from the history of {OtherRepo}@{OtherBranch}.");
        }
    }

    [Fact]
    public async Task ASweepDatesItsFailingNamesFromTheHistoryOfTheListItSweptAsync()
    {
        var wrong = new List<string>();
        for (int index = 0; index < _sweepOrders.Length; index++)
        {
            string[] order = _sweepOrders[index];
            string root = Path.Combine(_rootDirectory, $"order-{index}");
            var environment = new CacheDomainsTestEnvironment();
            CacheDomainsService domains = environment.NewService(root, _handler, new CapturingLogger<CacheDomainsService>());
            CacheDomainsList first = (await domains.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
            Assert.Contains(FailingInDefault, Assert.Single(first.Services).Domains);

            var sweep = new HeldSweep(environment, domains);
            StatusCheckResult? result = null;
            foreach (string step in order)
            {
                if (step == "install the other list")
                {
                    // The person points the LANCache settings at another repository, and the
                    // domain dropdown's load installs that repository's list.
                    environment.Repo = OtherRepo;
                    environment.Branch = OtherBranch;
                    CacheDomainsList installed = (await domains.GetDomainsAsync(forceRefresh: false, CancellationToken.None)).List;
                    Assert.Contains(FailingInOther, Assert.Single(installed.Services).Domains);
                }
                else if (step == "start the sweep")
                {
                    await sweep.StartAsync();
                }
                else
                {
                    result = await sweep.FinishAsync();
                }
            }

            List<DomainCheckResult> failing = result!.Services
                .SelectMany(service => service.Domains)
                .Where(domain => domain.Status == "mismatched")
                .ToList();
            Assert.Single(failing);
            foreach (DomainCheckResult domain in failing)
            {
                DateTime ownDate = domain.OriginalEntry == FailingInDefault ? _addedInDefaultUtc : _addedInOtherUtc;
                string ownSource = domain.OriginalEntry == FailingInDefault
                    ? $"{DefaultRepo}@{DefaultBranch}"
                    : $"{OtherRepo}@{OtherBranch}";
                if (domain.AddedToListAtUtc is { } added && added != ownDate)
                {
                    wrong.Add($"{string.Join(" -> ", order)}: the sweep checked the list from {ownSource}, but {domain.OriginalEntry}"
                        + $" is dated {added:O}, not {ownDate:O} from that list's own history");
                }
            }
        }

        Assert.True(wrong.Count == 0, "A sweep mixed one repository's list with another's dates: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// A Status Check sweep over <paramref name="domains"/> that stops where it locates the cache,
    /// after it has read its domain list and before it resolves any name, until the test finishes it.
    /// </summary>
    private sealed class HeldSweep
    {
        private readonly TaskCompletionSource _located = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CacheScanDetectionPhaseTests.RecordingNotifications _recorded;
        private readonly StatusCheckService _service;

        public HeldSweep(CacheDomainsTestEnvironment environment, CacheDomainsService domains)
        {
            ISignalRNotificationService notifications =
                DispatchProxy.Create<ISignalRNotificationService, CacheScanDetectionPhaseTests.RecordingNotifications>();
            _recorded = (CacheScanDetectionPhaseTests.RecordingNotifications)(object)notifications;
            ILancacheServerLocator locator = CacheScanGateHarness.CreateProxy<ILancacheServerLocator>((method, _) =>
                method.Name == nameof(ILancacheServerLocator.LocateAsync)
                    ? HeldLocationAsync()
                    : NullReturningProxy.DefaultFor(method.ReturnType));
            IOptionsMonitor<PrefillNetworkOptions> networkOptions =
                CacheScanGateHarness.CreateProxy<IOptionsMonitor<PrefillNetworkOptions>>((method, _) =>
                    method.Name == "get_CurrentValue" ? new PrefillNetworkOptions() : null);
            _service = new StatusCheckService(
                NullLogger<StatusCheckService>.Instance,
                domains,
                locator,
                environment,
                DispatchProxy.Create<IContentPathCheckService, NullReturningProxy>(),
                new UnifiedOperationTracker(new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance),
                notifications,
                DispatchProxy.Create<IStateService, NullReturningProxy>(),
                networkOptions);
        }

        public async Task StartAsync()
        {
            Assert.NotNull(_service.StartSweep());
            await _located.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        public async Task<StatusCheckResult> FinishAsync()
        {
            _release.TrySetResult();
            object? ended = await _recorded.WaitForAsync(SignalREvents.StatusCheckComplete, _ => true);
            StatusCheckResult? result = _service.GetLastResult();
            Assert.True(result is not null, $"the sweep ended without a result: {JsonSerializer.Serialize(ended)}");
            return result!;
        }

        private async Task<LancacheServerLocation> HeldLocationAsync()
        {
            _located.TrySetResult();
            await _release.Task;
            return new LancacheServerLocation { CacheIps = [CacheIp], Source = "config" };
        }
    }
}
