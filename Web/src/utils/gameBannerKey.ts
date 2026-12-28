// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Banner key helpers for Blizzard/Riot/Xbox games, which carry no Steam appId or Epic catalog id.
 * Their banner is keyed by the game key (Battle.net product code, Riot patchline, Xbox Store product
 * id). The service mapping MUST stay in lockstep with the backend BannerSource.NormalizeService
 * so the frontend requests the exact (service, game key) the GameImageFetchService stored under.
 */

import { isBlizzardService } from './serviceDisplayName';

type BannerService = 'blizzard' | 'riot' | 'xbox';

/**
 * Normalizes a raw service string to the canonical banner service key, or null if the
 * service is not one this banner source covers.
 */
export function normalizeBannerService(service: string | null | undefined): BannerService | null {
  if (!service) return null;
  if (isBlizzardService(service)) return 'blizzard';
  switch (service.toLowerCase()) {
    case 'riot':
    case 'riotgames':
      return 'riot';
    case 'xbox':
    case 'xboxlive':
    case 'microsoft':
      return 'xbox';
    default:
      return null;
  }
}

/**
 * Builds the banner's service and key, matching the stored GameImage Service and AppId (the game
 * key). Returns null when the game is not a covered banner service or has no game key.
 */
export function bannerImageKey(
  service: string | null | undefined,
  gameKey: string | null | undefined
): { service: BannerService; key: string } | null {
  const normalized = normalizeBannerService(service);
  if (!normalized || !gameKey) return null;
  return { service: normalized, key: gameKey };
}
