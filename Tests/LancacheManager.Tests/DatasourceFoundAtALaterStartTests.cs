using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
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

    [Fact]
    public async Task LogsThatChangeOnlyTheLetterCaseOfTheirNameGoOnFromTheSavedLineAsync()
    {
        AddLogs("");
        Directory.CreateDirectory(CacheRoot);
        string cacheContent = Path.Combine(CacheRoot, "00");
        long savedLine = OldLines;
        foreach (string name in new[] { "default", "Default", "default" })
        {
            if (name == "Default")
            {
                Directory.CreateDirectory(cacheContent);
            }
            else if (Directory.Exists(cacheContent))
            {
                Directory.Delete(cacheContent);
            }

            using LogsControllerRustFileOperationsTests.ControllerFixture start = await StartAsync();
            Assert.Equal(name, Assert.Single(start.Datasources.GetDatasources()).Name);
            Assert.Equal(savedLine, StartLine(start.State, name));
            Assert.Equal(savedLine, start.State.GetLogTotalLines(name));

            // An import saves its end like this.
            await AppendAsync("", "new line");
            savedLine++;
            start.State.RecordLogIngestPass(
                name, new Dictionary<string, long> { [Stem] = savedLine }, savedLine, diagnostics: null);
            foreach (string map in new[] { "DatasourcePositions", "DatasourceSourcePositions", "DatasourceTotalLines" })
            {
                Assert.Equal([name], NamesIn(map));
            }
        }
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
        using (LogsControllerRustFileOperationsTests.ControllerFixture first = NewStart())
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

    // A removal is killed inside its log step; the next start names the same datasource in another letter case.
    [Theory]
    [InlineData("alpha")]
    [InlineData("Alpha")]
    public async Task ARepairResetsTheLineOfTheNameInUseAsync(string firstName)
    {
        Guid removalId = await StopInsideARemovalAsync(firstName);

        await using OperationRepairTests.DispatchHarness harness =
            await OperationRepairTests.DispatchHarness.CreateAsync(_root, start: false);
        // The live monitor's start lists the names this start found.
        harness.State.StartLogSeed(["alpha"], foundBySearch: true);
        Assert.Equal(OldLines, StartLine(harness.State, "alpha"));
        long? startAtTheRedo = null;
        harness.Importer.OnRead = _ =>
        {
            startAtTheRedo ??= StartLine(harness.State, "alpha");
            return Task.FromResult(true);
        };
        await harness.Owner.StartAsync(CancellationToken.None);
        await harness.WaitForCompletedAsync(removalId);

        Assert.Equal(0, startAtTheRedo);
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
        OperationRepair removal = stopped.NewRemoval(OperationType.GameRemoval);
        removal.Target!.SteamDepotIds = [1];
        foreach (OperationRepairSource source in removal.Sources)
        {
            source.Datasource = name;
        }
        await stopped.Owner.PrepareRepairAsync(removal, CancellationToken.None);
        await stopped.Owner.StartWorkAsync(removal.Id, name, CancellationToken.None);
        await stopped.Owner.MarkLogRewriteStartedAsync(removal.Id, name);
        return removal.Id;
    }

    private static long StartLine(StateService state, string name) =>
        state.GetLogSourcePositions(name).GetValueOrDefault(Stem);

    private void AddLogs(string name)
    {
        string folder = Path.Combine(LogRoot, name);
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, Stem), Enumerable.Repeat("old", OldLines));
    }

    private void AddCache(string name) => Directory.CreateDirectory(Path.Combine(CacheRoot, name, "00"));

    private Task AppendAsync(string name, string line) =>
        File.AppendAllLinesAsync(Path.Combine(LogRoot, name, Stem), [line], CancellationToken.None);

    private string[] NamesIn(string map)
    {
        string path = Path.Combine(_root, nameof(LancacheManager.Core.Interfaces.IPathResolver.GetStateDirectory), "state.json");
        using JsonDocument state = JsonDocument.Parse(File.ReadAllText(path));
        return state.RootElement.GetProperty("LogProcessing").GetProperty(map)
            .EnumerateObject().Select(entry => entry.Name).ToArray();
    }

    private LogsControllerRustFileOperationsTests.ControllerFixture NewStart()
    {
        var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(discoveryRoot: _root);
        fixture.RustHelper.CountHandler = (logs, _) => Task.FromResult(LogRemovalBeforeTheStartPositionTests.CountLines(logs));
        return fixture;
    }

    private async Task<LogsControllerRustFileOperationsTests.ControllerFixture> StartAsync()
    {
        LogsControllerRustFileOperationsTests.ControllerFixture fixture = NewStart();
        await RunStartAsync(fixture, fixture.State);
        return fixture;
    }

    private static async Task RunStartAsync(LogsControllerRustFileOperationsTests.ControllerFixture fixture, StateService state)
    {
        state.SetSetupCompleted(true);
        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture, state, NullLogger<LiveLogMonitorService>.Instance);
        // RunStartupAsync takes no token; WaitAsync bounds the wait.
        await monitor.RunStartupAsync().WaitAsync(Limit, CancellationToken.None);
    }
}
