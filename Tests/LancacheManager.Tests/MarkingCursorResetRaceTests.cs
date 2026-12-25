using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log reprocess or a LogEntries clear resets the prefill marking pass and clears every stored cursor, so the
/// next pass, after a restart too, reads every run again. A pass that compared the reset generation just before
/// that reset must not store its cursor after it: the stored cursor would skip the runs the reset changed.
/// </summary>
public sealed class MarkingCursorResetRaceTests
{
    [Fact]
    public async Task AResetBetweenThePassCompareAndItsCursorWriteLeavesNoCursorStoredAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        // The log process harness lives in LogProcessingOperationOwnershipTests; it starts the built log
        // process on a pipe the test answers.
        var fixtureType = typeof(LogProcessingOperationOwnershipTests).GetNestedType("ProcessorFixture", BindingFlags.NonPublic)!;
        await using var fixture = (IAsyncDisposable)Activator.CreateInstance(fixtureType, null, true, 1, null, sessions)!;
        T Read<T>(string name) => (T)fixtureType.GetProperty(name)!.GetValue(fixture)!;
        var processor = Read<RustLogProcessorService>("Processor");
        var state = Read<StateService>("State");
        var pipe = Read<LogProcessingOperationOwnershipTests.LogPipe>("Pipe");
        processor.MarkingCursorWriting = () =>
        {
            sessions.ResetMarkingPass(state);
            return Task.CompletedTask;
        };

        var pass = processor.StartProcessingAsync(Path.GetDirectoryName(Read<string>("LogFilePath"))!);
        await pipe.ConnectAsync();
        await pipe.SendAsync(new LogProcessingProgress
        {
            SchemaVersion = 1,
            RunId = Guid.NewGuid().ToString("N"),
            TerminalStatus = "completed",
            Status = OperationStatus.Completed.ToWireString(),
            PercentComplete = 100,
            StageKey = "signalr.logProcessing.complete",
            SourcePositions = new Dictionary<string, long>()
        }, exitCode: 0);
        Assert.True(await pass.WaitAsync(TimeSpan.FromSeconds(10)));
        await pipe.WaitForExitAsync();

        Assert.Null(state.GetPrefillMarkingCursorUtc("alpha"));
    }
}
