using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Locks the two-step Blizzard CDN-path extraction: tpr segments resolve as before, and
/// URLs without a tpr prefix expose their first path segment for catalog-gated fallback
/// (btlr publishes cortez/Cerberus-B-Live instead of tpr/btlr). The gate itself lives at
/// the resolve call site; these tests lock the pure parsing halves.
/// </summary>
public sealed class BattleNetTactExtractionTests
{
    [Theory]
    [InlineData("/tpr/wow/data/ab/cd/abcdef", "wow")]
    [InlineData("/tpr/BTLR/config/aa/bb/cc", "btlr")]
    public void ExtractTactSegment_ParsesTprSegments(string url, string expected)
    {
        Assert.Equal(expected, BattleNetMappingService.ExtractTactSegment(url));
    }

    [Theory]
    [InlineData("/cortez/Cerberus-B-Live/data/81/1d/811de194873df83c")]
    [InlineData("/filestreamingservice/files/abc")]
    public void ExtractTactSegment_ReturnsNullWithoutTpr(string url)
    {
        Assert.Null(BattleNetMappingService.ExtractTactSegment(url));
    }

    [Theory]
    [InlineData("/cortez/Cerberus-B-Live/data/81/1d/811de194873df83c", "cortez")]
    [InlineData("/filestreamingservice/files/abc", "filestreamingservice")]
    public void ExtractCdnPathRootSegment_ReturnsLowercasedFirstSegment(string url, string expected)
    {
        Assert.Equal(expected, BattleNetMappingService.ExtractCdnPathRootSegment(url));
    }

    [Fact]
    public void ExtractCdnPathRootSegment_UrlWithoutSegments_ReturnsNull()
    {
        Assert.Null(BattleNetMappingService.ExtractCdnPathRootSegment(""));
        Assert.Null(BattleNetMappingService.ExtractCdnPathRootSegment("/"));
    }

    // A download on a product-agnostic path is keyed by the catalog's shared code, the same key the
    // log ingest stores, so a shared row is selected by key like every other Blizzard row.
    [Fact]
    public async Task ResolveDownloads_SharedPathStoresTheSharedCodeAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"battle-net-shared-code-{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new AppDbContext(options))
        {
            seed.Downloads.Add(new Download
            {
                Service = "blizzard",
                ClientIp = "127.0.0.1",
                LastUrl = "/tpr/configs/data/ab/cd/abcdef",
            });
            await seed.SaveChangesAsync();
        }

        var service = new BattleNetMappingService(
            new TestDbContextFactory(options),
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance),
            NullLogger<BattleNetMappingService>.Instance);

        Assert.Equal(1, await service.ResolveDownloadsAsync(new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled)));

        await using var context = new AppDbContext(options);
        var download = await context.Downloads.SingleAsync();
        Assert.Equal(
            ("Battle.net (shared)", "shared"),
            (download.GameName, download.BattleNetAppId));
    }
}
