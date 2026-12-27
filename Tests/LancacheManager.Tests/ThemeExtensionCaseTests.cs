using System.Reflection;
using LancacheManager.Controllers;

namespace LancacheManager.Tests;

/// <summary>
/// A theme file's extension is compared without regard to case so a TOML file still wins over a JSON file.
/// </summary>
public sealed class ThemeExtensionCaseTests
{
    private static readonly MethodInfo FindThemeFileMethod = typeof(ThemeController)
        .GetMethod("FindThemeFile", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Theory]
    [InlineData("ocean.JSON", "ocean.toml", "ocean", "ocean.toml")]
    [InlineData("Ocean.TOML", "ocean.json", "Ocean", "Ocean.TOML")]
    public void TomlFileWinsOverJsonFileRegardlessOfExtensionCase(
        string first,
        string second,
        string themeId,
        string expected)
    {
        string? served = (string?)FindThemeFileMethod.Invoke(null, [new[] { first, second }, themeId]);

        Assert.Equal(expected, served);
    }
}
