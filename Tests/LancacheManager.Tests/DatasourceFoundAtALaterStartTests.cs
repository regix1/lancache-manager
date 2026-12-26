using System.Collections;
using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An install that finds its log folders by itself can miss a datasource at its first start, because the cache is
/// still empty or a folder fails. Found at a later start, that datasource skips the lines from before the install and
/// reads no line twice.
/// </summary>
public sealed class DatasourceFoundAtALaterStartTests : IDisposable
{
    private const int OldLines = 4;
    private const string Stem = "access.log";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-later-start-" + Guid.NewGuid().ToString("N"));

    private string LogRoot => Path.Combine(_root, "logs");
    private string CacheRoot => Path.Combine(_root, "cache");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [LinuxTheory]
    [InlineData(false, "steam")]
    [InlineData(false, "steam", "epic")]
    [InlineData(true, "steam")]
    [InlineData(true, "steam", "epic")]
    public async Task ANamedFolderMissedAtTheFirstStartImportsNoOldLineAsync(bool cacheFails, params string[] names)
    {
        foreach (string name in names)
        {
            AddLogs(name);
        }
        // Only the cache of the first folder is not usable at the first start.
        foreach (string name in names.Skip(1))
        {
            AddCache(name);
        }
        string missed = Path.Combine(CacheRoot, names[0]);
        if (cacheFails)
        {
            Directory.CreateDirectory(CacheRoot);
            // A link to itself answers every access with an error, root included.
            Directory.CreateSymbolicLink(missed, missed);
        }
        else
        {
            Directory.CreateDirectory(missed);
        }

        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync())
        {
            Assert.Null(first.Datasources.GetDatasource(names[0]));
            first.State.SetHasProcessedLogs(true);
        }
        await AppendAsync(names[0], "new line");

        if (cacheFails)
        {
            File.Delete(missed);
        }
        AddCache(names[0]);
        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync();
        ResolvedDatasource found = second.Datasources.GetDatasource(names[0])!;

        Assert.Equal(OldLines, StartLine(second.State, found.Name));
    }

    // A file where the log folder belongs leaves the first start without any datasource.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AFirstStartWithoutADatasourceKeepsItsTimeForTheNextStartAsync(bool searchFolders, bool upgrade)
    {
        DateTime? positionWrittenUtc = upgrade ? LegacyStateFilesTests.WriteOldLogPosition(_root) : null;
        SetRootCache(_root, found: searchFolders);
        await File.WriteAllTextAsync(LogRoot, string.Empty, CancellationToken.None);
        DateTime beforeUtc = DateTime.UtcNow;
        DateTime? startedUtc;
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync(searchFolders))
        {
            Assert.Empty(first.Datasources.GetDatasources());
            startedUtc = first.State.GetSeedPendingSinceUtc();
        }
        DateTime afterUtc = DateTime.UtcNow;

        File.Delete(LogRoot);
        AddLogs("");
        await AppendAsync("", "new line");
        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync(searchFolders);

        if (upgrade)
        {
            Assert.Equal(positionWrittenUtc, startedUtc);
        }
        else
        {
            Assert.NotNull(startedUtc);
            Assert.InRange(startedUtc.Value, beforeUtc, afterUtc);
        }
        Assert.Equal([startedUtc], second.RustHelper.CountSinceUtc);
        Assert.Equal(OldLines, StartLine(second.State, OnlyName(second)));
    }

    [Fact]
    public async Task AnInstallThatProcessedLogsStoresNoTimeOfAStartWithoutADatasourceAsync()
    {
        SetRootCache(_root, found: false);
        await File.WriteAllTextAsync(LogRoot, string.Empty, CancellationToken.None);
        using LogsControllerRustFileOperationsTests.ControllerFixture start = LogFolderRefusedAtTheFirstStartTests.NewStart(_root);
        start.State.SetHasProcessedLogs(true);
        await RunStartAsync(start, start.State);

        Assert.Empty(start.Datasources.GetDatasources());
        Assert.Null(start.State.GetSeedPendingSinceUtc());
    }

    // The datasource is in the settings or was found, and its log folder is gone when the live monitor starts.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task AFirstStartWithoutTheLogFolderImportsTheLinesSinceThenAsync(
        bool searchFolders, bool folderBackWhileRunning, bool upgrade)
    {
        DateTime? positionWrittenUtc = upgrade ? LegacyStateFilesTests.WriteOldLogPosition(_root) : null;
        AddLogs("");
        SetRootCache(_root, found: searchFolders);
        LogsControllerRustFileOperationsTests.ControllerFixture current = LogFolderRefusedAtTheFirstStartTests.NewStart(_root, searchFolders);
        try
        {
            current.State.SetSetupCompleted(true);
            string name = OnlyName(current);
            Directory.Delete(LogRoot, recursive: true);
            var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(current);
            // RunStartupAsync takes no token; WaitAsync bounds the wait.
            await monitor.RunStartupAsync().WaitAsync(Limit, CancellationToken.None);
            DateTime? startedUtc = current.State.GetSeedPendingSinceUtc();
            Assert.True(
                current.State.IsLogStartUnset(name),
                "a missing log folder was settled as one without logs, so its old lines are imported once it is back");

            AddLogs("");
            await AppendAsync("", "new line");
            if (folderBackWhileRunning)
            {
                await CountAgainAsync(monitor);
            }
            else
            {
                current.Dispose();
                current = await StartAsync(searchFolders);
            }

            if (upgrade)
            {
                Assert.Equal(positionWrittenUtc, startedUtc);
            }
            Assert.Equal([startedUtc], current.RustHelper.CountSinceUtc);
            Assert.Equal(OldLines, StartLine(current.State, name));
        }
        finally
        {
            current.Dispose();
        }
    }

    // The search names logs directly in the log folder "Default", and a search that finds nothing runs them as
    // "default". The install keeps the name of its first start.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogsThatChangeOnlyTheLetterCaseOfTheirNameGoOnFromTheSavedLineAsync(bool foundAtTheFirstStart)
    {
        AddLogs("");
        long savedLine = OldLines;
        string? firstName = null;
        foreach (bool found in new[] { foundAtTheFirstStart, !foundAtTheFirstStart, foundAtTheFirstStart })
        {
            SetRootCache(_root, found);
            using LogsControllerRustFileOperationsTests.ControllerFixture start = await StartAsync();
            string name = OnlyName(start);
            firstName ??= name;
            Assert.Equal(firstName, name);
            Assert.Equal(savedLine, StartLine(start.State, name));
            Assert.Equal(savedLine, start.State.GetLogTotalLines(name));

            // An import saves its end like this.
            await AppendAsync("", "new line");
            savedLine++;
            SaveImport(start.State, name, savedLine);
            foreach (string map in new[] { "DatasourcePositions", "DatasourceSourcePositions", "DatasourceTotalLines" })
            {
                Assert.Equal([name], NamesIn(map));
            }
        }
    }

    // The folder search is switched off for one start and on again; a later search finds nothing.
    [Fact]
    public async Task ALineLoweredBesideAnOldEntryStaysLoweredAsync()
    {
        AddLogs("");
        SetRootCache(_root, found: true);
        foreach (bool searchFolders in new[] { true, false })
        {
            using LogsControllerRustFileOperationsTests.ControllerFixture start = await StartAsync(searchFolders);
            SaveImport(start.State, OnlyName(start), 150);
        }
        using (LogsControllerRustFileOperationsTests.ControllerFixture lowered = await StartAsync())
        {
            RemoveReadLines(lowered.State, OnlyName(lowered), 110);
            Assert.Equal(40, StartLine(lowered.State, OnlyName(lowered)));
        }

        SetRootCache(_root, found: false);
        using LogsControllerRustFileOperationsTests.ControllerFixture last = await StartAsync();

        Assert.Equal(40, StartLine(last.State, OnlyName(last)));
    }

    [Fact]
    public async Task TheResumeRecordStaysWithTheLogsAsync()
    {
        AddLogs("");
        SetRootCache(_root, found: false);
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync())
        {
            SaveImport(first.State, OnlyName(first), 10);
            first.WriteResume(OnlyName(first), "record at line 10");
        }

        SetRootCache(_root, found: true);
        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync();

        // Listed names keep their letter case also where a file opens under either spelling.
        Assert.Equal(
            [Path.GetFileName(second.ResumePath(OnlyName(second)))],
            Directory.GetFiles(second.OperationsPath, "rust_resume_*").Select(Path.GetFileName));
        Assert.Equal(
            "record at line 10",
            await File.ReadAllTextAsync(second.ResumePath(OnlyName(second)), CancellationToken.None));
        Assert.Equal(10, StartLine(second.State, OnlyName(second)));
    }

    // A log step that runs again makes the start count a log an import has read before. The record of that import names
    // files the step replaced.
    [Fact]
    public async Task TheCountOfALogRemovesItsResumeRecordAsync()
    {
        AddLogs("");
        SetRootCache(_root, found: false);
        using LogsControllerRustFileOperationsTests.ControllerFixture start = LogFolderRefusedAtTheFirstStartTests.NewStart(_root);
        start.WriteResume(OnlyName(start), "record from before the rewrite");
        await RunStartAsync(start, start.State);

        Assert.Equal(OldLines, StartLine(start.State, OnlyName(start)));
        Assert.False(File.Exists(start.ResumePath(OnlyName(start))), "the record of the replaced log is still there");
    }

    // Repairs start before the live monitor, so a killed removal can redo its log step first.
    [Fact]
    public async Task ALogStepRedoneBeforeTheNamesAreListedLowersTheLineAsync()
    {
        AddLogs("");
        SetRootCache(_root, found: false);
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync())
        {
            SaveImport(first.State, OnlyName(first), 10);
        }

        SetRootCache(_root, found: true);
        using LogsControllerRustFileOperationsTests.ControllerFixture second = LogFolderRefusedAtTheFirstStartTests.NewStart(_root);
        RemoveReadLines(second.State, OnlyName(second), 3);
        await RunStartAsync(second, second.State);

        Assert.Equal(7, StartLine(second.State, OnlyName(second)));
    }

    // The log folder does not answer at the first start, so no line is saved before the search is switched on.
    [Fact]
    public async Task ANameStillWaitingForItsFirstLineIsKeptAsync()
    {
        AddLogs("");
        SetRootCache(_root, found: true);
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = LogFolderRefusedAtTheFirstStartTests.NewStart(_root, searchFolders: false))
        {
            first.RustHelper.CountHandler = (_, _) => throw new IOException("The log folder does not answer.");
            await RunStartAsync(first, first.State);
            Assert.True(first.State.IsLogStartUnset(OnlyName(first)));
        }
        await AppendAsync("", "new line");

        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync();

        Assert.Equal(OldLines, StartLine(second.State, OnlyName(second)));
    }

    // The log folder is empty at the first start, so the name is listed with no line and no longer waits for one.
    [Fact]
    public async Task ANameListedBeforeItsFirstLogIsKeptAsync()
    {
        Directory.CreateDirectory(LogRoot);
        SetRootCache(_root, found: false);
        string firstName;
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync())
        {
            firstName = OnlyName(first);
            Assert.False(first.State.IsLogSeedPending(firstName));
        }

        AddLogs("");
        SetRootCache(_root, found: true);
        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync();

        Assert.Equal(firstName, OnlyName(second));
    }

    // The import after a database reset saves rows before its first line, so a stop in between must not change the name.
    [Fact]
    public async Task ADatabaseResetKeepsTheNameAsync()
    {
        AddLogs("");
        SetRootCache(_root, found: false);
        string firstName;
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync())
        {
            firstName = OnlyName(first);
            SaveImport(first.State, firstName, 10);
            first.State.ClearLogProcessingPositions();
        }

        SetRootCache(_root, found: true);
        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync();

        Assert.Equal(firstName, OnlyName(second));
        Assert.Equal(0, StartLine(second.State, firstName));
    }

    [Theory]
    [InlineData("default", "Default", false)]
    [InlineData("default", "Default", true)]
    [InlineData("Default", "default", false)]
    [InlineData("Default", "default", true)]
    public async Task OfTwoSavedSpellingsTheOneReadLastIsUsedAsync(string readLast, string readBefore, bool found)
    {
        AddLogs("");
        SetRootCache(_root, found);
        StateService saved = StateTestMethods.CreateStateService(_root);
        SaveImport(saved, readBefore, 5000, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        SaveImport(saved, readLast, 21, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        using LogsControllerRustFileOperationsTests.ControllerFixture start = await StartAsync();

        Assert.Equal(readLast, OnlyName(start));
        Assert.Equal(21, StartLine(start.State, readLast));
    }

    [Theory]
    [InlineData(false, 21)]
    [InlineData(true, 5000)]
    public async Task OfTwoSavedSpellingsWithNoReadTimeTheOneOfThisStartIsUsedAsync(bool found, long line)
    {
        AddLogs("");
        SetRootCache(_root, found);
        StateService saved = StateTestMethods.CreateStateService(_root);
        SaveImport(saved, "default", 21);
        SaveImport(saved, "Default", 5000);

        using LogsControllerRustFileOperationsTests.ControllerFixture start = await StartAsync();

        Assert.Equal(line, StartLine(start.State, OnlyName(start)));
    }

    [Fact]
    public async Task ASpellingWithOnlyALineTotalDoesNotReplaceTheOneWithALineAsync()
    {
        AddLogs("");
        SetRootCache(_root, found: true);
        StateService saved = StateTestMethods.CreateStateService(_root);
        SaveImport(saved, "default", 21);
        saved.SetLogTotalLines("Default", 5000);

        using LogsControllerRustFileOperationsTests.ControllerFixture start = await StartAsync();

        Assert.Equal(21, StartLine(start.State, OnlyName(start)));
    }

    [Fact]
    public void ANameFromTheSettingsIsUsedAsWritten()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture start = LogFolderRefusedAtTheFirstStartTests.NewStart(_root);
        SaveImport(start.State, "steam", 21);

        Assert.Equal("Default", NameFromTheSettings(start, "Default"));
    }

    [Fact]
    public void TwoNamesFromTheSettingsInDifferentLetterCaseAreRefused()
    {
        using LogsControllerRustFileOperationsTests.ControllerFixture start = LogFolderRefusedAtTheFirstStartTests.NewStart(_root);
        SaveImport(start.State, "default", 21);

        Assert.Throws<ArgumentException>(() => NameFromTheSettings(start, "Default", "DEFAULT"));
    }

    // The settings then name the same folders. An import that starts at line 0 reads the lines from before the install,
    // and every line read so far a second time.
    [Theory]
    [InlineData(false, "Default")]
    [InlineData(true, "default")]
    public async Task ANameFromTheSettingsInAnotherLetterCaseGoesOnFromTheSavedLineAsync(bool found, string settingsName)
    {
        AddLogs("");
        SetRootCache(_root, found);
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync())
        {
            Assert.NotEqual(settingsName, OnlyName(first));
            Assert.Equal(OldLines, StartLine(first.State, OnlyName(first)));
        }

        using LogsControllerRustFileOperationsTests.ControllerFixture second = LogFolderRefusedAtTheFirstStartTests.NewStart(_root);

        Assert.Equal(OldLines, StartLine(second.State, NameFromTheSettings(second, settingsName)));
    }

    /// <summary>The name in use when the settings have one entry for the root folders per name.</summary>
    private string NameFromTheSettings(
        LogsControllerRustFileOperationsTests.ControllerFixture start, params string[] names)
    {
        var entries = new Dictionary<string, string?>();
        for (int index = 0; index < names.Length; index++)
        {
            entries[$"LanCache:DataSources:{index}:Name"] = names[index];
            entries[$"LanCache:DataSources:{index}:CachePath"] = CacheRoot;
            entries[$"LanCache:DataSources:{index}:LogPath"] = LogRoot;
        }
        IConfigurationRoot settings = new ConfigurationBuilder().AddInMemoryCollection(entries).Build();
        DatasourceService named = LogsControllerRustFileOperationsTests.ControllerFixture.ResolveDatasources(
            settings, start.PathResolver, start.State);
        return Assert.Single(named.GetDatasources()).Name;
    }

    [Fact]
    public void AStateFileWithBothSpellingsKeepsBothLines()
    {
        Directory.CreateDirectory(_root);
        StateService saved = StateTestMethods.CreateStateService(_root);
        saved.SetLogSourcePositions("Default", new Dictionary<string, long> { [Stem] = 5000 });
        saved.SetLogSourcePositions("default", new Dictionary<string, long> { [Stem] = 21 });

        StateService loaded = StateTestMethods.CreateStateService(_root);
        loaded.SetLogTotalLines("Default", 5000);

        StateService again = StateTestMethods.CreateStateService(_root);
        Assert.Equal(5000, StartLine(again, "Default"));
        Assert.Equal(21, StartLine(again, "default"));
    }

    [Fact]
    public async Task AnInstallThatProcessedLogsTakesNoLaterNameAsync()
    {
        AddLogs("steam");
        AddCache("steam");
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = LogFolderRefusedAtTheFirstStartTests.NewStart(_root))
        {
            first.State.SetHasProcessedLogs(true);
            await RunStartAsync(first, first.State);
            Assert.Equal(0, StartLine(first.State, "Steam"));
        }

        AddLogs("epic");
        AddCache("epic");
        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync();

        Assert.NotNull(second.Datasources.GetDatasource("Epic"));
        Assert.Equal(0, StartLine(second.State, "Steam"));
        Assert.Equal(0, StartLine(second.State, "Epic"));
        Assert.Empty(second.RustHelper.CountRequests);
    }

    [Fact]
    public async Task ANameFromTheSettingsIsNotAddedToWhatASearchFoundAsync()
    {
        AddLogs("steam");
        AddCache("steam");
        using LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync();
        Assert.Equal(OldLines, StartLine(first.State, "Steam"));

        using LogsControllerRustFileOperationsTests.ControllerFixture named = new(includeBeta: false);
        await File.WriteAllLinesAsync(Path.Combine(named.AlphaLogPath, Stem), ["old"], CancellationToken.None);
        StateService restarted = StateTestMethods.CreateStateService(_root);
        await RunStartAsync(named, restarted);

        Assert.Empty(named.RustHelper.CountRequests);
        Assert.Equal(0, StartLine(restarted, "alpha"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResetToTheBeginningIsKeptByLaterStartsAsync(bool databaseReset)
    {
        AddLogs("steam");
        AddCache("steam");
        AddLogs("epic");
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = await StartAsync())
        {
            Assert.Equal(OldLines, StartLine(first.State, "Steam"));
            if (databaseReset)
            {
                first.State.ClearLogProcessingPositions();
            }
            else
            {
                await first.Processor.ResetLogPosition("Steam");
            }
        }

        AddCache("epic");
        using LogsControllerRustFileOperationsTests.ControllerFixture second = await StartAsync();

        Assert.NotNull(second.Datasources.GetDatasource("Epic"));
        Assert.Equal(0, StartLine(second.State, "Steam"));
        // The database reset reads every log from its first line, also one that is found later.
        Assert.Equal(databaseReset ? 0 : OldLines, StartLine(second.State, "Epic"));
    }

    // A removal is killed inside its log step. Its stored repair can name the datasource in another letter case than
    // the one in use when the state file was lost in between.
    [Theory]
    [InlineData("alpha")]
    [InlineData("Alpha")]
    public async Task ARepairResetsTheLineOfTheNameInUseAsync(string firstName)
    {
        Guid removalId = await StopInsideARemovalAsync(firstName);

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        // The importer saved a line under the name in use before the repair runs.
        harness.State.SetLogSourcePositions("alpha", new Dictionary<string, long> { [Stem] = OldLines });
        List<long> starts = FirstStartSeedRepairTests.RecordStarts(harness);
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        Assert.Equal(0, starts[0]);
    }

    // Nothing makes the repair wait for the live monitor, so it can also finish before the names are listed.
    [Theory]
    [InlineData("alpha")]
    [InlineData("Alpha")]
    public async Task ANameListedAfterTheRepairKeepsTheResetLineAsync(string firstName)
    {
        Guid removalId = await StopInsideARemovalAsync(firstName);

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);
        Assert.Equal(0, StartLine(harness.State, "alpha"));
        harness.State.StartLogSeed(["alpha"], foundBySearch: true);

        Assert.Equal(0, StartLine(harness.State, "alpha"));
    }

    private async Task<Guid> StopInsideARemovalAsync(string name)
    {
        await using OperationRepairTests.DispatchHarness stopped = await OperationRepairTests.DispatchHarness.CreateAsync(_root);
        stopped.State.StartLogSeed([name], foundBySearch: true);
        stopped.State.SetLogSourcePositions(name, new Dictionary<string, long> { [Stem] = OldLines });
        return await stopped.BeginGameRemovalLogStepAsync(name);
    }

    private static long StartLine(StateService state, string name) =>
        state.GetLogSourcePositions(name).GetValueOrDefault(Stem);

    private void AddLogs(string name)
    {
        string folder = Path.Combine(LogRoot, name);
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, Stem), Enumerable.Repeat("old", OldLines));
    }

    /// <summary>The next tick reads a waiting datasource again, as it does once the retry time is over.</summary>
    internal static void EndTheRetryWait(LiveLogMonitorService monitor) =>
        ((IDictionary)CacheScanGateHarness.GetField(monitor, "_seedRetries")!).Clear();

    /// <summary>The live monitor's next look at a log that waits for its start position, once the retry time is over.</summary>
    internal static async Task CountAgainAsync(StalledLogMountLiveMonitorTests.MonitorRuns monitor)
    {
        EndTheRetryWait(monitor);
        // RunAsync takes no token; WaitAsync bounds the wait.
        await monitor.RunAsync().WaitAsync(Limit, CancellationToken.None);
    }

    private void AddCache(string name) => Directory.CreateDirectory(Path.Combine(CacheRoot, name, "00"));

    /// <summary>Whether the search finds the logs directly in the log folder: only beside a cache with content.</summary>
    internal static void SetRootCache(string root, bool found)
    {
        string cacheRoot = Path.Combine(root, "cache");
        Directory.CreateDirectory(cacheRoot);
        string content = Path.Combine(cacheRoot, "00");
        if (found)
        {
            Directory.CreateDirectory(content);
        }
        else if (Directory.Exists(content))
        {
            Directory.Delete(content);
        }
    }

    internal static string OnlyName(LogsControllerRustFileOperationsTests.ControllerFixture start) =>
        Assert.Single(start.Datasources.GetDatasources()).Name;

    private static void SaveImport(StateService state, string name, long line, DateTime? readUtc = null) =>
        state.RecordLogIngestPass(
            name,
            new Dictionary<string, long> { [Stem] = line },
            line,
            readUtc is null ? null : new LogIngestDiagnostics { LastRunUtc = readUtc.Value });

    /// <summary>A removal rewrote the log without this many lines the importer had read.</summary>
    internal static void RemoveReadLines(StateService state, string name, long lines)
    {
        var removed = new Dictionary<string, long> { [Stem] = lines };
        state.ReduceLogPositionsAfterPurge(name, removed, removed);
    }

    private Task AppendAsync(string name, string line) =>
        File.AppendAllLinesAsync(Path.Combine(LogRoot, name, Stem), [line], CancellationToken.None);

    private string[] NamesIn(string map)
    {
        string path = Path.Combine(_root, nameof(LancacheManager.Core.Interfaces.IPathResolver.GetStateDirectory), "state.json");
        using JsonDocument state = JsonDocument.Parse(File.ReadAllText(path));
        return state.RootElement.GetProperty("LogProcessing").GetProperty(map)
            .EnumerateObject().Select(entry => entry.Name).ToArray();
    }

    private async Task<LogsControllerRustFileOperationsTests.ControllerFixture> StartAsync(bool searchFolders = true)
    {
        LogsControllerRustFileOperationsTests.ControllerFixture fixture = LogFolderRefusedAtTheFirstStartTests.NewStart(_root, searchFolders);
        await RunStartAsync(fixture, fixture.State);
        return fixture;
    }

    internal static async Task RunStartAsync(LogsControllerRustFileOperationsTests.ControllerFixture fixture, StateService state)
    {
        state.SetSetupCompleted(true);
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture, state, NullLogger<LiveLogMonitorService>.Instance);
        // RunStartupAsync takes no token; WaitAsync bounds the wait.
        await monitor.RunStartupAsync().WaitAsync(Limit, CancellationToken.None);
    }
}
