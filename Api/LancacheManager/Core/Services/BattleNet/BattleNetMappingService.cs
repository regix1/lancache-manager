// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services.BattleNet;

/// <summary>
/// Re-maps EXISTING Blizzard/Battle.net downloads to game names by parsing the TACT
/// CDN-path / product segment out of <c>Downloads.LastUrl</c> (<c>/tpr/&lt;seg&gt;/</c>).
///
/// Mirrors Epic's <c>ResolveEpicDownloadsAsync</c> (string-match on <c>LastUrl</c>, no
/// app-id column dependency). Unlike Steam PICS / Epic OAuth this needs no account, no
/// API, and no login - the catalog is the static, single-sourced
/// <c>tact_products.json</c> embedded from the rust-processor (the SAME file the Rust
/// <c>log_processor</c> compiles in via <c>include_str!</c>), so the inline-ingest naming
/// and this re-map can never drift.
///
/// Resolution for a <c>/tpr/&lt;seg&gt;/</c> segment (lowercased): products[seg] -> game;
/// else aliases[seg] -> the product code of a CDN path that differs from its product slug,
/// named by products[code]; else if seg in shared -> sharedLabel; else unresolved
/// (GameName left NULL). SteamAppId is always left NULL (Blizzard has no integer app id).
/// </summary>
public class BattleNetMappingService
{
    private const string CatalogResourceName = "LancacheManager.tact_products.json";

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ISignalRNotificationService _notifications;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly ILogger<BattleNetMappingService> _logger;
    private readonly Lazy<TactCatalog> _catalog;
    private readonly SemaphoreSlim _resolveGate = new(1, 1);
    private UnmatchedResolveScan? _lastUnmatchedScan;

    public BattleNetMappingService(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ISignalRNotificationService notifications,
        IUnifiedOperationTracker operationTracker,
        ILogger<BattleNetMappingService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _notifications = notifications;
        _operationTracker = operationTracker;
        _logger = logger;
        _catalog = new Lazy<TactCatalog>(LoadCatalog);
    }

    /// <summary>
    /// Re-maps existing Blizzard downloads with no GameName by resolving the TACT segment
    /// from LastUrl. Sets GameName (game display name or the shared label), leaves
    /// SteamAppId NULL, persists, and emits <see cref="SignalREvents.DownloadsRefresh"/> so the
    /// renamed rows are re-pulled. Returns the number of downloads that were resolved.
    /// </summary>
    public async Task<int> ResolveDownloadsAsync(RunNotice notice, CancellationToken cancellationToken = default)
    {
        await _resolveGate.WaitAsync(cancellationToken);
        try
        {
            await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            // The SQL form of BannerSource.NormalizeService's Blizzard test (`blizzard-eu`,
            // `battlenet` and `battle.net` are Blizzard too).
            const string blizzardServicePattern = "%blizzard%";
            const string battleServicePattern = "%battle%";

            // Summarize the candidates before loading them: the log pass calls this after every run,
            // and on a cache with no Blizzard traffic there is never anything to name. An active
            // download's end moves on every pass, so only inactive candidates contribute an end; the
            // final URL of a session that ended is still examined once.
            var candidates = await db.Downloads
                .Where(d => (EF.Functions.Like(d.Service, blizzardServicePattern)
                             || EF.Functions.Like(d.Service, battleServicePattern))
                            && d.GameName == null
                            && d.LastUrl != null)
                .GroupBy(d => 1)
                .Select(g => new
                {
                    Count = g.Count(),
                    InactiveCount = g.Sum(d => d.IsActive ? 0 : 1),
                    MaxId = g.Max(d => d.Id),
                    IdSum = g.Sum(d => d.Id),
                    MaxInactiveEnd = g.Max(d => d.IsActive ? (DateTime?)null : d.EndTimeUtc)
                })
                .SingleOrDefaultAsync(cancellationToken);

            var unresolvedCount = candidates?.Count ?? 0;

            if (unresolvedCount == 0)
            {
                _logger.LogInformation("No unnamed Blizzard downloads with a LastUrl to resolve");
                return 0;
            }

            var scan = new UnmatchedResolveScan(
                unresolvedCount,
                candidates!.InactiveCount,
                candidates.MaxId,
                candidates.IdSum,
                candidates.MaxInactiveEnd,
                0,
                null);
            if (_lastUnmatchedScan == scan)
            {
                _logger.LogDebug("Blizzard resolver skipped an unchanged unmatched scan");
                return 0;
            }

            var unresolvedDownloads = await db.Downloads
                .Where(d => (EF.Functions.Like(d.Service, blizzardServicePattern)
                             || EF.Functions.Like(d.Service, battleServicePattern))
                            && d.GameName == null
                            && d.LastUrl != null)
                .ToListAsync(cancellationToken);

            if (unresolvedDownloads.Count == 0)
            {
                // A concurrent ingest pass can name the last candidate between the count and this load.
                return 0;
            }

            var matches = new List<(Download Download, TactResolution Resolution)>();
            var unmatchedSampleLogged = false;
            foreach (var download in unresolvedDownloads)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(download.LastUrl))
                {
                    continue;
                }

                var segment = ExtractTactSegment(download.LastUrl);
                if (segment == null)
                {
                    var rootSegment = ExtractCdnPathRootSegment(download.LastUrl);
                    if (rootSegment != null
                        && _catalog.Value.Resolve(rootSegment).Kind != TactResolutionKind.Unknown)
                    {
                        segment = rootSegment;
                    }
                }

                if (segment == null)
                {
                    continue;
                }

                var resolution = _catalog.Value.Resolve(segment);
                if (resolution.Kind == TactResolutionKind.Unknown)
                {
                    if (!unmatchedSampleLogged)
                    {
                        _logger.LogWarning(
                            "Unmapped Blizzard CDN path '{Segment}' (sample url: '{Url}')",
                            segment,
                            download.LastUrl);
                        unmatchedSampleLogged = true;
                    }

                    continue;
                }

                matches.Add((download, resolution));
            }

            if (matches.Count == 0)
            {
                _lastUnmatchedScan = scan;
                _logger.LogInformation("No unnamed Blizzard downloads matched the embedded TACT catalog");
                return 0;
            }

            var processed = 0;
            var resolvedCount = 0;
            var lastReportedBucket = -1;
            Dictionary<string, object?> Context(string? errorDetail = null) =>
                new()
                {
                    ["processed"] = processed,
                    ["total"] = matches.Count,
                    ["mapped"] = resolvedCount,
                    ["errorDetail"] = errorDetail,
                };

            await using var reporter = new MappingOperationReporter(
                _notifications,
                _operationTracker,
                MappingOperations.BattleNet,
                notice,
                _logger,
                cancellationToken: cancellationToken);
            await reporter.StartAsync(Context());

            try
            {
                foreach (var (download, resolution) in matches)
                {
                    reporter.Token.ThrowIfCancellationRequested();
                    download.GameName = resolution.Name;
                    download.BattleNetAppId = resolution.ProductCode;
                    resolvedCount++;

                    processed++;
                    var bucket = processed * 20 / matches.Count;
                    if (bucket > lastReportedBucket || processed == matches.Count)
                    {
                        lastReportedBucket = bucket;
                        await reporter.ReportAsync(
                            processed * 90.0 / matches.Count,
                            "signalr.battleNetMapping.resolving",
                            Context());
                    }
                }

                await reporter.ReportAsync(
                    95,
                    "signalr.battleNetMapping.saving",
                    Context());
                while (true)
                {
                    try
                    {
                        await db.SaveChangesAsync(reporter.Token);
                        break;
                    }
                    catch (DbUpdateConcurrencyException ex)
                    {
                        // The one-time download-history merge can delete a loaded row in the background.
                        // That row stays deleted and the rest are saved again; every retry has at least
                        // one fewer tracked row.
                        foreach (var entry in ex.Entries)
                        {
                            entry.State = EntityState.Detached;
                        }

                        resolvedCount -= ex.Entries.Count;
                        _logger.LogInformation(
                            "Blizzard resolve: {Count} download(s) were merged or removed before the save; saving the rest",
                            ex.Entries.Count);
                    }
                }

                _lastUnmatchedScan = null;
                await _notifications.NotifyAllAsync(SignalREvents.DownloadsRefresh, new SignalRNotifications.HistoryRefresh());
                await _notifications.NotifyAllAsync(SignalREvents.DownloadHistoryChanged);
                await reporter.CompleteAsync(success: true, context: Context());

                return resolvedCount;
            }
            catch (OperationCanceledException)
            {
                await reporter.CompleteAsync(
                    success: false,
                    canceled: true,
                    context: Context());
                throw;
            }
            catch (Exception ex)
            {
                await reporter.CompleteAsync(
                    success: false,
                    error: ex.Message,
                    context: Context(ex.Message));
                throw;
            }
        }
        finally
        {
            _resolveGate.Release();
        }
    }

    /// <summary>
    /// Parse the TACT CDN-path / product segment from a Blizzard CDN URL
    /// (<c>/tpr/&lt;seg&gt;/...</c>). C# port of the Rust <c>extract_tact_product</c>.
    /// Returns the lowercased segment, or null if the URL has no <c>/tpr/&lt;segment&gt;</c>.
    /// </summary>
    internal static string? ExtractTactSegment(string url)
    {
        if (string.IsNullOrEmpty(url)) return null;

        var segments = url.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i] == "tpr")
            {
                var seg = segments[i + 1];
                return string.IsNullOrEmpty(seg) ? null : seg.ToLowerInvariant();
            }
        }
        return null;
    }

    /// <summary>
    /// First path segment of a Blizzard CDN URL, lowercased: the CDN path root for
    /// products that publish a non-tpr path (verified against the live cdns configs,
    /// btlr uses <c>cortez/Cerberus-B-Live</c>). Callers must catalog-gate the result;
    /// an arbitrary path also has a first segment.
    /// </summary>
    internal static string? ExtractCdnPathRootSegment(string url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var segments = url.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0 ? null : segments[0].ToLowerInvariant();
    }

    private TactCatalog LoadCatalog()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(CatalogResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded TACT catalog resource '{CatalogResourceName}' not found. " +
                "Verify the EmbeddedResource link in LancacheManager.csproj.");

        var raw = JsonSerializer.Deserialize<RawCatalog>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("Embedded tact_products.json is malformed");

        // Aliases first, then products, so a product slug always wins on collision. An alias maps a
        // CDN path to the product code it belongs to; the name comes from that product.
        var games = new Dictionary<string, (string Code, string Name)>(StringComparer.OrdinalIgnoreCase);
        if (raw.Aliases != null)
        {
            foreach (var kvp in raw.Aliases)
            {
                if (raw.Products == null || !raw.Products.TryGetValue(kvp.Value, out var aliasName))
                    throw new InvalidOperationException(
                        $"Embedded tact_products.json alias '{kvp.Key}' names no product '{kvp.Value}'");
                games[kvp.Key] = (kvp.Value, aliasName);
            }
        }
        if (raw.Products != null)
        {
            foreach (var kvp in raw.Products)
                games[kvp.Key] = (kvp.Key, kvp.Value);
        }

        var shared = new HashSet<string>(raw.Shared ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        return new TactCatalog(
            raw.SharedLabel ?? "Battle.net (shared)",
            raw.SharedCode,
            games,
            shared,
            raw.Products?.Count ?? 0);
    }

    /// <summary>Raw deserialization shape matching tact_products.json.</summary>
    private sealed class RawCatalog
    {
        [JsonPropertyName("sharedLabel")]
        public string? SharedLabel { get; set; }

        /// <summary>The key a shared-path download is stored with; required, so a catalog without it fails at load.</summary>
        [JsonPropertyName("sharedCode")]
        public required string SharedCode { get; set; }

        [JsonPropertyName("products")]
        public Dictionary<string, string>? Products { get; set; }

        [JsonPropertyName("aliases")]
        public Dictionary<string, string>? Aliases { get; set; }

        [JsonPropertyName("shared")]
        public List<string>? Shared { get; set; }
    }

    /// <summary>Parsed, case-insensitive catalog used for resolution (mirrors the Rust Catalog).</summary>
    private sealed class TactCatalog
    {
        private readonly string _sharedLabel;
        private readonly string _sharedCode;
        private readonly Dictionary<string, (string Code, string Name)> _games;
        private readonly HashSet<string> _shared;

        public int ProductCount { get; }

        public TactCatalog(string sharedLabel, string sharedCode, Dictionary<string, (string Code, string Name)> games, HashSet<string> shared, int productCount)
        {
            _sharedLabel = sharedLabel;
            _sharedCode = sharedCode;
            _games = games;
            _shared = shared;
            ProductCount = productCount;
        }

        public TactResolution Resolve(string segment)
        {
            if (_games.TryGetValue(segment, out var game))
                return new TactResolution(TactResolutionKind.Game, game.Name, game.Code);
            if (_shared.Contains(segment))
                return new TactResolution(TactResolutionKind.Shared, _sharedLabel, _sharedCode);
            return new TactResolution(TactResolutionKind.Unknown, null, null);
        }
    }

    private enum TactResolutionKind
    {
        Game,
        Shared,
        Unknown
    }

    private readonly struct TactResolution
    {
        public TactResolutionKind Kind { get; }
        public string? Name { get; }

        /// <summary>Product code of a resolved game (the Battle.net daemon's key), the shared code for a shared path; null for unknown paths.</summary>
        public string? ProductCode { get; }

        public TactResolution(TactResolutionKind kind, string? name, string? productCode)
        {
            Kind = kind;
            Name = name;
            ProductCode = productCode;
        }
    }
}
