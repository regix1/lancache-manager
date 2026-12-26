using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Core.Services.UserPreferencesService;

namespace LancacheManager.Tests;

/// <summary>
/// A deleted custom theme must not stay stored as the guest default or as another session's
/// chosen theme, and preference writes must refuse a theme that no longer exists on disk.
/// </summary>
public sealed class DeletedThemePreferenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-deleted-theme-prefs-{Guid.NewGuid():N}");

    [Fact]
    public async Task DeletingOrCleaningUpThemesClearsGuestDefaultAndOtherSessionChoicesAsync()
    {
        List<string> wrong = [];

        // Single delete: ocean is deleted while forest and built-in light-default remain valid.
        await using (Scene scene = await CreateSceneAsync())
        {
            await scene.WriteThemeFileAsync("ocean.toml", "ocean", "Ocean");
            await scene.WriteThemeFileAsync("forest.toml", "forest", "Forest");

            ActionResult<ThemePreferenceResponse> guestSet = await scene.Themes.SetDefaultGuestThemeAsync(
                new ThemePreferenceRequest { ThemeId = "ocean" });
            Assert.IsType<OkObjectResult>(guestSet.Result);

            UserSession deletedChoice = await scene.AddSessionAsync(SessionType.Guest, "ocean");
            UserSession keptCustom = await scene.AddSessionAsync(SessionType.User, "forest");
            UserSession keptBuiltIn = await scene.AddSessionAsync(SessionType.Guest, "light-default");

            ActionResult<ThemeDeleteResponse> deleted = scene.Themes.DeleteTheme("ocean");
            Assert.IsType<OkObjectResult>(deleted.Result);

            string guestAfter = scene.State.GetDefaultGuestTheme() ?? "dark-default";
            if (guestAfter != "dark-default")
            {
                wrong.Add($"DeleteTheme('ocean'): default guest theme stayed '{guestAfter}' instead of 'dark-default'");
            }

            string? deletedChoiceAfter = await scene.StoredThemeAsync(deletedChoice.Id);
            if (deletedChoiceAfter is not (null or "dark-default"))
            {
                wrong.Add($"DeleteTheme('ocean'): other session stayed on '{deletedChoiceAfter}' instead of null or 'dark-default'");
            }

            string? keptCustomAfter = await scene.StoredThemeAsync(keptCustom.Id);
            if (keptCustomAfter != "forest")
            {
                wrong.Add($"DeleteTheme('ocean'): unrelated custom choice became '{keptCustomAfter}' instead of 'forest'");
            }

            string? keptBuiltInAfter = await scene.StoredThemeAsync(keptBuiltIn.Id);
            if (keptBuiltInAfter != "light-default")
            {
                wrong.Add($"DeleteTheme('ocean'): built-in choice became '{keptBuiltInAfter}' instead of 'light-default'");
            }
        }

        // Cleanup: all custom themes are removed while built-in light-default remains valid.
        await using (Scene scene = await CreateSceneAsync())
        {
            await scene.WriteThemeFileAsync("forest.toml", "forest", "Forest");
            await scene.WriteThemeFileAsync("river.toml", "river", "River");

            ActionResult<ThemePreferenceResponse> guestSet = await scene.Themes.SetDefaultGuestThemeAsync(
                new ThemePreferenceRequest { ThemeId = "forest" });
            Assert.IsType<OkObjectResult>(guestSet.Result);

            UserSession deletedChoice = await scene.AddSessionAsync(SessionType.User, "forest");
            UserSession keptBuiltIn = await scene.AddSessionAsync(SessionType.Guest, "light-default");

            ActionResult<ThemeCleanupResponse> cleaned = scene.Themes.CleanupThemes();
            Assert.IsType<OkObjectResult>(cleaned.Result);

            string guestAfter = scene.State.GetDefaultGuestTheme() ?? "dark-default";
            if (guestAfter != "dark-default")
            {
                wrong.Add($"CleanupThemes(): default guest theme stayed '{guestAfter}' instead of 'dark-default'");
            }

            string? deletedChoiceAfter = await scene.StoredThemeAsync(deletedChoice.Id);
            if (deletedChoiceAfter is not (null or "dark-default"))
            {
                wrong.Add($"CleanupThemes(): other session stayed on '{deletedChoiceAfter}' instead of null or 'dark-default'");
            }

            string? keptBuiltInAfter = await scene.StoredThemeAsync(keptBuiltIn.Id);
            if (keptBuiltInAfter != "light-default")
            {
                wrong.Add($"CleanupThemes(): built-in choice became '{keptBuiltInAfter}' instead of 'light-default'");
            }
        }

        Assert.True(wrong.Count == 0, "Deleted theme remained stored: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task SavingADeletedThemeIsRefusedOnEveryPreferenceWriteRouteAsync()
    {
        List<string> wrong = [];
        await using Scene scene = await CreateSceneAsync();

        await scene.WriteThemeFileAsync("ocean.toml", "ocean", "Ocean");
        await scene.WriteThemeFileAsync("foo.toml", "foo", "Foo");
        Assert.IsType<OkObjectResult>(scene.Themes.DeleteTheme("foo").Result);

        UserSession target = await scene.AddSessionAsync(SessionType.Guest, "ocean");
        UserSession admin = scene.Admin;

        ActionResult<MessageResponse> putSession = await scene.Preferences.SaveForSessionAsync(
            target.Id,
            new UserPreferencesDto { SelectedTheme = "foo" });
        CheckRefused(wrong, "PUT session/{id}", putSession.Result, await scene.StoredThemeAsync(target.Id), "ocean");

        ActionResult<MessageResponse> patchSession = await scene.Preferences.UpdateForSessionAsync(
            target.Id,
            "selectedTheme",
            JsonSerializer.SerializeToElement("foo"));
        CheckRefused(wrong, "PATCH session/{id}/selectedTheme", patchSession.Result, await scene.StoredThemeAsync(target.Id), "ocean");

        IActionResult putOwn = await scene.Preferences.SavePreferencesAsync(
            new UserPreferencesDto { SelectedTheme = "foo" });
        CheckRefused(wrong, "PUT own", putOwn, await scene.StoredThemeAsync(admin.Id), "light-default");

        IActionResult patchOwn = await scene.Preferences.UpdatePreferenceAsync(
            "selectedTheme",
            JsonSerializer.SerializeToElement("foo"));
        CheckRefused(wrong, "PATCH own selectedTheme", patchOwn, await scene.StoredThemeAsync(admin.Id), "light-default");

        // Built-in theme, existing custom theme, and null (use guest default) remain accepted.
        ActionResult<MessageResponse> patchValidCustom = await scene.Preferences.UpdateForSessionAsync(
            target.Id,
            "selectedTheme",
            JsonSerializer.SerializeToElement("ocean"));
        if (patchValidCustom.Result is not OkObjectResult)
        {
            wrong.Add($"PATCH session/{{id}}/selectedTheme rejected existing theme 'ocean' with {Describe(patchValidCustom.Result)}");
        }

        ActionResult<MessageResponse> patchValidBuiltIn = await scene.Preferences.UpdateForSessionAsync(
            target.Id,
            "selectedTheme",
            JsonSerializer.SerializeToElement("light-default"));
        if (patchValidBuiltIn.Result is not OkObjectResult)
        {
            wrong.Add($"PATCH session/{{id}}/selectedTheme rejected built-in 'light-default' with {Describe(patchValidBuiltIn.Result)}");
        }

        ActionResult<MessageResponse> patchNull = await scene.Preferences.UpdateForSessionAsync(
            target.Id,
            "selectedTheme",
            JsonSerializer.SerializeToElement<string?>(null));
        if (patchNull.Result is not OkObjectResult)
        {
            wrong.Add($"PATCH session/{{id}}/selectedTheme rejected null with {Describe(patchNull.Result)}");
        }

        Assert.True(wrong.Count == 0, "Preference theme validation failed: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task ADeleteOfAThemeWhoseFileIsGoneStillMovesThePeopleWhoChoseItAsync()
    {
        await using Scene scene = await CreateSceneAsync();
        await scene.WriteThemeFileAsync("ocean.toml", "ocean", "Ocean");
        Assert.IsType<OkObjectResult>((await scene.Themes.SetDefaultGuestThemeAsync(
            new ThemePreferenceRequest { ThemeId = "ocean" })).Result);
        UserSession chose = await scene.AddSessionAsync(SessionType.Guest, "ocean");
        File.Delete(Path.Combine(scene.ThemesDirectory, "ocean.toml"));

        await ThemeDeleteTests.RefuseChoiceWritesAsync(scene.Database.Factory);
        ObjectResult refused = Assert.IsType<ObjectResult>(scene.Themes.DeleteTheme("ocean").Result);
        Assert.Equal("errors.themes.deleteFailed", Assert.IsType<ErrorResponse>(refused.Value).StageKey);
        Assert.Equal("ocean", await scene.StoredThemeAsync(chose.Id));
        Assert.Equal("ocean", scene.State.GetDefaultGuestTheme());

        await ThemeDeleteTests.AllowChoiceWritesAsync(scene.Database.Factory);
        Assert.IsType<NotFoundObjectResult>(scene.Themes.DeleteTheme("ocean").Result);
        Assert.Equal("dark-default", await scene.StoredThemeAsync(chose.Id));
        Assert.Equal("dark-default", scene.State.GetDefaultGuestTheme());
    }

    [Theory]
    [InlineData(false, "MyTheme.toml")]
    [InlineData(false, "My Theme.toml")]
    [InlineData(true, "MyTheme.toml")]
    [InlineData(true, "My Theme.toml")]
    public async Task ADeletedThemeIsNobodysChoiceAlsoWhenAnotherFileHasItsIdNowAsync(bool cleanup, string deletedFile)
    {
        await using Scene scene = await CreateSceneAsync();
        await scene.WriteThemeFileAsync(deletedFile, "mine", "Mine");
        // A read serves the first name by ordinal order when no file has the exact name.
        await scene.WriteThemeFileAsync("My.Theme.toml", "other", "Other");
        Assert.IsType<OkObjectResult>((await scene.Themes.SetDefaultGuestThemeAsync(
            new ThemePreferenceRequest { ThemeId = "MyTheme" })).Result);
        UserSession chose = await scene.AddSessionAsync(SessionType.Guest, "MyTheme");

        Assert.IsType<OkObjectResult>(cleanup
            ? scene.Themes.CleanupThemes().Result
            : scene.Themes.DeleteTheme("MyTheme", fileName: deletedFile).Result);

        string[] left = cleanup ? [] : ["My.Theme.toml"];
        Assert.Equal(left, Directory.GetFiles(scene.ThemesDirectory).Select(file => Path.GetFileName(file)));
        Assert.Equal("dark-default", await scene.StoredThemeAsync(chose.Id));
        Assert.Equal("dark-default", scene.State.GetDefaultGuestTheme());
    }

    [Fact]
    public async Task TheDeleteOfAHiddenFileLeavesTheChoicesOfItsIdAsync()
    {
        await using Scene scene = await CreateSceneAsync();
        await scene.WriteThemeFileAsync("MyTheme.toml", "mine", "Mine");
        await scene.WriteThemeFileAsync("My Theme.toml", "other", "Other");
        scene.State.SetDefaultGuestTheme("MyTheme");
        UserSession chose = await scene.AddSessionAsync(SessionType.Guest, "MyTheme");

        Assert.IsType<OkObjectResult>(scene.Themes.DeleteTheme("MyTheme", fileName: "My Theme.toml").Result);

        Assert.Equal("MyTheme", await scene.StoredThemeAsync(chose.Id));
        Assert.Equal("MyTheme", scene.State.GetDefaultGuestTheme());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheDeleteOfAFileWithABuiltInIdLeavesTheBuiltInThemeChosenAsync(bool cleanup)
    {
        await using Scene scene = await CreateSceneAsync();
        await scene.WriteThemeFileAsync("light-default.toml", "light-default", "Mine");
        scene.State.SetDefaultGuestTheme("light-default");

        Assert.IsType<OkObjectResult>(cleanup
            ? scene.Themes.CleanupThemes().Result
            : scene.Themes.DeleteTheme("light-default", fileName: "light-default.toml").Result);

        Assert.Empty(Directory.GetFiles(scene.ThemesDirectory));
        Assert.Equal("light-default", await scene.StoredThemeAsync(scene.Admin.Id));
        Assert.Equal("light-default", scene.State.GetDefaultGuestTheme());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void CheckRefused(
        List<string> wrong,
        string route,
        IActionResult? result,
        string? storedAfter,
        string expectedKept)
    {
        if (result is not (NotFoundObjectResult or BadRequestObjectResult))
        {
            wrong.Add($"{route} returned {Describe(result)} instead of 404 or 400 for deleted theme 'foo'");
        }

        if (storedAfter != expectedKept)
        {
            wrong.Add($"{route} stored '{storedAfter ?? "<null>"}' instead of keeping '{expectedKept}'");
        }
    }

    private static string Describe(IActionResult? result) =>
        result is ObjectResult objectResult
            ? $"{objectResult.StatusCode} ({objectResult.Value?.GetType().Name})"
            : result?.GetType().Name ?? "<null>";

    private async Task<Scene> CreateSceneAsync()
    {
        string instanceRoot = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(instanceRoot);
        string themesDir = Path.Combine(instanceRoot, nameof(IPathResolver.GetThemesDirectory));
        Directory.CreateDirectory(themesDir);

        TestDatabase database = await TestDatabase.CreateAsync();
        UserSession admin = AccountResetTests.Session(null, "live");
        admin.SessionType = SessionType.Admin;
        admin.Preferences = new UserPreferences
        {
            SelectedTheme = "light-default",
            UpdatedAtUtc = DateTime.UtcNow
        };
        await using (AppDbContext seed = await database.Factory.CreateDbContextAsync())
        {
            seed.UserSessions.Add(admin);
            await seed.SaveChangesAsync();
        }

        StateService state = StateTestMethods.CreateStateService(instanceRoot);
        IConfiguration configuration = new ConfigurationBuilder().Build();
        IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)pathResolver).Root = instanceRoot;
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();

        ServiceProvider app = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IPathResolver>(pathResolver)
            .AddSingleton(state)
            .AddSingleton<IStateService>(state)
            .AddSingleton(notifications)
            .AddSingleton<IDbContextFactory<AppDbContext>>(database.Factory)
            .AddSingleton(services => ActivatorUtilities.CreateInstance<UserPreferencesService>(services))
            .AddSingleton(new SessionService(
                database.Factory,
                apiKeyService: null!,
                NullLogger<SessionService>.Instance,
                state,
                notifications,
                configuration))
            .BuildServiceProvider();

        DefaultHttpContext http = new()
        {
            RequestServices = app,
            Items = { ["Session"] = admin }
        };

        ThemeController themes = ActivatorUtilities.CreateInstance<ThemeController>(app);
        themes.ControllerContext = new ControllerContext { HttpContext = http };
        UserPreferencesController preferences = ActivatorUtilities.CreateInstance<UserPreferencesController>(app);
        preferences.ControllerContext = new ControllerContext { HttpContext = http };

        return new Scene(database, app, state, admin, themes, preferences, themesDir);
    }

    private sealed record Scene(
        TestDatabase Database,
        ServiceProvider App,
        StateService State,
        UserSession Admin,
        ThemeController Themes,
        UserPreferencesController Preferences,
        string ThemesDirectory) : IAsyncDisposable
    {
        public async Task WriteThemeFileAsync(string fileName, string id, string name)
        {
            string content =
                $"[meta]\nname = \"{name}\"\nid = \"{id}\"\nversion = \"1.0.0\"\n\n"
                + "[colors]\nprimaryColor = \"#00aa88\"\nbgPrimary = \"#101018\"\ntextPrimary = \"#f0f0f0\"\nbgSecondary = \"#181824\"\n";
            await File.WriteAllTextAsync(Path.Combine(ThemesDirectory, fileName), content);
        }

        public async Task<UserSession> AddSessionAsync(SessionType sessionType, string? selectedTheme)
        {
            UserSession session = AccountResetTests.Session(null, "live");
            session.SessionType = sessionType;
            session.Preferences = new UserPreferences
            {
                SelectedTheme = selectedTheme,
                UpdatedAtUtc = DateTime.UtcNow
            };
            await using AppDbContext seed = await Database.Factory.CreateDbContextAsync();
            seed.UserSessions.Add(session);
            await seed.SaveChangesAsync();
            return session;
        }

        public async Task<string?> StoredThemeAsync(Guid sessionId)
        {
            await using AppDbContext read = await Database.Factory.CreateDbContextAsync();
            UserPreferences row = await read.UserPreferences
                .AsNoTracking()
                .SingleAsync(item => item.SessionId == sessionId);
            return row.SelectedTheme;
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            await Database.DisposeAsync();
        }
    }
}
