namespace LancacheManager.Tests;

/// <summary>Stops the first save inside its store until another save has had its turn.</summary>
internal sealed class HeldStateWrite : IDisposable
{
    private readonly ManualResetEventSlim _entered = new();
    private readonly ManualResetEventSlim _release = new();
    private int _hold = 1;

    /// <summary>The stand-in calls this at the store. Only the first call waits.</summary>
    public void Hold()
    {
        if (Interlocked.Exchange(ref _hold, 0) == 1)
        {
            _entered.Set();
            _release.Wait(TimeSpan.FromSeconds(10));
        }
    }

    public void WaitUntilHeld() => Assert.True(_entered.Wait(TimeSpan.FromSeconds(10)));

    /// <summary>Gives <paramref name="other"/> half a second to end, then lets the held save go on.</summary>
    public async Task ReleaseAfterAsync(Task other)
    {
        await Task.WhenAny(other, Task.Delay(TimeSpan.FromMilliseconds(500)));
        _release.Set();
    }

    public void Dispose()
    {
        _entered.Dispose();
        _release.Dispose();
    }
}
