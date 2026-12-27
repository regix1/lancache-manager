using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// When the saved PICS JSON file exists on disk but cannot be read, the depot status response keeps
/// reporting <c>exists: false</c> and carries the unreadable stage key so setup can explain why.
/// </summary>
public sealed class DepotStatusUnreadableFileTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static DepotsController CreateController(DepotImportTests.Fixture fixture) =>
        new(
            fixture.Service,
            fixture.Pics,
            fixture.State,
            NullLogger<DepotsController>.Instance,
            OperationConflictTestServices.Create(fixture.Tracker, NullLogger<OperationConflictChecker>.Instance),
            fixture.Queue);

    [Fact]
    public async Task UnreadableDepotFileReportsFileUnreadableStageKeyAsync()
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();
        await fixture.SeedAsync();
        // A directory in place of the file fails the read on every operating system.
        File.Delete(fixture.MappingFile);
        Directory.CreateDirectory(fixture.MappingFile);
        fixture.Pics.ClearCache();

        ActionResult<DepotFullStatusResponse> answer =
            await CreateController(fixture).GetDepotStatusAsync(CancellationToken.None);

        DepotFullStatusResponse status =
            Assert.IsType<DepotFullStatusResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        JsonElement json = JsonSerializer.SerializeToElement(status, WebJson);
        JsonElement jsonFile = json.GetProperty("jsonFile");
        Assert.False(jsonFile.GetProperty("exists").GetBoolean());
        Assert.Equal(3, json.GetProperty("database").GetProperty("totalMappings").GetInt32());
        Assert.True(
            jsonFile.TryGetProperty("stageKey", out JsonElement stageKey) && stageKey.ValueKind == JsonValueKind.String,
            "the depot status answer must include jsonFile.stageKey when the depot file cannot be read");
        Assert.Equal("errors.depot.fileUnreadable", stageKey.GetString());
    }

    [Fact]
    public async Task MissingDepotFileLeavesStageKeyNullOrAbsentAsync()
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();
        await fixture.SeedAsync();
        if (File.Exists(fixture.MappingFile)) File.Delete(fixture.MappingFile);
        fixture.Pics.ClearCache();

        ActionResult<DepotFullStatusResponse> answer =
            await CreateController(fixture).GetDepotStatusAsync(CancellationToken.None);

        DepotFullStatusResponse status =
            Assert.IsType<DepotFullStatusResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        JsonElement json = JsonSerializer.SerializeToElement(status, WebJson);
        JsonElement jsonFile = json.GetProperty("jsonFile");
        Assert.False(jsonFile.GetProperty("exists").GetBoolean());
        Assert.Equal(3, json.GetProperty("database").GetProperty("totalMappings").GetInt32());
        bool hasStageKey = jsonFile.TryGetProperty("stageKey", out JsonElement stageKey)
            && stageKey.ValueKind != JsonValueKind.Null;
        Assert.False(hasStageKey);
    }
}
