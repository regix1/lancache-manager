using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// "Start from the beginning" on a log folder that answers with an error either moves the start line or says that it
/// did not. A refused reset leaves every datasource as it was, and works once the folder answers again.
/// </summary>
public sealed class LogPositionResetWithARefusedFolderTests
{
    private const long SavedLine = 12;
    private const string Stem = "steam-access.log";

    [LinuxFact]
    public async Task AResetAnsweredAsDoneMovedEveryStartLineAsync()
    {
        var wrong = new List<string>();
        foreach (string refusedName in new[] { "alpha", "beta" })
        {
            foreach (bool everyDatasource in new[] { true, false })
            {
                foreach (bool logsInHttpFolder in new[] { false, true })
                {
                    string steps = $"{(everyDatasource ? "every datasource" : refusedName)} reset while the "
                        + $"{(logsInHttpFolder ? "http folder in the log folder" : "log folder")} of {refusedName} answers with an error";
                    foreach (string problem in await ProblemsAsync(refusedName, everyDatasource, logsInHttpFolder))
                    {
                        wrong.Add($"{steps}: {problem}");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    private static async Task<List<string>> ProblemsAsync(string refusedName, bool everyDatasource, bool logsInHttpFolder)
    {
        var problems = new List<string>();
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        foreach (ResolvedDatasource datasource in fixture.Datasources.GetDatasources())
        {
            string logs = logsInHttpFolder ? Path.Combine(datasource.ConfiguredLogPath, "http") : datasource.ConfiguredLogPath;
            Directory.CreateDirectory(logs);
            await File.WriteAllLinesAsync(
                Path.Combine(logs, Stem), Enumerable.Repeat("line", (int)SavedLine), CancellationToken.None);
            datasource.RefreshLogSources();
            Assert.Equal([Stem], datasource.LogSourceStems);
            fixture.State.SetLogSourcePositions(datasource.Name, new Dictionary<string, long> { [Stem] = SavedLine });
        }

        string[] asked = everyDatasource ? ["alpha", "beta"] : [refusedName];
        string refused = fixture.Datasources.GetDatasource(refusedName)!.LogPath;
        string aside = refused + ".aside";
        Directory.Move(refused, aside);
        // A link to itself answers every access with an error, root included.
        Directory.CreateSymbolicLink(refused, refused);
        Assert.Throws<IOException>(() => Directory.GetFiles(refused));

        IActionResult? answer = null;
        Exception? refusal = await Record.ExceptionAsync(async () => answer = await ResetAsync());
        if (answer is OkObjectResult { Value: LogPositionResponse done })
        {
            problems.AddRange(asked
                .Where(name => SavedPosition(name) != 0)
                .Select(name => $"answered '{done.Message}', but the next import of {name} still starts at line {SavedPosition(name)}"));
        }
        else
        {
            Assert.True(refusal is not null || answer is ObjectResult { StatusCode: >= 400 }, $"the reset ended with {answer}");
            problems.AddRange(new[] { "alpha", "beta" }
                .Where(name => SavedPosition(name) != SavedLine)
                .Select(name => $"refused, but {name} moved to line {SavedPosition(name)}"));
        }

        File.Delete(refused);
        Directory.Move(aside, refused);
        Assert.IsType<OkObjectResult>(await ResetAsync());
        problems.AddRange(asked
            .Where(name => SavedPosition(name) != 0)
            .Select(name => $"with the folder back, a second reset left {name} at line {SavedPosition(name)}"));
        return problems;

        Task<IActionResult> ResetAsync()
        {
            var toTheBeginning = new UpdateLogPositionRequest { Position = 0 };
            return everyDatasource
                ? fixture.Controller.ResetLogPositionAsync(toTheBeginning)
                : fixture.Controller.ResetDatasourceLogPositionAsync(refusedName, toTheBeginning);
        }

        long SavedPosition(string name) => fixture.State.GetLogSourcePositions(name).GetValueOrDefault(Stem);
    }
}
