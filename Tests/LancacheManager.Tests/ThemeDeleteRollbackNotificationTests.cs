using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// When storing updated choices fails during theme cleanup, ThemesChanged is announced only if at least one
/// removed file could not be moved back into the themes folder.
/// </summary>
public sealed class ThemeDeleteRollbackNotificationTests : IDisposable
{
    private const string FirstTheme = "name = \"A\"\n";
    private const string SecondTheme = "name = \"B\"\n";

    private readonly ThemeControllerCancelTests _themes = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedChoiceSaveAnnouncesThemesChangedOnlyWhenMoveBackFailsAsync(bool blockMoveBack)
    {
        Directory.CreateDirectory(_themes.ThemesDirectory);
        string firstPath = _themes.PathOf("a.toml");
        string secondPath = _themes.PathOf("b.toml");
        await File.WriteAllTextAsync(firstPath, FirstTheme);
        await File.WriteAllTextAsync(secondPath, SecondTheme);

        IStateService state = CacheScanGateHarness.CreateProxy<IStateService>((method, _) =>
        {
            if (method.Name == nameof(IStateService.GetDefaultGuestTheme))
            {
                return "a";
            }

            if (method.Name == nameof(IStateService.SetDefaultGuestTheme))
            {
                if (blockMoveBack)
                {
                    // File.Move without overwrite fails when the destination already exists.
                    File.WriteAllText(firstPath, "blocker");
                }

                throw new IOException("simulated state write failure");
            }

            return null;
        });

        ISignalRNotificationService notifications =
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        ThemeController controller = _themes.Themes(state, notifications);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        ObjectResult refused = Assert.IsType<ObjectResult>(controller.CleanupThemes().Result);

        Assert.Equal(StatusCodes.Status500InternalServerError, refused.StatusCode);
        Assert.Equal("errors.themes.deleteFailed", Assert.IsType<ErrorResponse>(refused.Value).StageKey);
        Assert.Equal(SecondTheme, await File.ReadAllTextAsync(secondPath));

        IReadOnlyList<CapturedEvent> sent = ((RecordingNotifications)(object)notifications).Events;
        if (blockMoveBack)
        {
            string parkedFirst = Path.Combine(_themes.ThemesDirectory, ".deleted", "a.toml");
            Assert.True(File.Exists(parkedFirst));
            Assert.Equal(FirstTheme, await File.ReadAllTextAsync(parkedFirst));
            CapturedEvent changed = Assert.Single(sent, item => item.EventName == SignalREvents.ThemesChanged);
            Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), changed.Method);
        }
        else
        {
            Assert.Equal(FirstTheme, await File.ReadAllTextAsync(firstPath));
            Assert.Empty(sent);
        }
    }

    public void Dispose() => _themes.Dispose();
}
