using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The theme reads forward the request token and stop at the file read when the browser goes away.
/// </summary>
public sealed class ThemeControllerCancelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-theme-cancel-{Guid.NewGuid():N}");

    [Fact]
    public async Task ACanceledThemeListStopsAtTheFileReadAsync()
    {
        ThemeController controller = Themes();
        await File.WriteAllTextAsync(Path.Combine(ThemesDirectory, "custom.json"), """{"name":"Custom"}""");
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        // ASP.NET binds every token parameter an action declares to the request's aborted token.
        MethodInfo action = typeof(ThemeController).GetMethod(nameof(ThemeController.GetThemesAsync))!;
        object?[] arguments = action.GetParameters().Select(object? (ParameterInfo _) => canceled.Token).ToArray();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => (Task)action.Invoke(controller, arguments)!);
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

    internal string PathOf(string file) => Path.Combine(ThemesDirectory, file);

    internal ThemeController Controller()
    {
        ThemeController controller = Themes();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    internal ThemeController Themes(
        IStateService? state = null,
        ISignalRNotificationService? notifications = null,
        IDbContextFactory<AppDbContext>? contexts = null)
    {
        Directory.CreateDirectory(ThemesDirectory);
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = _root;
        ServiceProvider services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ILogger<ThemeController>>(NullLogger<ThemeController>.Instance)
            .AddSingleton(pathResolver)
            .AddSingleton(state ?? DispatchProxy.Create<IStateService, NullReturningProxy>())
            .AddSingleton(notifications ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>())
            .AddSingleton(new UserPreferencesService(
                NullLogger<UserPreferencesService>.Instance, contexts ?? new ThrowingDbContextFactory()))
            // Asked only whose session a changed choice belongs to.
            .AddSingleton(new SessionService(
                contexts ?? new ThrowingDbContextFactory(), apiKeyService: null!, NullLogger<SessionService>.Instance,
                stateService: null!, signalR: null!, configuration: null!))
            .BuildServiceProvider();
        return ActivatorUtilities.CreateInstance<ThemeController>(services);
    }
}
