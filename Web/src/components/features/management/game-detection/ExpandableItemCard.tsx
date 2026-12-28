// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useContext, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { ChevronDown, Trash2 } from 'lucide-react';
import '../managementSectionContent.css';
import { Button } from '@components/ui/Button';
import { Checkbox } from '@components/ui/Checkbox';
import { Tooltip } from '@components/ui/Tooltip';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import Badge from '@components/ui/Badge';
import { GameImage } from '../../../common/GameImage';
import { ImageCacheContext } from '@components/common/ImageCacheContext';
import { useAvailableGameImages } from '@hooks/useAvailableGameImages';
import { bannerImageKey, normalizeBannerService } from '@utils/gameBannerKey';
import { useCacheRemovalActive } from '@hooks/useCacheRemovalActive';
import { useDiskObjectCapability } from '@hooks/useDiskObjectCapability';
import { useMockMode } from '@contexts/useMockMode';
import { rowToggleHandlers } from '@utils/rowToggle';

export interface ExpandableItemStat {
  icon: React.ComponentType<{ className?: string }>;
  value: string | number;
  label: string;
  labelCount?: number;
}

interface ExpandableItemCardProps {
  id: number | string;
  title: string;
  /** True when the item is a Steam depot no game could be matched to. */
  isUnresolvedDepot?: boolean;
  titleClassName?: string;
  subtitle?: React.ReactNode;
  steamAppId?: string | number;
  epicAppId?: string;
  /** Battle.net product code, Riot patchline or Xbox product id that keys this game's banner. */
  gameKey?: string | null;
  service?: string;
  stats: ExpandableItemStat[];
  datasources?: string[];
  isExpanded: boolean;
  isRemoving: boolean;
  isAdmin: boolean;
  diskActionBlocked?: boolean;
  nginxReopenAvailable: boolean;
  nginxReopenUnavailableMessage: string;
  hasExpandableContent?: boolean;
  onToggleDetails: (id: number | string) => void;
  onRemove: () => void;
  removeTooltip: string;
  /** When true, a selection checkbox renders as the first child of the header row. */
  selectable?: boolean;
  selected?: boolean;
  onSelectToggle?: () => void;
  selectLabel?: string;
  children?: React.ReactNode;
}

const ExpandableItemCard: React.FC<ExpandableItemCardProps> = ({
  id,
  title,
  isUnresolvedDepot,
  titleClassName,
  subtitle,
  steamAppId,
  epicAppId,
  gameKey,
  service,
  stats,
  datasources,
  isExpanded,
  isRemoving,
  isAdmin,
  diskActionBlocked = false,
  nginxReopenAvailable,
  nginxReopenUnavailableMessage,
  hasExpandableContent = true,
  onToggleDetails,
  onRemove,
  removeTooltip,
  selectable = false,
  selected = false,
  onSelectToggle,
  selectLabel,
  children
}) => {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  // Any running/waiting removal in the game-cache domain disables every per-item
  // Remove button - single removes and Remove All gate together.
  const isCacheRemovalActive = useCacheRemovalActive();
  // Disk-level object removal needs one resolved cache-key scheme for every enabled datasource
  // because an entity can span datasource roots.
  const { available: diskObjectsAvailable, denialMessage: diskObjectDenialMessage } =
    useDiskObjectCapability();
  const [imageError, setImageError] = useState(false);
  const imageCacheVersion = useContext(ImageCacheContext);
  const availableImages = useAvailableGameImages();

  // A new version means the stored images changed, so an earlier failure stops being evidence that
  // this card has no artwork. Without this the card shows its placeholder until the page reloads.
  useEffect(() => {
    setImageError(false);
  }, [imageCacheVersion]);

  const handleImageFinalError = (_imageKey: string) => {
    setImageError(true);
  };

  const isEpic = service === 'epicgames';
  // A Blizzard, Riot or Xbox game is found only by its own key, so one with no key has no banner and
  // its app id is never looked up in Steam's set.
  const keyedService = normalizeBannerService(service);
  const banner = bannerImageKey(service, gameKey);
  const imageId = keyedService ? banner?.key : isEpic ? epicAppId : String(steamAppId ?? '');
  const imageService = keyedService ?? (isEpic ? 'epicgames' : 'steam');
  const showImage = !!imageId && availableImages.has(imageService, imageId) && !imageError;
  const isUnknownGame = isUnresolvedDepot === true;
  const actionTooltip = mockMode
    ? t('management.sections.settings.mockModeActive')
    : !diskObjectsAvailable
      ? diskObjectDenialMessage
      : diskActionBlocked
        ? t('initialization.permissionsCheck.hasErrors')
        : !nginxReopenAvailable
          ? nginxReopenUnavailableMessage
          : removeTooltip;

  return (
    <div>
      <div
        className={`mgmt-row${hasExpandableContent ? ' mgmt-row--interactive focus-ring--inset' : ''}`}
        aria-expanded={hasExpandableContent ? isExpanded : undefined}
        {...(hasExpandableContent ? rowToggleHandlers(() => onToggleDetails(id)) : {})}
      >
        {selectable && (
          <Checkbox
            checked={selected}
            onChange={() => onSelectToggle?.()}
            disabled={isRemoving || isCacheRemovalActive}
            aria-label={selectLabel}
            className="flex-shrink-0"
          />
        )}
        <div className="mgmt-row__body game-card-content">
          <div className="game-card-titleline">
            {showImage && (
              <GameImage
                steamAppId={banner || isEpic ? undefined : steamAppId}
                epicAppId={isEpic ? epicAppId : undefined}
                bannerService={banner ? banner.service : undefined}
                bannerKey={banner ? banner.key : undefined}
                alt={title}
                className="game-card-image hidden sm:block"
                loading="lazy"
                onError={handleImageFinalError}
              />
            )}
            <div className="min-w-0 flex-1">
              <div className="game-card-heading">
                <h4 className={titleClassName || 'mgmt-row__title'}>{title}</h4>
                {isUnknownGame && (
                  <Badge variant="warning">{t('management.gameDetection.unknownGameBadge')}</Badge>
                )}
                {subtitle && subtitle}
              </div>
              <div className="mgmt-row__meta game-card-meta">
                {stats.map((stat, idx) => {
                  const Icon = stat.icon;
                  return (
                    <span key={idx}>
                      <Icon className="game-card-stat-icon" />
                      <strong>{stat.value}</strong>{' '}
                      {stat.labelCount !== undefined
                        ? t(stat.label, { count: stat.labelCount })
                        : t(stat.label)}
                    </span>
                  );
                })}
                {datasources &&
                  datasources.length > 0 &&
                  datasources.map((ds) => (
                    <span
                      key={ds}
                      className="themed-badge bg-themed-accent-subtle text-themed-primary"
                    >
                      {ds}
                    </span>
                  ))}
              </div>
            </div>
          </div>
        </div>
        <div className="mgmt-row__actions game-card-actions">
          <Tooltip content={actionTooltip}>
            <Button
              type="button"
              onClick={onRemove}
              awaitPermissions
              loading={isRemoving}
              disabled={
                !isAdmin ||
                mockMode ||
                diskActionBlocked ||
                !nginxReopenAvailable ||
                isCacheRemovalActive ||
                !diskObjectsAvailable
              }
              variant="filled"
              color="destructive"
              size="sm"
              className="btn-icon-square btn-icon-square--sm pointer-target-44"
              aria-label={t('common.remove')}
            >
              <Trash2 className="w-4 h-4" />
            </Button>
          </Tooltip>
          {hasExpandableContent && (
            <Button
              type="button"
              variant="accordion"
              size="sm"
              open={isExpanded}
              className="btn-icon-square btn-icon-square--sm pointer-target-44"
              onClick={(e) => {
                e.stopPropagation();
                onToggleDetails(id);
              }}
              aria-label={
                isExpanded ? t('ui.accordion.collapseSection') : t('ui.accordion.expandSection')
              }
              aria-expanded={isExpanded}
            >
              <ChevronDown
                className={`w-4 h-4 transition duration-200 ease-out${
                  isExpanded ? ' rotate-180 text-themed-accent' : ' rotate-0 text-themed-muted'
                }`}
              />
            </Button>
          )}
        </div>
      </div>

      <CollapsibleRegion
        open={hasExpandableContent && isExpanded}
        contentClassName="mgmt-row-detail game-card-detail"
      >
        {children}
      </CollapsibleRegion>
    </div>
  );
};

export default ExpandableItemCard;
