// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Core.Services.EpicMapping;

namespace LancacheManager.Models;

/// <summary>
/// JSON converter that reads both JSON numbers and JSON strings as string.
/// Needed because Steam returns numeric appIds (730) while Epic returns string appIds ("abc123").
/// Shared between Steam and Epic game types.
/// </summary>
public class FlexibleStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.GetInt64().ToString(),
            JsonTokenType.Null => null,
            _ => throw new JsonException($"Unexpected token type: {reader.TokenType}")
        };
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        // Write numeric strings as JSON numbers for backward compatibility with daemons
        if (long.TryParse(value, out var numericValue))
            writer.WriteNumberValue(numericValue);
        else
            writer.WriteStringValue(value);
    }
}

public class OwnedGame
{
    [JsonPropertyName("appId")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string AppId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("imageUrl")]
    public string? ImageUrl { get; set; }

    /// <summary>
    /// Raw Epic catalog artwork entries, sent so the landscape picker runs on the
    /// lancache-manager side instead of the daemon (the daemon's own picker produced
    /// portrait art and was removed). Null for every daemon except Epic.
    /// </summary>
    [JsonPropertyName("keyImages")]
    public List<EpicKeyImage>? KeyImages { get; set; }
}

public class CdnInfo
{
    [JsonPropertyName("appId")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string AppId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("cdnHost")]
    public string CdnHost { get; set; } = string.Empty;

    [JsonPropertyName("chunkBaseUrl")]
    public string ChunkBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Stable per-file path fragments (e.g. <c>/filestreamingservice/files/&lt;GUID&gt;</c>, query
    /// string stripped) for each downloadable package file. Xbox uses these to map an opaque
    /// <c>wsus</c> cache hit back to its product; empty for Steam/Epic (their identity comes from
    /// <see cref="ChunkBaseUrl"/>). Mirrors the daemon-side <c>CdnInfo.FilePathFragments</c>.
    /// </summary>
    [JsonPropertyName("filePathFragments")]
    public List<string> FilePathFragments { get; set; } = new();
}

public class CdnInfoResult
{
    [JsonPropertyName("apps")]
    public List<CdnInfo> Apps { get; set; } = new();

    /// <summary>How many games the daemon could not read and left out of <see cref="Apps"/>. An older daemon sends none.</summary>
    [JsonPropertyName("failedApps")]
    public int FailedApps { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
