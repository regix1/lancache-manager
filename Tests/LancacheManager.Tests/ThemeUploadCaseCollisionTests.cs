using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A plain upload without createOnly or expectedVersion never overwrites a file whose name differs only in case
/// on a case-insensitive file system, while an upload of the exact file name still replaces it.
/// </summary>
public sealed class ThemeUploadCaseCollisionTests : IDisposable
{
    private const string First = "name = \"My Theme\"\n";
    private const string Second = "name = \"Replaced\"\n";

    private readonly ThemeControllerCancelTests _themes = new();

    [Fact]
    public async Task APlainUploadNeverOverwritesAFileDifferingOnlyInCaseAsync()
    {
        ThemeController controller = _themes.Controller();
        await File.WriteAllTextAsync(_themes.PathOf("MyTheme.toml"), First);
        // True only when the underlying file system ignores case.
        bool ignoresCase = File.Exists(_themes.PathOf("mytheme.toml"));

        ActionResult<ThemeUploadResponse> upload = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("mytheme.toml", Second));

        if (ignoresCase)
        {
            ConflictObjectResult taken = Assert.IsType<ConflictObjectResult>(upload.Result);
            Assert.Equal("errors.themes.nameTaken", Assert.IsType<ErrorResponse>(taken.Value).StageKey);
            Assert.Equal(["MyTheme.toml"], StoredFiles());
            Assert.Equal(First, await File.ReadAllTextAsync(_themes.PathOf("MyTheme.toml")));
        }
        else
        {
            Assert.IsType<OkObjectResult>(upload.Result);
            Assert.Equal(["MyTheme.toml", "mytheme.toml"], StoredFiles());
            Assert.Equal(First, await File.ReadAllTextAsync(_themes.PathOf("MyTheme.toml")));
            Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf("mytheme.toml")));
        }
    }

    [Fact]
    public async Task APlainUploadWithTheExactFileNameStillReplacesAsync()
    {
        ThemeController controller = _themes.Controller();
        await File.WriteAllTextAsync(_themes.PathOf("MyTheme.toml"), First);

        ActionResult<ThemeUploadResponse> upload = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("MyTheme.toml", Second));

        Assert.IsType<OkObjectResult>(upload.Result);
        Assert.Equal(["MyTheme.toml"], StoredFiles());
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf("MyTheme.toml")));
    }

    public void Dispose() => _themes.Dispose();

    private string[] StoredFiles() =>
        Directory.GetFiles(_themes.ThemesDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;
}
