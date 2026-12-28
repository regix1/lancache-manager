// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useMemo, useCallback } from 'react';
import { PieChart } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { isActiveGame, getChartGames } from '@utils/gameDetection';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { useGameDetection, useStats } from '@contexts/DashboardDataContext/hooks';
import { Card } from '@components/ui/Card';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { Button } from '@components/ui/Button';
import { IpChip } from '@components/ui/IpChip';
import { ActionMenuDivider, ActionMenuGroup, ActionMenuItem } from '@components/ui/ActionMenu';
import { SettingsMenu } from '@components/ui/SettingsMenu';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { HelpPopover, HelpSection, HelpDefinition } from '@components/ui/HelpPopover';
import { EmptyState } from '@components/ui/ManagerCard';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import DoughnutChart from './DoughnutChart';
import ChartLegend from './ChartLegend';
import { useChartData } from './useChartData';
import { getLegendColorClass } from './serviceLegendClasses';
import { formatBytes, formatPercent } from '@utils/formatters';
import type { ServiceAnalyticsChartProps, TabId, LegendItem } from './types';
import { TAB_DESCRIPTION_KEYS, ALL_GAME_SERVICES, DEFAULT_GAME_SERVICE } from './constants';
import { APP_EVENTS } from '@utils/constants';
import { useMediaQuery } from '@hooks/useMediaQuery';
import { useHeldHeight } from '@hooks/useHeldHeight';

interface TabOption {
  value: TabId;
  label: string;
  tooltip: string;
}

const ServiceAnalyticsChart: React.FC<ServiceAnalyticsChartProps> = React.memo(
  ({ serviceStats, badge, glassmorphism = false, loading = false, onExpandedChange }) => {
    const { t } = useTranslation();
    const [activeTab, setActiveTab] = useState<TabId>('service');
    const [showList, setShowList] = useState<boolean>(true);
    const [gameService, setGameService] = useState<string>(ALL_GAME_SERVICES);
    const { gameDetectionData, failed: detectionFailed } = useGameDetection();
    // A batch whose every section failed (`batchFailed`) has one box at the top of the Dashboard.
    const { failedSections, batchFailed, error, rangeFetching, batchRetrying, retryBatch } =
      useStats();
    // The Games tab draws the detection cache; every other tab draws the service stats.
    const loadError = (activeTab === 'games' ? detectionFailed : failedSections.services)
      ? error
      : null;
    const isCompareTab = activeTab === 'hit-ratio';
    const hasBreakdownList = !isCompareTab;

    // Call onExpandedChange initially and when showList changes
    React.useEffect(() => {
      onExpandedChange?.(hasBreakdownList ? showList : true);
    }, [hasBreakdownList, showList, onExpandedChange]);

    const handleToggleList = useCallback(() => {
      setShowList((prev) => !prev);
    }, []);

    const { anchorRef, holdHeight } = useHeldHeight();

    const handleTabChange = useCallback(
      (next: TabId) => {
        if (!loading) {
          holdHeight();
        }
        setActiveTab(next);
      },
      [loading, holdHeight]
    );

    const games = useMemo(() => getChartGames(gameDetectionData), [gameDetectionData]);

    // Only services that actually have games on disk are offered, so the picker never lists a
    // service that would render an empty chart. They are listed by name, so a service keeps its
    // place in the menu when the data changes.
    const gameServiceOptions = useMemo(() => {
      const bytesByService = new Map<string, number>();
      for (const game of games) {
        if (!isActiveGame(game)) continue;
        const service = game.service ?? DEFAULT_GAME_SERVICE;
        bytesByService.set(service, (bytesByService.get(service) ?? 0) + game.total_size_bytes);
      }

      return [
        {
          value: ALL_GAME_SERVICES,
          label: t('dashboard.serviceAnalytics.gameService.all')
        },
        ...[...bytesByService.keys()]
          .map((service) => ({ value: service, label: formatServiceLabel(service) }))
          .sort((a, b) => a.label.localeCompare(b.label))
      ];
    }, [games, t]);

    const filteredGames = useMemo(
      () =>
        gameService === ALL_GAME_SERVICES
          ? games
          : games.filter((game) => (game.service ?? DEFAULT_GAME_SERVICE) === gameService),
      [games, gameService]
    );

    // A rescan can drop the selected service entirely (its last game evicted). Falling back keeps
    // the view from showing an empty chart for a service the picker no longer offers.
    React.useEffect(() => {
      if (gameService === ALL_GAME_SERVICES) return;
      if (!gameServiceOptions.some((option) => option.value === gameService)) {
        setGameService(ALL_GAME_SERVICES);
      }
    }, [gameService, gameServiceOptions]);

    // The Games view is the only one with a content filter. It shows whenever the view has any
    // service at all: requiring two made it vanish on setups where detection put every game under
    // one service.
    const showServiceFilter = activeTab === 'games' && gameServiceOptions.length > 1;

    // Compare draws one split bar per service that moved data, largest first.
    const compareServices = useMemo(
      () =>
        serviceStats
          .filter((service) => service.totalBytes > 0)
          .sort((a, b) => b.totalBytes - a.totalBytes),
      [serviceStats]
    );
    // Every bar shares one axis from zero, and the largest service's bytes are its full length.
    const compareMaxBytes = compareServices.length > 0 ? compareServices[0].totalBytes : 0;

    const tabs: TabOption[] = useMemo(
      () => [
        {
          value: 'service',
          label: t('dashboard.serviceAnalytics.tabs.service'),
          tooltip: t('dashboard.serviceAnalytics.tabs.serviceDistribution')
        },
        {
          value: 'hit-ratio',
          label: t('dashboard.serviceAnalytics.tabs.hitRatio'),
          tooltip: t('dashboard.serviceAnalytics.tabs.hitRatioFull')
        },
        {
          value: 'bandwidth',
          label: t('dashboard.serviceAnalytics.tabs.bandwidth'),
          tooltip: t('dashboard.serviceAnalytics.tabs.bandwidthFull')
        },
        {
          value: 'misses',
          label: t('dashboard.serviceAnalytics.tabs.misses'),
          tooltip: t('dashboard.serviceAnalytics.tabs.missesFull')
        },
        {
          value: 'games',
          label: t('dashboard.serviceAnalytics.tabs.games'),
          tooltip: t('dashboard.serviceAnalytics.tabs.gamesFull')
        }
      ],
      [t]
    );

    // The data panel is headed with the view's long name ("Service Distribution", "Games on Disk").
    const listTitle = tabs.find((tab) => tab.value === activeTab)?.tooltip;

    // Get chart data from hook
    const chartData = useChartData(serviceStats, activeTab, filteredGames);

    // Transform to legend items
    const legendItems: LegendItem[] = useMemo(() => {
      if (chartData.isEmpty) return [];

      const dataset = chartData.datasets[0];
      const originalData = dataset.originalData ?? dataset.data;
      // A service view's label is the service key: the name is built from it here, and the color
      // is looked up with the key itself. A game's label is already its title.
      return chartData.labels.map((label, index) => ({
        label: activeTab === 'games' ? label : formatServiceLabel(label),
        value: originalData[index],
        percentage: chartData.total > 0 ? (originalData[index] / chartData.total) * 100 : 0,
        valueLabel: formatBytes(originalData[index]),
        colorClassName: getLegendColorClass(label, index, activeTab)
      }));
    }, [activeTab, chartData]);

    // The donut's middle is the only place the total shows, so its word names which total it is.
    // Compare draws no donut.
    const centerLabel = useMemo(() => {
      switch (activeTab) {
        case 'bandwidth':
          return t('dashboard.analytics.center.saved');
        case 'misses':
          return t('dashboard.analytics.center.fromInternet');
        case 'games':
          return t('dashboard.analytics.center.onDisk');
        default:
          return t('dashboard.analytics.center.served');
      }
    }, [activeTab, t]);

    const settingsLabel = t('dashboard.serviceAnalytics.settings');

    // The service picked in the menu narrows only the Games view, so only that view names it, with
    // its own x to go back to every service. It ends the title row; a phone's title row has no room
    // for the whole name, so there it opens the Games view instead, inside the body's fixed height.
    const isPhone = useMediaQuery('(max-width: 639.98px)');
    const filterChip =
      activeTab === 'games' && gameService !== ALL_GAME_SERVICES ? (
        <IpChip
          address={t('dashboard.serviceAnalytics.gameService.chip', {
            value: formatServiceLabel(gameService)
          })}
          state="added"
          mono={false}
          removeAriaLabel={t('dashboard.serviceAnalytics.gameService.remove')}
          onRemove={() => setGameService(ALL_GAME_SERVICES)}
          className="service-analytics-filter-chip"
        />
      ) : null;

    // Not on the Games tab: its figures come from the detection cache, which no range changes.
    const awaitingRange =
      rangeFetching && chartData.isEmpty && loadError === null && activeTab !== 'games';
    // Empty state keeps the body's full height so the placeholder matches neighboring cards.
    const emptyBody = (
      <div className="service-analytics-body service-analytics-body--placeholder">
        <div className="well-surface dash-well p-3 flex flex-1">
          <EmptyState
            variant="panel"
            icon={PieChart}
            title={t('dashboard.serviceAnalytics.empty.title')}
            subtitle={t('dashboard.serviceAnalytics.empty.description')}
            action={
              <Button
                variant="filled"
                color="secondary"
                size="md"
                onClick={() =>
                  window.dispatchEvent(
                    new CustomEvent(APP_EVENTS.NAVIGATE_TO_TAB, {
                      detail: { tab: 'downloads' }
                    })
                  )
                }
              >
                {t('dashboard.serviceAnalytics.empty.action')}
              </Button>
            }
          />
        </div>
      </div>
    );
    // Drawn in the loaded chart's own boxes, with five services.
    const loadingChart = (
      <div
        className="service-analytics-loading"
        data-show-list={showList}
        role="status"
        aria-live="polite"
        aria-busy="true"
      >
        <span className="sr-only">{t('common.loading')}</span>
        <div className="service-analytics-view" aria-hidden="true">
          <div className="service-analytics-chart-row">
            <div className="analytics-chart-container">
              <div className="chart-wrapper skeleton-shimmer rounded-full" />
            </div>
            {showList && (
              <div className="well-surface dash-well analytics-list-container">
                <div className="analytics-list-header">
                  <span className="text-skeleton skeleton-shimmer w-1/3" />
                </div>
                <div className="legend-list divided-list">
                  {Array.from({ length: 5 }, (_, i) => (
                    <div key={i} className="legend-item">
                      <div className="legend-row">
                        <div className="legend-label">
                          <span className="legend-name">
                            <span className="text-skeleton skeleton-shimmer w-20" />
                          </span>
                        </div>
                        <div className="legend-figures">
                          <span className="legend-value">
                            <span className="text-skeleton skeleton-shimmer w-12" />
                          </span>
                        </div>
                      </div>
                      <div className="legend-meter skeleton-shimmer" />
                    </div>
                  ))}
                </div>
              </div>
            )}
          </div>
        </div>
      </div>
    );
    const loadErrorBlock =
      loadError === null || batchFailed ? null : (
        <ErrorBlock
          className="mb-3 last:mb-0"
          title={t('dashboard.serviceAnalytics.loadFailed')}
          message={loadError}
          retryLabel={t('common.retry')}
          onRetry={retryBatch}
          retrying={batchRetrying}
        />
      );

    return (
      <Card glassmorphism={glassmorphism} className="service-chart-panel">
        {/* Header */}
        <div ref={anchorRef} className="service-analytics-header">
          <div className="service-analytics-heading">
            <h3 className="dash-panel-title">{t('dashboard.serviceAnalytics.title')}</h3>
            <HelpPopover width={320} aria-label={t('common.help')}>
              <HelpSection title={t('dashboard.serviceAnalytics.help.aboutTitle')}>
                {t('dashboard.serviceAnalytics.help.about')}
              </HelpSection>
              <HelpSection title={t('dashboard.serviceAnalytics.help.viewsTitle')} variant="subtle">
                <HelpDefinition
                  items={tabs.map((tab) => ({
                    term: tab.label,
                    description: t(
                      `dashboard.serviceAnalytics.descriptions.${TAB_DESCRIPTION_KEYS[tab.value]}`
                    )
                  }))}
                />
              </HelpSection>
            </HelpPopover>
            {!isPhone && filterChip}
          </div>

          {/* One settings menu ends the view picker's row: the list toggle, and on Games the
              service filter. Compare has no list and no filter, so it draws no menu; the slot keeps
              its width there so the view picker does not change size between tabs. */}
          <div className="service-analytics-actions">
            {hasBreakdownList && (
              <SettingsMenu label={settingsLabel}>
                {(close) => (
                  <>
                    <ActionMenuItem
                      selected={showList}
                      onClick={() => {
                        handleToggleList();
                        close();
                      }}
                    >
                      {t('dashboard.serviceAnalytics.showList')}
                    </ActionMenuItem>
                    {showServiceFilter && (
                      <>
                        <ActionMenuDivider semantic />
                        <ActionMenuGroup label={t('dashboard.serviceAnalytics.gameService.label')}>
                          {gameServiceOptions.map((option) => (
                            <ActionMenuItem
                              key={option.value}
                              selected={option.value === gameService}
                              onClick={() => {
                                setGameService(option.value);
                                close();
                              }}
                            >
                              {option.label}
                            </ActionMenuItem>
                          ))}
                        </ActionMenuGroup>
                      </>
                    )}
                  </>
                )}
              </SettingsMenu>
            )}
          </div>

          {/* Both view pickers are rendered and CSS picks one by width: the dropdown on phones
              (<=639.98px) and in the narrow two-column range (1024px to 1179.98px), where the five
              tabs do not fit beside the settings menu, and the strip of labeled tabs everywhere
              else (640px to 1023.98px and >=1180px). The hidden one is display:none, so only the
              picker on screen is in the accessibility tree. */}
          <div className="service-analytics-controls">
            <EnhancedDropdown
              options={tabs}
              value={activeTab}
              onChange={(next: string) => handleTabChange(next as TabId)}
              size="md"
              variant="button"
              className="service-analytics-view-select"
            />
            <SegmentedControl
              options={tabs}
              value={activeTab}
              onChange={(next) => handleTabChange(next as TabId)}
              size="md"
              showLabels
            />
          </div>
        </div>

        {(loading || !chartData.isEmpty) && loadErrorBlock}

        {loading ? (
          loadingChart
        ) : awaitingRange ? (
          <HeldHeight loading={emptyBody}>{loadingChart}</HeldHeight>
        ) : !chartData.isEmpty ? (
          <div className="service-analytics-body" data-show-list={hasBreakdownList && showList}>
            {isCompareTab ? (
              <div className="analytics-compare">
                <div className="well-surface dash-well p-3 analytics-list-container">
                  {/* The key names the two parts of every bar, so it heads the panel in place of
                      the view's name, which says the same thing. */}
                  <div className="analytics-list-header analytics-compare-key">
                    <span className="flex items-center gap-2">
                      <span className="legend-dot legend-color-cache-hit" />
                      {t('dashboard.analytics.compareKeyCache')}
                    </span>
                    <span className="flex items-center gap-2">
                      <span className="legend-dot legend-color-cache-miss" />
                      {t('dashboard.analytics.compareKeyInternet')}
                    </span>
                  </div>
                  <div className="analytics-compare-plot">
                    <CustomScrollbar
                      maxHeight="100%"
                      paddingMode="none"
                      radius="none"
                      className="legend-scroll csb--flow"
                    >
                      <div className="analytics-compare-list">
                        {compareServices.map((service) => (
                          <div key={service.service} className="analytics-compare-row">
                            <div className="analytics-compare-label">
                              <span className="legend-name">
                                {formatServiceLabel(service.service)}
                              </span>
                              <span className="legend-figures">
                                <span className="legend-bytes">
                                  {formatBytes(service.totalBytes)}
                                </span>
                                <span className="legend-value">
                                  {t('dashboard.analytics.compareCached', {
                                    value: formatPercent(service.cacheHitPercent)
                                  })}
                                </span>
                              </span>
                            </div>
                            {/* The bar's length is the service's bytes; its cache part is the hit share. */}
                            <div
                              className="analytics-compare-bar legend-color-cache-miss"
                              style={
                                {
                                  '--compare-share': `${(service.totalBytes / compareMaxBytes) * 100}%`
                                } as React.CSSProperties
                              }
                            >
                              <div
                                className="analytics-compare-bar-hit legend-color-cache-hit"
                                style={
                                  {
                                    '--progress-width': `${service.cacheHitPercent}%`
                                  } as React.CSSProperties
                                }
                              />
                            </div>
                          </div>
                        ))}
                      </div>
                    </CustomScrollbar>
                    <div className="analytics-compare-axis">
                      <span>{formatBytes(0)}</span>
                      <span>{formatBytes(compareMaxBytes)}</span>
                    </div>
                    <div className="flex items-center gap-2 text-sm text-themed-muted">
                      {t('dashboard.analytics.missesNote')}
                      <HelpPopover width={320} aria-label={t('common.help')}>
                        {t('dashboard.serviceAnalytics.descriptions.misses')}
                      </HelpPopover>
                    </div>
                  </div>
                </div>
              </div>
            ) : (
              // Every donut view draws the same wrapper, so the chart stays mounted across views.
              <div className="service-analytics-view">
                {isPhone && filterChip !== null && (
                  <div className="cluster service-analytics-filter-row">{filterChip}</div>
                )}
                <div className="service-analytics-chart-row">
                  <div className="analytics-chart-container">
                    <DoughnutChart
                      labels={chartData.labels}
                      datasets={chartData.datasets}
                      total={chartData.total}
                      centerLabel={centerLabel}
                      gameSliceExtras={chartData.gameSliceExtras}
                      ariaLabel={t('dashboard.serviceAnalytics.tabs.serviceDistribution')}
                    />
                  </div>
                  {showList && (
                    <div className="well-surface dash-well analytics-list-container">
                      <div className="analytics-list-header">{listTitle}</div>
                      <ChartLegend items={legendItems} />
                    </div>
                  )}
                </div>
              </div>
            )}
          </div>
        ) : loadError !== null ? (
          <HeldHeight loading={loadingChart}>
            {loadErrorBlock ?? (
              <div className="well-surface dash-well mb-4 min-[1180px]:mb-2 p-3 flex flex-1">
                <EmptyState
                  variant="panel"
                  icon={PieChart}
                  title={t('dashboard.serviceAnalytics.loadFailed')}
                />
              </div>
            )}
          </HeldHeight>
        ) : (
          emptyBody
        )}
        {/* Outside the branches: the range still applies when the panel has nothing to show, and
            every other card keeps its chip in that state. */}
        {badge ? <div className="dash-range-footer">{badge}</div> : null}
      </Card>
    );
  }
);

ServiceAnalyticsChart.displayName = 'ServiceAnalyticsChart';

export default ServiceAnalyticsChart;
