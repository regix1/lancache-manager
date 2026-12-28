// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Core.Services;

/// <summary>
/// Games-on-disk freshness baseline. A successful game detection run records current cache
/// mount usage here; the dashboard compares live usage against it to flag the detection
/// summary as out of date. Fully independent of the cache-file scan's baseline: re-running
/// detection re-anchors only this baseline and never touches the Cache Files card.
/// </summary>
public partial class CacheManagementService
{
    private DetectionUsageBaseline? _detectionUsageBaseline;
    private readonly SemaphoreSlim _detectionBaselineLock = new(1, 1);

    private string DetectionBaselineFilePath =>
        Path.Combine(_pathResolver.GetStateDirectory(), "detection_usage_baseline.json");

    /// <summary>
    /// Records current cache mount usage as the games-on-disk freshness baseline.
    /// Called after a successful game detection run. Never throws: a failed capture only
    /// means the staleness flag keeps comparing against the previous baseline.
    /// </summary>
    public async Task CaptureDetectionUsageBaselineAsync()
    {
        try
        {
            var allCachePaths = SelectFullScanCachePaths(
                _datasourceService.GetDatasources(),
                _pathResolver.GetCacheDirectory(),
                _datasourceService.Origin);
            if (allCachePaths.Count == 0)
            {
                _logger.LogWarning("Detection usage baseline capture skipped because no datasource is enabled");
                return;
            }

            var usedBytesByMount = OperatingSystemDetector.IsWindows
                ? null
                : GetCacheMountUsage(allCachePaths);
            long usedBytesTotal;
            if (usedBytesByMount is { Count: > 0 })
            {
                usedBytesTotal = usedBytesByMount.Values.Sum();
            }
            else
            {
                CacheInfo current = await GetCacheInfoAsync();
                if (current.DatasourcesNotAnswering.Count > 0)
                {
                    _logger.LogWarning(
                        "Detection usage baseline capture skipped because the cache disk of {Datasources} did not answer",
                        string.Join(", ", current.DatasourcesNotAnswering));
                    return;
                }

                usedBytesTotal = current.UsedCacheSize;
            }

            var baseline = new DetectionUsageBaseline
            {
                UsedCacheSizeAtDetection = usedBytesTotal,
                UsedCacheSizeByMountAtDetection = usedBytesByMount?.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    CachePathComparer) ?? new Dictionary<string, long>(CachePathComparer),
                CapturedAtUtc = DateTime.UtcNow
            };

            await _detectionBaselineLock.WaitAsync();
            try
            {
                // In-memory readers observe the new baseline even if persistence fails;
                // the next successful detection run retries the file write.
                _detectionUsageBaseline = baseline;

                var options = new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                };
                var json = System.Text.Json.JsonSerializer.Serialize(baseline, options);
                await AtomicFile.ReplaceFileAsync(DetectionBaselineFilePath, json);
            }
            finally
            {
                _detectionBaselineLock.Release();
            }

            _logger.LogInformation(
                "Captured detection usage baseline (usedBytes={UsedBytes}, mounts={MountCount})",
                usedBytesTotal, baseline.UsedCacheSizeByMountAtDetection.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to capture detection usage baseline");
        }
    }

    /// <summary>
    /// True when live cache usage has drifted from the baseline captured at the last
    /// successful game detection run. False when no baseline exists yet, so installs
    /// upgraded before this baseline existed never flag until a detection run records one.
    /// </summary>
    /// <param name="liveUsedCacheSize">
    /// Already-known live used cache size, when the caller has one. When omitted and the
    /// baseline has no per-mount data, current usage is read via <see cref="GetCacheInfoAsync"/>.
    /// </param>
    public async Task<bool> IsDetectionSummaryStaleAsync(long? liveUsedCacheSize = null, CancellationToken cancellationToken = default)
    {
        await LoadDetectionBaselineAsync(cancellationToken);
        var baseline = _detectionUsageBaseline;
        if (baseline == null)
        {
            return false;
        }

        var currentUsedBytesByMount = baseline.UsedCacheSizeByMountAtDetection is { Count: > 0 }
            ? ReadCacheMountUsage(baseline.UsedCacheSizeByMountAtDetection.Keys)
            : null;
        long currentUsedBytes = 0L;
        if (baseline.UsedCacheSizeByMountAtDetection is not { Count: > 0 })
        {
            if (liveUsedCacheSize.HasValue)
            {
                currentUsedBytes = liveUsedCacheSize.Value;
            }
            else
            {
                try
                {
                    CacheInfo current = await GetCacheInfoAsync();
                    if (current.DatasourcesNotAnswering.Count > 0)
                    {
                        return true;
                    }

                    currentUsedBytes = current.UsedCacheSize;
                }
                catch (ServiceUnavailableException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Cache mount did not answer while checking detection summary staleness; marking stale");
                    return true;
                }
            }
        }

        return IsDetectionBaselineStale(baseline, currentUsedBytesByMount, currentUsedBytes);
    }

    /// <summary>
    /// Pure staleness decision: per-mount drift when the baseline recorded mounts,
    /// total-usage drift otherwise. Shares the cache-file scan's drift thresholds.
    /// </summary>
    internal static bool IsDetectionBaselineStale(
        DetectionUsageBaseline? baseline,
        IReadOnlyDictionary<string, long>? currentUsedBytesByMount,
        long liveUsedCacheSize)
    {
        if (baseline == null)
        {
            return false;
        }

        if (baseline.UsedCacheSizeByMountAtDetection is { Count: > 0 })
        {
            return IsAnyMountUsageStale(
                baseline.UsedCacheSizeByMountAtDetection,
                currentUsedBytesByMount);
        }

        return CacheScanStaleCalculator.IsAnyScanStale(
            liveUsedCacheSize,
            baseline.UsedCacheSizeAtDetection);
    }

    private async Task LoadDetectionBaselineAsync(CancellationToken cancellationToken = default)
    {
        await _detectionBaselineLock.WaitAsync(cancellationToken);
        try
        {
            if (_detectionUsageBaseline != null)
            {
                return;
            }

            if (!File.Exists(DetectionBaselineFilePath))
            {
                return;
            }

            var json = await File.ReadAllTextAsync(DetectionBaselineFilePath, cancellationToken);
            var options = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
            };
            _detectionUsageBaseline =
                System.Text.Json.JsonSerializer.Deserialize<DetectionUsageBaseline>(json, options);
        }
        // A canceled caller is not a broken baseline file: logging it as one would send people looking for a fault.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to load detection usage baseline from {FilePath} - staleness stays unflagged until the next detection run",
                DetectionBaselineFilePath);
            _detectionUsageBaseline = null;
        }
        finally
        {
            _detectionBaselineLock.Release();
        }
    }

    /// <summary>
    /// Persisted model for the cache usage recorded at the last successful detection run.
    /// </summary>
    public class DetectionUsageBaseline
    {
        public long UsedCacheSizeAtDetection { get; set; }
        public Dictionary<string, long> UsedCacheSizeByMountAtDetection { get; set; } = new();
        public DateTime CapturedAtUtc { get; set; }
    }
}
