using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A theme delete whose version check hits an I/O failure answers deleteFailed and leaves the file in place,
/// and a stale version still answers 409 changedMeanwhile.
/// </summary>
public sealed class ThemeDeleteReadFailureTests : IDisposable
{
    private readonly ThemeControllerCancelTests _themes = new();
    private readonly string _directoryTarget = Path.Combine(Path.GetTempPath(), $"lcm-theme-dir-{Guid.NewGuid():N}");

    public ThemeDeleteReadFailureTests() => Directory.CreateDirectory(_directoryTarget);

    [Fact]
    public async Task ADeleteWhoseVersionReadThrowsIoExceptionAnswersDeleteFailedAsync()
    {
        if (!OperatingSystem.IsLinux()) return;

        ThemeController controller = _themes.Controller();
        string linkPath = Path.Combine(_themes.ThemesDirectory, "mine.toml");
        File.CreateSymbolicLink(linkPath, Path.Combine(_directoryTarget, "missing"));
        // Directory.GetFiles lists the dangling link while File.ReadAllText throws FileNotFoundException (an IOException).
        Assert.Contains(linkPath, Directory.GetFiles(_themes.ThemesDirectory, "*.toml"));
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => File.ReadAllText(linkPath)));

        int? status;
        string? stageKey;
        try
        {
            ObjectResult answer = Assert.IsAssignableFrom<ObjectResult>(
                controller.DeleteTheme("mine", format: "toml", fileName: "mine.toml", expectedVersion: "v1").Result);
            status = answer.StatusCode;
            stageKey = Assert.IsType<ErrorResponse>(answer.Value).StageKey;
        }
        catch (Exception thrown)
        {
            ErrorStageKeyResponseTests.Refusal refusal = await ErrorStageKeyResponseTests.RunMiddlewareAsync(thrown);
            status = refusal.StatusCode;
            stageKey = refusal.StageKey;
        }

        Assert.Equal(StatusCodes.Status500InternalServerError, status);
        Assert.Equal("errors.themes.deleteFailed", stageKey);
        Assert.Contains(linkPath, Directory.GetFiles(_themes.ThemesDirectory, "*.toml"));
    }

    [Fact]
    public async Task ADeleteWithAStaleVersionStillAnswersChangedMeanwhileAsync()
    {
        const string content = "name = \"Other\"\n";
        ThemeController controller = _themes.Controller();
        string path = Path.Combine(_themes.ThemesDirectory, "other.toml");
        await File.WriteAllTextAsync(path, content);

        ConflictObjectResult refused = Assert.IsType<ConflictObjectResult>(
            controller.DeleteTheme("other", format: "toml", fileName: "other.toml", expectedVersion: StoredVersion.Of("older")).Result);

        Assert.Equal("errors.themes.changedMeanwhile", Assert.IsType<ErrorResponse>(refused.Value).StageKey);
        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    public void Dispose()
    {
        _themes.Dispose();
        if (Directory.Exists(_directoryTarget))
        {
            Directory.Delete(_directoryTarget, recursive: true);
        }
    }
}
