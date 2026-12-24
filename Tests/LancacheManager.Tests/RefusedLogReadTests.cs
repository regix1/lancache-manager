using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// A log file or log folder the app is not allowed to read is not an empty one: its line count is unknown, and an
/// install's first start keeps waiting for its start position until the folder can be read.
/// </summary>
public sealed class RefusedLogReadTests
{
    [Fact]
    public async Task AFirstCountThatCouldNotReadALogAnswersUnknownAndSavesNoTotalAsync()
    {
        (string Name, LogLineCountResult Count)[] counts =
        [
            ("the only log is refused", new LogLineCountResult(0, 1, new Dictionary<string, long>())
            {
                UnreadableSources = ["access.log"]
            }),
            ("one of two logs is refused", new LogLineCountResult(5, 2, new Dictionary<string, long> { ["steam-access.log"] = 5 })
            {
                UnreadableSources = ["blizzard-access.log"]
            })
        ];

        var wrong = new List<string>();
        foreach ((string name, LogLineCountResult count) in counts)
        {
            using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
            fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(count);

            IActionResult reply = await fixture.Controller.GetLogPositionsAsync(CancellationToken.None);

            DatasourceLogPositionResponse row = Assert.Single(
                Assert.IsType<List<DatasourceLogPositionResponse>>(Assert.IsType<OkObjectResult>(reply).Value));
            long savedTotal = fixture.State.GetLogTotalLines("alpha");
            if (!row.TotalLinesUnknown || savedTotal != 0)
            {
                wrong.Add($"{name}: answered {row.TotalLines} lines with TotalLinesUnknown = {row.TotalLinesUnknown}"
                    + $" and saved a total of {savedTotal}");
            }
        }

        Assert.True(wrong.Count == 0,
            "a log the app may not read was counted as empty:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public async Task AFirstStartOnARefusedLogFolderImportsNoOldLineOnceItCanBeReadAsync()
    {
        // The refused folder is a Linux kernel path.
        if (!OperatingSystem.IsLinux()) return;

        // Following a map_files link needs a capability containers do not give, so the kernel refuses the folder to
        // root too, where a closed folder mode would not.
        string mappedRange = File.ReadLines("/proc/self/maps")
            .First(line => line.EndsWith("libcoreclr.so", StringComparison.Ordinal))
            .Split(' ')[0];

        var wrong = new List<string>();
        foreach ((string name, string child, string logName) in new[]
                 {
                     ("the log folder", string.Empty, "access.log"),
                     ("its http folder", "http", "steam-access.log")
                 })
        {
            using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
            fixture.State.SetSetupCompleted(true);
            fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
                new LogLineCountResult(6, 1, new Dictionary<string, long> { [logName] = 6 }));

            string refused = Path.Combine(fixture.AlphaLogPath, child);
            if (Directory.Exists(refused))
            {
                Directory.Delete(refused, recursive: true);
            }
            File.CreateSymbolicLink(refused, $"/proc/self/map_files/{mappedRange}");
            try
            {
                Assert.False(Directory.Exists(refused));
                Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(refused));

                await new StalledLogMountLiveMonitorTests.MonitorRuns(fixture).RunStartupAsync();
            }
            finally
            {
                File.Delete(refused);
            }

            // The rights are corrected and the app starts again.
            Directory.CreateDirectory(refused);
            await File.WriteAllTextAsync(
                Path.Combine(refused, logName),
                string.Concat(Enumerable.Repeat("x\n", 6)),
                CancellationToken.None);
            await new StalledLogMountLiveMonitorTests.MonitorRuns(fixture).RunStartupAsync();

            long position = fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault(logName);
            if (position != 6)
            {
                wrong.Add($"{name} was refused: the import starts after line {position} of the 6 old lines");
            }
        }

        Assert.True(wrong.Count == 0,
            "a log folder the app could not enter on its first start was taken for no log folder:\n"
            + string.Join("\n", wrong));
    }
}
