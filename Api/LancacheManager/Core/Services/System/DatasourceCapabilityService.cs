// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Configuration;
using LancacheManager.Infrastructure.Utilities;

namespace LancacheManager.Core.Services;

/// <summary>
/// Computes per-datasource capabilities from disk evidence and enforces them at the
/// mutating chokepoints. Destructive operations must revalidate HERE immediately before
/// mutation (evidence can change between queueing and execution), and multi-datasource
/// operations fail closed when ANY targeted datasource lacks the capability.
/// </summary>
public class DatasourceCapabilityService
{
    private readonly DatasourceService _datasourceService;

    public DatasourceCapabilityService(DatasourceService datasourceService)
    {
        _datasourceService = datasourceService;
    }

    /// <summary>
    /// Capabilities for one datasource, computed from the sources on disk right now. A log mount that does not
    /// answer the listing ends the call with the mount's 503, so no caller waits on it longer than one limit.
    /// </summary>
    public DatasourceCapabilities GetCapabilities(ResolvedDatasource datasource)
    {
        IReadOnlyList<string> stems = LogMount.Ask(() =>
        {
            datasource.RefreshLogSources();
            return datasource.LogSourceStems;
        }, datasource.LogPath);
        return BuildCapabilities(datasource, stems);
    }

    /// <summary>
    /// Asynchronous capabilities read for one datasource under the log mount's answer limit.
    /// </summary>
    public async Task<DatasourceCapabilities> GetCapabilitiesAsync(
        ResolvedDatasource datasource,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> stems = await LogMount.AskAsync(() =>
        {
            datasource.RefreshLogSources();
            return datasource.LogSourceStems;
        }, datasource.LogPath, cancellationToken);
        return BuildCapabilities(datasource, stems);
    }

    private static DatasourceCapabilities BuildCapabilities(
        ResolvedDatasource datasource,
        IReadOnlyList<string> stems)
    {
        bool hasMonolithic = stems.Contains(LogSourceLayout.MonolithicStem);
        bool hasPerService = stems.Any(LogSourceLayout.IsPerServiceStem);

        // Explicit configuration is authoritative for the key recipe. Auto retains the existing
        // evidence inference and its mixed/unknown default-deny behavior.
        CacheKeyScheme scheme;
        if (datasource.SchemeOverride == DatasourceSchemeOverride.Monolithic)
        {
            scheme = CacheKeyScheme.SupportedMonolithic;
        }
        else if (datasource.SchemeOverride == DatasourceSchemeOverride.BareMetal)
        {
            scheme = CacheKeyScheme.ObservedBareMetal;
        }
        else if (hasMonolithic && hasPerService)
        {
            scheme = CacheKeyScheme.Mixed;
        }
        else if (hasMonolithic)
        {
            scheme = CacheKeyScheme.SupportedMonolithic;
        }
        else if (hasPerService)
        {
            scheme = CacheKeyScheme.ObservedBareMetal;
        }
        else
        {
            scheme = CacheKeyScheme.Unknown;
        }

        bool canUseObjectScopedDiskFeatures = scheme is
            CacheKeyScheme.SupportedMonolithic or CacheKeyScheme.ObservedBareMetal;

        return new DatasourceCapabilities
        {
            DatasourceName = datasource.Name,
            CacheKeyScheme = scheme,
            SchemeOverride = datasource.SchemeOverride,
            DenialReason = canUseObjectScopedDiskFeatures ? null : DenialMessage(datasource.Name),
            CanIngest = stems.Count > 0,
            CanRewriteAllActiveLogs = scheme == CacheKeyScheme.SupportedMonolithic,
            CanInspectCacheStructure = canUseObjectScopedDiskFeatures,
            CanClearWholeCacheRoot = true,
            CanMapLogicalObjects = canUseObjectScopedDiskFeatures,
            // The speed tracker discovers and tails BOTH layouts (the monolithic cachelog and
            // the per-service bare-metal http-detailed files), so any datasource with a single
            // trustworthy layout can be tracked. Unknown/Mixed evidence has no reliable service
            // attribution and stays off.
            CanTrackLiveSpeed = scheme is
                CacheKeyScheme.SupportedMonolithic or CacheKeyScheme.ObservedBareMetal
        };
    }

    /// <summary>
    /// Native key-scheme value selected from the datasource's current log evidence.
    /// Ambiguous or absent evidence is refused rather than silently selecting a recipe.
    /// </summary>
    public string GetKeySchemeWireValue(ResolvedDatasource datasource)
    {
        var capabilities = GetCapabilities(datasource);
        if (!capabilities.CanMapLogicalObjects)
        {
            throw new InvalidOperationException(capabilities.DenialReason);
        }

        return GetSchemeWireValue(capabilities);
    }

    /// <summary>
    /// Effective scheme exposed by the capability API, including denied inferred states.
    /// </summary>
    public static string GetSchemeWireValue(DatasourceCapabilities capabilities)
    {
        return capabilities.CacheKeyScheme switch
        {
            CacheKeyScheme.SupportedMonolithic => LogSourceLayout.LayoutMonolithic,
            CacheKeyScheme.ObservedBareMetal => LogSourceLayout.LayoutBareMetal,
            CacheKeyScheme.Mixed => LogSourceLayout.LayoutMixed,
            CacheKeyScheme.Unknown => "unknown",
            _ => throw new ArgumentOutOfRangeException(
                nameof(capabilities),
                capabilities.CacheKeyScheme,
                "Unknown cache-key scheme")
        };
    }

    /// <summary>Capabilities for a datasource by name, or null when it does not exist.</summary>
    public DatasourceCapabilities? GetCapabilities(string datasourceName)
    {
        var datasource = _datasourceService.GetDatasource(datasourceName);
        return datasource == null ? null : GetCapabilities(datasource);
    }

    /// <summary>Capabilities for every enabled datasource, asked side by side when more than one is enabled.</summary>
    public List<DatasourceCapabilities> GetAllCapabilities()
    {
        return GetAllCapabilitiesAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Asynchronous capabilities read for every enabled datasource, running each datasource's log-mount ask
    /// side by side without blocking pool threads.
    /// </summary>
    public async Task<List<DatasourceCapabilities>> GetAllCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        List<ResolvedDatasource> enabled = _datasourceService.GetDatasources()
            .Where(ds => ds.Enabled)
            .ToList();
        if (enabled.Count == 0)
        {
            return [];
        }

        Task<DatasourceCapabilities>[] tasks = enabled
            .Select(ds => GetCapabilitiesAsync(ds, cancellationToken))
            .ToArray();
        DatasourceCapabilities[] all = await Task.WhenAll(tasks);
        return all.ToList();
    }

    /// <summary>
    /// Names of every enabled datasource, read from configuration without touching any log mount.
    /// </summary>
    public List<string> GetEnabledDatasourceNames()
    {
        return _datasourceService.GetDatasources()
            .Where(ds => ds.Enabled)
            .Select(ds => ds.Name)
            .ToList();
    }

    /// <summary>
    /// Guard for object-scoped mutations that span every datasource. Returns null when
    /// permitted; otherwise a denial naming the first datasource that fails.
    /// </summary>
    public string? CheckAllCanMapLogicalObjects()
    {
        return SelectDenial(GetAllCapabilities());
    }

    /// <summary>
    /// Asynchronous guard for object-scoped mutations that span every datasource, running each
    /// datasource's log-mount ask side by side so slow mounts do not stack past one limit.
    /// </summary>
    public async Task<string?> CheckAllCanMapLogicalObjectsAsync(CancellationToken cancellationToken = default)
    {
        return SelectDenial(await GetAllCapabilitiesAsync(cancellationToken));
    }

    private static string? SelectDenial(List<DatasourceCapabilities> all)
    {
        if (all.Count == 0)
        {
            return "No datasources configured";
        }

        DatasourceCapabilities? blocked = all.FirstOrDefault(c => !c.CanMapLogicalObjects);
        return blocked?.DenialReason;
    }

    private static string DenialMessage(string datasourceName) =>
        $"Datasource '{datasourceName}' has mixed or unknown cache-key evidence, so this feature " +
        "cannot safely select a key scheme. Disk-level game and service operations are not " +
        "available; clearing the whole cache remains available.";
}
