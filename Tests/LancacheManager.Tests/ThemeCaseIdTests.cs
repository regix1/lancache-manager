using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// A theme file copied into the themes directory with capital letters or spaces in its name keeps
/// working as the guest default, when edited, when replaced by upload, and when deleted. A delete and
/// an edit reach the file they name and no other file that shows under the same id.
/// </summary>
public sealed class ThemeCaseIdTests : IDisposable
{
    // Two files whose names both clean to the id "MyTheme".
    private const string Copied = "My Theme.toml";
    private const string Exact = "MyTheme.toml";
    private const string First = "name = \"My Theme\"\n";
    private const string Second = "name = \"My Theme\"\nauthor = \"Updated\"\n";

    private readonly string _root =Path.Combine(Path.GetTempPath(), $"lcm-theme-case-{Guid.NewGuid():N}");
    private readonly ThemeControllerCancelTests _themes = new();

    [Fact]
    public async Task MixedCaseThemeFileCanBeGuestDefaultEditedAndReplacedAsync()
    {
        const string initial = "name = \"My Theme\"\n";
        const string edited = "name = \"My Theme\"\nauthor = \"Updated\"\n";
        const string replaced = "name = \"My Theme\"\nauthor = \"Replaced\"\n";

        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_themes.ThemesDirectory);
        await File.WriteAllTextAsync(_themes.PathOf("MyTheme.toml"), initial);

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
            if (await File.ReadAllTextAsync(_themes.PathOf("MyTheme.toml")) != edited)
            {
                wrong.Add("UploadThemeAsync edit did not update MyTheme.toml");
            }
        }
        else
        {
            wrong.Add($"UploadThemeAsync edit of 'MyTheme.toml' returned {editResult.Result?.GetType().Name ?? "<null>"} instead of 200");
        }

        string[] filesAfterEdit = StoredFiles();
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
            if (await File.ReadAllTextAsync(_themes.PathOf("MyTheme.toml")) != replaced)
            {
                wrong.Add("UploadThemeAsync replace did not overwrite MyTheme.toml");
            }
        }
        else
        {
            wrong.Add($"UploadThemeAsync replace of 'MyTheme.toml' returned {replaceResult.Result?.GetType().Name ?? "<null>"} instead of 200");
        }

        string[] filesAfterReplace = StoredFiles();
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

    [Fact]
    public async Task ACopiedFileWithASpaceWorksLikeAnyOtherThemeAsync()
    {
        await StoreAsync(Copied, First);
        Directory.CreateDirectory(_root);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        StateService state = StateTestMethods.CreateStateService(_root);
        ThemeController controller = Controller(state, Quiet(), database);

        ThemeInfo listed = Assert.Single(await ListAsync(controller));
        Assert.Equal(("MyTheme", "toml", Copied), (listed.Id, listed.Format, listed.FileName));
        Assert.True(ThemeController.ThemeExists(_themes.ThemesDirectory, "MyTheme"), "the theme cannot be chosen");
        Assert.Equal(First, await ReadAsync(controller, "MyTheme"));
        Assert.IsType<OkObjectResult>((await controller.SetDefaultGuestThemeAsync(
            new ThemePreferenceRequest { ThemeId = "MyTheme" })).Result);
        Assert.Equal("MyTheme", state.GetDefaultGuestTheme());

        ThemeUploadResponse saved = ThemeConcurrentSaveTests.SavedOf(await EditAsync(controller, "MyTheme", Second, First, Copied));
        Assert.Equal("MyTheme", saved.ThemeId);
        Assert.Equal([Copied], StoredFiles());
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf(Copied)));

        // The next save starts from the version of the answer, in the same file.
        ThemeConcurrentSaveTests.SavedOf(await EditAsync(controller, "MyTheme", First, Second, Copied));
        Assert.Equal([Copied], StoredFiles());

        ThemeDeleteResponse deleted = Assert.IsType<ThemeDeleteResponse>(Assert.IsType<OkObjectResult>(
            controller.DeleteTheme("MyTheme", "toml", Copied, StoredVersion.Of(First)).Result).Value);
        Assert.Equal([Copied], deleted.FilesDeleted);
        Assert.Empty(StoredFiles());
        Assert.Equal(AppState.DefaultThemeId, state.GetDefaultGuestTheme());
    }

    [Theory]
    [InlineData("../x", "../x.toml")]
    [InlineData("..%2Fx", "..%2Fx.toml")]
    [InlineData("x", "../x.toml")]
    [InlineData("x", "..\\x.toml")]
    [InlineData("", "深海.toml")]
    [InlineData("", "")]
    [InlineData(" ", "深海.toml")]
    public async Task AnIdOrFileNameFromOutsideReachesNoFileAsync(string id, string fileName)
    {
        // Cleaned, the name of this file is as empty as the empty id.
        await StoreAsync("深海.toml", First);
        string outside = Path.Combine(Path.GetDirectoryName(_themes.ThemesDirectory)!, "x.toml");
        await File.WriteAllTextAsync(outside, First);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = Controller(null, Quiet(), database);
        string version = StoredVersion.Of(First);

        Assert.False(ThemeController.ThemeExists(_themes.ThemesDirectory, id), "the id names a theme");
        Assert.IsType<NotFoundObjectResult>(await controller.GetThemeAsync(id, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(controller.DeleteTheme(id).Result);
        Assert.IsType<NotFoundObjectResult>(controller.DeleteTheme(id, "toml", fileName, version).Result);
        Assert.IsType<NotFoundObjectResult>(await EditAsync(controller, id, Second, First, fileName));

        Assert.Equal(First, await File.ReadAllTextAsync(outside));
        Assert.Equal(["深海.toml"], StoredFiles());
        Assert.Equal(First, await File.ReadAllTextAsync(_themes.PathOf("深海.toml")));
    }

    [Fact]
    public async Task TheExactNameWinsAndTheLogNamesEachHiddenFileAsync()
    {
        await StoreAsync(Copied, First);
        await StoreAsync(Exact, Second);
        await StoreAsync("深海.toml", First);
        CapturingLogger<ThemeController> log = new();
        IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = Path.GetDirectoryName(_themes.ThemesDirectory)!;
        ThemeController controller = new(
            new ConfigurationBuilder().Build(), log, paths, null!, Quiet(), null!, null!);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        ThemeInfo listed = Assert.Single(await ListAsync(controller));

        Assert.Equal(("MyTheme", Exact), (listed.Id, listed.FileName));
        Assert.Equal(Second, await ReadAsync(controller, "MyTheme"));
        Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains(Copied));
        Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("深海.toml"));
    }

    [Theory]
    [InlineData("mytheme.toml", "name = \"MyTheme\"\n", true)]
    [InlineData("new.json", """{"name":"MyTheme","colors":{}}""", true)]
    [InlineData("new.json", """{"name":"MyTheme","colors":{}}""", false)]
    public async Task ANewThemeNeverTakesTheIdOfACopiedFileAsync(string file, string text, bool createOnly)
    {
        await StoreAsync("my theme.toml", First);
        ThemeController controller = Controller();

        ThemeUploadResponse saved = ThemeConcurrentSaveTests.SavedOf((await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form(file, text), createOnly: createOnly)).Result);

        Assert.Equal("mytheme-1", saved.ThemeId);
        Assert.Equal(
            [("my theme.toml", "mytheme"), ($"mytheme-1{Path.GetExtension(file)}", "mytheme-1")],
            (await ListAsync(controller)).Select(item => (item.FileName, item.Id)).Order());
        Assert.Equal(First, await ReadAsync(controller, "mytheme"));
    }

    [Theory]
    [InlineData(Second)]
    [InlineData(First)]
    public async Task ASecondDeleteLeavesAnotherFileOfTheSameIdAsync(string otherText)
    {
        await StoreAsync(Exact, First);
        await StoreAsync(Copied, otherText);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = Controller(null, Quiet(), database);

        Assert.IsType<OkObjectResult>(controller.DeleteTheme("MyTheme", "toml", Exact, StoredVersion.Of(First)).Result);
        Assert.IsType<NotFoundObjectResult>(controller.DeleteTheme("MyTheme", "toml", Exact, StoredVersion.Of(First)).Result);

        Assert.Equal([Copied], StoredFiles());
        Assert.Equal(otherText, await File.ReadAllTextAsync(_themes.PathOf(Copied)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondDeleteLeavesAThemeThatChangedMeanwhileAsync(bool firstDeleteLanded)
    {
        await StoreAsync(Exact, First);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = Controller(null, Quiet(), database);
        if (firstDeleteLanded)
        {
            Assert.IsType<OkObjectResult>(controller.DeleteTheme("MyTheme", "toml", Exact, StoredVersion.Of(First)).Result);
        }
        // A new theme of the same file name, or an edit of the one that is still there.
        await StoreAsync(Exact, Second);

        ConflictObjectResult refused = Assert.IsType<ConflictObjectResult>(
            controller.DeleteTheme("MyTheme", "toml", Exact, StoredVersion.Of(First)).Result);

        Assert.Equal("errors.themes.changedMeanwhile", Assert.IsType<ErrorResponse>(refused.Value).StageKey);
        Assert.Equal([Exact], StoredFiles());
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf(Exact)));
    }

    [Fact]
    public async Task ADeleteAfterTheDeleteOfSomebodyElseIsNotFoundAsync()
    {
        await StoreAsync(Exact, First);
        await StoreAsync("Other.toml", Second);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = Controller(null, Quiet(), database);
        Assert.IsType<OkObjectResult>(controller.DeleteTheme("MyTheme").Result);

        Assert.IsType<NotFoundObjectResult>(
            controller.DeleteTheme("MyTheme", "toml", Exact, StoredVersion.Of(First)).Result);

        Assert.Equal(["Other.toml"], StoredFiles());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("toml")]
    [InlineData("json")]
    public async Task ADeleteWithoutAFileNameRemovesOnlyTheExactNameAsync(string? format)
    {
        string extension = format ?? "toml";
        await StoreAsync($"My Theme.{extension}", First);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = Controller(null, Quiet(), database);

        Assert.IsType<NotFoundObjectResult>(controller.DeleteTheme("MyTheme", format).Result);
        Assert.Equal([$"My Theme.{extension}"], StoredFiles());

        await StoreAsync($"MyTheme.{extension}", Second);
        Assert.IsType<OkObjectResult>(controller.DeleteTheme("MyTheme", format).Result);
        Assert.Equal([$"My Theme.{extension}"], StoredFiles());
    }

    [Fact]
    public async Task ANewThemeOrAnEditNeverWritesTheOtherFileOfItsIdAsync()
    {
        await StoreAsync(Exact, First);
        await StoreAsync(Copied, Second);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = Controller(null, Quiet(), database);

        // The same text under another name of its own is no repeat of this upload.
        ConflictObjectResult taken = Assert.IsType<ConflictObjectResult>((await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form(Exact, Second), createOnly: true)).Result);
        Assert.Equal("errors.themes.nameTaken", Assert.IsType<ErrorResponse>(taken.Value).StageKey);

        Assert.IsType<OkObjectResult>(controller.DeleteTheme("MyTheme", "toml", Exact, StoredVersion.Of(First)).Result);
        Assert.IsType<NotFoundObjectResult>(await EditAsync(controller, "MyTheme", "name = \"Third\"\n", First, Exact));
        Assert.IsType<NotFoundObjectResult>(await EditAsync(controller, "MyTheme", "name = \"Third\"\n", First, null));

        Assert.Equal([Copied], StoredFiles());
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf(Copied)));
    }

    [Fact]
    public async Task APlainUploadIsRefusedWhenAnotherFileHasItsIdAsync()
    {
        await StoreAsync("my theme.toml", First);
        ThemeController controller = Controller();

        ConflictObjectResult taken = Assert.IsType<ConflictObjectResult>((await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form("mytheme.toml", Second))).Result);

        Assert.Equal("errors.themes.nameTaken", Assert.IsType<ErrorResponse>(taken.Value).StageKey);
        Assert.Equal(["my theme.toml"], StoredFiles());
        Assert.Equal(First, await File.ReadAllTextAsync(_themes.PathOf("my theme.toml")));
    }

    [Fact]
    public async Task AnEditKeepsAnIdLongerThanTheIdsOfTheAppAsync()
    {
        string file = $"My {new string('L', 60)}.toml";
        string id = $"My{new string('L', 60)}";
        await StoreAsync(file, First);

        ThemeUploadResponse saved = ThemeConcurrentSaveTests.SavedOf(await EditAsync(Controller(), id, Second, First, file));

        Assert.Equal(id, saved.ThemeId);
        Assert.Equal([file], StoredFiles());
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf(file)));
    }

    [Fact]
    public async Task AnEditThatNamesAJsonFileIsNotFoundAndLeavesItAsync()
    {
        const string json = """{"name":"MyTheme","colors":{}}""";
        await StoreAsync("MyTheme.json", json);

        Assert.IsType<NotFoundObjectResult>(await EditAsync(Controller(), "MyTheme", First, json, "MyTheme.json"));

        Assert.Equal(["MyTheme.json"], StoredFiles());
        Assert.Equal(json, await File.ReadAllTextAsync(_themes.PathOf("MyTheme.json")));
    }

    [Theory]
    [InlineData(Copied, "My.Theme.toml")]
    [InlineData("My.Theme.toml", Copied)]
    public async Task WithoutTheExactNameTheFirstFileByNameIsServedAsync(string storedFirst, string storedNext)
    {
        await StoreAsync(storedFirst, $"name = \"{storedFirst}\"\n");
        await StoreAsync(storedNext, $"name = \"{storedNext}\"\n");
        ThemeController controller = Controller();

        ThemeInfo listed = Assert.Single(await ListAsync(controller));

        Assert.Equal(("MyTheme", Copied), (listed.Id, listed.FileName));
        Assert.Equal($"name = \"{Copied}\"\n", await ReadAsync(controller, "MyTheme"));
    }

    public void Dispose()
    {
        _themes.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string[] StoredFiles() =>
        Directory.GetFiles(_themes.ThemesDirectory).Select(file => Path.GetFileName(file)).Order().ToArray();

    private async Task StoreAsync(string file, string text)
    {
        Directory.CreateDirectory(_themes.ThemesDirectory);
        await File.WriteAllTextAsync(_themes.PathOf(file), text);
    }

    private static ISignalRNotificationService Quiet() =>
        DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();

    private static async Task<List<ThemeInfo>> ListAsync(ThemeController controller) =>
        Assert.IsType<List<ThemeInfo>>(Assert.IsType<OkObjectResult>((await controller.GetThemesAsync()).Result).Value);

    private static async Task<string?> ReadAsync(ThemeController controller, string id) =>
        Assert.IsType<ContentResult>(await controller.GetThemeAsync(id, CancellationToken.None)).Content;

    /// <summary>Saves an edit of the theme read as <paramref name="opened"/>, the way the theme page sends it.</summary>
    private static async Task<ActionResult> EditAsync(
        ThemeController controller, string id, string text, string opened, string? fileName) =>
        (await controller.UploadThemeAsync(
            ThemeConcurrentSaveTests.Form($"{id}.toml", text),
            expectedVersion: StoredVersion.Of(opened),
            fileName: fileName)).Result!;

    private ThemeController Controller(
        StateService? state = null,
        ISignalRNotificationService? notifications = null,
        TestDatabase? database = null)
    {
        ThemeController controller = _themes.Themes(state, notifications, database?.Factory);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
