using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Middleware;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Covers the PICS depot graph being let go once its cache entry expires. The parsed graph runs to
/// hundreds of megabytes, so keeping the expired one until some later reader happens to replace it
/// leaves a stale copy resident for as long as nothing asks for the mappings.
/// </summary>
public sealed class PicsDataServiceCacheTests : IDisposable
{
    private const string MappingFileName = "pics_depot_mappings.json";

    private readonly string _root;
    private readonly IPathResolver _pathResolver;
    private readonly string _mappingFile;

    public PicsDataServiceCacheTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-pics-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)_pathResolver).Root = _root;

        var picsDirectory = _pathResolver.GetPicsDirectory();
        Directory.CreateDirectory(picsDirectory);
        _mappingFile = Path.Combine(picsDirectory, MappingFileName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFromJsonAsync_AfterExpiry_ReturnsANewlyParsedGraph()
    {
        var clock = new SteppedClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var service = CreateService(clock);

        var first = await service.LoadFromJsonAsync();
        var whileFresh = await service.LoadFromJsonAsync();

        Assert.NotNull(first);
        Assert.Same(first, whileFresh);

        clock.Advance(TimeSpan.FromMinutes(6));
        var afterExpiry = await service.LoadFromJsonAsync();

        Assert.NotNull(afterExpiry);
        Assert.NotSame(first, afterExpiry);
        Assert.Equal(first!.DepotMappings!.Count, afterExpiry!.DepotMappings!.Count);
    }

    [Fact]
    public async Task LoadFromJsonAsync_WhenTheExpiredEntryCannotBeReplaced_StillLetsTheGraphGo()
    {
        var clock = new SteppedClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var service = CreateService(clock);

        Assert.NotNull(await service.LoadFromJsonAsync());

        // A depot scan truncates the mapping file while it rewrites it, so the reload that follows
        // the expiry has nothing to cache. The expired graph must be gone even then, which is what
        // separates releasing it up front from overwriting it once a replacement has been parsed.
        File.WriteAllText(_mappingFile, string.Empty);
        clock.Advance(TimeSpan.FromMinutes(6));

        Assert.Null(await service.LoadFromJsonAsync());
        Assert.Null(typeof(PicsDataService)
            .GetField("_cachedPicsData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service));
    }

    [Fact]
    public async Task AFileDeletedRightAfterItWasRead_MeansNoneAndDropsTheKeptCopyAsync()
    {
        PicsDataService service = CreateService(TimeProvider.System);
        Assert.NotNull(await service.LoadFromJsonAsync());

        File.Delete(_mappingFile);

        Assert.Null(await service.LoadFromJsonAsync());
        Assert.Null(typeof(PicsDataService)
            .GetField("_cachedPicsData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service));
    }

    [Fact]
    public async Task ADamagedFile_MeansNoneAndIsRemovedAsync()
    {
        PicsDataService service = CreateService(TimeProvider.System);
        File.WriteAllText(_mappingFile, "{\"metadata\":{\"lastChange");

        Assert.Null(await service.LoadFromJsonAsync());
        Assert.False(File.Exists(_mappingFile));
    }

    // A folder in place of the file refuses the read on every system.
    [Fact]
    public async Task AFileThatMayNotBeRead_IsAnErrorAndNoSaveReplacesItAsync()
    {
        int replaced = 0;
        PicsDataService service = CreateService(TimeProvider.System, (_, _, _) => replaced++);
        File.Delete(_mappingFile);
        Directory.CreateDirectory(_mappingFile);

        ServiceUnavailableException read = await Assert.ThrowsAsync<ServiceUnavailableException>(service.LoadFromJsonAsync);
        ServiceUnavailableException merge = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            service.MergeToJsonAsync(new() { [10] = [1] }, new() { [1] = "New game" }, [], []));
        ServiceUnavailableException pending = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            service.SavePendingAsync([], [], CancellationToken.None));
        ServiceUnavailableException import = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            service.ImportToDatabaseAsync());

        Assert.All([read, merge, pending, import], error =>
        {
            Assert.Equal("errors.depot.fileUnreadable", error.StageKey);
            Assert.NotNull(error.InnerException);
        });
        Assert.Equal(0, replaced);
        Assert.True(Directory.Exists(_mappingFile));
    }

    private PicsDataService CreateService(TimeProvider timeProvider, Action<string, string, bool>? moveFile = null)
    {
        File.WriteAllText(
            _mappingFile,
            """
            {
              "metadata": {
                "lastUpdated": "2026-01-01T00:00:00Z",
                "totalMappings": 2,
                "version": "1.0",
                "nextUpdateDue": "2026-01-02T00:00:00Z",
                "lastChangeNumber": 42
              },
              "depotMappings": {
                "731": {
                  "ownerId": 730,
                  "depotName": "Counter-Strike 2 Content",
                  "appIds": [730],
                  "appNames": ["Counter-Strike 2"],
                  "source": "SteamKit2-PICS",
                  "discoveredAt": "2026-01-01T00:00:00Z"
                },
                "441": {
                  "ownerId": 440,
                  "depotName": "Team Fortress 2 Content",
                  "appIds": [440],
                  "appNames": ["Team Fortress 2"],
                  "source": "SteamKit2-PICS",
                  "discoveredAt": "2026-01-01T00:00:00Z"
                }
              }
            }
            """);

        return new PicsDataService(
            NullLogger<PicsDataService>.Instance,
            DispatchProxy.Create<IServiceScopeFactory, NullReturningProxy>(),
            _pathResolver,
            StateTestMethods.CreateStateService(_root),
            timeProvider,
            moveFile);
    }

    [Fact]
    public async Task PublicationCannotBeFollowedByAnOlderCacheInstallation()
    {
        var clock = new SteppedClock(DateTimeOffset.UtcNow);
        var service = CreateService(clock);
        var replacement = File.ReadAllText(_mappingFile).Replace("\"lastChangeNumber\": 42", "\"lastChangeNumber\": 84", StringComparison.Ordinal);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        clock.BeforeRead = () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        };
        var loading = Task.Run(service.LoadFromJsonAsync);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var publishing = Task.Run(() =>
        {
            attempted.TrySetResult();
            service.WritePicsJsonFile(replacement);
        });
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        release.Set();
        await Task.WhenAll(loading, publishing);
        clock.BeforeRead = null;
        Assert.Equal(84u, (await service.LoadFromJsonAsync())!.Metadata!.LastChangeNumber);
    }

    [Fact]
    public async Task FailedPublicationRetainsTheExistingFileAndCache()
    {
        var service = CreateService(
            TimeProvider.System,
            static (_, _, _) => throw new IOException("Publication unavailable"));
        var before = await service.LoadFromJsonAsync();
        Assert.Throws<IOException>(() => service.WritePicsJsonFile("replacement"));
        Assert.Same(before, await service.LoadFromJsonAsync());
        Assert.Contains("\"lastChangeNumber\": 42", File.ReadAllText(_mappingFile));
    }

    internal sealed class SteppedClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public Action? BeforeRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            BeforeRead?.Invoke();
            return _now;
        }

        public void Advance(TimeSpan amount) => _now += amount;
    }
}
