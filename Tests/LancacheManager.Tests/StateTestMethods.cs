using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

internal static class StateTestMethods
{
    internal static StateService CreateStateService(string root)
    {
        var configuration = new ConfigurationBuilder().Build();

        var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = root;

        var dataProtection = DataProtectionProvider.Create(
            new DirectoryInfo(Path.Combine(root, "dp-keys")));
        var apiKeyService = new ApiKeyService(
            NullLogger<ApiKeyService>.Instance,
            configuration,
            pathResolver);
        var encryption = new SecureStateEncryptionService(
            dataProtection,
            apiKeyService,
            NullLogger<SecureStateEncryptionService>.Instance);
        var steamAuthStorage = new SteamAuthStorageService(
            NullLogger<SteamAuthStorageService>.Instance,
            pathResolver,
            encryption);

        return new StateService(
            NullLogger<StateService>.Instance, pathResolver, encryption, steamAuthStorage);
    }

    internal static IConfiguration Configuration(string root, bool authenticationEnabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:ApiKeyPath"] = Path.Combine(root, "api_key.txt"),
                ["Security:EnableAuthentication"] = authenticationEnabled ? "true" : "false"
            })
            .Build();

    internal static ApiKeyService NewApiKeyService(IConfiguration configuration) =>
        new(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!);

    /// <summary>The sign-in settings as a start of the app finds them in <paramref name="root"/> with these variables.</summary>
    internal static AccessService NewAccessService(string root, params (string Key, string? Value)[] environment)
        => new(
            CreateStateService(root),
            new ConfigurationBuilder()
                .AddInMemoryCollection(environment.ToDictionary(variable => variable.Key, variable => variable.Value))
                .Build(),
            dbContextFactory: null!);

    /// <summary>A request to an app with sign-in off, for a controller that a test builds without the app.</summary>
    internal static ControllerContext RequestWithSignInOff()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:EnableAuthentication"] = "false" })
            .Build();
        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection()
                    .AddSingleton(configuration)
                    .AddSingleton(new SessionService(
                        dbContextFactory: null!,
                        apiKeyService: null!,
                        NullLogger<SessionService>.Instance,
                        stateService: null!,
                        signalR: null!,
                        configuration))
                    .BuildServiceProvider()
            }
        };
    }

    internal static SteamAuthStorageService SteamStoreOf(StateService state)
        => (SteamAuthStorageService)CacheScanGateHarness.GetField(state, "_steamAuthStorage")!;

    /// <summary>The signed-in state a finished sign-in leaves, which needs the provider's servers to reach otherwise.</summary>
    internal static void SignIn(object process)
        => (process.GetType().GetField("_isAuthenticated", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{process.GetType().Name} no longer has _isAuthenticated."))
            .SetValue(process, true);

    /// <summary>
    /// Saves a Cache Size scan, in the file the given cache service reads, at the used space its card
    /// reads now, so the used space alone does not mark it outdated. Returns why a case proves nothing
    /// when the card does not then show that scan as current, or null when it does.
    /// </summary>
    internal static async Task<string?> SaveScanAtTodaysUsageAsync(CacheManagementService cache)
    {
        var live = await cache.GetCacheInfoAsync();
        var scanFile = (string)typeof(CacheManagementService)
            .GetField("_cachedScanFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(cache)!;
        Directory.CreateDirectory(Path.GetDirectoryName(scanFile)!);
        await File.WriteAllTextAsync(scanFile, ScanJson(live.UsedCacheSize));
        var before = await cache.GetCacheInfoAsync();
        return before.HasCacheScan && !before.ScanStale
            ? null
            : $"before the removal the card showed scan {before.HasCacheScan}, outdated {before.ScanStale}, so this case proves nothing";
    }

    /// <summary>
    /// A saved Cache Size scan of 18 files at the given used space, taken at <paramref name="scannedAtUtc"/>,
    /// or five minutes ago when no time is given.
    /// </summary>
    internal static string ScanJson(long usedCacheSize, DateTime? scannedAtUtc = null) => JsonSerializer.Serialize(
        new CacheManagementService.CachedCacheScan
        {
            ScanResult = new CacheSizeResponse { TotalBytes = 4096, TotalFiles = 18, FormattedSize = "4 KB" },
            UsedCacheSizeAtScan = usedCacheSize,
            ScannedAtUtc = scannedAtUtc ?? DateTime.UtcNow.AddMinutes(-5)
        },
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
}
