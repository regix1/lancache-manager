using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// While the app may not enter the themes folder, no theme in it counts as missing or deleted.
/// </summary>
// Runs alone: a thread started while a request runs without rights keeps going without them, and freeing the
// process-wide lock of the theme files can start one for another test's save.
[Collection(nameof(ThemeFilesLockCollection))]
public sealed class RefusedThemesFolderTests : IDisposable
{
    private readonly ThemeControllerCancelTests _themes = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-themes-refused-{Guid.NewGuid():N}");

    public RefusedThemesFolderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _themes.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ACleanupThatDeletesNothingLeavesTheChoicesAsync()
    {
        // The rights of a folder do not stop root, so the request runs as a user without rights, which only root
        // can switch to.
        if (OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            return;
        }

        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserPreferencesService preferences = new(NullLogger<UserPreferencesService>.Instance, database.Factory);
        Guid chose = await GuestRateLockRaceTests.SeedGuestAsync(database);
        await preferences.UpdatePreferenceAsync(
            chose, PreferenceKey.SelectedTheme, JsonSerializer.SerializeToElement("mine"));
        ThemeController controller = Controller(_themes.Themes(contexts: database.Factory));
        string folder = _themes.ThemesDirectory;
        string theme = Path.Combine(folder, "mine.toml");
        // Everyone may list this folder and nobody but root may enter it.
        Directory.Delete(folder);
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        await File.WriteAllTextAsync(theme, "name = \"Mine\"");

        (ActionResult? cleanup, ActionResult? delete) = await ThemeFileAccessRefusalTests.AsUserWithoutRightsAsync(() =>
        {
            Assert.Equal([theme], Directory.GetFiles(folder));
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(theme));
            return Task.FromResult((controller.CleanupThemes().Result, controller.DeleteTheme("mine").Result));
        });

        Assert.True(File.Exists(theme), "the theme is gone, so this case proves nothing");
        string? stored = preferences.GetPreferences(chose)!.SelectedTheme;
        Assert.True(stored == "mine", $"no theme was deleted, but the person who had picked one was moved to '{stored}'");
        ThemeCleanupResponse cleaned = Assert.IsType<ThemeCleanupResponse>(Assert.IsType<OkObjectResult>(cleanup).Value);
        Assert.Single(cleaned.Errors);
        ObjectResult refused = Assert.IsType<ObjectResult>(delete);
        Assert.Equal(StatusCodes.Status500InternalServerError, refused.StatusCode);
        Assert.Equal("errors.themes.deletePermission", Assert.IsType<ErrorResponse>(refused.Value).StageKey);
    }

    [Fact]
    public async Task AThemeThatCannotBeReachedIsNotAnsweredAsMissingAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using TestDatabase database = await TestDatabase.CreateAsync();
        StateService state = StateTestMethods.CreateStateService(_root);
        ThemeController controller = Controller(_themes.Themes(state, contexts: database.Factory));
        string folder = _themes.ThemesDirectory;
        // A link to itself refuses every access below it, root included.
        Directory.Delete(folder);
        Directory.CreateSymbolicLink(folder, folder);

        await Assert.ThrowsAsync<IOException>(() => controller.GetThemeAsync("mine", CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("mine.toml", "name = \"Mine\""), expectedVersion: "read before"));
        Assert.Throws<IOException>(() => controller.DeleteTheme("mine"));
        ActionResult<ThemePreferenceResponse> saved = await controller.SetDefaultGuestThemeAsync(
            new ThemePreferenceRequest { ThemeId = "mine" });
        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.Equal("mine", state.GetDefaultGuestTheme());

        // The refused requests freed the lock of the theme files, so a delete is answered again.
        File.Delete(folder);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "other.toml"), "name = \"Other\"");
        Task<ActionResult<ThemeDeleteResponse>> later = Task.Run(() => controller.DeleteTheme("other"));
        Assert.IsType<OkObjectResult>((await later.WaitAsync(TimeSpan.FromSeconds(30))).Result);
    }

    [Fact]
    public async Task AnIdTooLongForTheDiskNamesNoThemeAsync()
    {
        string id = new('a', 300);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        StateService state = StateTestMethods.CreateStateService(_root);
        ThemeController controller = Controller(_themes.Themes(state, contexts: database.Factory));

        Assert.IsType<NotFoundObjectResult>(await controller.GetThemeAsync(id, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(controller.DeleteTheme(id).Result);
        ActionResult<ThemePreferenceResponse> saved = await controller.SetDefaultGuestThemeAsync(
            new ThemePreferenceRequest { ThemeId = id });
        Assert.IsType<NotFoundObjectResult>(saved.Result);
    }

    [Fact]
    public async Task AMissingFolderHoldsNoThemesAndASaveCreatesItAsync()
    {
        ThemeController controller = Controller(_themes.Themes());
        Directory.Delete(_themes.ThemesDirectory);

        ActionResult<List<ThemeInfo>> listed = await controller.GetThemesAsync();
        Assert.Empty(Assert.IsType<List<ThemeInfo>>(Assert.IsType<OkObjectResult>(listed.Result).Value));
        Assert.IsType<OkObjectResult>(controller.CleanupThemes().Result);
        Assert.False(Directory.Exists(_themes.ThemesDirectory), "a read or a clean-up created the themes folder");

        ActionResult<ThemeUploadResponse> saved = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("mine.toml", "name = \"Mine\""), createOnly: true);
        Assert.IsType<OkObjectResult>(saved.Result);
        Assert.True(File.Exists(Path.Combine(_themes.ThemesDirectory, "mine.toml")));
    }

    private static ThemeController Controller(ThemeController controller)
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
