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
/// A theme in a folder the app cannot enter is not a deleted theme. A delete that cannot reach it leaves everyone who
/// picked it, and the guests, on it, and does not answer that the theme does not exist.
///
/// The refused folder is a link to itself: every access below it fails with "too many levels of symbolic links", and
/// File.Exists answers false for every file in it, as it does for a folder the app has no rights on.
/// </summary>
public sealed class ThemeDeleteInRefusedFolderTests : IDisposable
{
    private readonly ThemeControllerCancelTests _themes = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-theme-refused-{Guid.NewGuid():N}");

    public ThemeDeleteInRefusedFolderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _themes.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("toml")]
    [InlineData("json")]
    public async Task ADeleteThatCannotReachTheThemeLeavesItChosenAsync(string? format)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserPreferencesService preferences = new(NullLogger<UserPreferencesService>.Instance, database.Factory);
        Guid chose = await GuestRateLockRaceTests.SeedGuestAsync(database);
        await preferences.UpdatePreferenceAsync(
            chose, PreferenceKey.SelectedTheme, JsonSerializer.SerializeToElement("mine"));
        StateService state = StateTestMethods.CreateStateService(_root);
        state.SetDefaultGuestTheme("mine");
        ThemeController controller = _themes.Themes(state, contexts: database.Factory);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        string folder = _themes.ThemesDirectory;
        string movedFolder = Path.Combine(_root, "moved-themes");
        string theme = Path.Combine(folder, $"mine.{format ?? "toml"}");
        await File.WriteAllTextAsync(theme, "name = \"Mine\"");
        Directory.Move(folder, movedFolder);
        Directory.CreateSymbolicLink(folder, folder);
        Assert.False(File.Exists(theme), "the refused theme reads as present, so this case proves nothing");
        Exception? refusal = Record.Exception(() => File.ReadAllText(theme));
        Assert.False(refusal is null or FileNotFoundException or DirectoryNotFoundException,
            $"the folder reads as missing instead of refused ({refusal?.GetType().Name}), so this case proves nothing");

        // A refusal the action does not answer itself goes to the app's error handler, which is no "not found" either.
        ActionResult? answer = null;
        _ = Record.Exception(() => { answer = controller.DeleteTheme("mine", format).Result; });
        File.Delete(folder);
        Directory.Move(movedFolder, folder);

        Assert.True(File.Exists(theme), "the theme is gone, so this case proves nothing");
        string? stored = preferences.GetPreferences(chose)!.SelectedTheme;
        Assert.True(stored == "mine",
            $"the theme is still there, but the person who had picked it was moved to '{stored}'");
        Assert.Equal("mine", state.GetDefaultGuestTheme());
        Assert.False(answer is OkObjectResult or NotFoundObjectResult,
            $"a theme that could not be reached was answered with {answer?.GetType().Name}");
    }
}
