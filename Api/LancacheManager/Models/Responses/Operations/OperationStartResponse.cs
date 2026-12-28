// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace LancacheManager.Models;

/// <summary>
/// Accepted-response body returned by endpoints that used to reply 409 on operation
/// conflicts. Under the wait-queue model a conflicting request is never rejected:
/// it waits (<see cref="OperationStartStatus.Queued"/>, <see cref="OperationId"/> = the waiting
/// operation's id, cancelable via the universal cancel endpoint; a request that joins an identical
/// waiting one gets that one's id), is answered by the identical operation already running
/// (<see cref="OperationStartStatus.AlreadyRunning"/>, that operation's id), or starts immediately
/// when the blocker finished before the enqueue committed.
/// </summary>
public sealed class OperationStartResponse
{
    public bool? FollowUpWaiting { get; init; }

    public Guid OperationId { get; init; }

    /// <summary>What happened to the request. "skipped" is the same word the operation tracker already
    /// puts on the wire for a run that stopped without doing anything, so one idea keeps one name.</summary>
    public OperationStartStatus Status { get; init; } = OperationStartStatus.Queued;

    /// <summary>Why nothing was started, set only when <see cref="Status"/> is
    /// <see cref="OperationStartStatus.Skipped"/>. Null on every other status.</summary>
    public string? SkippedReason { get; init; }
}

/// <summary>What the queue did with a request, sent as "queued", "started", "alreadyRunning" or "skipped".</summary>
[JsonConverter(typeof(OperationStartStatusJsonConverter))]
public enum OperationStartStatus
{
    Queued,
    Started,
    AlreadyRunning,
    Skipped
}

/// <summary>
/// Serializes <see cref="OperationStartStatus"/> as camelCase strings
/// ("queued", "started", "alreadyRunning", "skipped") and accepts any casing on deserialization,
/// reading the legacy "waiting" spelling as <see cref="OperationStartStatus.Queued"/>.
/// </summary>
internal sealed class OperationStartStatusJsonConverter : JsonConverter<OperationStartStatus>
{
    public override OperationStartStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return OperationStartStatusExtensions.ParseWireValue(reader.GetString());
        }

        throw new JsonException($"Unexpected token {reader.TokenType} when parsing {nameof(OperationStartStatus)}.");
    }

    public override void Write(Utf8JsonWriter writer, OperationStartStatus value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireString());
    }
}

/// <summary>
/// Helpers for serializing and parsing <see cref="OperationStartStatus"/> wire values.
/// </summary>
public static class OperationStartStatusExtensions
{
    /// <summary>
    /// Returns the canonical camelCase wire value ("queued", "started", "alreadyRunning", "skipped").
    /// </summary>
    public static string ToWireString(this OperationStartStatus status) => status switch
    {
        OperationStartStatus.Queued => "queued",
        OperationStartStatus.Started => "started",
        OperationStartStatus.AlreadyRunning => "alreadyRunning",
        OperationStartStatus.Skipped => "skipped",
        _ => JsonNamingPolicy.CamelCase.ConvertName(status.ToString())
    };

    /// <summary>
    /// Parses a wire string in any casing into an <see cref="OperationStartStatus"/>,
    /// reading the legacy "waiting" spelling as <see cref="OperationStartStatus.Queued"/>
    /// and throwing <see cref="JsonException"/> on unknown values.
    /// </summary>
    public static OperationStartStatus ParseWireValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new JsonException($"Unexpected empty value when parsing {nameof(OperationStartStatus)}.");
        }

        return value.ToLowerInvariant() switch
        {
            "queued" => OperationStartStatus.Queued,
            "started" => OperationStartStatus.Started,
            "alreadyrunning" => OperationStartStatus.AlreadyRunning,
            "skipped" => OperationStartStatus.Skipped,
            // Older replies may carry "waiting" for a queued start reply.
            "waiting" => OperationStartStatus.Queued,
            _ => throw new JsonException($"Unknown {nameof(OperationStartStatus)} value '{value}'.")
        };
    }
}
