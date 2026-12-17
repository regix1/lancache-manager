using System.Reflection;
using LancacheManager.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The theme list deletes the retired high-contrast theme file while it walks the themes folder, so a
/// browser that goes away during the request must not leave that delete undone.
/// </summary>
public sealed class ThemeListDisconnectCleanupTests
{
    [Fact]
    public async Task ADisconnectedThemeListStillDeletesTheHighContrastFileAsync()
    {
        using ThemeControllerCancelTests themes = new();
        ThemeController controller = themes.Themes();
        // JSON themes are listed before TOML ones, so this file is read before the delete below is reached.
        await File.WriteAllTextAsync(Path.Combine(themes.ThemesDirectory, "custom.json"), """{"name":"Custom"}""");
        string highContrast = Path.Combine(themes.ThemesDirectory, "high-contrast.toml");
        await File.WriteAllTextAsync(highContrast, "name = \"High Contrast\"");

        using CancellationTokenSource aborted = new();
        await aborted.CancelAsync();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestAborted = aborted.Token }
        };
        // ASP.NET binds every token parameter an action declares to the request's aborted token.
        MethodInfo action = typeof(ThemeController).GetMethod(nameof(ThemeController.GetThemesAsync))!;
        object?[] arguments = action.GetParameters()
            .Select(object? (ParameterInfo parameter) =>
                parameter.ParameterType == typeof(CancellationToken) ? aborted.Token : parameter.DefaultValue)
            .ToArray();

        Exception? stopped = await Record.ExceptionAsync(() => (Task)action.Invoke(controller, arguments)!);

        Assert.False(File.Exists(highContrast),
            $"GET /api/themes from a browser that had gone away left {Path.GetFileName(highContrast)} on disk: " +
            $"the list stopped with {stopped?.GetType().Name} before its cleanup reached the file");
        Assert.Null(stopped);
    }
}
