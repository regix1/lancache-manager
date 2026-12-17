using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// <see cref="PrefillProgressState"/> maps any unrecognized or non-string daemon value to
/// <see cref="PrefillProgressState.Unknown"/> without throwing during JSON deserialization,
/// leaving surrounding object properties readable.
/// </summary>
public sealed class PrefillProgressStateJsonConverterTests
{
    private sealed class ProgressEnvelope
    {
        [JsonPropertyName("state")]
        public PrefillProgressState State { get; set; }

        [JsonPropertyName("after")]
        public string? After { get; set; }
    }

    [Theory]
    [InlineData("""{"state":1,"after":"ok"}""")]
    [InlineData("""{"state":true,"after":"ok"}""")]
    [InlineData("""{"state":false,"after":"ok"}""")]
    [InlineData("""{"state":null,"after":"ok"}""")]
    [InlineData("""{"state":{},"after":"ok"}""")]
    [InlineData("""{"state":{"nested":[1,2]},"after":"ok"}""")]
    [InlineData("""{"state":[1,"two",{"three":3}],"after":"ok"}""")]
    public void NonStringStateValuesDeserializeAsUnknownWithoutThrowing(string json)
    {
        ProgressEnvelope? envelope = JsonSerializer.Deserialize<ProgressEnvelope>(json);

        Assert.NotNull(envelope);
        Assert.Equal(PrefillProgressState.Unknown, envelope.State);
        Assert.Equal("ok", envelope.After);
    }

    [Theory]
    [InlineData("""{"state":"idle"}""", PrefillProgressState.Idle)]
    [InlineData("""{"state":"downloading"}""", PrefillProgressState.Downloading)]
    [InlineData("""{"state":"unknown"}""", PrefillProgressState.Unknown)]
    [InlineData("""{"state":"unexpected-daemon-state"}""", PrefillProgressState.Unknown)]
    [InlineData("""{"state":""}""", PrefillProgressState.Unknown)]
    public void StringStateValuesMapToExpectedMembers(string json, PrefillProgressState expected)
    {
        ProgressEnvelope? envelope = JsonSerializer.Deserialize<ProgressEnvelope>(json);

        Assert.NotNull(envelope);
        Assert.Equal(expected, envelope.State);
    }
}
