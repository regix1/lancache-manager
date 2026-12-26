using System.Text.Json;
using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

/// <summary>
/// A new install that finds its log folders by itself skips the lines from before its first start. A log folder that
/// answered with an error at that start is found at a later one, and its old lines are skipped then too.
/// </summary>
public sealed class LogFolderRefusedAtTheFirstStartTests : IDisposable
{
    private const int OldLines = 4;
    private const string Stem = "steam-access.log";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-refused-first-start-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [LinuxFact]
    public async Task ALogFolderFoundAfterTheFirstStartImportsNoOldLineAsync()
    {
        var wrong = new List<string>();
        foreach ((string layout, string[] sources, string refused) in new[]
                 {
                     ("the logs directly in the log folder", new[] { "" }, "http"),
                     ("the logs in one named folder", ["steam"], Path.Combine("steam", "http")),
                     ("one of two named folders", ["steam", "epic"], Path.Combine("steam", "http")),
                     ("the whole log folder", [""], "")
                 })
        {
            foreach (bool answersBeforeTheRestart in new[] { false, true })
            {
                string steps = $"{layout} refused at the first start, readable "
                    + (answersBeforeTheRestart ? "before the restart" : "only at the restart");
                foreach (string problem in await ProblemsAsync(steps, sources, refused, answersBeforeTheRestart))
                {
                    wrong.Add($"{steps}: {problem}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    private async Task<List<string>> ProblemsAsync(
        string steps, string[] sources, string refusedFolder, bool answersBeforeTheRestart)
    {
        string root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        string logRoot = Path.Combine(root, "logs");
        foreach (string source in sources)
        {
            Directory.CreateDirectory(Path.Combine(root, "cache", source, "00"));
            Directory.CreateDirectory(Path.Combine(logRoot, source, "http"));
            await File.WriteAllLinesAsync(LogOf(source), Enumerable.Repeat("old", OldLines), CancellationToken.None);
        }

        string refused = Path.TrimEndingDirectorySeparator(Path.Combine(logRoot, refusedFolder));
        string aside = Path.Combine(root, "aside");
        Directory.Move(refused, aside);
        // A link to itself answers every access with an error, root included.
        Directory.CreateSymbolicLink(refused, refused);
        Assert.Throws<IOException>(() => Directory.GetFiles(refused));

        using (var firstStart = NewStart(root))
        {
            firstStart.State.SetSetupCompleted(true);
            var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(firstStart);
            await monitor.RunStartupAsync().WaitAsync(Limit);
            await monitor.RunAsync().WaitAsync(Limit);
            if (answersBeforeTheRestart)
            {
                Answer();
                await monitor.RunAsync().WaitAsync(Limit);
            }
        }

        if (!answersBeforeTheRestart)
        {
            Answer();
        }

        using LogsControllerRustFileOperationsTests.ControllerFixture restart = NewStart(root);
        var restarted = new StalledLogMountLiveMonitorTests.MonitorRuns(restart);
        await restarted.RunStartupAsync().WaitAsync(Limit);
        await File.AppendAllLinesAsync(LogOf(sources[0]), ["new" + new string('x', 12_000)], CancellationToken.None);
        string refusedName = NameOf(sources[0]);
        // Each start imports every datasource once, and the imports of this fixture never end. With the others
        // off, the import of the refused folder is the one that begins.
        foreach (string source in sources.Skip(1))
        {
            restart.Datasources.GetDatasource(NameOf(source))!.Enabled = false;
        }
        // An import writes this file before its child starts.
        string importStart = Path.Combine(restart.OperationsPath, $"rust_positions_{refusedName}.json");
        for (int tick = 0; tick < 3 && !File.Exists(importStart); tick++)
        {
            await restarted.RunAsync().WaitAsync(Limit);
        }

        Assert.True(File.Exists(importStart), $"{steps}: no import of {refusedName} began, so this case proves nothing");
        using JsonDocument import = JsonDocument.Parse(await File.ReadAllTextAsync(importStart, CancellationToken.None));
        var problems = new List<string>();
        AddProblem(refusedName, import.RootElement.GetProperty("sources").TryGetProperty(Stem, out JsonElement line)
            ? line.GetInt64()
            : 0);
        foreach (string source in sources.Skip(1))
        {
            AddProblem(NameOf(source), restart.State.GetLogSourcePositions(NameOf(source)).GetValueOrDefault(Stem));
        }

        return problems;

        string LogOf(string source) => Path.Combine(logRoot, source, "http", Stem);

        string NameOf(string source) => restart.Datasources.GetDatasources()
            .Single(found => found.ConfiguredLogPath == Path.TrimEndingDirectorySeparator(Path.Combine(logRoot, source)))
            .Name;

        void AddProblem(string name, long startLine)
        {
            if (startLine < OldLines)
            {
                problems.Add($"the import of {name} starts at line {startLine} and reads "
                    + $"{OldLines - startLine} of the {OldLines} lines from before the first start");
            }
        }

        void Answer()
        {
            File.Delete(refused);
            Directory.Move(aside, refused);
        }
    }

    /// <summary>One app start over this folder, whose line counts are those of the logs on the disk.</summary>
    internal static LogsControllerRustFileOperationsTests.ControllerFixture NewStart(string root, bool searchFolders = true)
    {
        var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(
            discoveryRoot: root, searchFolders: searchFolders);
        fixture.RustHelper.CountHandler = (logs, _) => Task.FromResult(LogRemovalBeforeTheStartPositionTests.CountLines(logs));
        return fixture;
    }
}
