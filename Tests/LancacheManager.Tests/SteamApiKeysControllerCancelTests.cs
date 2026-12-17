using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Controllers;
using LancacheManager.Core.Services.SteamKit2;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The Steam API status read forwards the request token, so a browser that goes away stops it.
/// </summary>
public sealed class SteamApiKeysControllerCancelTests
{
    // A forced refresh waits on the status lock first; a wait that ignores the token takes the lock and
    // goes on to the check.
    [Fact]
    public async Task ACanceledSteamApiStatusReadStopsAtTheStatusLockAsync()
    {
        var steamWebApi = (SteamWebApiService)RuntimeHelpers.GetUninitializedObject(typeof(SteamWebApiService));
        typeof(SteamWebApiService)
            .GetField("_statusCheckLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(steamWebApi, new SemaphoreSlim(1, 1));
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        var controller = new SteamApiKeysController(steamWebApi, NullLogger<SteamApiKeysController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:EnableAuthentication"] = "false" })
                            .Build())
                        .BuildServiceProvider()
                }
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.GetStatusAsync(forceRefresh: true, canceled.Token));
    }
}
