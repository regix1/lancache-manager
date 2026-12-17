using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Tests;

/// <summary>
/// A <c>which rsync</c> that answers "not found" once (rsync not installed yet, or the check killed by
/// the kernel) must not hide the rsync delete option for the rest of the process.
/// </summary>
public sealed class RsyncAvailabilityRecheckTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(137)]
    public async Task NotFoundAnswer_IsAskedAgainOnTheNextCallAsync(int firstExitCode)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var owner = new CacheClearingRsyncAvailabilityTests();
        int attempt = 0;
        (CacheClearingService service, _) = owner.CreateService((_, _) => Task.FromResult(
            new ProcessExecutionResult { ExitCode = Interlocked.Increment(ref attempt) == 1 ? firstExitCode : 0 }));

        bool first = await service.IsRsyncAvailableAsync();
        bool second = await service.IsRsyncAvailableAsync();

        Assert.False(first);
        Assert.True(
            second,
            $"After one `which rsync` exited {firstExitCode}, the next ask still answers that rsync is missing although `which rsync` now exits 0, so the rsync delete option stays hidden until a restart");
    }
}
