using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The rows of a datasource whose name is longer than their 100-character column: a corruption scan is saved and
/// leads back to the whole name, log rows follow the spelling of the settings, and two datasources whose names agree
/// in those characters are both loaded and named in one error.
/// </summary>
public sealed class LongDatasourceNameStoredRowsTests
{
    /// <summary>The width of the datasource column of the log rows and the corruption results.</summary>
    private const int StoredNameLength = 100;

    private static readonly DateTime ScanCompletedUtc = new(2026, 7, 11, 0, 0, 2, DateTimeKind.Utc);

    [Theory]
    [InlineData(5)]
    [InlineData(StoredNameLength)]
    [InlineData(StoredNameLength + 20)]
    public async Task ACorruptionScanIsSavedAndLeadsBackToItsDatasourceAsync(int nameLength)
    {
        var datasource = new string('D', nameLength);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        CorruptionDetectionService service = CorruptionDetectionPersistenceTests.NewService(database.Factory);
        Guid scanId = Guid.NewGuid();

        Exception? failure = await Record.ExceptionAsync(() => CorruptionDetectionPersistenceTests.PersistScanAsync(
            service, scanId, CorruptionDetectionMethod.Structural, 1, ScanCompletedUtc, datasource: datasource));

        Assert.Null(failure);
        Assert.Equal(datasource, Assert.Single(await service.GetDetailsAsync(scanId, "steam")).Datasource);
        Assert.Equal(datasource, Assert.Single(await service.GetSnapshotDetailsAsync(scanId, "steam")).Datasource);
        CorruptionRemovalSelection selection = await service.GetRemovalSelectionAsync(scanId, "steam");
        Assert.Equal([datasource], selection.CandidatesByDatasource.Keys);

        await service.InvalidateRepairAsync(
            new OperationRepair
            {
                Id = Guid.NewGuid(),
                Type = OperationType.CorruptionRemoval,
                Name = "Corruption removal: steam",
                StartedAt = ScanCompletedUtc,
                Corruption = new CorruptionRepair
                {
                    ScanId = scanId,
                    ContractVersion = CorruptionReport.SupportedContractVersion,
                    DetectionMethod = CorruptionDetectionMethod.Structural,
                    Service = "steam"
                },
                Sources =
                [
                    new OperationRepairSource
                    {
                        Datasource = datasource,
                        CacheRoot = "/cache/default",
                        NativeLaunchAuthorized = true,
                        InvalidateCorruption = true
                    }
                ]
            },
            CancellationToken.None);

        await using AppDbContext check = database.Factory.CreateDbContext();
        CachedCorruptionDetection row = await check.CachedCorruptionDetections.SingleAsync(
            detection => detection.ScanId == scanId && detection.ServiceName == "steam");
        Assert.False(row.RemovalAllowed);
    }

    /// <summary>
    /// Log rows take the letter case of the settings. When two datasources agree in the stored characters, nothing
    /// says whose rows they are, so they stay as they are.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogRowsFollowTheSpellingOfTheSettingsAsync(bool sharedWithAnotherDatasource)
    {
        var configured = new string('D', StoredNameLength) + "-first";
        string[] names = sharedWithAnotherDatasource
            ? [configured, new string('D', StoredNameLength) + "-second"]
            : [configured];
        var storedBefore = new string('d', StoredNameLength);
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await using (AppDbContext seed = database.Factory.CreateDbContext())
        {
            LongDatasourceNameRemovalTests.AddDownload(
                seed, configured.ToLowerInvariant(), "steam", isEvicted: false, _ => { }, ["/depot/441/chunk/own"]);
            await seed.SaveChangesAsync();
        }

        await using (AppDbContext context = database.Factory.CreateDbContext())
        {
            await DownloadCleanupService.NormalizeDatasourceMappingsCoreAsync(
                context, names, configured, NullLogger.Instance, CancellationToken.None);
        }

        await using AppDbContext check = database.Factory.CreateDbContext();
        Assert.Equal(configured, (await check.Downloads.SingleAsync()).Datasource);
        Assert.Equal(
            sharedWithAnotherDatasource ? storedBefore : new string('D', StoredNameLength),
            (await check.LogEntries.SingleAsync()).Datasource);
    }

    [Theory]
    [InlineData(true, StoredNameLength, 1)]
    [InlineData(false, StoredNameLength, 1)]
    [InlineData(true, StoredNameLength - 1, 0)]
    [InlineData(false, StoredNameLength - 1, 0)]
    public void TwoNamesThatAgreeInTheStoredCharactersAreLoadedAndNamedInOneError(
        bool foundBySearch, int sharedLength, int expectedErrors)
    {
        using var fixture = new DatasourceServiceAutoDiscoveryTests.Fixture();
        string[] names = [new string('d', sharedLength) + "1st", new string('d', sharedLength) + "2nd"];
        var settings = new Dictionary<string, string?>();
        for (var index = 0; index < names.Length; index++)
        {
            DatasourceServiceAutoDiscoveryTests.CreatePair(fixture, names[index], names[index]);
            if (!foundBySearch)
            {
                settings[$"LanCache:DataSources:{index}:Name"] = names[index];
                settings[$"LanCache:DataSources:{index}:CachePath"] = Path.Combine(fixture.CachePath, names[index]);
                settings[$"LanCache:DataSources:{index}:LogPath"] = Path.Combine(fixture.LogPath, names[index]);
            }
        }
        var logger = new CapturingLogger<DatasourceService>();

        DatasourceService service = fixture.BuildService(foundBySearch, settings, logger);

        Assert.Equal(
            names,
            service.GetDatasources().Select(datasource => datasource.Name),
            StringComparer.OrdinalIgnoreCase);
        List<LogEntry> errors = logger.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        Assert.Equal(expectedErrors, errors.Count);
        Assert.All(errors, error => Assert.All(
            names, name => Assert.Contains(name, error.Message, StringComparison.OrdinalIgnoreCase)));
    }
}
