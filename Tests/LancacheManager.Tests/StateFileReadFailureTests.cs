using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// One failed read of state.json (an I/O error on the data mount) is not a broken file. The next read tries the
/// file again and gets the saved settings back, and the next save keeps them, instead of the app running on
/// default settings until a restart and then writing those defaults over the saved file.
///
/// The read failure is a state.json that is a link to itself: it exists, and every open of it fails with
/// "too many levels of symbolic links". Creating a link needs no privilege off Windows, and the suite runs there.
/// </summary>
public sealed class StateFileReadFailureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-state-read-failure-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void AStateFileThatFailedOneReadIsReadAgainAndNeverOverwrittenWithDefaults()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_root);
        StateTestMethods.CreateStateService(_root).SaveState(new AppState { SetupCompleted = true, TopGameCount = 77 });
        string statePath = Path.Combine(_root, nameof(IPathResolver.GetStateDirectory), "state.json");
        string savedPath = statePath + ".saved";
        File.Move(statePath, savedPath);
        File.CreateSymbolicLink(statePath, statePath);
        Assert.True(File.Exists(statePath), "the state file does not read as present, so this case proves nothing");
        Assert.ThrowsAny<IOException>(() => File.ReadAllText(statePath));

        StateService service = StateTestMethods.CreateStateService(_root);
        _ = Record.Exception(() => service.GetState());
        File.Delete(statePath);
        File.Move(savedPath, statePath);

        AppState read = service.GetState();
        Assert.True(
            read.SetupCompleted && read.TopGameCount == 77,
            "state.json is readable again, and the app still answers with default settings (setup not completed) "
            + "because one failed read left them in place until a restart");

        service.UpdateState(state => state.CrawlIntervalHours = 3.5);
        AppState reloaded = StateTestMethods.CreateStateService(_root).GetState();
        Assert.True(
            reloaded.SetupCompleted && reloaded.TopGameCount == 77,
            "the next save after one failed read wrote default settings over the saved state.json");
    }
}
