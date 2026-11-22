using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// The repair document the server hands to the Rust eviction scan is checked in, one file per
/// target kind, under <c>rust-processor/tests/fixtures/repair-documents</c>. This test holds each
/// file to the server's own serializer output, and the Rust scan's unit test parses the same files,
/// so a field added on either side fails one of the two.
/// </summary>
public class CacheRepairDocumentFixtureTests
{
    [Theory]
    [InlineData("steam")]
    [InlineData("epic")]
    [InlineData("named")]
    [InlineData("service")]
    public void CheckedInRepairDocument_IsWhatTheServerWrites(string kind)
    {
        var document = new CacheRepairDocument
        {
            OperationId = Guid.Parse("6f1d2c3b-4a59-4e7d-8c1b-2a3e4f5d6c7b"),
            Sources =
            [
                new CacheRepairSource { Name = "default", CachePath = "/cache", KeyScheme = "monolithic" }
            ],
            Target = kind switch
            {
                "steam" => new CacheRepairTarget { SteamAppId = 440, SteamDepotIds = [441, 442] },
                "epic" => new CacheRepairTarget { EpicGame = "Fortnite", GameKey = "fn-catalog-id" },
                "named" => new CacheRepairTarget { GameName = "Halo", Service = "xbox", GameKey = "9N1" },
                "service" => new CacheRepairTarget { Service = "steam" },
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            }
        };
        var fixturePath = Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(), "rust-processor", "tests", "fixtures", "repair-documents", $"{kind}.json");

        var written = JsonSerializer.Serialize(document, CacheReconciliationService.RepairDocumentJsonOptions);

        Assert.True(
            File.ReadAllText(fixturePath) == written,
            $"{fixturePath} no longer matches the server's repair document. Replace its content with "
                + $"the line below and rerun the Rust eviction scan tests:\n{written}");
    }
}
