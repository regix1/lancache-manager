// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { GameCacheInfo } from '../../../../types';
import { detectionGameKey } from '@utils/gameDetection';

/**
 * Platform identity for cache-game removal.
 *
 * Key formats (do not unify):
 * - UI list keys: hyphen (`epic-{epicAppId}`, `{service}-{gameKey}`, `{steamAppId}`) via getGameUniqueId
 * - Conflict scopes: colon (`named:{service}:{gameKey}`) on the backend
 * - Eviction Started context: scope + key (epic key is epic_app_id; named key is the service)
 */
export type GameEntityIdentifier =
  | { kind: 'steamGame'; steamAppId: number }
  | { kind: 'epicGame'; epicAppId?: string; gameName?: string }
  // Named (Blizzard/Riot/Xbox) games have no Steam/Epic id; identity is the typed game key (two
  // Xbox editions can share a title). Every named game shares steam_app_id 0, so the steamGame arm
  // would collide them.
  | { kind: 'namedGame'; service: string; gameName: string; gameKey: string | null };

export type EntityIdentifier = GameEntityIdentifier | { kind: 'service'; service: string };

export function classifyGameFromCacheInfo(game: GameCacheInfo): GameEntityIdentifier {
  if (game.service === 'epicgames') {
    return {
      kind: 'epicGame',
      epicAppId: game.epic_app_id,
      gameName: game.game_name
    };
  }

  if (game.steam_app_id === 0 && !!game.service && game.service !== 'steam') {
    return {
      kind: 'namedGame',
      service: game.service,
      gameName: game.game_name,
      gameKey: detectionGameKey(game)
    };
  }

  return { kind: 'steamGame', steamAppId: game.steam_app_id };
}
