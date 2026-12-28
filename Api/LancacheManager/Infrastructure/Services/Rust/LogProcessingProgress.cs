// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Mirror of the Rust log processor's polled progress JSON. The final write doubles as the run's
/// terminal checkpoint: exit code 0 without a valid one is treated as a failure.
/// </summary>
public class LogProcessingProgress : RustProgressBase
{
    /// <summary>
    /// Only meaningful on the final "completed" write: the Rust processor no longer
    /// runs a line-counting pre-pass, so the total is unknown (0) while running.
    /// </summary>
    [JsonPropertyName("total_lines")]
    public long TotalLines { get; set; }

    [JsonPropertyName("lines_parsed")]
    public long LinesParsed { get; set; }

    [JsonPropertyName("entries_saved")]
    public long EntriesSaved { get; set; }

    /// <summary>Raw (compressed) log bytes consumed so far across all files.</summary>
    [JsonPropertyName("bytes_processed")]
    public long BytesProcessed { get; set; }

    /// <summary>Sum of on-disk sizes of every discovered log file.</summary>
    [JsonPropertyName("total_bytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("timestamp")]
    public DateTime Timestamp { get; set; }

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();

    [JsonPropertyName("errors")]
    public List<string> Errors { get; set; } = new();

    /// <summary>Contract version of the polled progress file (0 = pre-contract writer).</summary>
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("run_id")]
    public string RunId { get; set; } = string.Empty;

    /// <summary>
    /// Empty while running; on the final write one of completed | completed_with_warnings |
    /// partial | failed | canceled. This polled file is the single authority: exit code 0
    /// without a valid terminal checkpoint is treated as a failure.
    /// </summary>
    [JsonPropertyName("terminal_status")]
    public string TerminalStatus { get; set; } = string.Empty;

    /// <summary>Presentation-only source layout: monolithic | bare_metal | mixed.</summary>
    [JsonPropertyName("layout")]
    public string Layout { get; set; } = string.Empty;

    /// <summary>Per-source-stem series line counts as consumed by this run.</summary>
    [JsonPropertyName("source_positions")]
    public Dictionary<string, long> SourcePositions { get; set; } = new();

    [JsonPropertyName("unparsed_lines")]
    public long UnparsedLines { get; set; }

    [JsonPropertyName("hintless_http_detailed_lines")]
    public long HintlessHttpDetailedLines { get; set; }

    [JsonPropertyName("skipped_fallback_lines")]
    public long SkippedFallbackLines { get; set; }

    [JsonPropertyName("invalid_encoding_lines")]
    public long InvalidEncodingLines { get; set; }

    [JsonPropertyName("recognized_ignored_lines")]
    public long RecognizedIgnoredLines { get; set; }

    [JsonPropertyName("incomplete_final_records")]
    public long IncompleteFinalRecords { get; set; }

    [JsonPropertyName("riot_hosts_processed")]
    public long RiotHostsProcessed { get; set; }

    [JsonPropertyName("riot_hosts_mapped")]
    public long RiotHostsMapped { get; set; }

    [JsonPropertyName("files_with_errors")]
    public List<string> FilesWithErrors { get; set; } = new();

    /// <summary>
    /// How many files in <see cref="FilesWithErrors"/> this pass left with records it did not read. A
    /// rotated log the processor read up to a damaged or unfinished part is not counted: its position
    /// moves past that log, keeping the records read before the problem.
    /// </summary>
    [JsonPropertyName("files_left_unread")]
    public int FilesLeftUnread { get; set; }

    /// <summary>
    /// How many of <see cref="FilesLeftUnread"/> are logs the app has no permission to look at or open,
    /// or symbolic links whose status could not be read.
    /// </summary>
    [JsonPropertyName("refused_files_left_unread")]
    public int RefusedFilesLeftUnread { get; set; }

    /// <summary>
    /// True when a partial run saved no entry and could not open a current log it has no permission for.
    /// The live monitor then tries again without a new line in any log.
    /// </summary>
    [JsonPropertyName("saved_nothing_beside_refused_log")]
    public bool SavedNothingBesideRefusedLog { get; set; }

    /// <summary>
    /// The database error that stopped the run; null when none did. The processor stops reading every
    /// source at it, so a partial run that carries one fails with this error.
    /// </summary>
    [JsonPropertyName("database_error")]
    public string? DatabaseError { get; set; }
}

/// <summary>What an import pass left unread of a datasource's logs. It decides what a removal may do next.</summary>
public enum LogReadOutcome
{
    /// <summary>The pass read every log it handles to the end.</summary>
    EveryLogRead,

    /// <summary>Every log the pass left unread is one the app has no permission for, or a symbolic link whose status could not be read.</summary>
    OnlyRefusedLogsLeft,

    /// <summary>
    /// The pass failed or was canceled, left a log unread for another reason, did not find a log series read before,
    /// or did not run because the log's start is not set.
    /// </summary>
    SomethingElseLeft
}

public sealed class LogProcessingBatchState
{
    public required int ChildCount { get; init; }
    /// <summary>The datasources without a start position when the batch began; the batch reads them from line 1.</summary>
    public IReadOnlyList<string> StartUnsetDatasources { get; init; } = [];
    public int CompletedChildren { get; set; }
    public long EntriesProcessed { get; set; }
    public long LinesProcessed { get; set; }
    public long TotalLines { get; set; }
    public long BytesProcessed { get; set; }
    public long TotalBytes { get; set; }
    public long CurrentEntriesProcessed { get; set; }
    public long CurrentLinesProcessed { get; set; }
    public long CurrentTotalLines { get; set; }
    public long CurrentBytesProcessed { get; set; }
    public long CurrentTotalBytes { get; set; }
    public double PercentComplete { get; set; }
    public string? FailedDatasourceName { get; set; }
    /// <summary>Every datasource whose run failed, in order; the first also sets <see cref="FailedDatasourceName"/>.</summary>
    public List<string> FailedDatasourceNames { get; } = new();
    /// <summary>The processor's "path: reason" entries for the files that had errors in this batch.</summary>
    public List<string> FailedFiles { get; } = new();

    /// <summary>The database error that stopped the first failed child, named on the batch's failure.</summary>
    public string? DatabaseError { get; set; }

    /// <summary>The refusal key and context that stopped the first failed child, when it failed with one.</summary>
    public RunWarning? FailureReason { get; set; }
}
