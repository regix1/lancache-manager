using LancacheManager.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Password lockout expiry follows elapsed monotonic time so wall-clock jumps neither end an
/// active lockout early nor stretch it out.
/// </summary>
public sealed class AccountLockoutClockTests
{
    [Fact]
    public void ForwardClockStepDoesNotUnlockAccount()
    {
        TestClock clock = new(DateTimeOffset.UtcNow);
        AccountLockout lockout = new(NullLogger<AccountLockout>.Instance, clock);
        Guid accountId = Guid.NewGuid();

        for (int attempt = 0; attempt < 5; attempt++)
        {
            lockout.RecordFailure(accountId);
        }

        Assert.True(lockout.IsLocked(accountId));

        clock.UtcNow = clock.UtcNow.AddHours(3);

        Assert.True(lockout.IsLocked(accountId));
    }

    [Fact]
    public void BackwardClockStepDoesNotExtendLockout()
    {
        SteppedClock clock = new(DateTimeOffset.UtcNow);
        AccountLockout lockout = new(NullLogger<AccountLockout>.Instance, clock);
        Guid accountId = Guid.NewGuid();

        for (int attempt = 0; attempt < 5; attempt++)
        {
            lockout.RecordFailure(accountId);
        }

        Assert.True(lockout.IsLocked(accountId));

        clock.UtcNow = clock.UtcNow.AddHours(-2);
        clock.AdvanceElapsed(TimeSpan.FromMinutes(16));

        Assert.False(lockout.IsLocked(accountId));
    }

    private sealed class SteppedClock(DateTimeOffset utcNow) : TimeProvider
    {
        private long _timestamp = TimeSpan.TicksPerSecond * 1000;

        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public override long GetTimestamp() => _timestamp;

        public void AdvanceElapsed(TimeSpan duration) => _timestamp += duration.Ticks;
    }
}
