namespace LancacheManager.Tests;

/// <summary>
/// A clock a test sets by hand. Its timers are the system's, so a delay made on it still ends in
/// real time; use <see cref="CacheStatusClock"/> when a test must fire timers itself.
/// </summary>
internal sealed class MutableClock(DateTimeOffset utcNow) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => UtcNow;
}
