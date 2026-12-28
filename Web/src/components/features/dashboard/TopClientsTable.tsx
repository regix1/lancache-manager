// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useMemo, memo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { formatBytes, formatPercent } from '@utils/formatters';
import { isSeparatedMemberRow } from '@utils/clientRows';
import { efficiencyTier, HIT_TIER_CLASS } from '@utils/efficiencyTier';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { CacheInfoTooltip, Tooltip } from '@components/ui/Tooltip';
import { Card } from '@components/ui/Card';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { EmptyState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { useStats } from '@contexts/DashboardDataContext/hooks';
import { Users, ArrowDown } from 'lucide-react';
import type { ClientStat } from '@/types';

interface TopClientsTableProps {
  clientStats?: ClientStat[];
  /** The dashboard's range chip, shown beside the title. */
  badge?: React.ReactNode;
  timeRange?: string;
  customStartDate?: Date | null;
  customEndDate?: Date | null;
  glassmorphism?: boolean;
  loading?: boolean;
}

type SortOption = 'total' | 'hits' | 'misses' | 'hitRate';

interface TopClientRowProps {
  client: ClientStat;
}

const TopClientRow: React.FC<TopClientRowProps> = ({ client }) => {
  const { t } = useTranslation();
  const formattedLastActivity = useFormattedDateTime(client.lastActivityUtc);
  const displayLabel = client.displayName || client.clientIp;
  const ipTooltip =
    client.isGrouped && client.groupMemberIps
      ? t('dashboard.topClients.ipsTooltip', { ips: client.groupMemberIps.join(', ') })
      : client.displayName
        ? t('dashboard.topClients.ipTooltip', { ip: client.clientIp })
        : undefined;

  return (
    <tr>
      <td className="text-themed-primary font-medium whitespace-nowrap">
        <div className="flex items-center gap-2">
          {client.isGrouped && <Users className="w-4 h-4 text-themed-muted flex-shrink-0" />}
          {ipTooltip ? (
            <Tooltip content={ipTooltip}>
              <span className="cursor-help border-b border-dashed border-themed-muted">
                {displayLabel}
              </span>
            </Tooltip>
          ) : (
            <span>{displayLabel}</span>
          )}
          {client.isGrouped && client.groupMemberIps && client.groupMemberIps.length > 1 && (
            <span className="text-xs text-themed-muted">({client.groupMemberIps.length})</span>
          )}
          {isSeparatedMemberRow(client) && (
            <span className="identity-subtext">{client.clientIp}</span>
          )}
        </div>
      </td>
      <td className="text-right tabular-nums text-themed-secondary hidden sm:table-cell whitespace-nowrap">
        {formatBytes(client.totalBytes)}
      </td>
      <td className="text-right tabular-nums cache-hit hidden md:table-cell whitespace-nowrap">
        {formatBytes(client.totalCacheHitBytes)}
      </td>
      <td className="text-right tabular-nums cache-miss hidden md:table-cell whitespace-nowrap">
        {formatBytes(client.totalCacheMissBytes)}
      </td>
      <td className="text-right whitespace-nowrap">
        <span
          className={`text-xs font-semibold tabular-nums ${HIT_TIER_CLASS[efficiencyTier(client.cacheHitPercent)]}`}
        >
          {formatPercent(client.cacheHitPercent)}
        </span>
      </td>
      <td className="text-right text-themed-muted hidden lg:table-cell whitespace-nowrap">
        {formattedLastActivity}
      </td>
    </tr>
  );
};

const TopClientsTable: React.FC<TopClientsTableProps> = memo(
  ({ clientStats = [], badge, glassmorphism = false, loading = false }) => {
    const { t } = useTranslation();
    // The rows arrive as a prop; whether their section failed, and why, lives in the dashboard data.
    // A batch whose every section failed (`batchFailed`) has one box at the top of the Dashboard.
    const { failedSections, batchFailed, error, rangeFetching, batchRetrying, retryBatch } =
      useStats();
    const loadError = failedSections.clients ? error : null;
    const [sortBy, setSortBy] = useState<SortOption>('total');

    const sortedClients = useMemo(() => {
      const sorted = [...clientStats];

      switch (sortBy) {
        case 'total':
          sorted.sort((a, b) => b.totalBytes - a.totalBytes);
          break;
        case 'hits':
          sorted.sort((a, b) => b.totalCacheHitBytes - a.totalCacheHitBytes);
          break;
        case 'misses':
          sorted.sort((a, b) => b.totalCacheMissBytes - a.totalCacheMissBytes);
          break;
        case 'hitRate':
          sorted.sort((a, b) => b.cacheHitPercent - a.cacheHitPercent);
          break;
      }

      return sorted;
    }, [clientStats, sortBy]);

    const displayClients = useMemo(() => sortedClients.slice(0, 10), [sortedClients]);
    const awaitingRange = rangeFetching && displayClients.length === 0 && loadError === null;

    // The server ranks by traffic and stops at 100, so every sort here re-ranks that set only.
    const isRankedWithinCap = clientStats.length >= 100;

    // One header for the skeleton and the loaded table, so the columns cannot drift apart
    const tableHead = (
      <thead>
        <tr>
          <th scope="col">{t('dashboard.topClients.columns.client')}</th>
          <th scope="col" className="text-right hidden sm:table-cell">
            <span className="inline-flex items-center justify-end gap-1">
              {t('dashboard.topClients.columns.total')}
              {sortBy === 'total' && <ArrowDown className="w-3 h-3" />}
            </span>
          </th>
          <th scope="col" className="text-right hidden md:table-cell">
            <span className="inline-flex items-center justify-end gap-1">
              {t('dashboard.topClients.columns.hits')}
              {sortBy === 'hits' && <ArrowDown className="w-3 h-3" />}
            </span>
          </th>
          <th scope="col" className="text-right hidden md:table-cell">
            <span className="inline-flex items-center justify-end gap-1">
              {t('dashboard.topClients.columns.misses')}
              {sortBy === 'misses' && <ArrowDown className="w-3 h-3" />}
            </span>
          </th>
          <th scope="col" className="text-right">
            <span className="inline-flex items-center justify-end gap-1">
              {t('dashboard.topClients.columns.hitRate')}
              {sortBy === 'hitRate' && <ArrowDown className="w-3 h-3" />}
            </span>
          </th>
          <th scope="col" className="text-right hidden lg:table-cell">
            {t('dashboard.topClients.columns.lastSeen')}
          </th>
        </tr>
      </thead>
    );

    const loadingRows = (
      <div className="well-surface dash-well">
        <div className="overflow-x-auto">
          <table className="top-clients-table">
            {tableHead}
            <tbody className="text-sm">
              {Array.from({ length: 5 }, (_, i) => (
                <tr key={i}>
                  <td>
                    <div className="h-4 w-24 rounded skeleton-shimmer" />
                  </td>
                  <td className="hidden sm:table-cell">
                    <div className="h-4 w-16 rounded skeleton-shimmer ml-auto" />
                  </td>
                  <td className="hidden md:table-cell">
                    <div className="h-4 w-16 rounded skeleton-shimmer ml-auto" />
                  </td>
                  <td className="hidden md:table-cell">
                    <div className="h-4 w-16 rounded skeleton-shimmer ml-auto" />
                  </td>
                  <td>
                    <div className="h-4 w-12 rounded skeleton-shimmer ml-auto" />
                  </td>
                  <td className="text-right hidden lg:table-cell">
                    <div className="h-4 w-20 rounded skeleton-shimmer ml-auto" />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
    );

    const loadErrorBlock =
      loadError === null || batchFailed ? null : (
        <ErrorBlock
          className="mb-4 last:mb-0"
          title={t('dashboard.topClients.loadFailed')}
          message={loadError}
          retryLabel={t('common.retry')}
          onRetry={retryBatch}
          retrying={batchRetrying}
        />
      );

    return (
      <Card glassmorphism={glassmorphism}>
        <div className="flex items-center justify-between mb-4 flex-wrap gap-2">
          <h3 className="dash-panel-title flex items-center gap-2">
            {t('dashboard.topClients.title')}
            <CacheInfoTooltip />
          </h3>
          <div className="cluster top-clients-controls">
            <EnhancedDropdown
              options={[
                { value: 'total', label: t('dashboard.topClients.sort.total') },
                { value: 'hits', label: t('dashboard.topClients.sort.hits') },
                { value: 'misses', label: t('dashboard.topClients.sort.misses') },
                { value: 'hitRate', label: t('dashboard.topClients.sort.hitRate') }
              ]}
              value={sortBy}
              onChange={(value) => setSortBy(value as SortOption)}
              className="top-clients-sort"
            />
          </div>
        </div>

        {(loading || displayClients.length > 0) && loadErrorBlock}

        {loading || awaitingRange ? (
          loadingRows
        ) : displayClients.length > 0 ? (
          <>
            <div className="well-surface dash-well">
              <div className="overflow-x-auto">
                <table className="top-clients-table">
                  {tableHead}
                  <tbody className="text-sm">
                    {displayClients.map((client, idx) => (
                      <TopClientRow key={`${client.clientIp}-${idx}`} client={client} />
                    ))}
                  </tbody>
                </table>
              </div>
            </div>
            {isRankedWithinCap && (
              <p className="text-xs text-themed-muted mt-2">
                {t('dashboard.topClients.rankedWithinCap')}
              </p>
            )}
          </>
        ) : (
          <div className="mb-4 last:mb-0">
            <HeldHeight loading={loadingRows}>
              {loadErrorBlock ?? (
                <div className="well-surface dash-well p-3 flex-1 flex flex-col">
                  {loadError !== null ? (
                    <EmptyState
                      variant="panel"
                      icon={Users}
                      title={t('dashboard.topClients.loadFailed')}
                    />
                  ) : (
                    <EmptyState
                      variant="panel"
                      icon={Users}
                      title={t('dashboard.topClients.noData')}
                      subtitle={t('dashboard.topClients.noDataHint')}
                    />
                  )}
                </div>
              )}
            </HeldHeight>
          </div>
        )}
        {badge ? <div className="dash-range-footer">{badge}</div> : null}
      </Card>
    );
  },
  (prevProps, nextProps) => {
    // The caller builds clientStats in a useMemo, so a new array reference means the rows changed.
    // Comparing identity keeps a SignalR speed tick from serializing the whole list to compare it.
    return (
      prevProps.clientStats === nextProps.clientStats &&
      prevProps.badge === nextProps.badge &&
      prevProps.timeRange === nextProps.timeRange &&
      prevProps.glassmorphism === nextProps.glassmorphism &&
      prevProps.customStartDate?.getTime() === nextProps.customStartDate?.getTime() &&
      prevProps.customEndDate?.getTime() === nextProps.customEndDate?.getTime() &&
      prevProps.loading === nextProps.loading
    );
  }
);

TopClientsTable.displayName = 'TopClientsTable';

export default TopClientsTable;
