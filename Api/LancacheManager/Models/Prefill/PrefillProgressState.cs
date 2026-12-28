// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Models;

/// <summary>
/// Recognized prefill progress state values used by the server when initializing or inspecting
/// progress updates. Any other daemon-emitted state maps to <see cref="Unknown"/>.
///
/// Serialized as lowercase strings on the wire ("unknown", "idle", "downloading").
/// </summary>
[JsonConverter(typeof(PrefillProgressStateJsonConverter))]
public enum PrefillProgressState
{
    /// <summary>
    /// Catch-all for any daemon-emitted state outside the recognized members so deserialization
    /// and parsing never throw on other values.
    /// </summary>
    Unknown,

    /// <summary>Default / idle state - no prefill is active.</summary>
    Idle,

    /// <summary>Daemon is actively downloading content.</summary>
    Downloading
}

/// <summary>
/// Serializes <see cref="PrefillProgressState"/> as its canonical lowercase wire string
/// and maps any unknown / empty input to <see cref="PrefillProgressState.Unknown"/> on
/// deserialization (never throws).
/// </summary>
internal sealed class PrefillProgressStateJsonConverter : JsonConverter<PrefillProgressState>
{
    public override PrefillProgressState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // Non-string tokens map to Unknown rather than throwing; skip compound tokens so
        // surrounding properties remain readable.
        if (reader.TokenType != JsonTokenType.String)
        {
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }

            return PrefillProgressState.Unknown;
        }

        string? raw = reader.GetString();
        return PrefillProgressStateExtensions.ParseOrUnknown(raw);
    }

    public override void Write(Utf8JsonWriter writer, PrefillProgressState value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToWireString());
    }
}

/// <summary>
/// Extension helpers for <see cref="PrefillProgressState"/>.
/// </summary>
public static class PrefillProgressStateExtensions
{
    /// <summary>
    /// Returns the canonical lowercase wire value.
    /// </summary>
    public static string ToWireString(this PrefillProgressState state) => state switch
    {
        PrefillProgressState.Idle => "idle",
        PrefillProgressState.Downloading => "downloading",
        PrefillProgressState.Unknown => "unknown",
        _ => state.ToString().ToLowerInvariant()
    };

    /// <summary>
    /// Parses a raw state string (case-insensitive) into a <see cref="PrefillProgressState"/>,
    /// returning <see cref="PrefillProgressState.Unknown"/> for null, whitespace, or
    /// unrecognized values. Never throws.
    /// </summary>
    public static PrefillProgressState ParseOrUnknown(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return PrefillProgressState.Unknown;
        }

        if (EnumNames.TryParse<PrefillProgressState>(value, out var parsed))
        {
            return parsed;
        }

        return PrefillProgressState.Unknown;
    }
}
