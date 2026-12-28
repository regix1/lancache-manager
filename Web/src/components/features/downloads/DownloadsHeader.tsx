// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useCallback, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Zap, Clock, TrendingUp } from 'lucide-react';
import { useDownloads } from '@contexts/DashboardDataContext/hooks';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useSpeed } from '@contexts/SpeedContext/useSpeed';
import { useActivityStatus } from '@contexts/ActivityContext/useActivityStatus';
import { useMockMode } from '@contexts/useMockMode';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { buildTrafficKey } from './liveDownloadPreviews';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import Badge from '@components/ui/Badge';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { formatBytes, formatPercent, formatSpeedWithSeparatedUnit } from '@utils/formatters';
import ApiService from '@services/api.service';
import { useConnectionLost } from '@hooks/useConnectionLost';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useRefreshThrottle } from '@hooks/useRefreshThrottle';
import { useRefreshRate } from '@contexts/useRefreshRate';
import { getErrorMessage } from '@utils/error';
import type { SpeedHistorySnapshot } from '../../../types';

interface DownloadsHeaderProps {
  activeTab: 'active' | 'recent';
  onTabChange: (tab: 'active' | 'recent') => void;
}

const DownloadsHeader: React.FC<DownloadsHeaderProps> = ({ activeTab, onTabChange }) => {
  const { t } = useTranslation();
  const { downloadTotals, loading } = useDownloads();
  const signalR = useSignalR();
  const {
    speedSnapshot,
    gameSpeeds,
    activeDownloadCount,
    totalActiveClients,
    isLoading: speedLoading
  } = useSpeed();
  const activity = useActivityStatus();
  const connectionLost = useConnectionLost();
  const { mockMode } = useMockMode();
  const { timeRange } = useTimeFilter();
  const { getRefreshInterval } = useRefreshRate();
  const isHistoricalView = timeRange !== 'live';

  const [historySnapshot, setHistorySnapshot] = useState<SpeedHistorySnapshot | null>(null);
  // Read only while there is no snapshot, so a later success needs no reset.
  const [historyFailed, setHistoryFailed] = useState(false);
  // The mount, refresh events and a reconnect can overlap; only the newest read is drawn.
  const historyRequestRef = useRef(0);

  // Fetch aggregated 24h history for "today" total bytes stat.
  // This intentionally calls ApiService directly rather than using SpeedContext because
  // SpeedContext provides real-time snapshot data (current speed, active games/clients),
  // while this needs aggregated historical data (totalBytes over 24 hours) - a fundamentally
  // different concern that doesn't belong in the real-time speed context.
  const fetchHistory = useCallback(async () => {
    // The total is the real server's, which demo mode never shows.
    if (mockMode) return;
    const request = ++historyRequestRef.current;
    try {
      const data = await ApiService.getSpeedHistory(1440); // 24 hours
      if (request !== historyRequestRef.current) return;
      setHistorySnapshot(data);
    } catch (err) {
      // Background refresh - retried on the next SignalR refresh event; the header's speed/count
      // stats still come from the live SpeedContext, so this only affects the 24h history figures.
      console.error('Failed to fetch history:', getErrorMessage(err));
      if (request === historyRequestRef.current) setHistoryFailed(true);
    }
  }, [mockMode]);

  const scheduleHistoryRefresh = useRefreshThrottle(getRefreshInterval);
  // A live pass sends these events about once a second. The history uses the same cadence as the
  // other live surfaces instead of requesting its 24-hour aggregate once per event.
  const handleHistoryEvent = useCallback(
    () => scheduleHistoryRefresh(() => void fetchHistory()),
    [scheduleHistoryRefresh, fetchHistory]
  );

  // Fetch history on mount and listen for refresh events
  // Note: Speed data comes from SpeedContext (single source of truth)
  useEffect(() => {
    fetchHistory();

    // Listen for data refresh events to update history
    signalR.on('DownloadsRefresh', handleHistoryEvent);
    signalR.on('LogProcessingComplete', handleHistoryEvent);
    signalR.on('PrefillTrafficSettingChanged', handleHistoryEvent);

    return () => {
      signalR.off('DownloadsRefresh', handleHistoryEvent);
      signalR.off('LogProcessingComplete', handleHistoryEvent);
      signalR.off('PrefillTrafficSettingChanged', handleHistoryEvent);
    };
  }, [signalR, fetchHistory, handleHistoryEvent]);

  // Refresh events emitted while the connection was down are gone, so refetch on reconnect.
  useReconnectRefetch(signalR.isConnected, fetchHistory);

  // Use speedSnapshot from SpeedContext (single source of truth for real-time data)
  const isActive = speedSnapshot?.hasActiveDownloads ?? false;
  const speedUnknown = !speedSnapshot || (!isActive && !speedSnapshot.isAvailable);
  const isDownloadingDot = gameSpeeds.some((game) =>
    activity.isActive('download', buildTrafficKey(game), 'downloading')
  );
  const totalSpeed = isActive ? (speedSnapshot?.totalBytesPerSecond ?? 0) : 0;
  const activeGamesCount = activeDownloadCount;
  const activeClientsCount = totalActiveClients;
  const { value: speedValue, unit: speedUnit } = formatSpeedWithSeparatedUnit(totalSpeed);

  // Overall cache hit rate, counted server-side over every visible row rather than the recent slice
  const totalHitBytes = downloadTotals?.cacheHitBytes ?? 0;
  const totalBytesAll = totalHitBytes + (downloadTotals?.cacheMissBytes ?? 0);
  const overallHitPercent = totalBytesAll > 0 ? (totalHitBytes / totalBytesAll) * 100 : 0;

  return (
    <div className="downloads-header">
      <div className="header-content">
        {/* Left: Speed Display */}
        <div className="speed-section">
          <div className={`speed-indicator ${isDownloadingDot ? 'active' : ''}`}>
            <div className="speed-ring" />
            <TrendingUp className="speed-icon" size={28} />
          </div>

          <div className="speed-content">
            <span className="speed-label caps-label">{t('downloads.header.transferSpeed')}</span>
            <div className="speed-value">
              <span className={`speed-number ${isActive ? 'active' : ''}`}>
                {!speedSnapshot && speedLoading ? (
                  <span
                    className="inline-block h-[0.75em] w-20 rounded skeleton-shimmer"
                    aria-hidden="true"
                  />
                ) : speedUnknown ? (
                  '—'
                ) : (
                  speedValue
                )}
              </span>
              {/* A blank unit keeps the line as tall as it is with one. */}
              <span className="speed-unit">{speedUnknown ? '\u00a0' : speedUnit}</span>
            </div>
            <div className="stats-row">
              {activeGamesCount > 0 && (
                <span className="text-themed-muted">
                  {t('downloads.header.activeGames', { count: activeGamesCount })}
                </span>
              )}
              {activeClientsCount > 0 && (
                <span className="text-themed-muted">
                  {t('downloads.header.activeClients', { count: activeClientsCount })}
                </span>
              )}
              {!isActive && (
                <span className="text-themed-muted">
                  {!speedSnapshot && speedLoading ? (
                    <span
                      className="inline-block h-3 w-32 rounded skeleton-shimmer"
                      aria-hidden="true"
                    />
                  ) : speedUnknown ? (
                    // The Active tab words an outage the same way.
                    t(
                      speedSnapshot && connectionLost
                        ? 'downloads.activity.unavailableTitle'
                        : 'downloads.activity.waitingTitle'
                    )
                  ) : (
                    t('downloads.header.noActive')
                  )}
                </span>
              )}
            </div>
          </div>
        </div>

        {/* Right: Tabs & Today Stat */}
        <div className="right-section">
          <SegmentedControl
            value={activeTab}
            onChange={(next) => onTabChange(next as 'active' | 'recent')}
            showLabels
            options={[
              {
                value: 'active',
                icon: <Zap />,
                label: (
                  <>
                    {t('downloads.header.activeTab')}
                    {activeGamesCount > 0 && (
                      <Badge variant="neutral" className="badge-count">
                        {activeGamesCount}
                      </Badge>
                    )}
                  </>
                )
              },
              {
                value: 'recent',
                icon: <Clock />,
                label: t('downloads.header.recentTab')
              }
            ]}
          />

          <div className={`today-stats well-surface ${isHistoricalView ? 'disabled' : ''}`}>
            <div className="stat-pair">
              <span className="stat-pair__label">{t('downloads.header.todayLabel')}</span>
              <span className="stat-pair__value">
                {isHistoricalView ? (
                  t('downloads.header.disabled')
                ) : mockMode ? (
                  '—'
                ) : historySnapshot ? (
                  formatBytes(historySnapshot.totalBytes)
                ) : historyFailed ? (
                  '—'
                ) : (
                  <span className="h-4 w-10 rounded skeleton-shimmer" aria-hidden="true" />
                )}
                <HelpPopover position="left" width={320} aria-label={t('common.help')}>
                  <HelpSection title={t('downloads.header.help.totalBytes.title')} variant="subtle">
                    {t('downloads.header.help.totalBytes.description')}
                  </HelpSection>
                </HelpPopover>
              </span>
            </div>

            <div className="stat-pair">
              <span className="stat-pair__label">{t('downloads.header.hitRateLabel')}</span>
              <span className="stat-pair__value">
                {isHistoricalView ? (
                  t('downloads.header.disabled')
                ) : loading ? (
                  <span className="h-4 w-10 rounded skeleton-shimmer" aria-hidden="true" />
                ) : downloadTotals ? (
                  formatPercent(overallHitPercent)
                ) : (
                  '—'
                )}
                <HelpPopover position="left" width={320} aria-label={t('common.help')}>
                  <HelpSection title={t('downloads.header.help.hitRate.title')} variant="subtle">
                    {t('downloads.header.help.hitRate.description')}
                  </HelpSection>
                </HelpPopover>
              </span>
            </div>
          </div>
        </div>
      </div>
    </div>
  );
};

export default DownloadsHeader;
