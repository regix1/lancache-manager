using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A theme named "High Contrast" must not be accepted and then removed by the next list read, and
/// deleting a TOML theme must leave a JSON theme sharing the same id untouched.
/// </summary>
public sealed class ThemeUploadAndDeleteTests : IDisposable
{
    private readonly ThemeControllerCancelTests _themes = new();

    [Fact]
    public async Task AHighContrastThemeIsNotStoredAndDeletedOnListReadAsync()
    {
        ThemeController controller = Controller();
        string filePath = Path.Combine(_themes.ThemesDirectory, "high-contrast.toml");
        string toml =
            "[meta]\nname = \"High Contrast\"\nid = \"high-contrast\"\nversion = \"1.0.0\"\n\n"
            + "[colors]\nprimaryColor = \"#ffffff\"\nbgPrimary = \"#000000\"\ntextPrimary = \"#ffffff\"\nbgSecondary = \"#111111\"\n";

        ActionResult<ThemeUploadResponse> upload = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("high-contrast.toml", toml),
            expectedVersion: null,
            createOnly: true);

        if (upload.Result is BadRequestObjectResult)
        {
            Assert.False(File.Exists(filePath), "Rejected high-contrast upload must not leave a file on disk");
            return;
        }

        Assert.IsType<OkObjectResult>(upload.Result);
        Assert.True(File.Exists(filePath), "Accepted high-contrast upload was not written to disk");

        ActionResult<List<ThemeInfo>> listed = await Controller().GetThemesAsync();
        OkObjectResult ok = Assert.IsType<OkObjectResult>(listed.Result);
        List<ThemeInfo> items = Assert.IsType<List<ThemeInfo>>(ok.Value);

        Assert.True(File.Exists(filePath), "GET /api/themes deleted high-contrast.toml after UploadThemeAsync accepted it");
        Assert.Contains(items, item => item.Id == "high-contrast" && item.Format == "toml");
        Assert.IsType<ContentResult>(await Controller().GetThemeAsync("high-contrast", CancellationToken.None));
    }

    [Fact]
    public async Task DeletingATomlThemeKeepsTheJsonThemeWithTheSameIdAsync()
    {
        string tomlPath = Path.Combine(_themes.ThemesDirectory, "ocean.toml");
        string jsonPath = Path.Combine(_themes.ThemesDirectory, "ocean.json");
        string tomlContent =
            "[meta]\nname = \"Ocean\"\nid = \"ocean\"\nversion = \"1.0.0\"\n\n"
            + "[colors]\nprimaryColor = \"#00aa88\"\nbgPrimary = \"#101018\"\ntextPrimary = \"#f0f0f0\"\nbgSecondary = \"#181824\"\n";
        string jsonContent = """{"name":"Ocean","colors":{"primaryColor":"#0088ff"}}""";

        Directory.CreateDirectory(_themes.ThemesDirectory);
        await File.WriteAllTextAsync(tomlPath, tomlContent);
        await File.WriteAllTextAsync(jsonPath, jsonContent);

        ActionResult<ThemeDeleteResponse> deleted = Controller().DeleteTheme("ocean");
        OkObjectResult ok = Assert.IsType<OkObjectResult>(deleted.Result);
        ThemeDeleteResponse response = Assert.IsType<ThemeDeleteResponse>(ok.Value);

        Assert.False(File.Exists(tomlPath), "DELETE /api/themes/ocean did not remove ocean.toml");
        Assert.True(File.Exists(jsonPath), "DELETE /api/themes/ocean also deleted ocean.json");
        Assert.Equal(jsonContent, await File.ReadAllTextAsync(jsonPath));
        Assert.Contains("ocean.toml", response.FilesDeleted);
        Assert.DoesNotContain("ocean.json", response.FilesDeleted);
    }

    public void Dispose() => _themes.Dispose();

    private ThemeController Controller()
    {
        ThemeController controller = _themes.Themes();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
