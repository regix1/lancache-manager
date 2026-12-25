using System.Reflection;
using System.Text;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task ADeleteWhoseChoicesCannotBeStoredChangesNothingAsync(
        bool cleanup, bool refuseState, bool refuseDatabase)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserPreferencesService preferences = new(NullLogger<UserPreferencesService>.Instance, database.Factory);
        Guid chose = await SessionWithThemeAsync(database, preferences, "mine");
        StateService state = StateTestMethods.CreateStateService(_root);
        state.SetDefaultGuestTheme("mine");
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        // UTF-16 with its byte order mark: a file written again from its text would not have the same bytes.
        byte[] mine = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("name = \"Mine\"")];
        await File.WriteAllBytesAsync(PathOf("mine.toml"), mine);
        if (cleanup) await StoreAsync("other.json");
        string[] stored = Directory.GetFiles(_themes.ThemesDirectory).Order().ToArray();
        ThemeController controller = _themes.Themes(state, notifications, database.Factory);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        ActionResult Send() => cleanup ? controller.CleanupThemes().Result! : controller.DeleteTheme("mine").Result!;

        // A save of the state writes this file first, and a folder of its name refuses the write.
        string stateWrite = Assert.Single(Directory.GetFiles(_root, "state.json", SearchOption.AllDirectories)) + ".tmp";
        if (refuseState) Directory.CreateDirectory(stateWrite);
        if (refuseDatabase) await RefuseChoiceWritesAsync(database.Factory);

        ObjectResult refused = Assert.IsType<ObjectResult>(Send());

        Assert.Equal(StatusCodes.Status500InternalServerError, refused.StatusCode);
        Assert.Equal("errors.themes.deleteFailed", Assert.IsType<ErrorResponse>(refused.Value).StageKey);
        Assert.Equal(stored, Directory.GetFiles(_themes.ThemesDirectory).Order());
        Assert.Equal(mine, await File.ReadAllBytesAsync(PathOf("mine.toml")));
        Assert.Equal("mine", preferences.GetPreferences(chose)!.SelectedTheme);
        Assert.Equal("mine", state.GetDefaultGuestTheme());
        IReadOnlyList<CapturedEvent> sent = ((RecordingNotifications)(object)notifications).Events;
        Assert.Empty(sent);

        if (refuseState) Directory.Delete(stateWrite);
        if (refuseDatabase) await AllowChoiceWritesAsync(database.Factory);

        Assert.IsType<OkObjectResult>(Send());

        Assert.Empty(Directory.GetFileSystemEntries(_themes.ThemesDirectory));
        Assert.Equal("dark-default", preferences.GetPreferences(chose)!.SelectedTheme);
        Assert.Equal("dark-default", state.GetDefaultGuestTheme());
        Assert.Equal(
            [SignalREvents.UserPreferencesUpdated, SignalREvents.DefaultGuestThemeChanged, SignalREvents.ThemesChanged],
            sent.Select(item => item.EventName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileLeftByAStoppedDeleteIsNoThemeAndGoesWithTheNextDeleteAsync(bool cleanup)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = _themes.Themes(contexts: database.Factory);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        string left = PathOf(".deleted");
        Directory.CreateDirectory(left);
        await File.WriteAllTextAsync(Path.Combine(left, "mine.toml"), "name = \"Older\"");

        ActionResult<List<ThemeInfo>> listed = await controller.GetThemesAsync();
        Assert.Empty(Assert.IsType<List<ThemeInfo>>(Assert.IsType<OkObjectResult>(listed.Result).Value));
        ActionResult<ThemeUploadResponse> saved = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("mine.toml", "name = \"Mine\""), createOnly: true);
        Assert.Equal("mine", Assert.IsType<ThemeUploadResponse>(Assert.IsType<OkObjectResult>(saved.Result).Value).ThemeId);
        Assert.IsType<OkObjectResult>(cleanup ? controller.CleanupThemes().Result : controller.DeleteTheme("mine").Result);

        Assert.Empty(Directory.GetFileSystemEntries(_themes.ThemesDirectory));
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
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await StoreAsync("mine.toml");
        await StoreAsync("mine.json");

        Assert.IsType<OkObjectResult>(Delete("mine", format, contexts: database.Factory));
        Assert.Equal([PathOf(kept)], Directory.GetFiles(_themes.ThemesDirectory));

        // A repeat after a lost answer names the format again and finds nothing more to delete.
        if (format is not null)
        {
            Assert.IsType<NotFoundObjectResult>(Delete("mine", format, contexts: database.Factory));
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

    /// <summary>The database refuses every change of a stored choice until <see cref="AllowChoiceWritesAsync"/>; reads go on.</summary>
    internal static async Task RefuseChoiceWritesAsync(TestDbContextFactory contexts)
    {
        await using AppDbContext context = contexts.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE FUNCTION refuse_choice_write() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'the choice write was refused';
            END
            $$;
            CREATE TRIGGER refuse_choice_write BEFORE UPDATE ON "UserPreferences"
                FOR EACH ROW EXECUTE FUNCTION refuse_choice_write();
            """);
    }

    internal static async Task AllowChoiceWritesAsync(TestDbContextFactory contexts)
    {
        await using AppDbContext context = contexts.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse_choice_write ON \"UserPreferences\"");
    }

    private static async Task<Guid> SessionWithThemeAsync(
        TestDatabase database, UserPreferencesService preferences, string themeId)
    {
        Guid sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        await preferences.UpdatePreferenceAsync(
            sessionId, PreferenceKey.SelectedTheme, JsonSerializer.SerializeToElement(themeId));
        return sessionId;
    }

    // Bound by name, as ASP.NET binds the route and the query.
    private ActionResult Delete(
        string id, string? format, IStateService? state = null, IDbContextFactory<AppDbContext>? contexts = null)
    {
        ThemeController controller = _themes.Themes(state, contexts: contexts);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        MethodInfo action = typeof(ThemeController).GetMethod(nameof(ThemeController.DeleteTheme))!;
        object?[] arguments = action.GetParameters()
            .Select(object? (ParameterInfo parameter) => parameter.Name == "id" ? id : format)
            .ToArray();
        return ((ActionResult<ThemeDeleteResponse>)action.Invoke(controller, arguments)!).Result!;
    }
}
