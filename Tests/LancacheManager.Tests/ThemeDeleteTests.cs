using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Deleting a theme removes that theme alone and leaves it neither the default of guests nor anyone's choice.
/// </summary>
public sealed class ThemeDeleteTests : IDisposable
{
    private readonly ThemeControllerCancelTests _themes = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-theme-delete-{Guid.NewGuid():N}");

    public ThemeDeleteTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_themes.ThemesDirectory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedThemeLeavesTheGuestDefaultAndTheStoredChoicesAsync(bool cleanup)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserPreferencesService preferences = new(NullLogger<UserPreferencesService>.Instance, database.Factory);
        Guid chose = await SessionWithThemeAsync(database, preferences, "mine");
        Guid other = await SessionWithThemeAsync(database, preferences, "graphite");
        await preferences.UpdatePreferenceAsync(
            chose, PreferenceKey.SteamMaxThreadCount, JsonSerializer.SerializeToElement(4));
        StateService state = StateTestMethods.CreateStateService(_root);
        state.SetDefaultGuestTheme("mine");
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        await StoreAsync("mine.toml");
        ThemeController controller = _themes.Themes(state, notifications, database.Factory);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        Assert.IsType<OkObjectResult>(cleanup ? controller.CleanupThemes().Result : controller.DeleteTheme("mine").Result);

        Assert.Equal("dark-default", state.GetDefaultGuestTheme());
        Assert.Equal("dark-default", preferences.GetPreferences(chose)!.SelectedTheme);
        Assert.Equal(4, preferences.GetPreferences(chose)!.SteamMaxThreadCount);
        Assert.Equal("graphite", preferences.GetPreferences(other)!.SelectedTheme);
        IReadOnlyList<CapturedEvent> sent = ((RecordingNotifications)(object)notifications).Events;
        CapturedEvent moved = Assert.Single(sent, item => item.EventName == SignalREvents.UserPreferencesUpdated);
        Assert.Equal(chose, DefaultGuestPreferencesTests.ReadPayload<Guid>(moved.Payload, "sessionId"));
        UserPreferencesService.UserPreferencesDto told =
            DefaultGuestPreferencesTests.ReadPayload<UserPreferencesService.UserPreferencesDto>(moved.Payload, "preferences");
        Assert.Equal("dark-default", told.SelectedTheme);
        Assert.Null(told.SteamMaxThreadCount);
        CapturedEvent guests = Assert.Single(sent, item => item.EventName == SignalREvents.DefaultGuestThemeChanged);
        Assert.Equal("dark-default", DefaultGuestPreferencesTests.ReadPayload<string>(guests.Payload, "newThemeId"));
        Assert.Single(sent, item => item.EventName == "ThemesChanged");
    }

    [Fact]
    public async Task ACustomFileWithABuiltInIdLeavesTheBuiltInChosenAsync()
    {
        StateService state = StateTestMethods.CreateStateService(_root);
        state.SetDefaultGuestTheme("graphite");
        await StoreAsync("graphite.toml");

        Assert.IsType<OkObjectResult>(Delete("graphite", format: null, state));

        Assert.Equal("graphite", state.GetDefaultGuestTheme());
    }

    [Fact]
    public async Task ACopiedFileWithCapitalLettersCanBeTheGuestDefaultAsync()
    {
        StateService state = StateTestMethods.CreateStateService(_root);
        await StoreAsync("MyTheme.toml");

        ActionResult<ThemePreferenceResponse> saved = await _themes.Themes(state)
            .SetDefaultGuestThemeAsync(new ThemePreferenceRequest { ThemeId = "MyTheme" });

        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.Equal("MyTheme", state.GetDefaultGuestTheme());
    }

    [Theory]
    [InlineData(null, "mine.json")]
    [InlineData("toml", "mine.json")]
    [InlineData("json", "mine.toml")]
    public async Task ADeleteLeavesTheOtherThemeOfTheIdAsync(string? format, string kept)
    {
        await StoreAsync("mine.toml");
        await StoreAsync("mine.json");

        Assert.IsType<OkObjectResult>(Delete("mine", format));
        Assert.Equal([PathOf(kept)], Directory.GetFiles(_themes.ThemesDirectory));

        // A repeat after a lost answer names the format again and finds nothing more to delete.
        if (format is not null)
        {
            Assert.IsType<NotFoundObjectResult>(Delete("mine", format));
            Assert.Equal([PathOf(kept)], Directory.GetFiles(_themes.ThemesDirectory));
        }
    }

    public void Dispose()
    {
        _themes.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string PathOf(string file) => Path.Combine(_themes.ThemesDirectory, file);

    private Task StoreAsync(string file) => File.WriteAllTextAsync(PathOf(file), "name = \"Mine\"");

    private static async Task<Guid> SessionWithThemeAsync(
        TestDatabase database, UserPreferencesService preferences, string themeId)
    {
        Guid sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        await preferences.UpdatePreferenceAsync(
            sessionId, PreferenceKey.SelectedTheme, JsonSerializer.SerializeToElement(themeId));
        return sessionId;
    }

    // Bound by name, as ASP.NET binds the route and the query.
    private ActionResult Delete(string id, string? format, IStateService? state = null)
    {
        ThemeController controller = _themes.Themes(state);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        MethodInfo action = typeof(ThemeController).GetMethod(nameof(ThemeController.DeleteTheme))!;
        object?[] arguments = action.GetParameters()
            .Select(object? (ParameterInfo parameter) => parameter.Name == "id" ? id : format)
            .ToArray();
        return ((ActionResult<ThemeDeleteResponse>)action.Invoke(controller, arguments)!).Result!;
    }
}
