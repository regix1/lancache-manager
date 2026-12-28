// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { Database } from 'lucide-react';
import { HeldHeight } from '@components/ui/HeldHeight';
import { LoadingState, EmptyState } from '@components/ui/ManagerCard';
import GamesList from './GamesList';
import ServicesList from './ServicesList';
import { getEvictedGames, getEvictedServices } from './cacheEntityFilters';
import type { DatasourceInfo, GameCacheInfo, ServiceCacheInfo } from '../../../../types';
import type { SelectionAdapter } from '@hooks/useSelectionSet';

interface EvictedItemsListProps {
  games: GameCacheInfo[];
  services: ServiceCacheInfo[];
  isAdmin: boolean;
  diskActionBlocked: boolean;
  datasourceConfigs: readonly DatasourceInfo[];
  onRemoveGame: (game: GameCacheInfo) => void;
  onRemoveService: (service: ServiceCacheInfo) => void;
  loading?: boolean;
  /** The box of a failed read: above the rows a read already brought, else in their place. */
  failure: React.ReactNode;
  servicesSelection?: SelectionAdapter;
  gamesSelection?: SelectionAdapter;
}

const EvictedItemsList: React.FC<EvictedItemsListProps> = ({
  games,
  services,
  isAdmin,
  diskActionBlocked,
  datasourceConfigs,
  onRemoveGame,
  onRemoveService,
  loading = false,
  failure,
  servicesSelection,
  gamesSelection
}) => {
  const { t } = useTranslation();

  const evictedGames = useMemo(() => getEvictedGames(games), [games]);

  const evictedServices = useMemo(() => getEvictedServices(services), [services]);

  const loadingCards = (
    <LoadingState message={t('management.gameDetection.loadingEvictedGames')} shape="cards" />
  );

  if (loading && !failure) return loadingCards;

  if (evictedGames.length === 0 && evictedServices.length === 0) {
    return (
      <HeldHeight loading={loadingCards}>
        {failure || (
          <EmptyState icon={Database} title={t('management.gameDetection.noEvictedItems')} />
        )}
      </HeldHeight>
    );
  }

  return (
    <div className="space-y-4">
      {failure}
      {evictedServices.length > 0 && (
        <ServicesList
          services={evictedServices}
          isAdmin={isAdmin}
          diskActionBlocked={diskActionBlocked}
          datasourceConfigs={datasourceConfigs}
          onRemoveService={onRemoveService}
          variant="evicted"
          selection={servicesSelection}
        />
      )}
      {evictedGames.length > 0 && (
        <GamesList
          games={evictedGames}
          isAdmin={isAdmin}
          diskActionBlocked={diskActionBlocked}
          datasourceConfigs={datasourceConfigs}
          onRemoveGame={onRemoveGame}
          variant="evicted"
          selection={gamesSelection}
        />
      )}
    </div>
  );
};

export default EvictedItemsList;
