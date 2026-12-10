using LancacheManager.Infrastructure.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A cache disk with no free space is not a permissions problem. The write check must not report it as an
/// ownership or mode denial (which the cache routes and the monitor word as a PUID/PGID fix), and it must not
/// leave its probe file behind on every poll.
/// </summary>
public sealed class CacheDiskFullWriteCheckTests
{
    private const string ProbePrefix = ".lancache_permcheck_";

    [SmallShmFact]
    public void WriteCheck_OnAFullDisk_ReportsNoPermissionDenialAndLeavesNoProbeFile()
    {
        // A full disk without chmod or an open handle: fill the small /dev/shm tmpfs of the test container.
        var root = Path.Combine("/dev/shm", "lm-disk-full-" + Guid.NewGuid().ToString("N"));
        var cacheDirectory = Path.Combine(root, "cache");
        Directory.CreateDirectory(cacheDirectory);
        try
        {
            using (var filler = new FileStream(Path.Combine(root, "filler"), FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1))
            {
                var block = new byte[4096];
                try
                {
                    while (true)
                    {
                        filler.Write(block, 0, block.Length);
                    }
                }
                catch (IOException)
                {
                    // The filesystem is full.
                }
            }
            var fullProof = Path.Combine(root, "full-proof");
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(fullProof, "x"));
            File.Delete(fullProof);

            var resolver = new LinuxPathResolver(NullLogger<LinuxPathResolver>.Instance);
            var access = resolver.GetDirectoryWriteAccess(cacheDirectory);
            var leftProbes = Directory.GetFiles(cacheDirectory, ProbePrefix + "*");

            var failures = new List<string>();
            if (access == DirectoryWriteAccess.OwnershipOrModeDenied)
            {
                failures.Add("a full disk was reported as an ownership or mode denial (a PUID/PGID fix)");
            }
            if (leftProbes.Length > 0)
            {
                failures.Add($"{leftProbes.Length} probe file(s) were left in the cache folder");
            }
            Assert.True(failures.Count == 0, "write check on a full cache disk: " + string.Join("; ", failures));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

/// <summary>
/// Runs only where /dev/shm is a small tmpfs (a container's default 64 MiB), so filling it to prove a
/// full-disk case takes a moment and never takes a large share of a host's memory.
/// </summary>
internal sealed class SmallShmFactAttribute : FactAttribute
{
    private const long LargestFilledBytes = 256L * 1024 * 1024;

    public SmallShmFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm")
            || new DriveInfo("/dev/shm").TotalSize > LargestFilledBytes)
        {
            Skip = "Needs a /dev/shm tmpfs of at most 256 MiB to fill; the test container has one.";
        }
    }
}
