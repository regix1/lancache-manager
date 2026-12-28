// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Configuration;
using LancacheManager.Infrastructure.Platform;

namespace LancacheManager.Core.Services;

internal enum DatasourceOrigin
{
    Legacy,
    Explicit,
    Discovery
}

/// <summary>
/// A candidate datasource pair discovered during bounded auto-discovery traversal, before
/// deduplication. Carries the depth and relative path used to resolve duplicate-name priority.
/// </summary>
internal sealed record DiscoveryCandidate(string Name, string CachePath, string LogPath, int Depth, string RelativePath);

/// <summary>
/// A datasource with resolved absolute paths.
/// </summary>
public class ResolvedDatasource
{
    /// <summary>
    /// Unique name/identifier for this datasource.
    /// </summary>
    public string Name { get; set; } = "default";

    /// <summary>
    /// Resolved absolute path to the cache directory.
    /// </summary>
    public string CachePath { get; set; } = string.Empty;

    /// <summary>
    /// Resolved absolute path to the logs directory.
    /// </summary>
    public string LogPath { get; set; } = string.Empty;

    /// <summary>
    /// Full path to the access.log file.
    /// </summary>
    public string LogFilePath { get; set; } = string.Empty;

    /// <summary>
    /// Whether this datasource is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    internal DatasourceOrigin Origin { get; set; }

    /// <summary>
    /// Configured cache-key scheme selection. Auto keeps the inferred log topology.
    /// </summary>
    public DatasourceSchemeOverride SchemeOverride { get; set; } = DatasourceSchemeOverride.Auto;

    /// <summary>
    /// Whether the cache directory is writable, derived from <see cref="CacheWriteAccess"/> so the two never disagree.
    /// </summary>
    public bool CacheWritable => CacheWriteAccess == DirectoryWriteAccess.Writable;

    /// <summary>
    /// Whether the logs directory is writable, derived from <see cref="LogsWriteAccess"/> so the two never disagree.
    /// </summary>
    public bool LogsWritable => LogsWriteAccess == DirectoryWriteAccess.Writable;

    /// <summary>
    /// Why the cache directory is or is not writable, as the last probe stored it. <see cref="CacheWritable"/> derives
    /// from it, so a refusal can tell a full disk from a permission denial.
    /// </summary>
    public DirectoryWriteAccess CacheWriteAccess { get; set; }

    /// <summary>
    /// Why the logs directory is or is not writable, as the last probe stored it. <see cref="LogsWritable"/> derives
    /// from it.
    /// </summary>
    public DirectoryWriteAccess LogsWriteAccess { get; set; }

    /// <summary>
    /// Whether cache files can be deleted here: the cache directory is writable, or its disk is full. A delete needs
    /// no free space and is how a full disk gets space back, so a clear or a removal runs on a full disk.
    /// </summary>
    public bool CacheFilesRemovable
    {
        get
        {
            // One read: a refresh that stores a new access between two reads would mix two states.
            var access = CacheWriteAccess;
            return FilesRemovable(access == DirectoryWriteAccess.Writable, access);
        }
    }

    /// <summary>
    /// The rule behind <see cref="CacheFilesRemovable"/>, for the removal routes' check that probes the cache folder
    /// without a datasource.
    /// </summary>
    internal static bool FilesRemovable(bool writable, DirectoryWriteAccess access) =>
        writable || access == DirectoryWriteAccess.DiskFull;

    /// <summary>
    /// Presentation-only source layout: monolithic | bare_metal | mixed. Derived from the
    /// stems on disk at the last refresh; never drives capability decisions by itself.
    /// </summary>
    public string Layout { get; set; } = LogSourceLayout.LayoutMonolithic;

    /// <summary>
    /// Logical source stems present at the last refresh (access.log, steam-access.log, ...).
    /// </summary>
    public IReadOnlyList<string> LogSourceStems { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Current (non-rotated) file paths for every source stem at the last refresh.
    /// LogFilePath above stays the legacy access.log path.
    /// </summary>
    public IReadOnlyList<string> LogFilePaths { get; set; } = Array.Empty<string>();

    private readonly object _refreshLock = new();

    /// <summary>
    /// The log directory exactly as configured, before any bare-metal http/ descent.
    /// </summary>
    public string ConfiguredLogPath { get; set; } = string.Empty;

    /// <summary>
    /// Re-enumerates the source stems on disk from the configured root and returns them, or null when a listing
    /// failed, so a caller that stores or confirms something does not take unread logs for missing ones.
    /// </summary>
    public IReadOnlyList<string>? RefreshLogSources()
    {
        lock (_refreshLock)
        {
            var root = string.IsNullOrEmpty(ConfiguredLogPath) ? LogPath : ConfiguredLogPath;
            var resolvedDir = LogSourceLayout.ResolveAccessLogDirectory(
                root, out HashSet<string> foundStems, out bool read);
            if (!string.Equals(resolvedDir, LogPath, StringComparison.Ordinal))
            {
                LogPath = resolvedDir;
                LogFilePath = Path.Combine(resolvedDir, "access.log");
            }

            List<string> stems = foundStems
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            LogSourceStems = stems;
            Layout = LogSourceLayout.DeriveLayout(stems);
            LogFilePaths = stems
                .Select(stem => Path.Combine(LogPath, stem))
                .Where(File.Exists)
                .ToList();
            return read ? stems : null;
        }
    }
}
