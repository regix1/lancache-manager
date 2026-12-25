namespace LancacheManager.Tests;

/// <summary>
/// A path Linux refuses to look behind. Following a map_files link needs a capability containers do not give, so
/// the kernel refuses it to root too, where a closed folder mode would not.
/// </summary>
internal static class RefusedFileLink
{
    public static void Create(string path)
    {
        string mappedRange = File.ReadLines("/proc/self/maps")
            .First(line => line.EndsWith("libcoreclr.so", StringComparison.Ordinal))
            .Split(' ')[0];
        File.CreateSymbolicLink(path, $"/proc/self/map_files/{mappedRange}");
    }
}
