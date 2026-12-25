using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// The first start after an upgrade from a version that kept each value in a file of its own. Every old file
/// that is there is taken over into state.json; one that cannot be read ends the load, so the next read finds
/// it again instead of its value being lost. The log position file held a byte offset, which is no line count,
/// so its write time is taken as the moment the import starts from, once.
/// </summary>
public sealed class LegacyStateFilesTests : IDisposable
{
    private const string LogPositionFile = "logposition.txt";
    private const string CacheClearFile = "cache_clear_status.json";
    private const string SetupFile = "setup_completed.txt";
    private const string LastCrawlFile = "last_pics_crawl.txt";

    private static readonly string[] _oldFiles = [LogPositionFile, CacheClearFile, SetupFile, LastCrawlFile];
    private static readonly DateTime _logPositionWrittenUtc = new(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private static readonly DateTime _lastCrawlUtc = new(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-legacy-state-" + Guid.NewGuid().ToString("N"));

    public LegacyStateFilesTests()
    {
        Directory.CreateDirectory(OldFile(string.Empty));
    }

    private string StatePath => Path.Combine(_root, nameof(IPathResolver.GetStateDirectory), "state.json");

    public static TheoryData<string> OldFiles => new(_oldFiles);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void EveryReadableOldFileIsTakenOver()
    {
        foreach (string file in _oldFiles)
        {
            WriteOldFile(file);
        }

        AppState state = StateTestMethods.CreateStateService(_root).GetState();

        foreach (string file in _oldFiles)
        {
            Assert.True(IsTaken(state, file), $"{file} was readable and its value was not taken over");
        }
        Assert.True(File.Exists(StatePath));
    }

    [Theory]
    [MemberData(nameof(OldFiles))]
    public void AnOldFileThatCannotBeReadEndsTheLoadAndIsTakenOverOnceItCanBe(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // A link to itself exists, and every open of it fails.
        string path = OldFile(file);
        File.CreateSymbolicLink(path, path);
        var logger = new CapturingLogger<StateService>();
        (IPathResolver resolver, SecureStateEncryptionService encryption, SteamAuthStorageService steamAuth) = OperationRepairTests.StateParts(_root);
        var service = new StateService(logger, resolver, encryption, steamAuth);

        IOException refusal = Assert.ThrowsAny<IOException>(() => service.GetState());

        Assert.Contains(path, refusal.Message, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains(path, StringComparison.Ordinal));
        Assert.False(File.Exists(StatePath), $"state.json was written although {file} could not be read");

        File.Delete(path);
        WriteOldFile(file);
        Assert.True(IsTaken(StateTestMethods.CreateStateService(_root).GetState(), file));
        Assert.True(File.Exists(StatePath));
    }

    [Theory]
    [MemberData(nameof(OldFiles))]
    public void AnOldFileWithDamagedContentLosesOnlyItsOwnValue(string damaged)
    {
        foreach (string file in _oldFiles)
        {
            WriteOldFile(file);
        }
        File.WriteAllText(OldFile(damaged), "<<<damaged");

        AppState state = StateTestMethods.CreateStateService(_root).GetState();

        foreach (string file in _oldFiles)
        {
            Assert.True(
                IsTaken(state, file) == (file != damaged),
                $"with {damaged} damaged, {file} was taken over: {IsTaken(state, file)}");
        }
    }

    [Fact]
    public void TheFirstStartImportsFromTheWriteTimeOfTheOldLogPosition()
    {
        WriteOldFile(LogPositionFile);
        StateService service = StateTestMethods.CreateStateService(_root);

        service.StartLogSeed(["default"]);

        Assert.Equal(_logPositionWrittenUtc, service.GetSeedPendingSinceUtc());
        // The number in the file is a byte offset, so it is no position: the start position is still open.
        Assert.Equal(0, service.GetLogPosition("default"));
        Assert.True(service.IsLogStartUnset("default"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("")]
    [InlineData("none")]
    public void AnOldLogPositionWithoutANumberAboveZeroSetsNoStartMoment(string content)
    {
        File.WriteAllText(OldFile(LogPositionFile), content);

        StateService service = StateTestMethods.CreateStateService(_root);

        Assert.Null(service.GetSeedPendingSinceUtc());
        Assert.Equal(0, service.GetLogPosition());
        Assert.False(File.Exists(OldFile(LogPositionFile)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheOldLogPositionIsGoneOnceStateJsonIsOnDisk(bool stateFileFound)
    {
        if (stateFileFound)
        {
            StateTestMethods.CreateStateService(_root).SaveState(new AppState { SetupCompleted = true });
        }
        WriteOldFile(LogPositionFile);

        DateTime? taken = StateTestMethods.CreateStateService(_root).GetSeedPendingSinceUtc();

        Assert.Equal(stateFileFound ? null : _logPositionWrittenUtc, taken);
        Assert.False(File.Exists(OldFile(LogPositionFile)), "the old log position is still there beside state.json");

        // A person who removed state.json to start over gets no old lines back.
        File.Delete(StatePath);
        Assert.Null(StateTestMethods.CreateStateService(_root).GetSeedPendingSinceUtc());
    }

    [Fact]
    public void TheOldLogPositionStaysWhileStateJsonCannotBeWritten()
    {
        WriteOldFile(LogPositionFile);
        OperationRepairTests.FailingStateService unwritable = OperationRepairTests.CreateFailingStateService(_root);
        unwritable.FailStateWrites = true;

        Assert.Equal(_logPositionWrittenUtc, unwritable.GetSeedPendingSinceUtc());

        Assert.False(File.Exists(StatePath));
        Assert.True(File.Exists(OldFile(LogPositionFile)));
        Assert.Equal(_logPositionWrittenUtc, StateTestMethods.CreateStateService(_root).GetSeedPendingSinceUtc());
        Assert.False(File.Exists(OldFile(LogPositionFile)));
    }

    [Fact]
    public void AnOldLogPositionThatCannotBeDeletedIsLoggedAndTheLoadGoesOn()
    {
        StateTestMethods.CreateStateService(_root).SaveState(new AppState { SetupCompleted = true });
        // Deleting a folder as a file is refused on every system, to every account.
        Directory.CreateDirectory(OldFile(LogPositionFile));
        var logger = new CapturingLogger<StateService>();
        (IPathResolver resolver, SecureStateEncryptionService encryption, SteamAuthStorageService steamAuth) = OperationRepairTests.StateParts(_root);

        AppState state = new StateService(logger, resolver, encryption, steamAuth).GetState();

        Assert.True(state.SetupCompleted);
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning && entry.Message.Contains(OldFile(LogPositionFile), StringComparison.Ordinal));
    }

    private string OldFile(string name) => Path.Combine(_root, nameof(IPathResolver.GetDataDirectory), name);

    /// <summary>
    /// Writes the position file of a version before state.json into <paramref name="root"/>'s data folder and returns
    /// the time it was written.
    /// </summary>
    internal static DateTime WriteOldLogPosition(string root)
    {
        string path = Path.Combine(root, nameof(IPathResolver.GetDataDirectory), LogPositionFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Larger than any line count of the log it was written for.
        File.WriteAllText(path, "987654321\n");
        File.SetLastWriteTimeUtc(path, _logPositionWrittenUtc);
        return _logPositionWrittenUtc;
    }

    private void WriteOldFile(string name)
    {
        if (name == LogPositionFile)
        {
            WriteOldLogPosition(_root);
            return;
        }
        File.WriteAllText(OldFile(name), name switch
        {
            CacheClearFile => """[{"Id":"0f0e0d0c-0b0a-0908-0706-050403020100","Status":"completed","Message":"old clear"}]""",
            SetupFile => "1\n",
            LastCrawlFile => "2025-02-03 04:05:06",
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
        });
    }

    private static bool IsTaken(AppState state, string name) => name switch
    {
        LogPositionFile => state.LogProcessing.SeedPendingSinceUtc == _logPositionWrittenUtc && state.LogProcessing.Position == 0,
        CacheClearFile => state.CacheClearOperations.Any(clear => clear.Message == "old clear"),
        SetupFile => state.SetupCompleted,
        LastCrawlFile => state.LastPicsCrawl == _lastCrawlUtc,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };
}
