using System.Net;
using LancacheManager.Core.Services.StatusCheck;
using LancacheManager.Models;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LancacheManager.Tests;

/// <summary>
/// Covers how <see cref="CacheDomainsService"/> loads behave while a GitHub fetch hangs or after it
/// fails: loads that already hold a list answer with it instead of waiting, and a failed fetch is
/// not retried by automatic loads until the normal 24 h interval passes.
/// </summary>
public sealed class CacheDomainsLoadTests : IDisposable
{
    private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), "cache-domains-load-" + Guid.NewGuid().ToString("N"));
    private readonly HeldHandler _handler = new();
    private readonly CacheDomainsTestEnvironment _environment = new();
    private readonly CapturingLogger<CacheDomainsService> _logger = new();

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task LoadWithListHeld_AnswersWhileForcedFetchHangs()
    {
        var service = NewService();
        await PrimeFromStaleDiskCopy(service);

        var forced = service.GetDomainsAsync(true, CancellationToken.None);
        await _handler.Reached.WaitAsync(TimeSpan.FromSeconds(10));

        var quick = service.GetDomainsAsync(false, CancellationToken.None);
        var finished = await Task.WhenAny(quick, Task.Delay(TimeSpan.FromSeconds(1)));

        Assert.Same(quick, finished);
        Assert.Equal("steam", Assert.Single((await quick).List.Services).Name);

        _handler.Release();
        await forced;
    }

    [Fact]
    public async Task FailedForcedFetch_StopsAutomaticLoadsFromRetrying()
    {
        var service = NewService();
        await PrimeFromStaleDiskCopy(service);
        _handler.Release();

        await service.GetDomainsAsync(true, CancellationToken.None);
        Assert.Equal(1, _handler.RequestCount);

        CacheDomainsList later = (await service.GetDomainsAsync(false, CancellationToken.None)).List;

        Assert.Equal(1, _handler.RequestCount);
        Assert.Equal("steam", Assert.Single(later.Services).Name);
    }

    [Fact]
    public async Task NoDiskCopy_RetriesOnEveryLoad()
    {
        var service = NewService();
        _handler.Release();

        CacheDomainsList first = (await service.GetDomainsAsync(false, CancellationToken.None)).List;
        Assert.Empty(first.Services);
        Assert.Equal(1, _handler.RequestCount);

        await service.GetDomainsAsync(false, CancellationToken.None);

        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task CanceledLoad_RecordsNoFailedFetch()
    {
        var service = NewService();
        await PrimeFromStaleDiskCopy(service);
        using var leave = new CancellationTokenSource();

        var load = service.GetDomainsAsync(false, leave.Token);
        await _handler.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        await leave.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(service.GetCurrentSource().Error);

        // The next automatic load still asks GitHub, since nothing failed.
        _handler.Release();
        await service.GetDomainsAsync(false, CancellationToken.None);
        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task LoadCanceledAtTheDiskWrite_StoresTheWholeFetchedCopy()
    {
        var service = NewService();
        await PrimeFromStaleDiskCopy(service);
        _handler.Archive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]},{"name":"epic","description":"Epic","domain_files":["epic.txt"]}]}"""),
            ("steam.txt", "new.steamcontent.com\n"));
        _handler.Release();
        using var leave = new CancellationTokenSource();
        // The missing epic.txt warning is logged after the download and before the disk writes,
        // which is where a person leaving the page cancels the load.
        _logger.OnLogged = entry =>
        {
            if (entry.Level == LogLevel.Warning) leave.Cancel();
        };

        var load = await Record.ExceptionAsync(() => service.GetDomainsAsync(true, leave.Token));

        var listDirectory = CurrentListDirectory();
        Assert.Contains("epic.txt", await File.ReadAllTextAsync(Path.Combine(listDirectory, "cache_domains.json")));
        Assert.Equal("new.steamcontent.com\n", await File.ReadAllTextAsync(Path.Combine(listDirectory, "steam.txt")));
        Assert.Null(load);

        // A restart serves the copy on disk.
        _logger.OnLogged = null;
        _environment.NoFetch = "true";
        CacheDomainsList restarted = (await NewService().GetDomainsAsync(false, CancellationToken.None)).List;
        Assert.Equal(new[] { "new.steamcontent.com" }, restarted.Services.Single(s => s.Name == "steam").Domains);
    }

    [Fact]
    public async Task DiskWriteFails_ServesTheFetchedListAndKeepsTheOldManifest()
    {
        var service = NewService();
        await PrimeFromStaleDiskCopy(service);
        _handler.Archive = CacheDomainsTestEnvironment.Archive(
            ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]},{"name":"epic","description":"Epic","domain_files":["epic.txt"]}]}"""),
            ("steam.txt", "new.steamcontent.com\n"),
            ("epic.txt", "epicgames-download1.akamaized.net\n"));
        _handler.Release();
        // A folder where current.txt belongs makes the switch to the new list throw, on Windows and Linux alike.
        var domainsDirectory = Path.Combine(_rootDirectory, "cache-domains");
        Directory.CreateDirectory(Path.Combine(domainsDirectory, "current.txt"));

        var loading = service.GetDomainsAsync(true, CancellationToken.None);
        Assert.Null(await Record.ExceptionAsync(() => loading));
        CacheDomainsList load = (await loading).List;

        Assert.Equal(new[] { "epic", "steam" }, load.Services.Select(s => s.Name).Order());
        var source = service.GetCurrentSource();
        Assert.Null(source.Error);
        Assert.False(source.FromCache);
        Assert.Empty(Directory.GetFiles(domainsDirectory, "*.tmp", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(domainsDirectory, "list-*"));

        // A restart serves the whole old list, not any part of the new one.
        _environment.NoFetch = "true";
        CacheDomainsList restarted = (await NewService().GetDomainsAsync(false, CancellationToken.None)).List;
        var steam = Assert.Single(restarted.Services);
        Assert.Equal("steam", steam.Name);
        Assert.Equal(new[] { "lancache.steamcontent.com" }, steam.Domains);
    }

    [Fact]
    public async Task SaveSwitches_KeepsOnlyTheNewListFolder()
    {
        var service = NewService();
        await PrimeFromStaleDiskCopy(service);
        var domainsDirectory = Path.Combine(_rootDirectory, "cache-domains");

        foreach (var steamDomain in new[] { "a.steamcontent.com", "b.steamcontent.com" })
        {
            _handler.Archive = CacheDomainsTestEnvironment.Archive(
                ("cache_domains.json", """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}"""),
                ("steam.txt", steamDomain + "\n"));
            _handler.Release();
            await service.GetDomainsAsync(true, CancellationToken.None);

            var listDirectory = CurrentListDirectory();
            Assert.True(File.Exists(Path.Combine(listDirectory, "cache_domains.json")));
            Assert.Equal(
                new[] { Path.Combine(domainsDirectory, "current.txt"), listDirectory }.Order(),
                Directory.GetFileSystemEntries(domainsDirectory).Order());
        }

        _environment.NoFetch = "true";
        CacheDomainsList restarted = (await NewService().GetDomainsAsync(false, CancellationToken.None)).List;
        Assert.Equal(new[] { "b.steamcontent.com" }, Assert.Single(restarted.Services).Domains);
    }

    /// <summary>The list folder that cache-domains/current.txt names.</summary>
    private string CurrentListDirectory()
    {
        var domainsDirectory = Path.Combine(_rootDirectory, "cache-domains");
        return Path.Combine(domainsDirectory, File.ReadAllText(Path.Combine(domainsDirectory, "current.txt")).Trim());
    }

    [Fact]
    public async Task FailedFetchThenNoFetch_ReportsNoFetchFailure()
    {
        var service = NewService();
        await PrimeFromStaleDiskCopy(service);
        _handler.Release();
        await service.GetDomainsAsync(true, CancellationToken.None);

        _environment.NoFetch = "true";
        await service.GetDomainsAsync(false, CancellationToken.None);

        var source = service.GetCurrentSource();
        Assert.True(source.NoFetch);
        Assert.Null(source.Error);
    }

    [Fact]
    public async Task SavedListThatFailedOneRead_IsReadAgainOnTheNextLoad()
    {
        // The failed read is a manifest that is a link to itself; creating one needs no privilege off Windows.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var service = NewService();
        var domainsDirectory = Path.Combine(_rootDirectory, "cache-domains");
        Directory.CreateDirectory(domainsDirectory);
        var manifestPath = Path.Combine(domainsDirectory, "cache_domains.json");
        File.CreateSymbolicLink(manifestPath, manifestPath);
        await File.WriteAllTextAsync(Path.Combine(domainsDirectory, "steam.txt"), "lancache.steamcontent.com\n");
        _environment.NoFetch = "true";

        Assert.Empty((await service.GetDomainsAsync(false, CancellationToken.None)).List.Services);

        File.Delete(manifestPath);
        await File.WriteAllTextAsync(manifestPath,
            """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}""");
        CacheDomainsList later = (await service.GetDomainsAsync(false, CancellationToken.None)).List;

        Assert.True(later.Services.Count == 1,
            "the saved cache-domains list is readable again, and Status Check still shows no list because one "
            + "failed read left the empty list in place until a restart");
    }

    private CacheDomainsService NewService() => _environment.NewService(_rootDirectory, _handler, _logger);

    /// <summary>Loads a disk copy written two days ago with NOFETCH set, so the service holds a
    /// stale list without any HTTP request, then lets later loads fetch.</summary>
    private async Task PrimeFromStaleDiskCopy(CacheDomainsService service)
    {
        var domainsDirectory = Path.Combine(_rootDirectory, "cache-domains");
        Directory.CreateDirectory(domainsDirectory);
        var manifestPath = Path.Combine(domainsDirectory, "cache_domains.json");
        await File.WriteAllTextAsync(manifestPath,
            """{"cache_domains":[{"name":"steam","description":"Steam","domain_files":["steam.txt"]}]}""");
        await File.WriteAllTextAsync(Path.Combine(domainsDirectory, "steam.txt"), "lancache.steamcontent.com\n");
        File.SetLastWriteTimeUtc(manifestPath, DateTime.UtcNow.AddDays(-2));

        _environment.NoFetch = "true";
        CacheDomainsList primed = (await service.GetDomainsAsync(false, CancellationToken.None)).List;
        _environment.NoFetch = null;

        Assert.Equal("steam", Assert.Single(primed.Services).Name);
        Assert.Equal(0, _handler.RequestCount);
    }

    /// <summary>Holds every request until the test releases it, then fails it, as an unreachable
    /// GitHub would, or answers with <see cref="Archive"/> when the test set one. Requests after the
    /// release answer at once.</summary>
    private sealed class HeldHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        public Task Reached => _reached.Task;

        public int RequestCount => Volatile.Read(ref _requests);

        public byte[]? Archive { get; set; }

        public void Release() => _released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            _reached.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await _released.Task.WaitAsync(cancellationToken);
            return Archive is { } archive
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        protected override void Dispose(bool disposing)
        {
            _released.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
