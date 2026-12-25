using System.Collections.Concurrent;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using static LancacheManager.Tests.SteamAppTextsTests;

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

    [Fact]
    public async Task AConnectionLostBeforeTheOwnersAreRead_IsMadeAgainAsync()
    {
        await using DepotImportTests.Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts();
        steam.Texts[100] = DepotImportTests.AppText(100, "Game X", "game", Lists(Depot, owner: 500));
        steam.Texts[500] = DepotImportTests.AppText(500, "Tool T", "tool", Lists(Depot));
        steam.Attach(fixture.Service);
        DepotImportTests.Set(fixture.Service, "_lastChangeNumberSeen", 200u);
        // The owner has a name, so only the look at its type is left for the end of the scan.
        DepotImportTests.Get<ConcurrentDictionary<uint, string>>(fixture.Service, "_appNames")[500] = "Tool T";
        using var source = new CancellationTokenSource();
        await using MappingOperationReporter reporter = await DepotImportTests.StartReporterAsync(fixture, source);

        await (Task)DepotImportTests.Invoke(fixture.Service, "ProcessAppBatchesAsync", new List<uint> { 100 }, reporter.Token)!;
        DepotImportTests.Set(fixture.Service, "_isLoggedOn", false);
        await (Task)DepotImportTests.Invoke(fixture.Service, "FinalizeAndNotifyAsync", true, reporter.Token)!;

        Assert.Single(steam.LogonsAfterApps);
        Assert.Equal("app 100 'Game X', download 'Game X'", await DepotImportTests.DescribeDepotAsync(fixture, Depot));
        await AssertPendingAsync(fixture);
    }
}
