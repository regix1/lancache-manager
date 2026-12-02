import React from 'react';
import { useTranslation } from 'react-i18next';
import { HardDrive, Database, FolderOpen } from 'lucide-react';
import { EpicIcon } from '@components/ui/EpicIcon';
import { formatBytes, formatCount } from '@utils/formatters';
import type { GameCacheInfo, CacheEntityVariant, DatasourceInfo } from '../../../../types';
import ExpandableItemCard, { type ExpandableItemStat } from './ExpandableItemCard';
import ExpandableList from './ExpandableList';
import { getGameUniqueId } from './gameUtils';
import { classifyGameFromCacheInfo } from './gameRemovalEntity';
import EvictedBadge from '@components/common/EvictedBadge';
import Badge from '@components/ui/Badge';
import { useIsEntityBusy } from '@hooks/useIsEntityBusy';
import { getNginxReopenGate } from '@utils/nginxReopenAvailability';
import { detectionGameKey } from '@utils/gameDetection';
import { normalizeBannerService } from '@utils/gameBannerKey';
import { formatServiceLabel, getServiceFilterKey } from '@utils/serviceDisplayName';

interface GameCardProps {
  game: GameCacheInfo;
  isExpanded: boolean;
  isAdmin: boolean;
  diskActionBlocked: boolean;
  datasourceConfigs: readonly DatasourceInfo[];
  onToggleDetails: (gameId: string) => void;
  onRemove: (game: GameCacheInfo) => void;
  variant?: CacheEntityVariant;
  selectable?: boolean;
  selected?: boolean;
  onSelectToggle?: () => void;
}

const MAX_INITIAL_URLS = 20;

const GameCard: React.FC<GameCardProps> = ({
  game,
  isExpanded,
  isAdmin,
  diskActionBlocked,
  datasourceConfigs,
  onToggleDetails,
  onRemove,
  variant = 'active',
  selectable = false,
  selected = false,
  onSelectToggle
}) => {
  const { t } = useTranslation();
  const entity = classifyGameFromCacheInfo(game);
  const isEpic = entity.kind === 'epicGame';
  const isNamed = entity.kind === 'namedGame';
  const isSteam = entity.kind === 'steamGame';
  const gameUniqueId = getGameUniqueId(game);
  const isRemoving = useIsEntityBusy(entity);
  const isEvictedVariant = variant === 'evicted';
  const nginxReopenGate = getNginxReopenGate(datasourceConfigs, game.datasources);
  const nginxReopenUnavailableMessage = nginxReopenGate.messageKey
    ? t(nginxReopenGate.messageKey)
    : '';

  const stats: ExpandableItemStat[] = [
    {
      icon: FolderOpen,
      value: isEvictedVariant
        ? formatCount(game.evicted_downloads_count ?? 0)
        : formatCount(game.cache_files_found),
      label: 'management.gameDetection.files'
    },
    {
      icon: HardDrive,
      value: isEvictedVariant
        ? formatBytes(game.evicted_bytes ?? 0)
        : formatBytes(game.total_size_bytes),
      label: ''
    }
  ];

  // Only show depot count for Steam games
  if (isSteam && game.depot_ids.length > 0) {
    stats.push({
      icon: Database,
      value: game.depot_ids.length,
      label: 'management.gameDetection.depot',
      labelCount: game.depot_ids.length
    });
  }

  // Blizzard, Riot and Xbox each arrive under several cache-domains names (`blizzard-eu`,
  // `battlenet`, `riotgames`, `xboxlive`); the fold gives each name its service's one badge.
  const namedService = isNamed ? normalizeBannerService(entity.service) : null;

  // Service badge: Epic and Steam have dedicated styling; Blizzard, Riot and Xbox get their own
  // modifier, and any other named service the neutral one, so it never masquerades as Steam.
  const namedBadgeModifier = namedService
    ? `game-card-service-badge--${namedService}`
    : 'game-card-service-badge--named';
  const serviceBadgeClass = isEpic
    ? 'themed-badge game-card-service-badge game-card-service-badge--epic'
    : isNamed
      ? `themed-badge game-card-service-badge ${namedBadgeModifier}`
      : 'themed-badge game-card-service-badge game-card-service-badge--steam';

  const serviceBadgeLabel = isEpic
    ? t('management.gameDetection.serviceEpicGames')
    : isNamed
      ? formatServiceLabel(namedService ?? getServiceFilterKey(entity.service))
      : t('management.gameDetection.serviceSteam');

  const isEvicted = game.is_evicted === true;

  const subtitle = (
    <span className="flex flex-wrap items-center gap-1.5">
      <span className={serviceBadgeClass}>
        {isEpic && <EpicIcon size={10} className="game-card-epic-icon" />}
        {serviceBadgeLabel}
      </span>
      {detectionGameKey(game) && <Badge variant="neutral">{detectionGameKey(game)}</Badge>}
      {isSteam && (
        <Badge variant="neutral">
          {t('management.gameDetection.appIdLabel')} {game.steam_app_id}
        </Badge>
      )}
      {game.slice_sizes && (
        <Badge variant="neutral">
          {game.slice_sizes.includes(',')
            ? t('management.gameDetection.sliceMixed')
            : t('management.gameDetection.sliceSize', {
                size: formatBytes(Number(game.slice_sizes), 0)
              })}
        </Badge>
      )}
      {isEvicted && <EvictedBadge />}
      {!isEvicted && variant === 'active' && (game.evicted_downloads_count ?? 0) > 0 && (
        <Badge variant="warning">
          {t('management.gameDetection.partialEvictedBadge', {
            count: game.evicted_downloads_count
          })}
        </Badge>
      )}
    </span>
  );

  const removeTooltip = isEvictedVariant
    ? t('management.gameDetection.removeEvictedTooltip')
    : t('management.gameDetection.removeGameCache');

  const depotIdsForExpansion = isEvictedVariant ? (game.evicted_depot_ids ?? []) : game.depot_ids;
  const urlsForExpansion = isEvictedVariant ? (game.evicted_sample_urls ?? []) : game.sample_urls;
  const hasExpandableContent =
    (isSteam && depotIdsForExpansion.length > 0) || urlsForExpansion.length > 0;

  return (
    <div className={isEvicted ? 'game-card-evicted' : undefined}>
      <ExpandableItemCard
        id={gameUniqueId}
        title={game.game_name}
        isUnresolvedDepot={game.is_unresolved_depot}
        subtitle={subtitle}
        steamAppId={game.steam_app_id}
        epicAppId={game.epic_app_id}
        gameKey={detectionGameKey(game)}
        service={game.service}
        stats={stats}
        datasources={game.datasources}
        isExpanded={isExpanded}
        isRemoving={isRemoving}
        isAdmin={isAdmin}
        diskActionBlocked={diskActionBlocked}
        nginxReopenAvailable={nginxReopenGate.available}
        nginxReopenUnavailableMessage={nginxReopenUnavailableMessage}
        hasExpandableContent={hasExpandableContent}
        onToggleDetails={(id) => onToggleDetails(String(id))}
        onRemove={() => onRemove(game)}
        removeTooltip={removeTooltip}
        selectable={selectable}
        selected={selected}
        onSelectToggle={onSelectToggle}
        selectLabel={t('management.batchSelect.selectItem', { name: game.game_name })}
      >
        {/* Depot IDs - Steam only */}
        {isSteam &&
          (() => {
            const depotIds = isEvictedVariant ? (game.evicted_depot_ids ?? []) : game.depot_ids;
            return depotIds.length > 0 ? (
              <div>
                <p className="text-xs text-themed-muted mb-1.5 font-medium">
                  {t('management.gameDetection.depotIds')}
                </p>
                <div className="flex flex-wrap gap-1">
                  {depotIds.map((depotId) => (
                    <Badge key={depotId} variant="neutral">
                      {depotId}
                    </Badge>
                  ))}
                </div>
              </div>
            ) : null;
          })()}

        {/* Sample URLs */}
        <ExpandableList
          items={isEvictedVariant ? (game.evicted_sample_urls ?? []) : game.sample_urls}
          maxInitial={MAX_INITIAL_URLS}
          labelKey="management.gameDetection.sampleUrls"
          showingLabelKey="management.gameDetection.showingUrls"
        />
      </ExpandableItemCard>
    </div>
  );
};

export default GameCard;
