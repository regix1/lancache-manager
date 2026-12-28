// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace LancacheManager.Models;

/// <summary>
/// Standardized operation status values for SignalR events and operation tracking.
/// Serialized as camelCase strings on the wire (e.g. "queued", "running", "canceling")
/// to preserve the JSON contract with the frontend and persisted state files.
/// </summary>
[JsonConverter(typeof(OperationStatusJsonConverter))]
public enum OperationStatus
{
    Running,
    Canceling,
    Completed,
    Failed,
    Canceled,

    /// <summary>
    /// Registered with the tracker but parked in the operation wait-queue behind a
    /// conflicting operation (see <c>OperationWaitlistService</c>). Queued ops are excluded
    /// from <c>GetActiveOperations</c> so they never block other operations themselves.
    /// </summary>
    Queued,

    /// <summary>
    /// The run started, found there was nothing for it to do, and stopped. Terminal exactly like
    /// <see cref="Completed"/>: it fires the tracker's terminal hook, so the wait-queue promotes
    /// behind it, and it is excluded from <c>GetActiveOperations</c> so it stops blocking. It is
    /// NOT a failure and carries no error. A signed-out Epic or Xbox catalog run is the case this
    /// exists for: it used to report "completed" after reading nothing at all.
    /// </summary>
    Skipped
}

/// <summary>
/// Serializes <see cref="OperationStatus"/> as lowercase/camelCase strings
/// ("queued", "running", "canceling", "completed", "failed", "canceled", "skipped")
/// and accepts any casing on deserialization, reading legacy persisted values
/// ("waiting" as <see cref="OperationStatus.Queued"/> and "pending" as <see cref="OperationStatus.Running"/>)
/// so state files saved by an older version continue to load.
/// </summary>
internal sealed class OperationStatusJsonConverter : JsonConverter<OperationStatus>
{
    public override OperationStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return OperationStatusExtensions.ParseWireValue(reader.GetString());
        }

        throw new JsonException($"Unexpected token {reader.TokenType} when parsing {nameof(OperationStatus)}.");
    }

    public override void Write(Utf8JsonWriter writer, OperationStatus value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireString());
    }
}

/// <summary>
/// Helpers for interop between <see cref="OperationStatus"/> and legacy string-based state
/// records (e.g. generic <c>OperationState</c> rows shared with log-processing entries).
/// </summary>
public static class OperationStatusExtensions
{
    /// <summary>
    /// Returns the canonical camelCase wire value ("queued", "running", "canceling", ...).
    /// </summary>
    public static string ToWireString(this OperationStatus status) => status switch
    {
        OperationStatus.Running => "running",
        OperationStatus.Canceling => "canceling",
        OperationStatus.Completed => "completed",
        OperationStatus.Failed => "failed",
        OperationStatus.Canceled => "canceled",
        OperationStatus.Queued => "queued",
        OperationStatus.Skipped => "skipped",
        _ => status.ToString().ToLowerInvariant()
    };

    /// <summary>
    /// Parses a wire or persisted status string in any casing into an <see cref="OperationStatus"/>,
    /// reading legacy persisted spellings ("waiting" as <see cref="OperationStatus.Queued"/> and
    /// "pending" as <see cref="OperationStatus.Running"/>) and throwing <see cref="JsonException"/>
    /// on unknown values.
    /// </summary>
    public static OperationStatus ParseWireValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new JsonException($"Unexpected empty value when parsing {nameof(OperationStatus)}.");
        }

        return value.ToLowerInvariant() switch
        {
            "running" => OperationStatus.Running,
            "canceling" => OperationStatus.Canceling,
            "completed" => OperationStatus.Completed,
            "failed" => OperationStatus.Failed,
            "canceled" => OperationStatus.Canceled,
            "queued" => OperationStatus.Queued,
            "skipped" => OperationStatus.Skipped,
            // Persisted state files saved by an older version may hold "waiting" or "pending".
            "waiting" => OperationStatus.Queued,
            "pending" => OperationStatus.Running,
            _ => throw new JsonException($"Unknown {nameof(OperationStatus)} value '{value}'.")
        };
    }

    /// <summary>
    /// True when the status is one of the four terminal states
    /// (<see cref="OperationStatus.Completed"/>, <see cref="OperationStatus.Failed"/>,
    /// <see cref="OperationStatus.Canceled"/>, <see cref="OperationStatus.Skipped"/>).
    /// Centralizes the terminal or-list so callers (e.g. <c>UnifiedOperationTracker</c>) no
    /// longer inline it.
    ///
    /// Every consumer of this helper depends on it staying complete. <c>GetActiveOperations</c>
    /// filters on it, and <c>OperationConflictChecker</c> asks <c>GetActiveOperations</c> whether
    /// anything conflicts, so a terminal status missing from this list would leave a finished
    /// operation blocking the wait-queue forever.
    /// </summary>
    public static bool IsTerminal(this OperationStatus status) =>
        status is OperationStatus.Completed
            or OperationStatus.Failed
            or OperationStatus.Canceled
            or OperationStatus.Skipped;
}
