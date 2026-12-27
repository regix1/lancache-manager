using System.Reflection;
using System.Text;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

public sealed class ThemeConcurrentSaveTests : IDisposable
{
    private const string First = "name = \"First\"";
    private const string Second = "name = \"Second\"";
    private const string Third = "name = \"Third\"";
    private readonly ThemeControllerCancelTests _themes = new();

    [Fact]
    public async Task ASecondEditOnTheOldVersionIsRefusedAndTheFileStaysAsync()
    {
        string read = await StoredFirstAsync();
        Assert.IsType<OkObjectResult>(await UploadAsync("mine.toml", Second, read));

        ThemeFile current = Editor.CurrentOf<ThemeFile>(await UploadAsync("mine.toml", Third, read));

        Assert.Equal(Second, current.Content);
        Assert.Equal(await ReadVersionAsync("mine"), current.Version);
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));
    }

    [Fact]
    public async Task OfTwoEditsAtTheSameMomentOneLandsAndOneIsRefusedAsync()
    {
        string read = await StoredFirstAsync();
        using Barrier bothRead = new(2);

        (string Text, ActionResult Result)[] answers = await Task.WhenAll(
            Task.Run(async () => (Second, await UploadAsync(Meeting(Form("mine.toml", Second), bothRead), read))),
            Task.Run(async () => (Third, await UploadAsync(Meeting(Form("mine.toml", Third), bothRead), read))));

        (string Text, ActionResult Result) winner = Assert.Single(answers, item => item.Result is OkObjectResult);
        Assert.Single(answers, item => item.Result is ConflictObjectResult);
        Assert.Equal(winner.Text, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));
    }

    [Fact]
    public async Task AnOwnNextEditOnTheAnsweredVersionLandsAsync()
    {
        string read = await StoredFirstAsync();
        OkObjectResult saved = Assert.IsType<OkObjectResult>(await UploadAsync("mine.toml", Second, read));

        ThemeUploadResponse response = Assert.IsType<ThemeUploadResponse>(saved.Value);
        Assert.IsType<OkObjectResult>(await UploadAsync("mine.toml", Third, response.Version));

        Assert.Equal(Third, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));
    }

    [Theory]
    [InlineData("MyTheme")]
    [InlineData("a-copied-file-with-a-name-that-is-longer-than-fifty-letters")]
    public async Task AnEditOfACopiedFileReplacesThatFileAsync(string id)
    {
        await StoreAsync($"{id}.toml", First);
        string read = await ReadVersionAsync(id);

        Assert.Equal(id, ThemeIdOf(await UploadAsync($"{id}.toml", Second, read)));

        Assert.Equal([_themes.PathOf($"{id}.toml")], Directory.GetFiles(_themes.ThemesDirectory));
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf($"{id}.toml")));
    }

    [Theory]
    [InlineData("mine.toml", Second)]
    [InlineData("mine.json", """{"name":"Mine","colors":{}}""")]
    public async Task AStoredUploadIsToldToOpenPagesAndARefusedOneIsNotAsync(string file, string text)
    {
        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        ThemeController controller = _themes.Themes(notifications: notifications);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        RecordingNotifications recorded = (RecordingNotifications)(object)notifications;

        Assert.IsType<BadRequestObjectResult>((await controller.UploadThemeAsync(Form("graphite.toml", First))).Result);
        Assert.Empty(recorded.Events);

        Assert.IsType<OkObjectResult>((await controller.UploadThemeAsync(Form(file, text))).Result);
        CapturedEvent told = Assert.Single(recorded.Events);
        Assert.Equal("ThemesChanged", told.EventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), told.Method);
    }

    [Fact]
    public async Task ANewThemeWithATakenNameIsRefusedAndTheOtherStaysAsync()
    {
        await StoreAsync("mine.toml", First);

        ConflictObjectResult refused = Assert.IsType<ConflictObjectResult>(await UploadAsync("mine.toml", First + "\nauthor = \"B\"", createOnly: true));

        Assert.Equal("errors.themes.nameTaken", Assert.IsType<ErrorResponse>(refused.Value).StageKey);
        Assert.Equal([_themes.PathOf("mine.toml")], Directory.GetFiles(_themes.ThemesDirectory));
        Assert.Equal(First, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));
    }

    [Fact]
    public async Task AFailedWriteLeavesTheStoredThemeAsItWasAsync()
    {
        string read = await StoredFirstAsync();
        string blocked = _themes.PathOf("mine.toml.tmp");
        Directory.CreateDirectory(blocked);

        await Record.ExceptionAsync(() => UploadAsync("mine.toml", Second, read));

        Assert.Equal(First, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));

        Directory.Delete(blocked);
        await File.WriteAllTextAsync(blocked, "half");
        OkObjectResult listed = Assert.IsType<OkObjectResult>((await Controller().GetThemesAsync()).Result);
        Assert.Equal("mine", Assert.Single(Assert.IsType<List<ThemeInfo>>(listed.Value)).Id);
        Assert.IsType<OkObjectResult>(await UploadAsync("mine.toml", Second, read));
        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));
        Assert.False(File.Exists(blocked));
    }

    [Fact]
    public async Task AFailedWriteOfAJsonThemeLeavesNoThemeAsync()
    {
        Directory.CreateDirectory(_themes.PathOf("mine.json.tmp"));

        await Record.ExceptionAsync(() => UploadAsync("mine.json", """{"name":"Mine","colors":{}}"""));

        Assert.False(File.Exists(_themes.PathOf("mine.json")));
    }

    [Fact]
    public async Task AnotherNameWithTheSameIdGetsAnIdOfItsOwnAsync()
    {
        const string blue = "name = \"深海蓝色\"";
        const string forest = "name = \"暗夜森林\"";
        Assert.Equal("----", ThemeIdOf(await UploadAsync("----.toml", blue, createOnly: true)));

        Assert.Equal("-----1", ThemeIdOf(await UploadAsync("----.toml", forest, createOnly: true)));
        Assert.Equal("-----1", ThemeIdOf(await UploadAsync("----.toml", forest, createOnly: true)));
        Assert.Equal(blue, await File.ReadAllTextAsync(_themes.PathOf("----.toml")));

        // The name stays taken when the theme that had the shared id first is gone.
        File.Delete(_themes.PathOf("----.toml"));
        Assert.IsType<ConflictObjectResult>(await UploadAsync("----.toml", forest + "\nauthor = \"B\"", createOnly: true));
        Assert.Equal([_themes.PathOf("-----1.toml")], Directory.GetFiles(_themes.ThemesDirectory));
    }

    [Fact]
    public async Task AJsonThemeOfTheSameNameDoesNotRefuseATomlThemeAsync()
    {
        const string json = """{"name":"First","colors":{}}""";
        await StoreAsync("mine.json", json);

        Assert.Equal("mine", ThemeIdOf(await UploadAsync("mine.toml", First, createOnly: true)));

        Assert.Equal(json, await File.ReadAllTextAsync(_themes.PathOf("mine.json")));
    }

    [Fact]
    public async Task ANewJsonThemeIsRefusedForItsNameAndNumberedForItsIdAsync()
    {
        await StoreAsync("first.toml", First);

        Assert.IsType<ConflictObjectResult>(await UploadAsync("x.json", """{"name":"First","colors":{}}""", createOnly: true));
        Assert.Equal("first-1", ThemeIdOf(await UploadAsync("x.json", """{"name":"first","colors":{}}""", createOnly: true)));
    }

    [Fact]
    public async Task ARepeatAfterALostAnswerStillFindsItsFilePastATakenOrUnreadableFileAsync()
    {
        const string json = """{"name":"First","colors":{}}""";
        await StoreAsync("first.toml", First);
        await StoreAsync("first.json", json);
        Assert.Equal("first", ThemeIdOf(await UploadAsync("x.json", json, createOnly: true)));

        await StoreAsync("mine.toml", "[meta] name = {");
        await StoreAsync("mine-1.toml", Second);
        Assert.Equal("mine-1", ThemeIdOf(await UploadAsync("mine.toml", Second, createOnly: true)));
    }

    [Fact]
    public async Task AnEscapedDoubleQuotedTomlNameMatchesJsonAndSingleQuotedTomlNamesAsync()
    {
        const string quotedToml = "name = \"My \\\"Blue\\\"\"";
        const string literalToml = "name = 'My \"Blue\"'";
        const string quotedJson = """{"name":"My \"Blue\"","colors":{}}""";
        await StoreAsync("quoted.toml", quotedToml);

        Assert.IsType<ConflictObjectResult>(await UploadAsync("other.toml", literalToml, createOnly: true));
        Assert.IsType<ConflictObjectResult>(await UploadAsync("other.json", quotedJson, createOnly: true));
    }

    [Theory]
    [InlineData(First, true, Second)]
    [InlineData("[meta] name = {", false, Second)]
    [InlineData(First, false, "[meta]\nversion = \"1.0.0\"")]
    public async Task AnIdThatMustStayOrCannotCompareNamesIsRefusedAsync(string stored, bool keepId, string uploaded)
    {
        await StoreAsync("mine.toml", stored);

        Assert.IsType<ConflictObjectResult>(await UploadAsync("mine.toml", uploaded, createOnly: true, keepId: keepId));

        Assert.Equal(stored, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));
    }

    [Fact]
    public async Task ANumberedLongIdCanStillBeEditedAsync()
    {
        string file = new string('l', 60) + ".toml";
        await UploadAsync(file, First, createOnly: true);
        ThemeUploadResponse second = Assert.IsType<ThemeUploadResponse>(
            Assert.IsType<OkObjectResult>(await UploadAsync(file, Second, createOnly: true)).Value);

        Assert.Equal(new string('l', 48) + "-1", second.ThemeId);
        Assert.Equal(second.ThemeId, ThemeIdOf(await UploadAsync($"{second.ThemeId}.toml", Third, second.Version)));
    }

    [Fact]
    public async Task RepeatingCreateOnlyWithTheSameTextAnswersAsSavedAsync()
    {
        OkObjectResult first = Assert.IsType<OkObjectResult>(await UploadAsync("mine.toml", First, createOnly: true));
        OkObjectResult second = Assert.IsType<OkObjectResult>(await UploadAsync("mine.toml", First, createOnly: true));

        ThemeUploadResponse firstBody = Assert.IsType<ThemeUploadResponse>(first.Value);
        ThemeUploadResponse secondBody = Assert.IsType<ThemeUploadResponse>(second.Value);
        Assert.Equal(firstBody.Version, secondBody.Version);
        Assert.Equal([_themes.PathOf("mine.toml")], Directory.GetFiles(_themes.ThemesDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditAfterADeleteAnswersNotFoundAndTheFileStaysGoneAsync(bool cleanup)
    {
        string read = await StoredFirstAsync();
        await using TestDatabase database = await TestDatabase.CreateAsync();
        ThemeController controller = Controller(database.Factory);
        Assert.IsType<OkObjectResult>(cleanup ? controller.CleanupThemes().Result : controller.DeleteTheme("mine").Result);

        NotFoundObjectResult notFound = Assert.IsType<NotFoundObjectResult>(await UploadAsync("mine.toml", Second, read));

        Assert.Equal("errors.themes.notFound", Assert.IsType<ThemeNotFoundResponse>(notFound.Value).StageKey);
        Assert.Empty(Directory.GetFiles(_themes.ThemesDirectory));
    }

    [Fact]
    public async Task AThemeNamedHighContrastIsListedAndStaysAsync()
    {
        Assert.IsType<OkObjectResult>(await UploadAsync("high-contrast.toml", First, createOnly: true));

        OkObjectResult listed = Assert.IsType<OkObjectResult>((await Controller().GetThemesAsync()).Result);

        Assert.Equal("high-contrast", Assert.Single(Assert.IsType<List<ThemeInfo>>(listed.Value)).Id);
        Assert.Equal(First, await File.ReadAllTextAsync(_themes.PathOf("high-contrast.toml")));
    }

    [Fact]
    public async Task AnUploadWithNeitherFieldReplacesAsync()
    {
        await StoredFirstAsync();

        Assert.IsType<OkObjectResult>(await UploadAsync("mine.toml", Second));

        Assert.Equal(Second, await File.ReadAllTextAsync(_themes.PathOf("mine.toml")));
    }

    public void Dispose() => _themes.Dispose();

    private ThemeController Controller(TestDbContextFactory? contexts = null)
    {
        ThemeController controller = _themes.Themes(contexts: contexts);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private async Task StoreAsync(string file, string text)
    {
        Directory.CreateDirectory(_themes.ThemesDirectory);
        await File.WriteAllTextAsync(_themes.PathOf(file), text);
    }

    private async Task<string> StoredFirstAsync()
    {
        await StoreAsync("mine.toml", First);
        return await ReadVersionAsync("mine");
    }

    private async Task<string> ReadVersionAsync(string id)
    {
        ThemeController controller = Controller();
        Assert.IsType<ContentResult>(await controller.GetThemeAsync(id, CancellationToken.None));
        return controller.Response.Headers["X-Theme-Version"].ToString();
    }

    internal static FormFile Form(string file, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", file);
    }

    private static IFormFile Meeting(FormFile file, Barrier bothRead) =>
        CacheScanGateHarness.CreateProxy<IFormFile>((method, args) =>
        {
            if (method.Name == nameof(IFormFile.OpenReadStream))
            {
                Assert.True(bothRead.SignalAndWait(TimeSpan.FromSeconds(10)));
            }
            return method.Invoke(file, args);
        });

    internal static ThemeUploadResponse SavedOf(ActionResult? answer) =>
        Assert.IsType<ThemeUploadResponse>(Assert.IsType<OkObjectResult>(answer).Value);

    private static string ThemeIdOf(ActionResult result) => SavedOf(result).ThemeId;

    private Task<ActionResult> UploadAsync(string file, string text, string? expectedVersion = null, bool createOnly = false, bool keepId = false) =>
        UploadAsync(Form(file, text), expectedVersion, createOnly, keepId);

    private async Task<ActionResult> UploadAsync(IFormFile file, string? expectedVersion, bool createOnly = false, bool keepId = false)
    {
        ActionResult<ThemeUploadResponse> answer = await Controller().UploadThemeAsync(file, expectedVersion, createOnly, keepId);
        return answer.Result!;
    }
}
