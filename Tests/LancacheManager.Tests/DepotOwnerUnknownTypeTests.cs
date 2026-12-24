using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class DepotOwnerUnknownTypeTests
{
    [Theory]
    [InlineData("game")]
    [InlineData("dlc")]
    [InlineData("music")]
    public async Task OwnerWithKnownTypeKeepsItsDepotWhenLaterAnswerOmitsTypeAsync(string ownerType)
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();
        fixture.StoreAnswer = "{}";
        (_, DepotImportTests.ScriptedPicsListener listener) = DepotImportTests.AttachScriptedSteam(fixture);

        int ownerRequests = 0;
        listener.Apps[100] = DepotImportTests.AppText(100, "Game A", "game", """ "101" { "depotfromapp" "500" } """);
        listener.Apps[500] = DepotImportTests.AppText(500, "Owner App", ownerType, string.Empty);
        listener.OnAppRequest = requested =>
        {
            if (requested.Contains(500u) && Interlocked.Increment(ref ownerRequests) == 2)
            {
                listener.Apps[500] = DepotImportTests.AppText(500, "Owner App", null, string.Empty);
            }
        };
        DepotImportTests.Set(fixture.Service, "_lastChangeNumberSeen", 200u);

        List<uint> appIds = [100, .. Enumerable.Range(1000, 199).Select(id => (uint)id), 500];
        using var source = new CancellationTokenSource();
        await using MappingOperationReporter reporter = await DepotImportTests.StartReporterAsync(fixture, source);
        await (Task)DepotImportTests.Invoke(fixture.Service, "ProcessAppBatchesAsync", appIds, reporter.Token)!;
        await (Task)DepotImportTests.Invoke(fixture.Service, "FinalizeAndNotifyAsync", false, reporter.Token)!;

        Assert.Equal(2, ownerRequests);
        await using AppDbContext db = fixture.Database.Factory.CreateDbContext();
        SteamDepotMapping owner = await db.SteamDepotMappings.SingleAsync(row => row.DepotId == 101 && row.IsOwner);
        Assert.Equal(500L, owner.AppId);
    }
}
