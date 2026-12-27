using LancacheManager.Infrastructure.Platform;

namespace LancacheManager.Tests;

public sealed class LinuxPathResolverOvermountTests
{
    [Theory]
    [InlineData("/mnt/cache", "rw,relatime", "ro,relatime")]
    [InlineData("/mnt/cache/steam", "rw,relatime", "ro,relatime")]
    [InlineData("/mnt/cache", "ro,relatime", "rw,relatime")]
    public void OvermountedPathReturnsTheTopMountEntry(string folder, string hiddenOptions, string topOptions)
    {
        if (!OperatingSystem.IsLinux()) return;

        string[] mounts =
        [
            "overlay / overlay rw,relatime 0 0",
            $"/dev/sdb1 /mnt/cache ext4 {hiddenOptions} 0 0",
            $"/dev/sdc1 /mnt/cache ext4 {topOptions} 0 0"
        ];

        Assert.Equal(("/mnt/cache", topOptions), LinuxPathResolver.FindMount(folder, mounts));
    }

    [Fact]
    public void DeeperMountStillBeatsAnOvermountedParent()
    {
        if (!OperatingSystem.IsLinux()) return;

        string[] mounts =
        [
            "overlay / overlay rw,relatime 0 0",
            "/dev/sdb1 /mnt/cache ext4 rw,relatime 0 0",
            "/dev/sdc1 /mnt/cache/sub ext4 rw,relatime 0 0",
            "/dev/sdd1 /mnt/cache ext4 ro,relatime 0 0"
        ];

        Assert.Equal(("/mnt/cache/sub", "rw,relatime"), LinuxPathResolver.FindMount("/mnt/cache/sub/steam", mounts));
    }
}
