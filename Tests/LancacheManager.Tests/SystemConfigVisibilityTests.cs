using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// What <c>GET /api/system/config</c> tells a caller who has not signed in.
///
/// The app fetches this response on its very first paint, above the auth gate and before any
/// session can exist, and refuses to render anything at all until it arrives. So the route has to
/// stay open to a caller with no identity. What it does not have to do is hand that caller the
/// cache directory, the logs directory, the data directory and the writability of each one, which
/// together describe the host's filesystem layout and answer nothing the sign-in screen asks.
///
/// The two halves are tested separately: the layout is gone for a caller with no identity, the
/// fields the first paint actually reads are not, and a signed-in caller still gets the paths, so
/// this stays a split rather than a deletion.
///
/// The controller is exercised directly rather than through the pipeline, so the returned
/// <see cref="ObjectResult"/> carries the same body in every hosting environment.
/// </summary>
public sealed class SystemConfigVisibilityTests : IDisposable
{
    internal readonly string _root;
    private readonly SystemController _controller;
    private readonly DatasourceService _datasources;

    public SystemConfigVisibilityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-system-config-" + Guid.NewGuid().ToString("N"));
        var cachePath = Path.Combine(_root, "alpha-cache");
        var logPath = Path.Combine(_root, "alpha-logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true",
                ["NginxLogRotation:Enabled"] = "false"
            })
            .Build();

        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;

        var stateService = CreateStateService(_root);
        var datasourceService = new DatasourceService(
            configuration,
            pathResolver,
            NullLogger<DatasourceService>.Instance);
        _datasources = datasourceService;
        var capabilityService = new DatasourceCapabilityService(datasourceService);
        var nginxLogRotationService = new NginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            pathResolver);
        var cacheClearingService = new CacheClearingService(
            NullLogger<CacheClearingService>.Instance,
            notifications: null!,
            configuration,
            pathResolver,
            stateService,
            rustProcessHelper: null!,
            datasourceService,
            operationTracker: null!,
            capabilityService,
            operationStateService: null!,
            conflictChecker: null!);
        var cacheManagementService = new CacheManagementService(
            configuration,
            NullLogger<CacheManagementService>.Instance,
            pathResolver,
            rustProcessHelper: null!,
            nginxLogRotationService,
            datasourceService,
            stateService,
            dbContextFactory: null!,
            gameCacheDetectionService: null!,
            operationTracker: null!,
            notifications: null!,
            envFileReader: null!,
            conflictChecker: null!,
            capabilityService,
            CacheScanGateHarness.Idle(),
            operationStateService: null!,
            logProcessor: null!);

        _controller = new SystemController(
            stateService,
            configuration,
            NullLogger<SystemController>.Instance,
            pathResolver,
            cacheClearingService,
            steamKit2Service: null!,
            datasourceService,
            notifications: null!,
            userPreferencesService: null!,
            capabilityService,
            nginxLogRotationService,
            cacheManagementService,
            dbContextFactory: null!,
            claimWindow: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task AnAnonymousCaller_IsNotToldWhereTheCacheLivesAsync()
    {
        var body = await ReadConfigAsync();

        Assert.Equal(string.Empty, body.CachePath);
        Assert.Equal(string.Empty, body.LogsPath);
        Assert.Equal(string.Empty, body.DataPath);
        Assert.False(body.CacheWritable);
        Assert.False(body.LogsWritable);

        var datasource = Assert.Single(body.DataSources);
        Assert.Equal(string.Empty, datasource.CachePath);
        Assert.Equal(string.Empty, datasource.LogsPath);
        Assert.False(datasource.CacheWritable);
        Assert.False(datasource.LogsWritable);
    }

    [Fact]
    public async Task AnAnonymousCaller_StillReceivesWhatTheFirstPaintReadsAsync()
    {
        var body = await ReadConfigAsync();

        // The one field the app reads from this response before a session exists, plus the
        // datasource list itself, which stays present with its paths blanked rather than dropped.
        Assert.False(string.IsNullOrEmpty(body.TimeZone));
        var datasource = Assert.Single(body.DataSources);
        Assert.Equal("alpha", datasource.Name);
        Assert.True(datasource.Enabled);
    }

    // Every page loads with this answer. A folder in place of the saved Steam login refuses each read of it, on each
    // system and for each user, as a folder the app may not enter does.
    [Fact]
    public async Task ASteamLoginThatCannotBeReadStillLeavesTheConfigAnswerAsync()
    {
        Directory.CreateDirectory(Path.Combine(
            _root, nameof(IPathResolver.GetSecurityDirectory), "steam_auth", "credentials.json"));

        SystemConfigResponse body = await ReadConfigAsync();

        Assert.Equal(SteamAuthMode.Anonymous, body.SteamAuthMode);
        Assert.Equal("alpha", Assert.Single(body.DataSources).Name);
    }

    [Fact]
    public async Task ASignedInCaller_IsToldTheLogsDiskIsFullAsync()
    {
        SignInAsAdmin();
        // The write probe's answer as the datasource refresh stores it.
        var alpha = _datasources.GetDatasource("alpha")!;
        alpha.LogsWriteAccess = DirectoryWriteAccess.DiskFull;

        var body = await ReadConfigAsync();

        var datasource = JsonSerializer.SerializeToElement(Assert.Single(body.DataSources), JsonSerializerOptions.Web);
        Assert.True(datasource.TryGetProperty("logsDiskFull", out var full) && full.GetBoolean(),
            $"the config answered {datasource} for a full logs disk, which the setup step can only show as a read-only folder");
    }

    [Fact]
    public async Task ASignedInCaller_StillReceivesTheCachePathsAsync()
    {
        SignInAsAdmin();

        var body = await ReadConfigAsync();

        Assert.False(string.IsNullOrEmpty(body.CachePath));
        Assert.False(string.IsNullOrEmpty(body.LogsPath));
        Assert.False(string.IsNullOrEmpty(body.DataPath));

        var datasource = Assert.Single(body.DataSources);
        Assert.False(string.IsNullOrEmpty(datasource.CachePath));
        Assert.False(string.IsNullOrEmpty(datasource.LogsPath));
    }

    // Before it lists the datasources, the config read waits its turn to refresh the configured cache sizes.
    // Another refresh holds that turn here. A browser that goes away during the wait must end the read there;
    // a wait that ignores the token stays queued until the other refresh finishes. The reads after the wait
    // take the token as well, so only a cancel during the wait tells this one apart.
    [Fact]
    public async Task ACanceledConfigReadStopsWaitingForTheCacheSizeRefreshAsync()
    {
        var cacheManagementService = (CacheManagementService)CacheScanGateHarness.GetField(_controller, "_cacheManagementService")!;
        var refreshLock = (SemaphoreSlim)CacheScanGateHarness.GetField(cacheManagementService, "_configuredCacheSizeRefreshLock")!;
        FieldInfo asyncWaiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("SemaphoreSlim no longer keeps its async waiters in m_asyncHead.");

        await refreshLock.WaitAsync();
        try
        {
            using CancellationTokenSource request = new();
            Task<ActionResult<SystemConfigResponse>> read = _controller.GetConfigAsync(request.Token);
            Assert.True(
                SpinWait.SpinUntil(() => asyncWaiters.GetValue(refreshLock) is not null || read.IsCompleted, TimeSpan.FromSeconds(10)),
                "the config read never reached the cache-size refresh");
            Assert.False(read.IsCompleted, "the config read ended before it reached the cache-size refresh");

            await request.CancelAsync();

            Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10))));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private void SignInAsAdmin()
    {
        _controller.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "Session"));
        Assert.True(_controller.HttpContext.User.Identity?.IsAuthenticated);
        // The session middleware stores the caller's session here; the paths follow its type.
        _controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionTokenHash = Guid.NewGuid().ToString("N"),
            SessionType = SessionType.Admin,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(1),
            LastSeenAtUtc = DateTime.UtcNow
        };
    }

    internal async Task<SystemConfigResponse> ReadConfigAsync()
    {
        var result = await _controller.GetConfigAsync();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        return Assert.IsType<SystemConfigResponse>(ok.Value);
    }
}
