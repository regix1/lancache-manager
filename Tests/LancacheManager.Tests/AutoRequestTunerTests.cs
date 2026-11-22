using LancacheManager.Core.Services;

namespace LancacheManager.Tests;

/// <summary>
/// The Auto request total moves with the download speed the runs report: up while each added request still adds
/// speed, down once it stops, and never because a run started, ended, finished an app or sent an old reading.
/// Every window is 10 s on a scripted time and the bytes are scripted from the total before the window.
/// </summary>
public sealed class AutoRequestTunerTests
{
    private static readonly Guid RunA = Guid.Parse("6f1c2a52-8a0e-4d61-9a3b-1d1e5f0c7a01");
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private static AutoRunReading[] One(long bytes, int appsDone = 0, bool ending = false)
        => [new AutoRunReading(RunA, bytes, appsDone, ending, true)];

    [Fact]
    public void TheTotalClimbsToThePeakAndBacksOffPastIt()
    {
        var tuner = new AutoRequestTuner();
        var now = Start;
        long bytes = 0;
        tuner.Sample(now, One(bytes), lowest: 4, highest: 128);
        var totals = new List<int>();
        for (var window = 0; window < 12; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += Math.Min(tuner.Total, 40) * 10_000_000L;
            tuner.Sample(now, One(bytes), 4, 128);
            totals.Add(tuner.Total);
        }

        Assert.Equal(new[] { 34, 38, 42, 42, 38, 34, 34, 38, 42, 42, 38, 34 }, totals);
        Assert.True(totals.Max() <= 42);
    }

    [Fact]
    public void TheTotalStepsDownWhenTheLinkGetsSlower()
    {
        var tuner = new AutoRequestTuner();
        var now = Start;
        long bytes = 0;
        tuner.Sample(now, One(bytes), 4, 128);
        for (var window = 0; window < 12; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += Math.Min(tuner.Total, 40) * 10_000_000L;
            tuner.Sample(now, One(bytes), 4, 128);
        }
        Assert.Equal(34, tuner.Total);

        var totals = new List<int>();
        for (var window = 0; window < 12; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += Math.Min(tuner.Total, 20) * 10_000_000L;
            tuner.Sample(now, One(bytes), 4, 128);
            totals.Add(tuner.Total);
        }

        Assert.Equal(new[] { 34, 38, 38, 34, 30, 26, 22, 18, 18, 22, 26, 26 }, totals);
    }

    [Fact]
    public void AWindowWithNoBytesIsNotJudged()
    {
        var tuner = new AutoRequestTuner();
        tuner.Sample(Start, One(1_000), 4, 128);

        Assert.False(tuner.Sample(Start.AddSeconds(10), One(1_000), 4, 128));
        Assert.Equal(AutoRequestTuner.StartingTotal, tuner.Total);

        Assert.True(tuner.Sample(Start.AddSeconds(20), One(1_000 + 300_000_000), 4, 128));
        Assert.Equal(34, tuner.Total);
    }

    [Fact]
    public void OneSlowWindowDoesNotTurnTheTotalAround()
    {
        var tuner = new AutoRequestTuner();
        var now = Start;
        long bytes = 0;
        tuner.Sample(now, One(bytes), 4, 128);
        var totals = new List<int>();
        for (var window = 0; window < 3; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += Math.Min(tuner.Total, 80) * 10_000_000L;
            tuner.Sample(now, One(bytes), 4, 128);
            totals.Add(tuner.Total);
        }
        Assert.Equal(new[] { 34, 38, 42 }, totals);

        now += TimeSpan.FromSeconds(10);
        bytes += Math.Min(tuner.Total, 80) * 10_000_000L / 2;
        Assert.False(tuner.Sample(now, One(bytes), 4, 128));
        Assert.Equal(42, tuner.Total);

        totals.Clear();
        for (var window = 0; window < 2; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += Math.Min(tuner.Total, 80) * 10_000_000L;
            tuner.Sample(now, One(bytes), 4, 128);
            totals.Add(tuner.Total);
        }
        Assert.Equal(new[] { 46, 50 }, totals);
    }

    [Fact]
    public void ASlowWindowEveryThirdWindowKeepsTheTotalUp()
    {
        var tuner = new AutoRequestTuner();
        var now = Start;
        long bytes = 0;
        tuner.Sample(now, One(bytes), 4, 128);
        var totals = new List<int>();
        for (var window = 0; window < 120; window++)
        {
            now += TimeSpan.FromSeconds(10);
            var full = Math.Min(tuner.Total, 80) * 10_000_000L;
            bytes += window % 3 == 2 ? full / 2 : full;
            tuner.Sample(now, One(bytes), 4, 128);
            totals.Add(tuner.Total);
        }

        Assert.All(totals.Skip(9), total => Assert.True(total >= 30, $"the total fell to {total}"));
    }

    [Fact]
    public void AWindowWhereARunFinishesAnAppOrIsEndingIsNotJudged()
    {
        var tuner = new AutoRequestTuner();
        tuner.Sample(Start, One(0), 4, 128);
        tuner.Sample(Start.AddSeconds(10), One(300_000_000), 4, 128);
        Assert.Equal(34, tuner.Total);

        Assert.False(tuner.Sample(Start.AddSeconds(20), One(640_000_000, appsDone: 1), 4, 128));
        Assert.Equal(34, tuner.Total);
        Assert.False(tuner.Sample(Start.AddSeconds(30), One(980_000_000, appsDone: 1, ending: true), 4, 128));
        Assert.Equal(34, tuner.Total);

        Assert.True(tuner.Sample(Start.AddSeconds(40), One(1_320_000_000, appsDone: 1), 4, 128));
        Assert.Equal(38, tuner.Total);
    }

    [Fact]
    public void AnOlderReadingIsIgnored()
    {
        var tuner = new AutoRequestTuner();
        tuner.Sample(Start, One(0), 4, 128);
        tuner.Sample(Start.AddSeconds(10), One(300_000_000), 4, 128);
        Assert.Equal(34, tuner.Total);

        Assert.False(tuner.Sample(Start.AddSeconds(11), One(300_000_000 - 1_000), 4, 128));
        Assert.Equal(34, tuner.Total);

        Assert.True(tuner.Sample(Start.AddSeconds(20), One(640_000_000), 4, 128));
        Assert.Equal(38, tuner.Total);
    }

    [Fact]
    public void ARunSetChangeUndoesAnUnjudgedStepAndKeepsTheDirection()
    {
        var runB = Guid.Parse("6f1c2a52-8a0e-4d61-9a3b-1d1e5f0c7a02");
        var tuner = new AutoRequestTuner();
        tuner.Sample(Start, One(0), 4, 128);
        tuner.Sample(Start.AddSeconds(10), One(300_000_000), 4, 128);
        Assert.Equal(34, tuner.Total);

        Assert.True(tuner.Sample(Start.AddSeconds(11),
            [new AutoRunReading(RunA, 300_000_000, 0, false, true), new AutoRunReading(runB, 0, 0, false, true)], 8, 256));
        Assert.Equal(AutoRequestTuner.StartingTotal, tuner.Total);

        // An end and a start between two readings leave the count the same, and still change the set.
        var replaced = new AutoRequestTuner();
        replaced.Sample(Start, One(0), 4, 128);
        replaced.Sample(Start.AddSeconds(10), One(300_000_000), 4, 128);
        Assert.Equal(34, replaced.Total);
        Assert.True(replaced.Sample(Start.AddSeconds(11), [new AutoRunReading(runB, 0, 0, false, true)], 4, 128));
        Assert.Equal(AutoRequestTuner.StartingTotal, replaced.Total);

        // Five windows of min(Total, 40) turn the total down at 42; a change sets it back to 42, and the next
        // window keeps falling.
        var falling = new AutoRequestTuner();
        var now = Start;
        long bytes = 0;
        falling.Sample(now, One(bytes), 4, 128);
        for (var window = 0; window < 5; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += Math.Min(falling.Total, 40) * 10_000_000L;
            falling.Sample(now, One(bytes), 4, 128);
        }
        Assert.Equal(38, falling.Total);
        Assert.True(falling.Sample(now.AddSeconds(1), [new AutoRunReading(runB, 0, 0, false, true)], 4, 128));
        Assert.Equal(42, falling.Total);
        Assert.True(falling.Sample(now.AddSeconds(11),
            [new AutoRunReading(runB, Math.Min(falling.Total, 40) * 10_000_000L, 0, false, true)], 4, 128));
        Assert.Equal(38, falling.Total);
    }

    [Fact]
    public void StartsAndEndsEvery15SecondsDoNotRaiseTheTotal()
    {
        var tuner = new AutoRequestTuner();
        tuner.Sample(Start, One(0), 4, 128);
        long bytesA = 0, bytesB = 0;
        Guid? runB = null;
        var highest = tuner.Total;
        for (var second = 1; second <= 600; second++)
        {
            var speed = Math.Min(tuner.Total, 20) * 1_000_000L;
            if (second / 15 % 2 == 1)
            {
                // Each 15 s with two runs is a new second run, and both runs move.
                if (runB is null)
                {
                    runB = Guid.NewGuid();
                    bytesB = 0;
                }
                bytesA += speed / 2;
                bytesB += speed / 2;
                tuner.Sample(Start.AddSeconds(second),
                    [new AutoRunReading(RunA, bytesA, 0, false, true), new AutoRunReading(runB.Value, bytesB, 0, false, true)], 8, 256);
            }
            else
            {
                runB = null;
                bytesA += speed;
                tuner.Sample(Start.AddSeconds(second), One(bytesA), 4, 128);
            }
            highest = Math.Max(highest, tuner.Total);
        }

        Assert.True(highest <= 34, $"the total reached {highest}");
    }

    [Fact]
    public void TheTotalStaysInsideItsBounds()
    {
        var capped = new AutoRequestTuner();
        var now = Start;
        long bytes = 0;
        capped.Sample(now, One(bytes), 4, 32);
        var high = new List<int>();
        for (var window = 0; window < 10; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += Math.Min(capped.Total, 40) * 10_000_000L;
            capped.Sample(now, One(bytes), 4, 32);
            high.Add(capped.Total);
        }
        Assert.Equal(new[] { 32, 32, 32, 28, 28, 32, 32, 32, 28, 28 }, high);
        Assert.True(high.Max() <= 32);

        var floored = new AutoRequestTuner();
        now = Start;
        bytes = 0;
        floored.Sample(now, One(bytes), 28, 128);
        var low = new List<int>();
        for (var window = 0; window < 10; window++)
        {
            now += TimeSpan.FromSeconds(10);
            bytes += (60 - floored.Total) * 10_000_000L;
            floored.Sample(now, One(bytes), 28, 128);
            low.Add(floored.Total);
        }
        Assert.Equal(new[] { 34, 34, 30, 28, 28, 28, 32, 32, 28, 28 }, low);
        Assert.True(low.Min() >= 28);
    }
}
