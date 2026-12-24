using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Middleware;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services.EpicMapping;

public partial class EpicMappingService
{
    /// <summary>
    /// Well-known Epic content that lives on the CDN but is not in the games catalog
    /// (e.g., the Epic Games Launcher itself updates via a separate URL prefix).
    /// Seeded into the CDN pattern table so the resolver labels them correctly instead
    /// of leaving thousands of launcher chunks as Unknown.
    /// </summary>
    private static readonly (string AppId, string Name, string ChunkBaseUrl)[] _wellKnownNonGamePatterns =
    {
        ("UnrealEngineLauncher", "Epic Games Launcher", "/Builds/UnrealEngineLauncher/")
    };

    /// <summary>
    /// Ensure well-known non-game Epic CDN patterns exist in the DB. The Epic catalog API
    /// never publishes these (the launcher isn't a game), so we seed them locally.
    /// Idempotent - safe to call on every resolve.
    /// </summary>
    public async Task EnsureWellKnownPatternsAsync(CancellationToken cancellationToken = default)
    {
        using var db = _dbContextFactory.CreateDbContext();
        var now = DateTime.UtcNow;
        var addedPatterns = 0;
        var addedMappings = 0;

        foreach (var (appId, name, chunkBaseUrl) in _wellKnownNonGamePatterns)
        {
            bool hasPattern = await db.EpicCdnPatterns.AnyAsync(p => p.ChunkBaseUrl == chunkBaseUrl, cancellationToken);
            if (!hasPattern)
            {
                db.EpicCdnPatterns.Add(new EpicCdnPattern
                {
                    AppId = appId,
                    Name = name,
                    CdnHost = string.Empty,
                    ChunkBaseUrl = chunkBaseUrl,
                    DiscoveredAtUtc = now,
                    LastSeenAtUtc = now
                });
                addedPatterns++;
            }

            bool hasMapping = await db.EpicGameMappings.AnyAsync(m => m.AppId == appId, cancellationToken);
            if (!hasMapping)
            {
                db.EpicGameMappings.Add(new EpicGameMapping
                {
                    AppId = appId,
                    Name = name,
                    DiscoveredAtUtc = now,
                    LastSeenAtUtc = now,
                    DiscoveredByHash = string.Empty,
                    Source = "system"
                });
                addedMappings++;
            }
        }

        if (addedPatterns + addedMappings > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Seeded Epic non-game catalog: {Patterns} pattern(s), {Mappings} mapping(s)",
                addedPatterns, addedMappings);
        }
    }

    /// <summary>
    /// Merge a list of owned games into the persistent mapping.
    /// Called after successful Epic login when get-owned-games returns.
    /// </summary>
    public async Task<MergeResult> MergeOwnedGamesAsync(
        List<OwnedGame> games,
        string sessionIdHash,
        string source = "prefill-login",
        CancellationToken cancellationToken = default)
    {
        using var db = _dbContextFactory.CreateDbContext();

        var result = new MergeResult();
        var now = DateTime.UtcNow;

        var existingMappings = await db.EpicGameMappings
            .ToDictionaryAsync(m => m.AppId, cancellationToken);

        _logger.LogDebug("Loaded {Count} existing Epic game mappings for merge comparison", existingMappings.Count);

        foreach (var game in games)
        {
            if (string.IsNullOrWhiteSpace(game.AppId))
                continue;

            if (existingMappings.TryGetValue(game.AppId, out var existing))
            {
                var changed = false;
                if (!string.IsNullOrWhiteSpace(game.Name) && existing.Name != game.Name)
                {
                    existing.Name = game.Name;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(game.ImageUrl) && existing.ImageUrl != game.ImageUrl)
                {
                    _logger.LogInformation("Updating ImageUrl for {AppId} ({Name}): {OldUrl} -> {NewUrl}",
                        game.AppId, game.Name, existing.ImageUrl ?? "null", game.ImageUrl);
                    existing.ImageUrl = game.ImageUrl;
                    changed = true;
                }

                // Only update LastSeenAtUtc when it's more than 1 hour old to reduce unnecessary DB writes.
                // Seeing a game again is not a change to it, so the touch does not count the game as updated.
                if ((now - existing.LastSeenAtUtc).TotalHours >= 1)
                {
                    existing.LastSeenAtUtc = now;
                }

                if (changed)
                    result.UpdatedGames++;
                else
                    result.UnchangedGames++;
            }
            else
            {
                var mapping = new EpicGameMapping
                {
                    AppId = game.AppId,
                    // a catalog read that failed or had no title leaves the name empty; the Epic id stands in
                    Name = string.IsNullOrWhiteSpace(game.Name) ? game.AppId : game.Name,
                    ImageUrl = game.ImageUrl,
                    DiscoveredAtUtc = now,
                    LastSeenAtUtc = now,
                    DiscoveredByHash = sessionIdHash,
                    Source = source
                };
                db.EpicGameMappings.Add(mapping);
                existingMappings[game.AppId] = mapping;
                result.NewGames++;
                _logger.LogTrace("New Epic game discovered: {AppId} = {Name}", game.AppId, game.Name);
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        result.TotalGames = existingMappings.Count;

        return result;
    }

    /// <summary>
    /// Get all known Epic game mappings from the database.
    /// </summary>
    public async Task<List<EpicGameMapping>> GetAllMappingsAsync(CancellationToken cancellationToken = default)
    {
        using var db = _dbContextFactory.CreateDbContext();
        return await db.EpicGameMappings
            .AsNoTracking()
            .OrderBy(m => m.Name)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get mapping statistics (total games, last updated, etc.)
    /// </summary>
    public async Task<EpicMappingStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        using var db = _dbContextFactory.CreateDbContext();
        var mappings = db.EpicGameMappings;

        if (!await mappings.AnyAsync(cancellationToken))
        {
            return new EpicMappingStats
            {
                CdnPatterns = await db.EpicCdnPatterns.CountAsync(cancellationToken)
            };
        }

        return new EpicMappingStats
        {
            TotalGames = await mappings.CountAsync(cancellationToken),
            LastUpdatedUtc = await mappings.MaxAsync(m => m.LastSeenAtUtc, cancellationToken),
            OldestGameUtc = await mappings.MinAsync(m => m.DiscoveredAtUtc, cancellationToken),
            DistinctSources = await mappings.Select(m => m.Source).Distinct().CountAsync(cancellationToken),
            CdnPatterns = await db.EpicCdnPatterns.CountAsync(cancellationToken)
        };
    }

    /// <summary>
    /// Re-fetches catalog metadata for all known Epic games and updates ImageUrl if changed.
    /// Called during periodic catalog refresh to keep images current.
    /// </summary>
    public async Task<int> PropagateGameImagesAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        using var db = _dbContextFactory.CreateDbContext();

        // Get all games that could benefit from an image refresh
        List<EpicGameMapping> games = await db.EpicGameMappings.AsNoTracking().ToListAsync(cancellationToken);
        if (games.Count == 0) return 0;

        _logger.LogDebug("Refreshing images for {Count} Epic games", games.Count);

        // Only process games that have an image URL - filter before bulk-querying downloads
        var epicGamesNeedingImages = games.Where(g => !string.IsNullOrEmpty(g.ImageUrl)).ToList();
        if (epicGamesNeedingImages.Count == 0) return 0;

        // Bulk-query ALL downloads for ALL relevant AppIds at once - eliminates N+1 pattern
        var allAppIds = epicGamesNeedingImages.Select(g => g.AppId).ToList();
        var allDownloads = await db.Downloads
            .Where(d => d.EpicAppId != null && allAppIds.Contains(d.EpicAppId))
            .ToListAsync(cancellationToken);

        // Build per-game lookup for O(1) access inside the loop
        var downloadsByApp = allDownloads
            .GroupBy(d => d.EpicAppId!)
            .ToDictionary(g => g.Key, g => g.ToList());

        var updated = 0;
        foreach (var game in epicGamesNeedingImages)
        {
            if (cancellationToken.IsCancellationRequested) break;

            try
            {
                // We don't have namespace/catalogItemId stored in EpicGameMappings,
                // so we can't call the catalog API per-game directly.
                // Instead, images are already refreshed during GetOwnedGamesAsync()
                // which is called in RefreshCatalogAsync(). This method serves as
                // a secondary pass to update any downloads that reference these images.
                // For now, just ensure all Downloads with EpicAppId get the current ImageUrl.

                if (!downloadsByApp.TryGetValue(game.AppId, out var gameDownloads))
                    continue;

                // Filter in-memory: only downloads whose GameImageUrl differs from this game's ImageUrl
                var staleDownloads = gameDownloads
                    .Where(d => d.GameImageUrl != game.ImageUrl)
                    .ToList();

                if (staleDownloads.Count > 0)
                {
                    _logger.LogInformation("Propagating Epic image to {Count} downloads: EpicAppId={AppId}, ImageUrl={Url}",
                        staleDownloads.Count, game.AppId, game.ImageUrl);
                }

                foreach (var download in staleDownloads)
                {
                    download.GameImageUrl = game.ImageUrl;
                    updated++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to refresh image for Epic game {AppId}", game.AppId);
            }
        }

        if (updated > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Updated {Count} download image URLs from Epic game mappings", updated);
        }

        return updated;
    }

    /// <summary>
    /// Public method for on-demand image URL refresh. Called by GameImagesController
    /// when user clicks "Refresh game banners". Lighter than full RefreshCatalogAsync -
    /// only re-fetches owned games (which updates ImageUrl via GetBestImageUrl) and
    /// propagates to Downloads table.
    /// </summary>
    /// <returns>
    /// How many image URLs were updated. Zero when nothing needed updating, when nobody is signed in and
    /// when another login replaced this one during the token refresh. A failed read and a refused saved
    /// login throw, so the caller can warn.
    /// </returns>
    public async Task<int> RefreshImagesAsync(CancellationToken cancellationToken = default)
    {
        if (!_isAuthenticated || _currentTokens == null)
        {
            _logger.LogWarning("Cannot refresh image URLs - not authenticated");
            return 0;
        }

        // Refresh token if expired
        if (_currentTokens.ExpiresAt <= DateTime.UtcNow)
        {
            _logger.LogInformation("Access token expired, refreshing before image URL update...");
            // Read before the token it guards: a login saved after this line moves the version, so a refusal of the older
            // token never clears it.
            long version = _authStorage.GetIntegrationSnapshot().Version;
            // The release check refuses the write once a logout began, so a cleared record never gets a refresh token back.
            var releaseVersion = _authStorage.IntegrationReleaseVersion;
            var refreshedAccountId = _currentTokens.AccountId;
            try
            {
                EpicOAuthTokens tokens = await _epicApiClient.RefreshTokenAsync(_currentTokens.RefreshToken, cancellationToken);
                _authStorage.UpdateAuthData(stored =>
                {
                    // a sign-in saved a different login during the token call; its tokens stay
                    if (stored.AccountId != refreshedAccountId) IntegrationLease.Refuse("login-in-progress");
                    stored.RefreshToken = tokens.RefreshToken;
                    stored.DisplayName = tokens.DisplayName;
                    stored.AccountId = tokens.AccountId;
                    stored.LastAuthenticated = DateTime.UtcNow;
                }, expectedReleaseVersion: releaseVersion);
                _currentTokens = tokens;
                _logger.LogInformation("Token refreshed successfully");
            }
            catch (ValidationException ex)
            {
                _logger.LogWarning(ex, "Saved Epic refresh token was rejected during image URL refresh");
                bool signedOut = _authStorage.TryInvalidateAuth(version, DropSignIn);
                if (signedOut) await _notifications.NotifyAdminAsync(SignalREvents.EpicAuthStatusChanged);
                throw;
            }
            // the write was refused because another login or a logout replaced this one; its tokens stay
            catch (ConflictException)
            {
                return 0;
            }
        }

        // Re-fetch owned games (this calls GetBestImageUrl which selects correct landscape images)
        _logger.LogInformation("Fetching owned games from Epic catalog...");
        (List<OwnedGame> games, int failedGames) = await _epicApiClient.GetOwnedGamesAsync(_currentTokens.AccessToken, static (_, _) => Task.CompletedTask, cancellationToken);
        _logger.LogInformation("Got {Count} games from Epic catalog", games.Count);

        if (games.Count == 0)
        {
            _logger.LogWarning("No games returned from Epic catalog");
            return 0;
        }

        // Log a sample of image URLs for diagnosis
        foreach (var game in games.Take(5))
        {
            _logger.LogInformation("Sample game: {Name} ({AppId}) -> ImageUrl: {Url}",
                game.Name, game.AppId, game.ImageUrl ?? "NULL");
        }

        // Merge into DB (updates ImageUrl where changed)
        var sessionHash = CryptoUtils.ComputeAnonymousHash("image-refresh");
        MergeResult result = await MergeOwnedGamesAsync(games, sessionHash, "image-refresh", cancellationToken);
        _logger.LogInformation("Merge result: {New} new, {Updated} updated, {Unchanged} unchanged",
            result.NewGames, result.UpdatedGames, result.UnchangedGames);

        // Also propagate to Downloads table
        int imageUpdates = await PropagateGameImagesAsync(_currentTokens.AccessToken, cancellationToken);
        _logger.LogInformation("Propagated {Count} image URLs to Downloads table", imageUpdates);

        var totalUpdated = result.NewGames + result.UpdatedGames;

        // Notify frontend of image updates
        await _notifications.NotifyAllAsync(SignalREvents.EpicGameMappingsUpdated, new
        {
            totalGames = result.TotalGames,
            newGames = result.NewGames,
            updatedGames = result.UpdatedGames,
            lastUpdatedUtc = DateTime.UtcNow,
            source = "image-refresh"
        });

        _logger.LogInformation("=== RefreshImageUrlsAsync END === Updated {Count} games", totalUpdated);

        if (failedGames > 0)
        {
            throw new InvalidOperationException($"Epic catalog reads failed for {failedGames} game(s)");
        }

        return totalUpdated;
    }

    /// <summary>
    /// Search games by name (case-insensitive partial match).
    /// </summary>
    public async Task<List<EpicGameMapping>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        using var db = _dbContextFactory.CreateDbContext();
        var lowerQuery = query.ToLowerInvariant();
        return await db.EpicGameMappings
            .AsNoTracking()
            .Where(m => m.Name.ToLower().Contains(lowerQuery) || m.AppId.ToLower().Contains(lowerQuery))
            .OrderBy(m => m.Name)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Merge CDN patterns into the persistent mapping.
    /// Called after get-cdn-info returns from the daemon.
    /// </summary>
    public async Task MergeCdnPatternsAsync(List<CdnInfo> cdnInfos, CancellationToken cancellationToken = default)
    {
        if (cdnInfos.Count == 0) return;

        using var db = _dbContextFactory.CreateDbContext();
        var now = DateTime.UtcNow;

        var existingPatterns = await db.EpicCdnPatterns
            .ToDictionaryAsync(p => p.ChunkBaseUrl, cancellationToken);

        var newCount = 0;
        var updatedCount = 0;
        var skippedCount = 0;

        foreach (var info in cdnInfos)
        {
            if (string.IsNullOrWhiteSpace(info.ChunkBaseUrl)) continue;

            // An empty AppId is not an Epic identity. GamesOnDiskCalculator.GetDownloadGameKey
            // buckets an empty EpicAppId as a named game, while the detection and persistence
            // layers test the column against null and would bucket the same row as Epic. The
            // daemon's get-cdn-info reply leaves AppId at its empty default when it reports a
            // chunk URL with no app attached, so drop the entry here: a pattern with no id
            // resolves to no game mapping anyway, and letting it through stamps the empty value
            // onto every download whose URL it matches.
            if (string.IsNullOrWhiteSpace(info.AppId))
            {
                skippedCount++;
                continue;
            }

            if (existingPatterns.TryGetValue(info.ChunkBaseUrl, out var existing))
            {
                existing.LastSeenAtUtc = now;
                if (!string.IsNullOrWhiteSpace(info.Name))
                    existing.Name = info.Name;
                updatedCount++;
            }
            else
            {
                var newPattern = new EpicCdnPattern
                {
                    AppId = info.AppId,
                    // the daemon sends no title for a game Epic no longer lists; the Epic id stands in
                    Name = string.IsNullOrWhiteSpace(info.Name) ? info.AppId : info.Name,
                    CdnHost = info.CdnHost,
                    ChunkBaseUrl = info.ChunkBaseUrl,
                    DiscoveredAtUtc = now,
                    LastSeenAtUtc = now
                };
                db.EpicCdnPatterns.Add(newPattern);
                existingPatterns[info.ChunkBaseUrl] = newPattern;
                newCount++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        if (skippedCount > 0)
        {
            _logger.LogWarning(
                "Epic CDN pattern merge skipped {Skipped} entries that carried a chunk URL but no app id",
                skippedCount);
        }

        _logger.LogInformation(
            "Epic CDN pattern merge: {New} new, {Updated} updated, {Total} total",
            newCount, updatedCount, newCount + updatedCount + (existingPatterns.Count - updatedCount));
    }
}
