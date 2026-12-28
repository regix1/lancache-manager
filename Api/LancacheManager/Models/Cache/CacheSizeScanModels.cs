// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
namespace LancacheManager.Models;

/// <summary>
/// SignalR event payload emitted when a cache file scan (Rust cache_size binary) starts.
/// </summary>
public record CacheSizeScanStarted(
    string StageKey,
    Guid OperationId,
    Dictionary<string, object?>? Context = null);

/// <summary>
/// SignalR event payload emitted while the cache file scan walks the cache directories
/// and runs the deletion-speed calibration tests.
/// </summary>
public record CacheSizeScanProgress(
    Guid OperationId,
    string Status,
    string StageKey,
    double PercentComplete,
    long DirectoriesScanned,
    long TotalDirectories,
    long TotalFiles,
    long TotalBytes,
    Dictionary<string, object?>? Context = null);

/// <summary>
/// SignalR event payload emitted when a cache file scan operation completes.
/// A scan can be canceled from its card, so <c>Canceled</c> travels on the wire: without it the
/// frontend reads the run as a failure and paints the card red. <c>Status</c> is derived from it.
/// </summary>
public record CacheSizeScanComplete(
    bool Success,
    Guid OperationId,
    string StageKey,
    long TotalFiles,
    long TotalBytes,
    string? FormattedSize = null,
    string? Error = null,
    Dictionary<string, object?>? Context = null,
    bool Canceled = false) : IOperationComplete
{
    Guid? IOperationComplete.OperationId => OperationId;
    OperationStatus IOperationComplete.Status => Canceled
        ? OperationStatus.Canceled
        : (Success ? OperationStatus.Completed : OperationStatus.Failed);
}
