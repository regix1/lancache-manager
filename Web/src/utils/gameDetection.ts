import type { CachedDetectionResponse } from '../contexts/DashboardDataContext/types';
import type { GameCacheInfo, GameDetectionSummary } from '../types';

export const EMPTY_CACHED_DETECTION: CachedDetectionResponse = {
  hasCachedResults: false,
  games: [],
  services: [],
  games_on_disk_bytes: 0,
  games_on_disk_count: 0,
  identified_cache_bytes: 0,
  identified_service_bytes: 0
};

/** Returns true when persisted on-disk totals are present and non-zero. */
function hasOnDiskDetectionData(detection: CachedDetectionResponse | null | undefined): boolean {
  return (
    detection?.hasCachedResults === true &&
    detection.games_on_disk_bytes !== undefined &&
    detection.games_on_disk_bytes > 0
  );
}

/** Games list for on-disk charts — empty when summary totals say nothing is on disk. */
export function getChartGames(
  detection: CachedDetectionResponse | null | undefined
): GameDetectionSummary[] {
  if (!hasOnDiskDetectionData(detection)) {
    return [];
  }

  return detection?.games ?? [];
}

export function buildDetectionLookupMaps(detection: CachedDetectionResponse | null | undefined): {
  byAppId: Map<number, GameDetectionSummary>;
  byKey: Map<string, GameDetectionSummary>;
  byService: Map<
    string,
    { service_name: string; cache_files_found: number; total_size_bytes: number }
  >;
} {
  const byAppId = new Map<number, GameDetectionSummary>();
  const byKey = new Map<string, GameDetectionSummary>();
  const byService = new Map<
    string,
    { service_name: string; cache_files_found: number; total_size_bytes: number }
  >();

  if (detection?.games) {
    for (const game of detection.games) {
      if (game.steam_app_id) {
        byAppId.set(game.steam_app_id, game);
        continue;
      }
      // Two editions can share a title, so a game without an app id is found by its store key
      // within its service.
      const key = game.epic_app_id ?? detectionGameKey(game);
      if (key && game.service) {
        byKey.set(`${game.service.toLowerCase()}:${key}`, game);
      }
    }
  }

  if (detection?.services) {
    for (const svc of detection.services) {
      if (svc.service_name) {
        byService.set(svc.service_name.toLowerCase(), svc);
      }
    }
  }

  return { byAppId, byKey, byService };
}

/** The store key a download's detection row is found by when it has no Steam app id. */
export function downloadGameKey(
  download: Partial<
    Record<'epicAppId' | 'battleNetAppId' | 'riotAppId' | 'xboxAppId', string | null>
  >
): string | null {
  return (
    download.epicAppId ??
    download.battleNetAppId ??
    download.riotAppId ??
    download.xboxAppId ??
    null
  );
}

/** The Blizzard, Riot or Xbox key of a detected game. */
export function detectionGameKey(
  game: Pick<GameCacheInfo, 'battle_net_app_id' | 'riot_app_id' | 'xbox_app_id'>
): string | null {
  return game.battle_net_app_id ?? game.riot_app_id ?? game.xbox_app_id ?? null;
}

/** Returns true when the game has NOT been evicted and occupies disk space. */
export const isActiveGame = (game: GameDetectionSummary): boolean =>
  game.is_evicted !== true && game.total_size_bytes > 0;

interface GamesOnDiskDisplayStats {
  totalSize: number;
  /** Identified bytes attributed to services rather than a named game. */
  serviceSize: number;
  gameCount: number;
  includesEvicted: boolean;
  evictedCount: number;
  isStale: boolean;
}

/**
 * Maps server-computed games-on-disk aggregates for dashboard display.
 * Totals always come from the API — never re-summed on the client.
 */
export function buildGamesOnDiskDisplayStats(
  detection: CachedDetectionResponse | null | undefined,
  options: { showEvictedBadge?: boolean; evictedCount?: number } = {}
): GamesOnDiskDisplayStats | null {
  if (
    !detection?.hasCachedResults ||
    detection.games_on_disk_bytes === undefined ||
    detection.games_on_disk_count === undefined
  ) {
    return null;
  }

  const evictedCount = options.evictedCount ?? 0;
  const showEvictedBadge = options.showEvictedBadge ?? false;

  return {
    totalSize: detection.games_on_disk_bytes,
    serviceSize: detection.identified_service_bytes ?? 0,
    gameCount: detection.games_on_disk_count,
    includesEvicted: showEvictedBadge && evictedCount > 0,
    evictedCount,
    isStale: detection.detection_stale === true
  };
}

interface DetectionResult {
  total_size_bytes: number;
  cache_files_found: number;
}

/**
 * Resolves detection info using a three-tier lookup:
 * 1. Primary: by numeric steamAppId (reliable for Steam)
 * 2. Fallback: by key within the service (Epic app id, Blizzard product code, Riot patchline, Xbox product id)
 * 3. Service fallback: by service name (aggregate service-level disk usage)
 */
export function resolveGameDetection(
  steamAppId: number | undefined | null,
  gameKey: string | undefined | null,
  detectionLookup: Map<number, GameDetectionSummary> | null | undefined,
  detectionByKey: Map<string, GameDetectionSummary> | null | undefined,
  service?: string | null,
  detectionByService?: Map<string, DetectionResult> | null
): DetectionResult | undefined {
  if (steamAppId && detectionLookup) {
    const byId = detectionLookup.get(steamAppId);
    if (byId) return byId;
  }

  if (gameKey && service && detectionByKey) {
    const byKey = detectionByKey.get(`${service.toLowerCase()}:${gameKey}`);
    if (byKey) return byKey;
  }

  if (service && detectionByService) {
    const bySvc = detectionByService.get(service.toLowerCase());
    if (bySvc) return bySvc;
  }

  return undefined;
}
