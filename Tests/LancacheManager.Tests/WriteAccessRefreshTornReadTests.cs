using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;

namespace LancacheManager.Tests;

/// <summary>
/// A permission refresh stores each folder's probed write access on the datasource that every request reads
/// (DatasourceService.RefreshWriteAccess). A full disk allows deletes and so does a writable folder, so a
/// request that reads the datasource while the refresh moves a folder from full to writable must be allowed
/// to delete whichever store it lands after: the stored access alone decides.
/// </summary>
public sealed class WriteAccessRefreshTornReadTests
{
    [Fact]
    public void AFolderMovingFromDiskFullToWritableStaysRemovableOnceItsAccessIsStored()
    {
        // The last refresh found both disks full, which still allows deletes.
        var datasource = new ResolvedDatasource
        {
            Name = "default",
            CacheWriteAccess = DirectoryWriteAccess.DiskFull,
            LogsWriteAccess = DirectoryWriteAccess.DiskFull
        };
        Assert.True(
            datasource.CacheFilesRemovable && ResolvedDatasource.FilesRemovable(datasource.LogsWritable, datasource.LogsWriteAccess),
            "a datasource on full disks refuses deletes, so the test proves nothing");

        // Space came back. The refresh stores each folder's new probe result, and a request reads right after.
        datasource.CacheWriteAccess = DirectoryWriteAccess.Writable;
        datasource.LogsWriteAccess = DirectoryWriteAccess.Writable;

        var refused = new List<string>();
        if (!datasource.CacheFilesRemovable)
            refused.Add("the cache folder (Clear all, the datasource clear, corruption removal, the clear run's recheck and the removal plan refuse it as read-only)");
        if (!ResolvedDatasource.FilesRemovable(datasource.LogsWritable, datasource.LogsWriteAccess))
            refused.Add("the logs folder (a log-file delete refuses it as read-only)");
        Assert.True(
            refused.Count == 0,
            "with its access stored as Writable, a datasource that both the disk-full state and the writable state allow to delete reads as not removable for: "
            + string.Join("; ", refused));
    }
}
