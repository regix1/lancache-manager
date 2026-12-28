// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;

namespace LancacheManager.Core.Services;

/// <summary>
/// Progress data from the Rust eviction scan binary (read from progress JSON file)
/// </summary>
internal class EvictionScanProgressData
{
    public OperationStatus Status { get; set; } = OperationStatus.Running;

    [System.Text.Json.Serialization.JsonPropertyName("stageKey")]
    public string StageKey { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
    public double PercentComplete { get; set; }
    public int Processed { get; set; }
    public int TotalEstimate { get; set; }
    public int Evicted { get; set; }
    public int UnEvicted { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("context")]
    public Dictionary<string, object?>? Context { get; set; }
}

/// <summary>
/// Result from the Rust eviction scan binary (parsed from stdout JSON)
/// </summary>
internal class EvictionScanResult
{
    public bool Success { get; set; }
    public int Processed { get; set; }
    public int Evicted { get; set; }
    public int UnEvicted { get; set; }
    public int FilesOnDisk { get; set; }
    public string? Error { get; set; }
    /// <summary>Cache folders the scan did not check (missing, empty, or partly unreadable); none of their downloads was marked evicted.</summary>
    public List<string> UncheckedFolders { get; set; } = new();
    /// <summary>Subset of <see cref="UncheckedFolders"/> that existed, had no unreadable subfolder, and held no cache files.</summary>
    public List<string> EmptyFolders { get; set; } = new();
}

internal sealed class CacheRepairDocument
{
    public int Version { get; set; } = 1;
    public required Guid OperationId { get; set; }
    public required List<CacheRepairSource> Sources { get; set; }
    public CacheRepairTarget? Target { get; set; }
}

internal sealed class CacheRepairSource
{
    public required string Name { get; set; }
    public required string CachePath { get; set; }
    public required string KeyScheme { get; set; }
}

/// <summary>
/// What one `cache_purge_log_entries` run removes from a datasource's logs: the lines with a
/// listed URL or depot, or, when <see cref="Service"/> is set, only that service's lines with a
/// listed URL.
/// </summary>
internal sealed record LogPurgeTargets(
    IReadOnlyList<string> Urls,
    IReadOnlyList<long> DepotIds,
    string? Service,
    DateTime? MaxTimestampUtc = null);

/// <summary>
/// Progress-file schema written by the `cache_purge_log_entries` Rust binary - the same
/// camelCase shape every other cache_* binary writes for the progress-file poller.
/// </summary>
internal sealed class PurgeLogProgressData
{
    [System.Text.Json.Serialization.JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("stageKey")]
    public string? StageKey { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("percentComplete")]
    public double PercentComplete { get; set; }
}

/// <summary>
/// Deserialized report from the `cache_purge_log_entries` Rust binary's output JSON.
/// </summary>
internal sealed class PurgeLogEntriesReport
{
    [System.Text.Json.Serialization.JsonPropertyName("success")]
    public bool Success { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("lines_removed")]
    public long LinesRemoved { get; set; }

    /// <summary>
    /// Removed-line count per log-source stem; subtracted from saved ingestion positions
    /// so the purge cannot shift them past unread lines.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("log_lines_removed_by_source")]
    public Dictionary<string, long> LogLinesRemovedBySource { get; set; } = new();

    /// <summary>
    /// The already-read subset of the map above; the amount the saved position comes back by.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("log_lines_removed_before_position_by_source")]
    public Dictionary<string, long> LogLinesRemovedBeforePositionBySource { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("permission_errors")]
    public int PermissionErrors { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>File names of the logs the app may not open. The host finds them itself before the purge.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> RefusedLogs { get; set; } = [];

    /// <summary>
    /// The datasource as the warning about kept log lines names it, with its refused logs when they are known,
    /// or null when the purge kept no line for want of permission.
    /// </summary>
    public string? LinesKeptIn(string datasourceName) =>
        RefusedLogs.Count > 0 ? $"{datasourceName} ({string.Join(", ", RefusedLogs)})"
        : PermissionErrors > 0 ? datasourceName
        : null;
}
