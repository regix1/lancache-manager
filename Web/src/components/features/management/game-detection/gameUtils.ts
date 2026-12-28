// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { GameCacheInfo } from '../../../../types';
import { classifyGameFromCacheInfo } from './gameRemovalEntity';

/**
 * Generate a unique key for a game.
 * - Steam games: keyed by steam_app_id (always > 0 for Steam).
 * - Epic games: keyed by epic_app_id (`epic-{epicAppId}`).
 * - Named games (Blizzard/Riot/Xbox): steam_app_id === 0, keyed by service + game key
 *   (`{service}-{gameKey}`) to prevent React duplicate-key collapse when several games share 0.
 */
export const getGameUniqueId = (game: GameCacheInfo): string => {
  const entity = classifyGameFromCacheInfo(game);
  if (entity.kind === 'epicGame') {
    return `epic-${game.epic_app_id}`;
  }
  if (entity.kind === 'namedGame') {
    return `${entity.service}-${entity.gameKey}`;
  }
  return String(entity.steamAppId);
};
