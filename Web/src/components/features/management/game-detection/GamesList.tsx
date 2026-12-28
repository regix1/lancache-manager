// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import GameCard from './GameCard';
import CacheEntityList from './CacheEntityList';
import { getGameUniqueId } from './gameUtils';
import type { GameCacheInfo, CacheEntityVariant, DatasourceInfo } from '../../../../types';
import type { SelectionAdapter } from '@hooks/useSelectionSet';

interface GamesListProps {
  games: GameCacheInfo[];
  isAdmin: boolean;
  diskActionBlocked: boolean;
  datasourceConfigs: readonly DatasourceInfo[];
  onRemoveGame: (game: GameCacheInfo) => void;
  variant?: CacheEntityVariant;
  /**
   * Optional client-only multi-select surface, forwarded straight to
   * CacheEntityList. Keyed on `getGameUniqueId(game)` (the list's item key).
   * Absent = no checkboxes / no select-all (behavior identical to today).
   */
  selection?: SelectionAdapter;
}

const filterAndSortGames = (games: GameCacheInfo[], searchQuery: string) => {
  const query = searchQuery.toLowerCase();
  const filtered = games.filter(
    (game) =>
      game.game_name.toLowerCase().includes(query) ||
      game.steam_app_id.toString().includes(searchQuery) ||
      (game.service && game.service.toLowerCase().includes(query))
  );

  filtered.sort((a, b) =>
    a.game_name.localeCompare(b.game_name, undefined, { sensitivity: 'base' })
  );

  return filtered;
};

const GamesList: React.FC<GamesListProps> = ({
  games,
  isAdmin,
  diskActionBlocked,
  datasourceConfigs,
  onRemoveGame,
  variant = 'active',
  selection
}) => {
  const { t } = useTranslation();
  return (
    <CacheEntityList
      items={games}
      searchPlaceholder={t('management.gameDetection.placeholders.searchGames')}
      getEmptyMessage={(query) => t('management.gameDetection.noGamesMatching', { query })}
      itemLabel={t('management.gameDetection.gamesLabel')}
      getItemKey={getGameUniqueId}
      filterAndSortItems={filterAndSortGames}
      selection={selection}
      renderItem={(game, state) => (
        <GameCard
          game={game}
          isExpanded={state.isExpanded}
          isAdmin={isAdmin}
          diskActionBlocked={diskActionBlocked}
          datasourceConfigs={datasourceConfigs}
          onToggleDetails={state.onToggleDetails}
          onRemove={onRemoveGame}
          variant={variant}
          selectable={state.selectable}
          selected={state.selected}
          onSelectToggle={state.onSelectToggle}
        />
      )}
    />
  );
};

export default GamesList;
