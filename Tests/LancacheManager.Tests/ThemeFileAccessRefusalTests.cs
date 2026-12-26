using System.Runtime.InteropServices;
using LancacheManager.Controllers;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// Runs alone: a theme save takes the process-wide lock of the theme files, and a wait on it would move the save off
/// the thread these tests took the rights from.
/// </summary>
[CollectionDefinition(nameof(ThemeFilesLockCollection), DisableParallelization = true)]
public sealed class ThemeFilesLockCollection { }

/// <summary>
/// When the operating system does not let the app read or write its theme files, the person asking has done nothing
/// wrong. The answer must not be the 403 of a missing right, and it names its reason with a key.
/// </summary>
[Collection(nameof(ThemeFilesLockCollection))]
public sealed class ThemeFileAccessRefusalTests
{
    // The kernel lets nobody open this file for reading, root included, where a closed file mode would not stop root.
    private const string UnreadableFile = "/sys/bus/cpu/uevent";

    // Only its owner, root, may list this folder.
    private const string RootOnlyFolder = "/proc/1/ns";

    // The user "nobody".
    private const uint UserWithoutRights = 65534;

    private const string Toml = "name = \"Mine\"";
    private const string Json = """{"name":"Mine","colors":{}}""";

    [Fact]
    public async Task ARefusedThemeFileIsNotAnsweredAsAMissingRightAsync()
    {
        // The refused paths are Linux kernel paths.
        if (!OperatingSystem.IsLinux()) return;

        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(UnreadableFile));

        var wrong = new List<string>();
        void Check(string request, (int? Status, string? StageKey) answer)
        {
            if (answer.Status == StatusCodes.Status403Forbidden
                || string.IsNullOrEmpty(answer.StageKey)
                || answer.StageKey == "errors.http.accessDenied")
            {
                wrong.Add($"{request}: {answer.Status} with the key {answer.StageKey ?? "none"}");
            }
        }

        Check("read a TOML theme", await WithUnreadableFileAsync("mine.toml",
            async controller => await controller.GetThemeAsync("mine", CancellationToken.None)));
        Check("read a JSON theme", await WithUnreadableFileAsync("mine.json",
            async controller => await controller.GetThemeAsync("mine", CancellationToken.None)));
        Check("save an edit of a theme that cannot be read", await WithUnreadableFileAsync("mine.toml",
            async controller => (await controller.UploadThemeAsync(
                ThemeConcurrentSaveTests.Form("mine.toml", Toml), expectedVersion: "read before")).Result));

        Check("save a TOML theme", await WithRefusedWriteAsync("mine.toml", Toml));
        Check("save a JSON theme", await WithRefusedWriteAsync("mine.json", Json));

        Check("list the themes", await WithRefusedFolderAsync(
            async controller => (await controller.GetThemesAsync(CancellationToken.None)).Result));
        Check("save into a folder that cannot be listed", await WithRefusedFolderAsync(
            async controller => (await controller.UploadThemeAsync(ThemeConcurrentSaveTests.Form("mine.toml", Toml))).Result));
        Check("delete every theme", await WithRefusedFolderAsync(
            controller => Task.FromResult<IActionResult?>(controller.CleanupThemes().Result)));

        Assert.True(wrong.Count == 0,
            "a theme file the app may not open was answered as a missing right or without a reason:\n"
            + string.Join("\n", wrong));
    }

    [Fact]
    public async Task AThemesFolderThatCannotBeReachedNamesItsReasonAsync()
    {
        // The rights of a folder do not stop root, so the requests run as a user without rights, which only root
        // can switch to.
        if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess) return;

        const string read = "errors.themes.readPermission";
        const string save = "errors.themes.savePermission";
        const string delete = "errors.themes.deletePermission";
        (string Request, string StageKey, Func<ThemeController, Task<IActionResult?>> Send)[] requests =
        [
            ("list", read, async controller => (await controller.GetThemesAsync(CancellationToken.None)).Result),
            ("download", read, async controller => await controller.GetThemeAsync("mine", CancellationToken.None)),
            ("clean up", read, controller => Task.FromResult<IActionResult?>(controller.CleanupThemes().Result)),
            ("delete", delete, controller => Task.FromResult<IActionResult?>(controller.DeleteTheme("mine").Result)),
            ("save a TOML theme", save, async controller => (await controller.UploadThemeAsync(
                ThemeConcurrentSaveTests.Form("mine.toml", Toml))).Result),
            ("save a new TOML theme", save, async controller => (await controller.UploadThemeAsync(
                ThemeConcurrentSaveTests.Form("mine.toml", Toml), createOnly: true)).Result),
            ("save an edit", save, async controller => (await controller.UploadThemeAsync(
                ThemeConcurrentSaveTests.Form("mine.toml", Toml), expectedVersion: "read before")).Result),
            ("save a JSON theme", save, async controller => (await controller.UploadThemeAsync(
                ThemeConcurrentSaveTests.Form("mine.json", Json))).Result),
        ];

        List<string> wrong = [];
        foreach ((string request, string stageKey, Func<ThemeController, Task<IActionResult?>> send) in requests)
        {
            (int? Status, string? StageKey) answer = await WithoutRightsAsync(closeTheFolderAbove: true, send);
            if (answer != (StatusCodes.Status500InternalServerError, stageKey))
            {
                wrong.Add($"{request}: {answer.Status} with the key {answer.StageKey ?? "none"} instead of {stageKey}");
            }
        }

        // Here the file is found, and only its removal is refused.
        (int? Status, string? StageKey) kept = await WithoutRightsAsync(
            closeTheFolderAbove: false,
            controller => Task.FromResult<IActionResult?>(controller.DeleteTheme("mine").Result));
        if (kept != (StatusCodes.Status500InternalServerError, delete))
        {
            wrong.Add($"delete a file that may not be removed: {kept.Status} with the key {kept.StageKey ?? "none"}");
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task ARefusedFolderHoldsEveryThemeAndAMissingOneHoldsNoneAsync()
    {
        if (OperatingSystem.IsWindows()) return;

        using ThemeControllerCancelTests themes = new();
        _ = themes.Themes();
        string folder = themes.ThemesDirectory;
        string theme = Path.Combine(folder, "My Theme.toml");
        await File.WriteAllTextAsync(theme, Toml);
        Assert.False(ThemeController.ThemeExists(folder, "gone"));

        RefusedFolder.Refuse(folder, theme);
        Assert.True(ThemeController.ThemeExists(folder, "MyTheme"), "a refused folder lost a theme");
        Assert.True(ThemeController.ThemeExists(folder, "gone"), "a refused folder says which themes it holds");
        RefusedFolder.Open(folder);

        Directory.Delete(folder, recursive: true);
        Assert.False(ThemeController.ThemeExists(folder, "MyTheme"), "a missing folder holds a theme");
    }

    private static async Task<(int? Status, string? StageKey)> WithoutRightsAsync(
        bool closeTheFolderAbove, Func<ThemeController, Task<IActionResult?>> request)
    {
        using ThemeControllerCancelTests themes = new();
        ThemeController controller = themes.Themes();
        string theme = Path.Combine(themes.ThemesDirectory, "mine.toml");
        await File.WriteAllTextAsync(theme, Toml);
        if (closeTheFolderAbove && OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Path.GetDirectoryName(themes.ThemesDirectory)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        (int? Status, string? StageKey) answer = await AsUserWithoutRightsAsync(() =>
        {
            Assert.Equal(!closeTheFolderAbove, Directory.Exists(themes.ThemesDirectory));
            return AnswerAsync(controller, request);
        });
        Assert.Equal(Toml, await File.ReadAllTextAsync(theme));
        return answer;
    }

    // Linux keeps the user for file access per thread, so the request runs on a thread of its own. Without root
    // the call changes nothing and the folder is refused already.
    internal static Task<T> AsUserWithoutRightsAsync<T>(Func<Task<T>> run) => Task.Factory.StartNew(
        () =>
        {
            int owner = SetFileAccessUser(UserWithoutRights);
            try
            {
                return run();
            }
            finally
            {
                // The code after the await can go on in this thread and deletes the test folder.
                _ = SetFileAccessUser((uint)owner);
            }
        },
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default).Unwrap();

    private static async Task<(int? Status, string? StageKey)> WithUnreadableFileAsync(
        string file, Func<ThemeController, Task<IActionResult?>> request)
    {
        using ThemeControllerCancelTests themes = new();
        ThemeController controller = themes.Themes();
        File.CreateSymbolicLink(Path.Combine(themes.ThemesDirectory, file), UnreadableFile);
        return await AnswerAsync(controller, request);
    }

    private static async Task<(int? Status, string? StageKey)> WithRefusedWriteAsync(string file, string text)
    {
        using ThemeControllerCancelTests themes = new();
        ThemeController controller = themes.Themes();
        // A save writes beside the theme first, and a folder of that name refuses the write.
        Directory.CreateDirectory(Path.Combine(themes.ThemesDirectory, file + ".tmp"));
        return await AnswerAsync(controller,
            async themeController => (await themeController.UploadThemeAsync(ThemeConcurrentSaveTests.Form(file, text))).Result);
    }

    private static async Task<(int? Status, string? StageKey)> WithRefusedFolderAsync(
        Func<ThemeController, Task<IActionResult?>> request)
    {
        using ThemeControllerCancelTests themes = new();
        ThemeController controller = themes.Themes();
        Directory.Delete(themes.ThemesDirectory);
        Directory.CreateSymbolicLink(themes.ThemesDirectory, RootOnlyFolder);

        return await AsUserWithoutRightsAsync(() =>
        {
            Assert.True(Directory.Exists(themes.ThemesDirectory));
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(themes.ThemesDirectory));
            return AnswerAsync(controller, request);
        });
    }

    /// <summary>What the caller receives, whether the controller answers the failure itself or the error handler does.</summary>
    private static async Task<(int? Status, string? StageKey)> AnswerAsync(
        ThemeController controller, Func<ThemeController, Task<IActionResult?>> request)
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        IActionResult? result;
        try
        {
            result = await request(controller);
        }
        catch (Exception thrown)
        {
            ErrorStageKeyResponseTests.Refusal refusal = await ErrorStageKeyResponseTests.RunMiddlewareAsync(thrown);
            return (refusal.StatusCode, refusal.StageKey);
        }

        ObjectResult answer = Assert.IsAssignableFrom<ObjectResult>(result);
        return (answer.StatusCode, (answer.Value as ErrorResponse)?.StageKey);
    }

    [DllImport("libc", EntryPoint = "setfsuid")]
    private static extern int SetFileAccessUser(uint user);
}
