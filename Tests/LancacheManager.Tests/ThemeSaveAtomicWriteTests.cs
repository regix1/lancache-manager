using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Theme uploads must replace an existing theme file via a sibling temporary file and rename
/// rather than truncating it in place, so a failed or interrupted write leaves the previous theme
/// readable, leaves no temporary file in the themes folder, and lists the theme once.
/// </summary>
public sealed class ThemeSaveAtomicWriteTests
{
    private const string OldToml =
        "[meta]\nname = \"Mine\"\nid = \"mine\"\n\n[colors]\nprimaryColor = \"#00aa88\"\n";
    private const string NewToml =
        "[meta]\nname = \"Mine\"\nid = \"mine\"\n\n[colors]\nprimaryColor = \"#ff0055\"\n";
    private const string StoredJson =
        """{"name":"Mine","colors":{"primaryColor":"#00aa88"}}""";

    [Fact]
    public async Task ThemeUploadsReplaceTheStoredFileWithoutOverwritingItsPreviousInodeAsync()
    {
        List<string> failures = [];

        using (ThemeControllerCancelTests tomlThemes = new())
        {
            ThemeController controller = tomlThemes.Themes();
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            string tomlPath = Path.Combine(tomlThemes.ThemesDirectory, "mine.toml");
            string tomlLink = Path.Combine(Path.GetDirectoryName(tomlThemes.ThemesDirectory)!, "mine-toml.before.link");
            await File.WriteAllTextAsync(tomlPath, OldToml);
            ScanStateAtomicWriteTests.CreateHardLink(tomlPath, tomlLink);
            NginxFileIdentity beforeTomlIdentity = NginxWriterProbe.ReadIdentity(tomlPath);

            ActionResult<ThemeUploadResponse> upload =
                await controller.UploadThemeAsync(ThemeConcurrentSaveTests.Form("mine.toml", NewToml));
            Assert.IsType<OkObjectResult>(upload.Result);

            Assert.Equal(NewToml, await File.ReadAllTextAsync(tomlPath));
            Assert.Equal([tomlPath], Directory.GetFiles(tomlThemes.ThemesDirectory));
            ActionResult<List<ThemeInfo>> listed = await controller.GetThemesAsync();
            List<ThemeInfo> themes = Assert.IsType<List<ThemeInfo>>(Assert.IsType<OkObjectResult>(listed.Result).Value);
            Assert.Equal("mine", Assert.Single(themes).Id);

            string tomlLinkAfter = await File.ReadAllTextAsync(tomlLink);
            NginxFileIdentity afterTomlIdentity = NginxWriterProbe.ReadIdentity(tomlPath);
            if (!string.Equals(tomlLinkAfter, OldToml, StringComparison.Ordinal) || afterTomlIdentity == beforeTomlIdentity)
            {
                failures.Add("mine.toml was overwritten in place instead of replaced by rename");
            }
        }

        using (ThemeControllerCancelTests jsonThemes = new())
        {
            ThemeController controller = jsonThemes.Themes();
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            string jsonPath = Path.Combine(jsonThemes.ThemesDirectory, "mine.json");
            string jsonLink = Path.Combine(Path.GetDirectoryName(jsonThemes.ThemesDirectory)!, "mine-json.before.link");
            await File.WriteAllTextAsync(jsonPath, StoredJson);
            ScanStateAtomicWriteTests.CreateHardLink(jsonPath, jsonLink);
            NginxFileIdentity beforeJsonIdentity = NginxWriterProbe.ReadIdentity(jsonPath);

            // JSON uploads without createOnly pick a numbered filename, and createOnly with different
            // content returns 409; repeating createOnly with identical content is the upload path that
            // writes back to the existing .json file path.
            ActionResult<ThemeUploadResponse> upload = await controller.UploadThemeAsync(
                ThemeConcurrentSaveTests.Form("mine.json", StoredJson),
                expectedVersion: null,
                createOnly: true);
            Assert.IsType<OkObjectResult>(upload.Result);

            Assert.Equal(StoredJson, await File.ReadAllTextAsync(jsonPath));
            Assert.Equal([jsonPath], Directory.GetFiles(jsonThemes.ThemesDirectory));
            ActionResult<List<ThemeInfo>> listed = await controller.GetThemesAsync();
            List<ThemeInfo> themes = Assert.IsType<List<ThemeInfo>>(Assert.IsType<OkObjectResult>(listed.Result).Value);
            Assert.Equal("mine", Assert.Single(themes).Id);
            Assert.Equal("Mine", Assert.Single(themes).Name);

            string jsonLinkAfter = await File.ReadAllTextAsync(jsonLink);
            NginxFileIdentity afterJsonIdentity = NginxWriterProbe.ReadIdentity(jsonPath);
            if (!string.Equals(jsonLinkAfter, StoredJson, StringComparison.Ordinal) || afterJsonIdentity == beforeJsonIdentity)
            {
                failures.Add("mine.json was overwritten in place instead of replaced by rename");
            }
        }

        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }
}
