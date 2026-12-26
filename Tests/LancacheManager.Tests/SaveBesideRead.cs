namespace LancacheManager.Tests;

/// <summary>
/// Lets another caller save a login right after a storage read it. The storage's override of
/// <c>GetIntegrationSnapshot</c> calls <see cref="AfterRead"/> with what it read.
/// </summary>
internal sealed class SaveBesideRead
{
    private Func<Task>? _next;

    /// <summary>The save <see cref="OnNextRead"/> asked for, once the login was read.</summary>
    public Task Saved { get; private set; } = Task.CompletedTask;

    public void OnNextRead(Func<Task> save) => _next = save;

    public void AfterRead(object storeLock, long readVersion, Func<long> currentVersion)
    {
        if (Interlocked.Exchange(ref _next, null) is not { } save) return;
        Saved = Task.Run(save);
        // A reader that holds the store's lock keeps the save out until it is done; for any other the login is
        // saved before the reader goes on.
        if (!Monitor.IsEntered(storeLock))
            Assert.True(SpinWait.SpinUntil(() => currentVersion() != readVersion, TimeSpan.FromSeconds(20)),
                "the login was never saved beside the read");
    }
}
