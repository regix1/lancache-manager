using System.Diagnostics;
using System.Text.Json;

namespace LancacheManager.Tests;

public sealed partial class LogProcessingOperationOwnershipTests
{
    /// <summary>
    /// The processor unpacks compressed logs to find the place an import goes on from. That can take longer than the
    /// time a live pass may go without a new line, and a pass stopped then starts the same search again, so the
    /// Dashboard stands still for good. A pass that stops working is still stopped.
    /// </summary>
    [Theory]
    [InlineData(0L)]
    [InlineData(5000L)]
    public async Task ALivePassGoesOnWhileItUnpacksLogsAndIsStoppedOnceItHangsAsync(long linesReadBefore)
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        await using var fixture = new ProcessorFixture(transport: true, clock: clock);
        int before = clock.ActiveTimerCount;

        Task<bool> run = fixture.Track(fixture.Processor.StartProcessingAsync(fixture.LogFolder, liveIngest: true));
        JsonElement connection = await fixture.Pipe!.ConnectAsync();
        using Process child = Process.GetProcessById(connection.GetProperty("processId").GetInt32());

        for (int window = 1; window <= 3; window++)
        {
            await UnpackAsync(fixture.Pipe, child, linesReadBefore);
            await clock.WaitForActiveTimersAsync(before + 1);
            clock.Advance(TimeSpan.FromMinutes(2));
            await clock.WaitForActiveTimersAsync(before + 1);
            // A pass that was asked to stop ends when these seconds are over.
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.True(
                clock.ActiveTimerCount == before + 1,
                $"the live pass was stopped in window {window} while the processor was unpacking logs");
        }

        clock.Advance(TimeSpan.FromMinutes(2));
        await clock.WaitForActiveTimersAsync(before + 1);
        clock.Advance(TimeSpan.FromSeconds(5));

        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        await fixture.Pipe.WaitForExitAsync();
        Assert.False(fixture.Processor.IsProcessing);
    }

    /// <summary>The processor uses two seconds of processor time and reports no new line.</summary>
    private static async Task UnpackAsync(LogPipe pipe, Process child, long linesRead)
    {
        child.Refresh();
        // Linux shows this process the child's time cut to hundredths of a second, so the full two seconds may
        // never be seen here.
        TimeSpan worked = child.TotalProcessorTime + TimeSpan.FromSeconds(1.9);
        await pipe.SendAsync(ProcessingCheckpoint(linesRead), cpuSeconds: 2);
        await OperationRepairTests.WaitForAsync(() =>
        {
            child.Refresh();
            return child.TotalProcessorTime >= worked;
        });
    }
}
