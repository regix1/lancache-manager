using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Creating a new theme refuses only a matching theme name among themes the page shows, never a
/// different name whose characters happen to produce the same sanitized id or a JSON file the page
/// does not list.
/// </summary>
public sealed class ThemeCreateNameCollisionTests
{
    [Fact]
    public async Task ANewThemeWithAFreeNameIsSavedAndAJsonFileDoesNotBlockATomlCreateAsync()
    {
        List<string> failures = [];

        // Case 1: two TOML themes with different non-ASCII names that both sanitize to "----".
        using (ThemeControllerCancelTests themes = new())
        {
            string firstToml = BuildTomlTheme("----", "深海蓝色", "#00aa88");
            string secondToml = BuildTomlTheme("----", "暗夜森林", "#ff0055");

            ActionResult first = await UploadAsync(themes, "----.toml", firstToml, createOnly: true);
            ActionResult second = await UploadAsync(themes, "----.toml", secondToml, createOnly: true);

            if (first is not OkObjectResult firstOk || second is not OkObjectResult secondOk)
            {
                failures.Add($"TOML distinct names sharing id '----': first={Describe(first)}, second={Describe(second)}");
            }
            else
            {
                string firstId = ((ThemeUploadResponse)firstOk.Value!).ThemeId;
                string secondId = ((ThemeUploadResponse)secondOk.Value!).ThemeId;
                string[] files = Directory.GetFiles(themes.ThemesDirectory, "*.toml");
                if (firstId == secondId || files.Length != 2)
                {
                    failures.Add($"TOML distinct names sharing id '----' did not keep two files with distinct ids (firstId='{firstId}', secondId='{secondId}', files={files.Length})");
                }
                else
                {
                    string firstStored = await File.ReadAllTextAsync(Path.Combine(themes.ThemesDirectory, $"{firstId}.toml"));
                    string secondStored = await File.ReadAllTextAsync(Path.Combine(themes.ThemesDirectory, $"{secondId}.toml"));
                    if (!firstStored.Contains("深海蓝色", StringComparison.Ordinal) || !secondStored.Contains("暗夜森林", StringComparison.Ordinal))
                    {
                        failures.Add("TOML distinct names sharing id '----' overwrote one theme's name");
                    }
                }
            }
        }

        // Case 2: two JSON themes with different non-ASCII names that both sanitize to "----".
        using (ThemeControllerCancelTests themes = new())
        {
            string firstJson = """{"name":"深海蓝色","colors":{"primaryColor":"#00aa88"}}""";
            string secondJson = """{"name":"暗夜森林","colors":{"primaryColor":"#ff0055"}}""";

            ActionResult first = await UploadAsync(themes, "first.json", firstJson, createOnly: true);
            ActionResult second = await UploadAsync(themes, "second.json", secondJson, createOnly: true);

            if (first is not OkObjectResult firstOk || second is not OkObjectResult secondOk)
            {
                failures.Add($"JSON distinct names sharing id '----': first={Describe(first)}, second={Describe(second)}");
            }
            else
            {
                string firstId = ((ThemeUploadResponse)firstOk.Value!).ThemeId;
                string secondId = ((ThemeUploadResponse)secondOk.Value!).ThemeId;
                string[] files = Directory.GetFiles(themes.ThemesDirectory, "*.json");
                if (firstId == secondId || files.Length != 2)
                {
                    failures.Add($"JSON distinct names sharing id '----' did not keep two files with distinct ids (firstId='{firstId}', secondId='{secondId}', files={files.Length})");
                }
                else
                {
                    string firstStored = await File.ReadAllTextAsync(Path.Combine(themes.ThemesDirectory, $"{firstId}.json"));
                    string secondStored = await File.ReadAllTextAsync(Path.Combine(themes.ThemesDirectory, $"{secondId}.json"));
                    if (!firstStored.Contains("深海蓝色", StringComparison.Ordinal) || !secondStored.Contains("暗夜森林", StringComparison.Ordinal))
                    {
                        failures.Add("JSON distinct names sharing id '----' overwrote one theme's name");
                    }
                }
            }
        }

        // Case 3: a stored JSON theme with the same id must not block creating a TOML theme with createOnly.
        using (ThemeControllerCancelTests themes = new())
        {
            Directory.CreateDirectory(themes.ThemesDirectory);
            string storedJson = """{"name":"Ocean","colors":{"primaryColor":"#00aa88"}}""";
            string jsonPath = Path.Combine(themes.ThemesDirectory, "ocean.json");
            await File.WriteAllTextAsync(jsonPath, storedJson);

            string toml = BuildTomlTheme("ocean", "Ocean", "#ff0055");
            ActionResult created = await UploadAsync(themes, "ocean.toml", toml, createOnly: true);

            if (created is not OkObjectResult createdOk)
            {
                failures.Add($"TOML createOnly blocked by existing JSON file: {Describe(created)}");
            }
            else
            {
                string createdId = ((ThemeUploadResponse)createdOk.Value!).ThemeId;
                string tomlPath = Path.Combine(themes.ThemesDirectory, $"{createdId}.toml");
                if (!File.Exists(tomlPath))
                {
                    failures.Add($"TOML createOnly returned ok for '{createdId}' but '{tomlPath}' does not exist");
                }
                if (await File.ReadAllTextAsync(jsonPath) != storedJson)
                {
                    failures.Add("TOML createOnly altered the existing ocean.json file");
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            "New theme creation refused a free name or was blocked by an unlisted JSON file: "
            + string.Join("; ", failures));
    }

    private static async Task<ActionResult> UploadAsync(
        ThemeControllerCancelTests themes,
        string fileName,
        string content,
        bool createOnly)
    {
        ThemeController controller = themes.Themes();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        ActionResult<ThemeUploadResponse> answer = await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form(fileName, content),
            expectedVersion: null,
            createOnly: createOnly);
        return answer.Result!;
    }

    private static string BuildTomlTheme(string id, string name, string primaryColor) =>
        $"[meta]\nname = \"{name}\"\nid = \"{id}\"\nversion = \"1.0.0\"\nauthor = \"Test\"\n\n"
        + $"[colors]\nprimaryColor = \"{primaryColor}\"\nbgPrimary = \"#101018\"\ntextPrimary = \"#f0f0f0\"\nbgSecondary = \"#181824\"\n";

    private static string Describe(ActionResult result) =>
        result is ObjectResult objectResult
            ? $"{objectResult.StatusCode} ({(objectResult.Value as ErrorResponse)?.StageKey ?? objectResult.Value?.GetType().Name})"
            : result.GetType().Name;
}
