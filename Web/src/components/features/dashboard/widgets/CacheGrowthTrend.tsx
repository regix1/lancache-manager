// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { memo } from 'react';
import { TrendingDown, TrendingUp } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { formatBytes, formatPercent } from '@utils/formatters';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { useCacheSnapshot, useStats } from '@contexts/DashboardDataContext/hooks';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { useConnectionLost } from '@hooks/useConnectionLost';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { EmptyState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { WidgetPanel } from '../WidgetPanel';
import { getCacheGrowth, getCacheGrowthEmptyState } from './cacheGrowth';

interface CacheGrowthTrendProps {
  /** Current used cache size in bytes (from cacheInfo) */
  usedCacheSize: number;
  /** Total cache capacity in bytes (from cacheInfo) */
  totalCacheSize: number;
  /** Shown beside the sizes when a cache disk did not answer. */
  diskNote?: string;
  /** Whether to use glassmorphism style */
  glassmorphism?: boolean;
  /** The dashboard's range chip, shown beside the title. */
  badge?: React.ReactNode;
}

/**
 * Widget showing current cache capacity and bounded occupancy change
 * Reads the cache snapshot slice of the batched dashboard response
 */
const CacheGrowthTrend: React.FC<CacheGrowthTrendProps> = memo(
  ({ usedCacheSize, totalCacheSize, diskNote, glassmorphism = false, badge }) => {
    const { t } = useTranslation();
    const { timeRange } = useTimeFilter();
    const { cacheSnapshot, loading, error, failed } = useCacheSnapshot();
    const loadError = failed ? error : null;
    // A batch whose every section failed (`batchFailed`) has one box at the top of the Dashboard.
    const { failedSections, batchFailed, rangeFetching, batchRetrying, retryBatch } = useStats();
    const connectionLost = useConnectionLost();
    const nextSnapshotTime = useFormattedDateTime(cacheSnapshot?.nextSnapshotUtc ?? null);

    const growth = getCacheGrowth(timeRange, loading, cacheSnapshot);
    const recordedChange = growth?.change ?? 0;
    const recordedPercent = growth?.percent ?? null;
    const hasCurrentCapacity = totalCacheSize > 0 || usedCacheSize > 0;
    const emptyState = getCacheGrowthEmptyState(
      timeRange,
      cacheSnapshot,
      hasCurrentCapacity,
      failedSections.cache
    );
    const displayUsedSize = Math.max(usedCacheSize, 0);
    const usagePercent = totalCacheSize > 0 ? (displayUsedSize / totalCacheSize) * 100 : 0;
    const progressValue = totalCacheSize > 0 ? Math.min(displayUsedSize, totalCacheSize) : 0;
    const progressTone =
      usagePercent >= 90
        ? 'cache-growth-progress--error'
        : usagePercent >= 75
          ? 'cache-growth-progress--warning'
          : 'cache-growth-progress--primary';
    const recordedChangeText =
      recordedChange > 0
        ? `+${formatBytes(recordedChange)}`
        : recordedChange < 0
          ? `-${formatBytes(Math.abs(recordedChange))}`
          : formatBytes(0);
    const recordedPercentText =
      recordedPercent === null
        ? '—'
        : `${recordedPercent > 0 ? '+' : ''}${formatPercent(recordedPercent, 1)}`;
    const changeState =
      recordedChange > 0 ? 'increased' : recordedChange < 0 ? 'decreased' : 'unchanged';
    const changeClass =
      recordedChange > 0
        ? 'text-themed-warning'
        : recordedChange < 0
          ? 'text-themed-info'
          : 'text-themed-primary';

    // Until the read answers, and after it failed with nothing to show, the card has the height of
    // its loaded form: the size with its bar, the well and, on a range that has them, the figures.
    const live = timeRange === 'live';
    const firstRead = loading && !growth && !failed;
    const failedWithoutGrowth = loadError !== null && !growth;
    const hasFigures = growth !== null || (!live && (firstRead || failedWithoutGrowth));
    const sizeBars = (
      <div aria-hidden="true">
        <div className="text-xl mb-3">
          <span className="text-skeleton skeleton-shimmer w-2/5" />
        </div>
        <div className="cache-growth-progress mb-3 skeleton-shimmer" />
      </div>
    );
    const liveText = (
      <EmptyState
        icon={TrendingUp}
        subtitle={t('widgets.cacheGrowthTrend.liveRangeDesc')}
        title={t('widgets.cacheGrowthTrend.liveRangeTitle')}
        variant="panel"
      />
    );
    const loadingText = (
      <div className="flex items-center justify-center gap-2 text-sm text-themed-muted">
        <LoadingSpinner size="sm" inline />
        <span>{t('common.loading')}</span>
      </div>
    );
    const noGrowthText = (
      <EmptyState
        icon={TrendingUp}
        subtitle={
          emptyState === 'waitingWithNextSnapshot'
            ? t('widgets.cacheGrowthTrend.noDataNextDesc', { time: nextSnapshotTime })
            : t('widgets.cacheGrowthTrend.noDataDesc')
        }
        title={t('widgets.cacheGrowthTrend.noDataTitle')}
        variant="panel"
      />
    );
    const loadingWell = (
      <div className="well-surface dash-well mb-4 p-3 flex-1 flex flex-col justify-center">
        {live ? (
          <HeldHeight loading={liveText}>{loadingText}</HeldHeight>
        ) : (
          <div className="flex items-center justify-center gap-2 text-xs text-themed-muted">
            <LoadingSpinner size="xs" inline />
            <span>{t('common.loading')}</span>
          </div>
        )}
      </div>
    );
    const valueBar = (
      <span>
        <span className="text-skeleton skeleton-shimmer w-16" />
      </span>
    );
    const figures = hasFigures && (
      <div className="dash-readout dash-readout--footer">
        <div className="dash-readout-item">
          <div
            className={`dash-readout-value${
              recordedChange > 0 ? ' is-warning' : recordedChange < 0 ? ' is-info' : ''
            }`}
          >
            {growth ? recordedChangeText : valueBar}
          </div>
          <div className="caps-label caps-label--wide dash-readout-label">
            {t('widgets.cacheGrowthTrend.recordedChange')}
          </div>
        </div>
        <div className="dash-readout-item">
          <div className="dash-readout-value">{growth ? recordedPercentText : valueBar}</div>
          <div className="caps-label caps-label--wide dash-readout-label">
            {t('widgets.cacheGrowthTrend.recordedPercent')}
          </div>
        </div>
      </div>
    );
    const loadErrorBlock = loadError !== null && !batchFailed && (
      <ErrorBlock
        className="mb-3 last:mb-0"
        title={t('widgets.cacheGrowthTrend.loadFailed')}
        message={loadError}
        retryLabel={t('common.retry')}
        onRetry={retryBatch}
        retrying={batchRetrying}
      />
    );

    return (
      <WidgetPanel glass={glassmorphism}>
        <div className="flex items-center gap-2 mb-3">
          <h3 className="dash-panel-title">{t('widgets.cacheGrowthTrend.title')}</h3>
        </div>

        {/* One failure, one message: the red box below speaks for the card when it shows, the
            Dashboard's own box does when the whole batch failed, and the connection banner does
            while the connection is lost. */}
        {!hasCurrentCapacity &&
          failedSections.cache &&
          loadError === null &&
          !connectionLost &&
          !batchFailed && (
            <div className="text-sm text-themed-muted mb-3">{t('common.failedToLoad')}</div>
          )}

        {loading && !hasCurrentCapacity && !failedSections.cache && sizeBars}

        {hasCurrentCapacity && (
          <>
            <div className="flex flex-wrap items-baseline gap-x-2 mb-3">
              <span className="text-xl font-bold text-themed-primary">
                {formatBytes(displayUsedSize)}
              </span>
              {totalCacheSize > 0 && (
                <span className="text-sm text-themed-muted">/ {formatBytes(totalCacheSize)}</span>
              )}
              <span className="text-xs text-themed-muted">
                {diskNote !== undefined ? diskNote : t('dashboard.cards.onDiskNow')}
              </span>
            </div>

            {totalCacheSize > 0 && (
              <progress
                aria-label={t('widgets.cacheGrowthTrend.capacity')}
                className={`cache-growth-progress mb-3 ${progressTone}`}
                max={totalCacheSize}
                value={progressValue}
              />
            )}
          </>
        )}

        {failedWithoutGrowth ? (
          <HeldHeight
            loading={
              <div className="flex flex-col h-full">
                {!hasCurrentCapacity && sizeBars}
                {loadingWell}
                {figures}
              </div>
            }
          >
            {/* On a whole-batch failure without cached data, show a quiet title inside the well
                while the page-level ErrorBlock carries the reason and Retry. */}
            {loadErrorBlock || (
              <div
                className={`well-surface dash-well p-3 flex-1 flex flex-col justify-center ${live ? 'mb-4' : 'mb-7'}`}
              >
                <EmptyState
                  icon={TrendingUp}
                  title={t('widgets.cacheGrowthTrend.loadFailed')}
                  variant="panel"
                />
              </div>
            )}
          </HeldHeight>
        ) : (
          // A failed refetch keeps the previous snapshot, so the growth figures stay under the box.
          loadErrorBlock
        )}

        {firstRead && loadingWell}
        {!firstRead && !failedWithoutGrowth && (
          <div className="well-surface dash-well p-3 flex-1 flex flex-col justify-center">
            {growth ? (
              <div
                className={`flex items-center justify-center gap-2 text-xs font-medium ${changeClass}`}
              >
                {recordedChange > 0 && <TrendingUp className="w-3 h-3" />}
                {recordedChange < 0 && <TrendingDown className="w-3 h-3" />}
                <span>{t(`widgets.cacheGrowthTrend.${changeState}`)}</span>
              </div>
            ) : emptyState === 'live' ? (
              liveText
            ) : emptyState === 'emptyCache' ? (
              <EmptyState
                icon={TrendingUp}
                subtitle={t('widgets.cacheGrowthTrend.emptyCacheDesc')}
                title={t('widgets.cacheGrowthTrend.emptyCacheTitle')}
                variant="panel"
              />
            ) : rangeFetching ? (
              // Only here: the two texts above are true whatever a new range answers.
              <HeldHeight loading={noGrowthText}>{loadingText}</HeldHeight>
            ) : (
              noGrowthText
            )}
          </div>
        )}

        {!failedWithoutGrowth && figures}
        {/* Joins the strip above when there is one, rules the card off itself when there is not. */}
        {badge ? (
          <div className={`dash-range-footer${hasFigures ? ' dash-range-footer--seamless' : ''}`}>
            {badge}
          </div>
        ) : null}
      </WidgetPanel>
    );
  }
);

CacheGrowthTrend.displayName = 'CacheGrowthTrend';

export default CacheGrowthTrend;
