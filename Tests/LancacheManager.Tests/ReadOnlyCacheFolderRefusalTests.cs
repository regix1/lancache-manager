using LancacheManager.Configuration;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Every refusal that can give the PUID/PGID advice for a cache folder it cannot delete in: Clear All Cache, the
/// datasource cache clear, the cache removal routes' folder check and a corruption removal. The advice fits only a
/// folder whose ownership or mode denies the write. A folder mounted read-only on purpose needs a writable mount, and
/// one the probe could not check needs no ownership change, so neither may be told to fix PUID/PGID. Each refusal
/// also names its reason by a key both locales define, so a reader of either language reads it in their own.
/// </summary>
public sealed class ReadOnlyCacheFolderRefusalTests
{
    private const string DatasourceName = "alpha";

    /// <summary>The words of the PUID/PGID advice, as the refusals write it.</summary>
    private const string Advice = "incorrect PUID/PGID settings";

    private static readonly Member[] Members =
    [
        new("CacheController.cs", "Clear All Cache",
            async scene => Refused(await scene.Controller().ClearAllCacheAsync(CancellationToken.None))),
        new("CacheController.cs", "the datasource cache clear",
            async scene => Refused(await scene.Controller().ClearDatasourceCacheAsync(DatasourceName, CancellationToken.None))),
        new("CacheRouteGuards.cs", "the cache removal routes' folder check",
            async scene => Refused(await CacheRouteGuards.EnsureDirectoriesWritable(
                scene.Paths, NullLogger.Instance, "remove service cache", "[Test]", CancellationToken.None))),
        new("CacheController.cs", "a corruption removal", scene => Task.FromResult(scene.CorruptionRefusal()))
    ];

    [Fact]
    public async Task ACacheFolderReadOnlyByMountOrUncheckedGetsNoOwnershipAdviceAsync()
    {
        AssertEveryAdvisingFileIsChecked();

        var wrong = new List<string>();
        foreach (var access in new[] { DirectoryWriteAccess.ReadOnlyMount, DirectoryWriteAccess.Indeterminate })
        {
            foreach (var member in Members)
            {
                using var scene = new Scene(access);
                var refusal = await member.Refuse(scene);
                if (refusal is null)
                {
                    wrong.Add($"{member.What} with a {access} cache folder was not refused");
                    continue;
                }

                var english = refusal.StageKey is { } key ? LocaleKeys.TextAt(LocaleKeys.Locales.Value[0], key) : null;
                if (refusal.Error.Contains(Advice, StringComparison.Ordinal)
                    || (english is not null && english.Contains(Advice, StringComparison.Ordinal)))
                {
                    wrong.Add($"{member.What} with a {access} cache folder gives the PUID/PGID advice: "
                        + $"'{refusal.Error}', key '{refusal.StageKey}' ('{english}')");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task AReadOnlyCacheFolderRefusalNamesItsReasonByAKeyBothLocalesDefineAsync()
    {
        AssertEveryAdvisingFileIsChecked();

        var wrong = new List<string>();
        foreach (var access in new[] { DirectoryWriteAccess.OwnershipOrModeDenied, DirectoryWriteAccess.ReadOnlyMount, DirectoryWriteAccess.Indeterminate })
        {
            foreach (var member in Members)
            {
                using var scene = new Scene(access);
                var refusal = await member.Refuse(scene);
                if (refusal is null)
                {
                    wrong.Add($"{member.What} with a {access} cache folder was not refused");
                }
                else if (refusal.StageKey is not { } key || !LocaleKeys.TranslatedInBothLocales(key))
                {
                    wrong.Add($"{member.What} with a {access} cache folder sent key '{refusal.StageKey}', which en.json and "
                        + $"zh.json do not both define, so a Chinese reader gets the English '{refusal.Error}'");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>Every controller file that writes the advice has its refusals in <see cref="Members"/>.</summary>
    private static void AssertEveryAdvisingFileIsChecked()
    {
        var controllers = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager", "Controllers");
        var advising = Directory.EnumerateFiles(controllers, "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadLines(file).Any(line =>
                line.Contains(Advice, StringComparison.Ordinal)
                && !line.TrimStart().StartsWith("//", StringComparison.Ordinal)))
            .Select(file => Path.GetFileName(file))
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(advising.Count > 0, "no controller file that gives the PUID/PGID advice was found, so this check reads nothing");
        var unlisted = advising.Except(Members.Select(member => member.File)).ToList();
        Assert.True(unlisted.Count == 0,
            "these controller files give the PUID/PGID advice but no refusal of theirs is checked here:\n" + string.Join("\n", unlisted));
    }

    private static Refusal? Refused(IActionResult? answer) =>
        answer is BadRequestObjectResult { Value: ErrorResponse error } ? new Refusal(error.Error, error.StageKey) : null;

    private sealed record Refusal(string Error, string? StageKey);

    private sealed record Member(string File, string What, Func<Scene, Task<Refusal?>> Refuse);

    /// <summary>One enabled datasource whose cache folder the write probe answers with the given access.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-read-only-folder-" + Guid.NewGuid().ToString("N"));
        private readonly DirectoryWriteAccess _cacheAccess;
        private readonly DatasourceService _datasources;

        public Scene(DirectoryWriteAccess cacheAccess)
        {
            _cacheAccess = cacheAccess;
            var cache = Path.Combine(_root, "cache");
            var logs = Path.Combine(_root, "logs");
            Directory.CreateDirectory(cache);
            Directory.CreateDirectory(logs);
            Paths = new CacheAccessPaths(_root, cache, logs, cacheAccess);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LanCache:DataSources:0:Name"] = DatasourceName,
                    ["LanCache:DataSources:0:CachePath"] = cache,
                    ["LanCache:DataSources:0:LogPath"] = logs,
                    ["LanCache:DataSources:0:Enabled"] = "true",
                    ["LanCache:DataSources:0:SchemeOverride"] = DatasourceSchemeOverrideValues.Monolithic
                })
                .Build();
            _datasources = new DatasourceService(configuration, Paths, NullLogger<DatasourceService>.Instance);
        }

        public CacheAccessPaths Paths { get; }

        public CacheController Controller() =>
            CacheSizeWaitlistTests.CreateController(new CacheFileCountRouteTests.RecordingWaitlist(), NotificationMode.All, _datasources);

        public Refusal? CorruptionRefusal()
        {
            var datasource = new ResolvedDatasource
            {
                Name = DatasourceName,
                CachePath = Paths.GetCacheDirectory(),
                LogPath = Paths.GetLogsDirectory(),
                CacheWriteAccess = _cacheAccess,
                LogsWriteAccess = DirectoryWriteAccess.Writable
            };
            var refusal = ClearMissingFolderTextTests.CorruptionCheck(datasource);
            return refusal is null ? null : new Refusal(refusal.Message, refusal.StageKey);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // A temp folder that will not delete is not worth failing a test over.
            }
        }
    }

    /// <summary>The full-disk test folders, with the cache folder's write probe answering <paramref name="cacheAccess"/>.</summary>
    private sealed class CacheAccessPaths(string root, string cache, string logs, DirectoryWriteAccess cacheAccess)
        : FullDiskDeleteRoutesTests.FullDiskPaths(root, cache, logs, new HashSet<string>(StringComparer.Ordinal))
    {
        public override DirectoryWriteAccess GetDirectoryWriteAccess(string directoryPath) =>
            string.Equals(FullDiskDeleteRoutesTests.Normalize(directoryPath), FullDiskDeleteRoutesTests.Normalize(GetCacheDirectory()), StringComparison.Ordinal)
                ? cacheAccess
                : base.GetDirectoryWriteAccess(directoryPath);
    }
}
