using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A theme file copied into the themes directory with capital letters in its name keeps working as
/// the guest default, when edited, when replaced by upload, and when deleted.
/// </summary>
public sealed class ThemeCaseIdTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lcm-theme-case-{Guid.NewGuid():N}");
    private readonly ThemeControllerCancelTests _themes = new();

    [Fact]
    public async Task MixedCaseThemeFileCanBeGuestDefaultEditedAndReplacedAsync()
    {
        const string initial = "name = \"My Theme\"\n";
        const string edited = "name = \"My Theme\"\nauthor = \"Updated\"\n";
        const string replaced = "name = \"My Theme\"\nauthor = \"Replaced\"\n";

        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_themes.ThemesDirectory);
        await File.WriteAllTextAsync(PathOf("MyTheme.toml"), initial);

        await using TestDatabase database = await TestDatabase.CreateAsync();
        StateService state = StateTestMethods.CreateStateService(_root);
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        List<string> wrong = [];

        ActionResult<List<ThemeInfo>> listedResult = await Controller(state, notifications, database).GetThemesAsync();
        List<ThemeInfo> listed = Assert.IsType<List<ThemeInfo>>(Assert.IsType<OkObjectResult>(listedResult.Result).Value);
        if (!listed.Any(item => item.Id == "MyTheme" && item.Format == "toml"))
        {
            wrong.Add($"GET /api/themes did not list 'MyTheme': {string.Join(", ", listed.Select(item => item.Id))}");
        }

        ThemeController readController = Controller(state, notifications, database);
        IActionResult readResult = await readController.GetThemeAsync("MyTheme", CancellationToken.None);
        Assert.IsType<ContentResult>(readResult);
        string version = readController.Response.Headers["X-Theme-Version"].ToString();
        Assert.False(string.IsNullOrEmpty(version), "GET /api/themes/MyTheme returned no X-Theme-Version header");

        ActionResult<ThemePreferenceResponse> guestResult = await Controller(state, notifications, database)
            .SetDefaultGuestThemeAsync(new ThemePreferenceRequest { ThemeId = "MyTheme" });
        if (guestResult.Result is OkObjectResult guestOk)
        {
            ThemePreferenceResponse guestBody = Assert.IsType<ThemePreferenceResponse>(guestOk.Value);
            if (guestBody.ThemeId != "MyTheme")
            {
                wrong.Add($"SetDefaultGuestThemeAsync('MyTheme') returned '{guestBody.ThemeId}' instead of 'MyTheme'");
            }
        }
        else
        {
            wrong.Add($"SetDefaultGuestThemeAsync('MyTheme') returned {guestResult.Result?.GetType().Name ?? "<null>"} instead of 200");
        }

        if (state.GetDefaultGuestTheme() != "MyTheme")
        {
            wrong.Add($"default guest theme was '{state.GetDefaultGuestTheme() ?? "<null>"}' instead of 'MyTheme'");
        }

        ActionResult<ThemePreferenceResponse> mixedBuiltInResult = await Controller(state, notifications, database)
            .SetDefaultGuestThemeAsync(new ThemePreferenceRequest { ThemeId = "Dark-Default" });
        if (mixedBuiltInResult.Result is not NotFoundObjectResult)
        {
            wrong.Add($"SetDefaultGuestThemeAsync('Dark-Default') returned {mixedBuiltInResult.Result?.GetType().Name ?? "<null>"} instead of 404");
        }

        ActionResult<ThemeUploadResponse> editResult = await Controller(state, notifications, database)
            .UploadThemeAsync(ThemeConcurrentSaveTests.Form("MyTheme.toml", edited), expectedVersion: version);
        if (editResult.Result is OkObjectResult editOk)
        {
            ThemeUploadResponse editBody = Assert.IsType<ThemeUploadResponse>(editOk.Value);
            if (editBody.ThemeId != "MyTheme")
            {
                wrong.Add($"UploadThemeAsync edit of 'MyTheme.toml' returned '{editBody.ThemeId}' instead of 'MyTheme'");
            }
            if (await File.ReadAllTextAsync(PathOf("MyTheme.toml")) != edited)
            {
                wrong.Add("UploadThemeAsync edit did not update MyTheme.toml");
            }
        }
        else
        {
            wrong.Add($"UploadThemeAsync edit of 'MyTheme.toml' returned {editResult.Result?.GetType().Name ?? "<null>"} instead of 200");
        }

        string[] filesAfterEdit = Directory.GetFiles(_themes.ThemesDirectory).Select(Path.GetFileName).Order().ToArray()!;
        if (!filesAfterEdit.SequenceEqual(["MyTheme.toml"]))
        {
            wrong.Add($"files after edit were [{string.Join(", ", filesAfterEdit)}] instead of [MyTheme.toml]");
        }

        ActionResult<ThemeUploadResponse> replaceResult = await Controller(state, notifications, database)
            .UploadThemeAsync(ThemeConcurrentSaveTests.Form("MyTheme.toml", replaced));
        if (replaceResult.Result is OkObjectResult replaceOk)
        {
            ThemeUploadResponse replaceBody = Assert.IsType<ThemeUploadResponse>(replaceOk.Value);
            if (replaceBody.ThemeId != "MyTheme")
            {
                wrong.Add($"UploadThemeAsync replace of 'MyTheme.toml' returned '{replaceBody.ThemeId}' instead of 'MyTheme'");
            }
            if (await File.ReadAllTextAsync(PathOf("MyTheme.toml")) != replaced)
            {
                wrong.Add("UploadThemeAsync replace did not overwrite MyTheme.toml");
            }
        }
        else
        {
            wrong.Add($"UploadThemeAsync replace of 'MyTheme.toml' returned {replaceResult.Result?.GetType().Name ?? "<null>"} instead of 200");
        }

        string[] filesAfterReplace = Directory.GetFiles(_themes.ThemesDirectory).Select(Path.GetFileName).Order().ToArray()!;
        if (!filesAfterReplace.SequenceEqual(["MyTheme.toml"]))
        {
            wrong.Add($"files after replace were [{string.Join(", ", filesAfterReplace)}] instead of [MyTheme.toml]");
        }

        ActionResult<ThemeDeleteResponse> deleteResult = Controller(state, notifications, database).DeleteTheme("MyTheme");
        Assert.IsType<OkObjectResult>(deleteResult.Result);
        if (state.GetDefaultGuestTheme() != AppState.DefaultThemeId)
        {
            wrong.Add($"after DeleteTheme('MyTheme'), default guest theme was '{state.GetDefaultGuestTheme() ?? "<null>"}' instead of '{AppState.DefaultThemeId}'");
        }

        Assert.True(wrong.Count == 0, "Mixed-case theme id failed: " + string.Join("; ", wrong));
    }

    public void Dispose()
    {
        _themes.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string PathOf(string file) => Path.Combine(_themes.ThemesDirectory, file);

    private ThemeController Controller(
        StateService state,
        ISignalRNotificationService notifications,
        TestDatabase database)
    {
        ThemeController controller = _themes.Themes(state, notifications, database.Factory);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
