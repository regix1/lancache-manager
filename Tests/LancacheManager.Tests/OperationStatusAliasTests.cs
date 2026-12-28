using System.Text.Json;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public sealed class OperationStatusAliasTests
{
    internal static readonly JsonSerializerOptions HubJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase
    };

    [Theory]
    [InlineData("waiting", OperationStatus.Queued)]
    [InlineData("WAITING", OperationStatus.Queued)]
    [InlineData("pending", OperationStatus.Running)]
    [InlineData("Pending", OperationStatus.Running)]
    [InlineData("queued", OperationStatus.Queued)]
    [InlineData("running", OperationStatus.Running)]
    public void CacheOperationsStateFileReadsCurrentAndLegacyStatuses(string rawStatus, OperationStatus expected)
    {
        var json = $$"""
            [
              {
                "Id": "11111111-1111-1111-1111-111111111111",
                "Status": "{{rawStatus}}",
                "Message": "Clearing cache",
                "Progress": 0
              }
            ]
            """;

        var entries = JsonSerializer.Deserialize<List<CacheClearOperation>>(json);

        var entry = Assert.Single(Assert.IsType<List<CacheClearOperation>>(entries));
        Assert.Equal(expected, entry.Status);
    }

    [Theory]
    [InlineData("waiting", OperationStatus.Queued)]
    [InlineData("Waiting", OperationStatus.Queued)]
    [InlineData("pending", OperationStatus.Running)]
    [InlineData("PENDING", OperationStatus.Running)]
    [InlineData("queued", OperationStatus.Queued)]
    [InlineData("running", OperationStatus.Running)]
    public void OperationHistoryStateFileReadsCurrentAndLegacyStatuses(string rawStatus, OperationStatus expected)
    {
        var json = $$"""
            [
              {
                "Id": "22222222-2222-2222-2222-222222222222",
                "Type": "cacheClearing",
                "Status": "{{rawStatus}}",
                "Message": "History entry"
              }
            ]
            """;

        var entries = JsonSerializer.Deserialize<List<OperationState>>(json);

        var entry = Assert.Single(Assert.IsType<List<OperationState>>(entries));
        Assert.Equal(expected, entry.Status);
    }

    [Theory]
    [InlineData("waiting", OperationStartStatus.Queued)]
    [InlineData("Waiting", OperationStartStatus.Queued)]
    [InlineData("queued", OperationStartStatus.Queued)]
    [InlineData("started", OperationStartStatus.Started)]
    [InlineData("alreadyRunning", OperationStartStatus.AlreadyRunning)]
    [InlineData("skipped", OperationStartStatus.Skipped)]
    public void OperationStartReplyReadsCurrentAndLegacyStatuses(string rawStatus, OperationStartStatus expected)
    {
        var json = $$"""
            {
              "operationId": "33333333-3333-3333-3333-333333333333",
              "status": "{{rawStatus}}"
            }
            """;

        var reply = JsonSerializer.Deserialize<OperationStartResponse>(json, HubJsonOptions);

        Assert.NotNull(reply);
        Assert.Equal(expected, reply.Status);
    }

    [Fact]
    public void OperationStatusQueuedWritesAsQueuedOnWireAndInStateFiles()
    {
        var stateJson = JsonSerializer.Serialize(
            new List<OperationState>
            {
                new()
                {
                    Id = Guid.Parse("44444444-4444-4444-4444-444444444444"),
                    Type = OperationType.CacheClearing,
                    Status = OperationStatus.Queued
                }
            },
            new JsonSerializerOptions { WriteIndented = true });

        using var stateDoc = JsonDocument.Parse(stateJson);
        Assert.Equal("queued", stateDoc.RootElement[0].GetProperty("Status").GetString());

        var wireJson = JsonSerializer.Serialize(new { Status = OperationStatus.Queued }, HubJsonOptions);
        using var wireDoc = JsonDocument.Parse(wireJson);
        Assert.Equal("queued", wireDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("queued", OperationStatus.Queued.ToWireString());
    }

    [Theory]
    [InlineData(OperationStartStatus.Queued, "queued")]
    [InlineData(OperationStartStatus.Started, "started")]
    [InlineData(OperationStartStatus.AlreadyRunning, "alreadyRunning")]
    [InlineData(OperationStartStatus.Skipped, "skipped")]
    public void OperationStartReplyWritesCanonicalCamelCaseWireWords(OperationStartStatus status, string expected)
    {
        var reply = new OperationStartResponse
        {
            OperationId = Guid.Parse("55555555-5555-5555-5555-555555555555"),
            Status = status
        };

        var json = JsonSerializer.Serialize(reply, HubJsonOptions);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, document.RootElement.GetProperty("status").GetString());
        Assert.Equal(expected, status.ToWireString());
    }

    [Fact]
    public void UnknownAndNonStringStatusValuesThrowJsonException()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OperationStatus>("\"unknownStatus\""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OperationStatus>("0"));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OperationStatus>("null"));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OperationStartStatus>("\"unknownStatus\"", HubJsonOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OperationStartStatus>("0", HubJsonOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OperationStartStatus>("null", HubJsonOptions));
    }

    [Fact]
    public void DefaultStatusesMatchCurrentContract()
    {
        Assert.Equal(OperationStatus.Running, new CacheClearOperation().Status);
        Assert.Equal(OperationStatus.Running, new OperationState().Status);
        Assert.Equal(
            OperationStatus.Running,
            new OperationInfo { Id = Guid.NewGuid(), Type = OperationType.CacheClearing, Name = "Clear" }.Status);
        Assert.Equal(OperationStartStatus.Queued, new OperationStartResponse().Status);
        Assert.Equal("queued", new WaitingOperationResponse().Status);
    }
}
