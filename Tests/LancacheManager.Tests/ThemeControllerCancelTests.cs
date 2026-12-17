using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The preference reads beside the Xbox mapping routes: a single theme read forwards the request token
/// and stops at the file read when the browser goes away. The theme list takes no token, because it
/// also deletes the retired high-contrast file, so it finishes for a browser that has gone away.
/// </summary>
public sealed class ThemeControllerCancelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-theme-cancel-{Guid.NewGuid():N}");

    [Fact]
    public async Task ACanceledThemeListStillListsItsThemesAsync()
    {
        ThemeController controller = Themes();
        await File.WriteAllTextAsync(Path.Combine(ThemesDirectory, "custom.json"), """{"name":"Custom"}""");
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestAborted = canceled.Token }
        };

        ActionResult<List<ThemeInfo>> result = await controller.GetThemesAsync();

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result.Result);
        List<ThemeInfo> themes = Assert.IsType<List<ThemeInfo>>(ok.Value);
        Assert.Equal("Custom", Assert.Single(themes, theme => theme.Id == "custom").Name);
    }

    [Fact]
    public async Task ACanceledTomlThemeReadStopsAtTheFileReadAsync()
    {
        ThemeController controller = Themes();
        await File.WriteAllTextAsync(Path.Combine(ThemesDirectory, "custom.toml"), "name = \"Custom\"");
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.GetThemeAsync("custom", canceled.Token));
    }

    [Fact]
    public async Task ACanceledJsonThemeReadStopsAtTheFileReadAsync()
    {
        ThemeController controller = Themes();
        await File.WriteAllTextAsync(Path.Combine(ThemesDirectory, "custom.json"), """{"name":"Custom"}""");
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.GetThemeAsync("custom", canceled.Token));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // PathResolverProxy answers each directory with Root joined to the method name.
    internal string ThemesDirectory => Path.Combine(_root, nameof(IPathResolver.GetThemesDirectory));

    internal ThemeController Themes()
    {
        Directory.CreateDirectory(ThemesDirectory);
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        return new ThemeController(
            new ConfigurationBuilder().Build(),
            NullLogger<ThemeController>.Instance,
            pathResolver,
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>());
    }
}
