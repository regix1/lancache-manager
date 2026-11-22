import React, { useMemo, useState, useCallback, useContext, useEffect } from 'react';
import { Activity, Clock, Rows3 } from 'lucide-react';
import { type TFunction } from 'i18next';
import { useTranslation } from 'react-i18next';
import { formatBytes, formatPercent, formatSpeed } from '@utils/formatters';
import BadgesRow from '../downloads/BadgesRow';
import { Card } from '@components/ui/Card';
import { Button } from '@components/ui/Button';
import Badge from '@components/ui/Badge';
import { EmptyState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { Alert } from '@components/ui/Alert';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { ClientIpDisplay } from '@components/ui/ClientIpDisplay';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { Tooltip } from '@components/ui/Tooltip';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { useDownloads, useStats } from '@contexts/DashboardDataContext/hooks';
import {
  DownloadFilterFetchContext,
  type DashboardGameGroup,
  type DownloadFilters
} from '@contexts/DashboardDataContext/types';
import { useDownloadAssociations } from '@contexts/useDownloadAssociations';
import { useClientGroups } from '@contexts/useClientGroups';
import { useClientHostnames } from '@contexts/useClientHostnames';
import { useSpeed } from '@contexts/SpeedContext/useSpeed';
import { useActivityStatus } from '@contexts/ActivityContext/useActivityStatus';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { useConnectionLost } from '@hooks/useConnectionLost';
import EventBadge from '../downloads/EventBadge';
import LiveDownloadRows from '../downloads/LiveDownloadRows';
import { useLiveDownloadPreviews } from '../downloads/useLiveDownloadPreviews';
import {
  buildTrafficKey,
  filterLivePreviews,
  getGameDisplayName,
  getLiveGameDisplayName
} from '../downloads/liveDownloadPreviews';
import { storage } from '@utils/storage';
import { APP_EVENTS, STORAGE_KEYS } from '@utils/constants';
import {
  formatServiceLabel,
  getServiceDisplayName,
  getServiceFilterKey
} from '@utils/serviceDisplayName';
import { buildClientFilterOptions, findClientFilterGroup } from '@utils/clientFilterOptions';
import { efficiencyTier, HIT_TIER_CLASS } from '@utils/efficiencyTier';
import type { Download, EventSummary, GameSpeedInfo, GameDetectionSummary } from '@/types';
import { downloadGameKey, resolveGameDetection } from '@utils/gameDetection';

/** What the panel hands the provider back when it holds no selection of its own. */
const UNFILTERED_DOWNLOADS: DownloadFilters = { service: 'all', client: 'all' };

interface RecentDownloadsPanelProps {
  /** The games the panel draws, folded and ordered by the server. */
  groups: DashboardGameGroup[];
  /** The raw rows behind them, which only the in-progress previews read. */
  downloads: Download[];
  /** The dashboard's range chip, shown beside the title. */
  badge?: React.ReactNode;
  loading?: boolean;
  timeRange?: string;
  glassmorphism?: boolean;
  detectionLookup?: Map<number, GameDetectionSummary> | null;
  detectionByKey?: Map<string, GameDetectionSummary> | null;
  detectionByService?: Map<
    string,
    { service_name: string; cache_files_found: number; total_size_bytes: number }
  > | null;
}

// Active download item component using real-time speed data
const ActiveDownloadItem: React.FC<{
  game: GameSpeedInfo;
  t: TFunction;
}> = ({ game, t }) => {
  const activity = useActivityStatus();
  const downloading = activity.isActive('download', buildTrafficKey(game), 'downloading');
  const displayName = getLiveGameDisplayName(
    game,
    game.depotId
      ? t('downloads.active.depotLabel', { depotId: game.depotId })
      : getServiceDisplayName(game.service)
  );
  return (
    <div className="rdl-row rdl-row-active">
      <div className="rdl-row-main">
        {downloading && (
          <div className="rdl-active-indicator">
            <div className="rdl-pulse-ring" />
            <div className="rdl-pulse-dot" />
          </div>
        )}
        <div className="rdl-row-info">
          <div className="rdl-row-name">
            <Tooltip content={displayName} position="top" className="flex min-w-0">
              <span className="rdl-name-text">{displayName}</span>
            </Tooltip>
          </div>
          <div className="rdl-row-meta">
            <BadgesRow service={game.service} showDatasource={false} />
            <span className="rdl-meta-sep">•</span>
            <span>{formatBytes(game.totalBytes)}</span>
            <span className="rdl-meta-sep">•</span>
            <span>
              {game.requestCount} {t('dashboard.downloadsPanel.req')}
            </span>
          </div>
        </div>
      </div>
      <div className="rdl-row-stats">
        <div className="rdl-row-figures">
          <span className="rdl-row-speed tabular-nums">{formatSpeed(game.bytesPerSecond)}</span>
          <div
            className={`tabular-nums rdl-hit ${HIT_TIER_CLASS[efficiencyTier(game.cacheHitPercent)]}`}
          >
            {formatPercent(game.cacheHitPercent, 0)} {t('dashboard.downloadsPanel.hitLabel')}
          </div>
        </div>
      </div>
    </div>
  );
};

// Recent download item component
interface RecentDownloadItemProps {
  item: DashboardGameGroup | Download;
  events?: EventSummary[];
  detectionLookup?: Map<number, GameDetectionSummary> | null;
  detectionByKey?: Map<string, GameDetectionSummary> | null;
  detectionByService?: Map<
    string,
    { service_name: string; cache_files_found: number; total_size_bytes: number }
  > | null;
  detailed?: boolean;
}

const RecentDownloadItem: React.FC<RecentDownloadItemProps> = ({
  item,
  events = [],
  detectionLookup = null,
  detectionByKey = null,
  detectionByService = null,
  detailed = false
}) => {
  const { t } = useTranslation();
  // The group carries no member rows, so the field that tells the two shapes apart has to be one
  // only the group has. A test for a member array would be false for every group and would send
  // each one down the single-download branch without failing anything.
  const isGroup = 'downloadIds' in item;
  // The group id says which kind of group it is: a resolved title keys on the game, anything else
  // keys on the folded service.
  const isServiceBucket = isGroup && item.id.startsWith('service-');
  const display = isGroup
    ? {
        service: item.service,
        // A game group's name is its resolved title and is printed as it arrived. A service
        // bucket's name is the folded service itself, so the label around it is written here in
        // the reader's language rather than shipped in English from the server.
        name: isServiceBucket
          ? item.name.toLowerCase() === 'epicgames'
            ? 'Epic Games'
            : t('dashboard.downloadsPanel.serviceGroup', {
                service: formatServiceLabel(item.name)
              })
          : getGameDisplayName(item.name, item.service, item.name),
        totalBytes: item.totalBytes,
        cacheHitPercent: item.totalBytes > 0 ? (item.cacheHitBytes / item.totalBytes) * 100 : 0,
        cacheHitBytes: item.cacheHitBytes,
        startTime: item.lastSeen,
        clientInfo: t('downloads.tab.normal.counts.clients', { count: item.clientIps.length }),
        clientIp: null as string | null, // Multiple clients, no single IP
        count: item.count,
        isEvicted: item.isEvicted,
        isPartiallyEvicted: item.isPartiallyEvicted,
        steamAppId: item.steamAppId ?? null,
        gameKey: downloadGameKey(item)
      }
    : {
        service: item.service,
        name: getGameDisplayName(
          item.gameName,
          item.service,
          item.depotId
            ? t('downloads.active.depotLabel', { depotId: item.depotId })
            : getServiceDisplayName(item.service)
        ),
        totalBytes: item.totalBytes,
        cacheHitPercent: item.cacheHitPercent,
        cacheHitBytes: item.cacheHitBytes,
        startTime: item.startTimeUtc,
        clientInfo: item.clientIp, // Fallback for display
        clientIp: item.clientIp, // Single client IP for nickname lookup
        count: 1,
        isEvicted: item.isEvicted,
        isPartiallyEvicted: false,
        steamAppId: item.steamAppId ?? null,
        gameKey: null
      };

  const detection = isServiceBucket
    ? resolveGameDetection(
        null,
        null,
        detectionLookup,
        detectionByKey,
        display.service,
        detectionByService
      )
    : resolveGameDetection(
        display.steamAppId,
        display.gameKey,
        detectionLookup,
        detectionByKey,
        display.service,
        detectionByService
      );
  const diskSizeBytes = detection?.total_size_bytes;

  const hitTooltip =
    display.cacheHitBytes > 0
      ? diskSizeBytes
        ? t('dashboard.downloadsPanel.hitTooltipDetailed', {
            percent: formatPercent(display.cacheHitPercent),
            saved: formatBytes(display.cacheHitBytes),
            disk: formatBytes(diskSizeBytes)
          })
        : t('dashboard.downloadsPanel.hitTooltipSaved', {
            percent: formatPercent(display.cacheHitPercent),
            saved: formatBytes(display.cacheHitBytes)
          })
      : t('dashboard.downloadsPanel.hitTooltip', {
          percent: formatPercent(display.cacheHitPercent)
        });

  const formattedTime = useFormattedDateTime(display.startTime);
  const showsDownloadCount = isGroup && display.count > 1;
  const downloadCountText = t('dashboard.downloadsPanel.downloadCount', { count: display.count });

  // Shared hit-rate band so the simple and detailed views color the figure the
  // same way (green = mostly served from cache, red = mostly missed).
  const hitClass = HIT_TIER_CLASS[efficiencyTier(display.cacheHitPercent)];

  const handleClick = useCallback(() => {
    // Service buckets use a synthesized display name ("Wsus Downloads") that the
    // downloads search can't match — search by the raw service instead.
    storage.setItem('lancache_downloads_search', isServiceBucket ? display.service : display.name);
    window.dispatchEvent(
      new CustomEvent(APP_EVENTS.NAVIGATE_TO_TAB, { detail: { tab: 'downloads' } })
    );
  }, [isServiceBucket, display.service, display.name]);

  return (
    <div
      className={`rdl-row rdl-row-clickable${display.isEvicted ? ' evicted-row' : ''}`}
      onClick={handleClick}
      role="button"
      tabIndex={0}
      onKeyDown={(e: React.KeyboardEvent) => {
        if (e.key === 'Enter' || e.key === ' ') handleClick();
      }}
    >
      <div className="rdl-row-main">
        <div className="rdl-row-info">
          <div className="rdl-row-name">
            {!detailed && <BadgesRow service={display.service} showDatasource={false} />}
            <Tooltip content={display.name} position="top" className="flex min-w-0">
              <span className="rdl-name-text">{display.name}</span>
            </Tooltip>
          </div>
          {detailed && (
            <div className="rdl-row-meta">
              <BadgesRow
                service={display.service}
                showDatasource={false}
                isEvicted={display.isEvicted}
                isPartiallyEvicted={display.isPartiallyEvicted}
              />
              <span className="rdl-meta-sep">•</span>
              <span>
                {display.clientIp ? (
                  <ClientIpDisplay clientIp={display.clientIp} />
                ) : (
                  display.clientInfo
                )}
              </span>
              <span className="rdl-meta-sep">•</span>
              <span>{formattedTime}</span>
              {showsDownloadCount && (
                <>
                  <span className="rdl-meta-sep">•</span>
                  <span>{downloadCountText}</span>
                </>
              )}

              {events.length > 0 &&
                events
                  .slice(0, 1)
                  .map((event) => <EventBadge key={event.id} event={event} size="sm" />)}
            </div>
          )}
        </div>
      </div>
      <div className="rdl-row-stats">
        <div className="rdl-row-figures">
          <span className="rdl-row-size">{formatBytes(display.totalBytes)}</span>
          {detailed ? (
            <div className="rdl-row-subline">
              {diskSizeBytes ? (
                <span className="rdl-row-sub">
                  {t('dashboard.downloadsPanel.onDisk', { size: formatBytes(diskSizeBytes) })} ·
                </span>
              ) : null}
              <Tooltip content={hitTooltip} className={`tabular-nums rdl-hit ${hitClass}`}>
                {formatPercent(display.cacheHitPercent)} {t('dashboard.downloadsPanel.hitLabel')}
              </Tooltip>
            </div>
          ) : (
            (showsDownloadCount || display.totalBytes > 0) && (
              <div className="rdl-row-subline">
                {showsDownloadCount && (
                  <span className="rdl-row-sub">
                    {downloadCountText}
                    {display.totalBytes > 0 && ' ·'}
                  </span>
                )}
                {display.totalBytes > 0 && (
                  <Tooltip content={hitTooltip} className={`tabular-nums rdl-hit ${hitClass}`}>
                    {formatPercent(display.cacheHitPercent)}{' '}
                    {t('dashboard.downloadsPanel.hitLabel')}
                  </Tooltip>
                )}
              </div>
            )
          )}
        </div>
      </div>
    </div>
  );
};

const RecentDownloadsPanel: React.FC<RecentDownloadsPanelProps> = ({
  groups = [],
  downloads = [],
  badge,
  loading = false,
  timeRange = 'live',
  glassmorphism = false,
  detectionLookup = null,
  detectionByKey = null,
  detectionByService = null
}) => {
  const { t } = useTranslation();
  const [selectedService, setSelectedService] = useState<string>('all');
  const [selectedClient, setSelectedClient] = useState<string>('all');
  const [viewMode, setViewMode] = useState<'recent' | 'active'>('recent');
  // Simple rows by default; the header toggle opts into the detailed stats view.
  const [showDetails, setShowDetails] = useState(
    () => storage.getItem(STORAGE_KEYS.RECENT_DOWNLOADS_DETAILED) === 'true'
  );
  const toggleDetails = () => {
    const next = !showDetails;
    setShowDetails(next);
    storage.setItem(STORAGE_KEYS.RECENT_DOWNLOADS_DETAILED, String(next));
  };

  const { fetchAssociations, getAssociations, refreshVersion } = useDownloadAssociations();
  const { getGroupForIp } = useClientGroups();
  const { getHostnameForIp } = useClientHostnames();
  // The dropdowns list every service and client the range holds, so those two come back
  // unfiltered; the totals and the rows below them come back narrowed by the selection.
  const {
    filteredDownloadTotals,
    serviceOptions,
    clientOptions: clientAddresses,
    setDownloadFilters,
    failed,
    error,
    refreshDownloads
  } = useDownloads();
  const loadError = failed ? error : null;
  // A batch whose every section failed has one box at the top of the Dashboard instead.
  const { batchFailed } = useStats();
  // Set while the answer to the current selection is still on its way. The rows below narrow
  // themselves the moment a dropdown moves; the totals cannot, so they need a way to say so.
  const downloadFilterFetching = useContext(DownloadFilterFetchContext);
  const { speedSnapshot, gameSpeeds, activeDownloadCount, isLoading: speedLoading } = useSpeed();
  const connectionLost = useConnectionLost();
  const { timeRange: contextTimeRange, selectedEventIds } = useTimeFilter();

  // Match Dashboard/DownloadsTab: non-live time range or event filter disables live Active tab
  const isHistoricalView = contextTimeRange !== 'live' || selectedEventIds.length > 0;

  // In-progress previews for the Recent view (live range, no event filter only). Matching runs
  // against the slice the server sent, which carries every still-running row whatever its age -
  // that row is what retires the preview beside it, and a preview the selection hides is dropped
  // by the same predicates below, so neither can be left stranded. Previews never enter the
  // recorded rows, the grouped items, the footer stats, or the association fetches.
  const livePreviews = useLiveDownloadPreviews(
    downloads,
    viewMode === 'recent' && !isHistoricalView
  );

  const getTimeRangeLabel = useMemo(() => {
    const key = `dashboard.downloadsPanel.timeRanges.${timeRange}` as const;
    return t(key);
  }, [timeRange, t]);

  // Group raw service names by their folded display name (e.g. "xbox" and
  // "xboxlive" both fold to "Xbox") so the filter dropdown shows one entry
  // per displayed name instead of one per raw alias. The fold stays here
  // because the server sends the raw names it recorded.
  const serviceFilterOptions = useMemo(() => {
    const representatives = new Map<string, string>();
    serviceOptions.forEach(({ service }) => {
      const key = getServiceFilterKey(service);
      if (!representatives.has(key)) {
        representatives.set(key, service);
      }
    });
    return Array.from(representatives.entries())
      .map(([key, service]) => ({ key, service }))
      .sort((a, b) => a.key.localeCompare(b.key));
  }, [serviceOptions]);

  const { clientGroups } = useClientGroups();

  const availableClients = useMemo(() => [...clientAddresses].sort(), [clientAddresses]);

  const clientOptions = useMemo(
    () =>
      buildClientFilterOptions(
        availableClients,
        getGroupForIp,
        getHostnameForIp,
        t('dashboard.downloadsPanel.allClients')
      ),
    [availableClients, getGroupForIp, getHostnameForIp, t]
  );

  // A selection naming a group that no longer exists resolves to null and is sent on as a plain
  // address, where it matches nothing, rather than quietly dropping the filter.
  const selectedClientGroup = useMemo(
    () => findClientFilterGroup(selectedClient, clientGroups),
    [selectedClient, clientGroups]
  );

  // Both filters are query parameters now, so the totals and the rows arrive already narrowed.
  // A group is sent as its member addresses, which the query takes as a list, so a group narrows
  // the totals as exactly as a single address does.
  useEffect(() => {
    setDownloadFilters({
      service: selectedService,
      client: selectedClientGroup ? selectedClientGroup.memberIps.join(',') : selectedClient
    });
  }, [selectedService, selectedClient, selectedClientGroup, setDownloadFilters]);

  // The provider outlives this panel while the selection does not, so a filter left behind would
  // narrow the batch for every other page.
  useEffect(() => () => setDownloadFilters(UNFILTERED_DOWNLOADS), [setDownloadFilters]);

  // Panel filters applied to previews with the same predicates as the recorded rows.
  const visibleLivePreviews = useMemo(() => {
    if (livePreviews.length === 0) return livePreviews;
    const clientFilter =
      selectedClient === 'all'
        ? { type: 'all' as const }
        : selectedClientGroup
          ? { type: 'group' as const, memberIps: selectedClientGroup.memberIps }
          : { type: 'ip' as const, ip: selectedClient };
    return filterLivePreviews(livePreviews, {
      serviceFilterKey: selectedService,
      clientFilter
    });
  }, [livePreviews, selectedService, selectedClient, selectedClientGroup]);

  // The server narrows these groups too, but only after a round trip, and the refetch leaves the
  // previous rows on screen while it runs. Applying the same predicate here drops the groups the
  // new selection excludes as soon as it is made; the response then replaces the list outright,
  // and every group in it already satisfies this predicate, so it changes nothing once it lands.
  // A group's totals stay the whole game's until that answer arrives. The footer totals are not
  // computed from these groups - they stay the server's.
  const visibleGroups = useMemo(() => {
    return groups.filter((group) => {
      if (selectedService !== 'all' && getServiceFilterKey(group.service) !== selectedService) {
        return false;
      }
      if (selectedClient === 'all') return true;
      return selectedClientGroup
        ? group.clientIps.some((ip) => selectedClientGroup.memberIps.includes(ip))
        : group.clientIps.includes(selectedClient);
    });
  }, [groups, selectedService, selectedClient, selectedClientGroup]);

  const displayCount = 10;

  // Live previews render above the recorded rows and share the 10-row cap. Recorded rows
  // yield space to previews; footer stats and the association fetch stay recorded-only.
  // The groups arrive newest game first, so the slice is the newest ones and nothing re-sorts.
  const displayedLivePreviews = visibleLivePreviews.slice(0, displayCount);
  const visibleDbItems = visibleGroups.slice(
    0,
    Math.max(0, displayCount - displayedLivePreviews.length)
  );

  // Fetch associations for every member of the displayed groups, not only the newest ones, so a
  // badge on an old member still resolves.
  useEffect(() => {
    const downloadIds: number[] = [];
    visibleGroups.slice(0, displayCount).forEach((group) => {
      group.downloadIds.forEach((id) => downloadIds.push(id));
    });

    if (downloadIds.length > 0) {
      fetchAssociations(downloadIds);
    }
  }, [visibleGroups, fetchAssociations, refreshVersion]);

  // Added up over the selection server-side, not over the rows on screen: those are the most
  // recent slice of it, so summing them would read low on any busy range. The narrowed total is
  // the one that moves with these dropdowns; the unfiltered one belongs to the downloads page,
  // which shares this provider and must not see a dashboard selection.
  const stats = useMemo(() => {
    if (!filteredDownloadTotals) return { totalBytes: 0, overallHitRate: 0 };
    const totalBytes = filteredDownloadTotals.cacheHitBytes + filteredDownloadTotals.cacheMissBytes;
    const overallHitRate =
      totalBytes > 0 ? (filteredDownloadTotals.cacheHitBytes / totalBytes) * 100 : 0;
    return { totalBytes, overallHitRate };
  }, [filteredDownloadTotals]);

  // Active downloads data from speed context (same source as Active Downloads stat card)
  const activeGames = gameSpeeds;
  const activeCount = activeDownloadCount;
  const totalSpeed = speedSnapshot?.totalBytesPerSecond ?? 0;
  const hasActiveDownloads = speedSnapshot?.hasActiveDownloads ?? false;

  const hitRateClass = HIT_TIER_CLASS[efficiencyTier(stats.overallHitRate)];

  // Footer readout only appears once there's real data to summarize, so an
  // empty panel shows no placeholder strip (matches Service Analytics / Peak Usage).
  const showFooterReadout =
    viewMode === 'active'
      ? hasActiveDownloads && activeGames.length > 0
      : !loading && visibleGroups.length > 0;

  const loadErrorBlock =
    loadError === null || batchFailed ? null : (
      <ErrorBlock
        title={t('dashboard.downloadsPanel.loadFailed')}
        message={loadError}
        retryLabel={t('common.retry')}
        onRetry={() => refreshDownloads()}
      />
    );

  return (
    <Card glassmorphism={glassmorphism} className="recent-downloads-panel">
      {/* Header: the title owns the first row and every control shares the second one, so this panel
          keeps the same two-row rhythm as the chart panel beside it and the two sets of rows land on
          the same baselines. */}
      <div className="rdl-header">
        <h3 className="dash-panel-title">{t('dashboard.downloadsPanel.title')}</h3>

        <div className="rdl-view-switch">
          <SegmentedControl
            options={[
              {
                value: 'recent',
                label: t('dashboard.downloadsPanel.recent')
              },
              {
                value: 'active',
                label: (
                  <>
                    {t('dashboard.downloadsPanel.active')}
                    {activeCount > 0 && (
                      <Badge variant="neutral" className="badge-count">
                        {activeCount}
                      </Badge>
                    )}
                  </>
                )
              }
            ]}
            value={viewMode}
            onChange={(value) => setViewMode(value as 'recent' | 'active')}
            size="md"
            showLabels={true}
          />
        </div>

        {/* Filters (only for recent view). The detail toggle leads the row, immediately left of the
            service filter. The row itself renders for the whole recent view, not only when there are
            downloads to filter, so the toggle keeps the visibility it had in the header. */}
        {viewMode === 'recent' && (
          <div className="rdl-filters">
            <Tooltip
              content={t('dashboard.downloadsPanel.showDetails')}
              className="rdl-detail-toggle-slot"
            >
              <Button
                variant="menu"
                size="md"
                open={showDetails}
                onClick={toggleDetails}
                aria-label={t('dashboard.downloadsPanel.showDetails')}
                aria-pressed={showDetails}
                className="btn-icon-square"
              >
                <Rows3 className="w-4 h-4" />
              </Button>
            </Tooltip>
            {serviceFilterOptions.length > 0 && (
              <>
                <EnhancedDropdown
                  options={[
                    { value: 'all', label: t('dashboard.downloadsPanel.allServices') },
                    ...serviceFilterOptions.map(({ key, service }) => ({
                      value: key,
                      label: formatServiceLabel(service)
                    }))
                  ]}
                  value={selectedService}
                  onChange={setSelectedService}
                  size="md"
                  variant="button"
                  prefix={t('dashboard.downloadsPanel.servicePrefix')}
                  className="rdl-filter-select"
                />
                <EnhancedDropdown
                  options={clientOptions}
                  value={selectedClient}
                  onChange={setSelectedClient}
                  size="md"
                  variant="button"
                  prefix={t('dashboard.downloadsPanel.clientPrefix')}
                  className="rdl-filter-select rdl-client-filter"
                />
              </>
            )}
          </div>
        )}
      </div>

      {/* Downloads list */}
      <div className="rdl-well well-surface">
        <CustomScrollbar maxHeight="380px" paddingMode="none" radius="none" className="rdl-scroll">
          <div className="rdl-list divided-list">
            {viewMode === 'active' ? (
              speedLoading ? (
                <div role="status" aria-live="polite" aria-busy="true">
                  <span className="sr-only">
                    {t('dashboard.downloadsPanel.emptyStates.loading')}
                  </span>
                  <div className="flex flex-col gap-3 py-2" aria-hidden="true">
                    {Array.from({ length: 3 }).map((_, i) => (
                      <div key={i} className="rdl-row">
                        <div className="rdl-row-main">
                          <div className="rdl-active-indicator skeleton-shimmer rounded-full" />
                          <div className="rdl-row-info">
                            <div className="rdl-row-name">
                              <div
                                className={`skeleton-shimmer rounded h-3.5 ${i % 2 === 0 ? 'w-2/5' : 'w-1/2'}`}
                              />
                            </div>
                            <div className="rdl-row-meta">
                              <div className="skeleton-shimmer rounded h-4 w-14" />
                              <div className="skeleton-shimmer rounded h-2.5 w-16" />
                            </div>
                          </div>
                        </div>
                        <div className="rdl-row-stats">
                          <div className="rdl-row-figures">
                            <div className="skeleton-shimmer rounded h-3.5 w-12" />
                            <div className="skeleton-shimmer rounded h-2.5 w-10" />
                          </div>
                        </div>
                      </div>
                    ))}
                  </div>
                </div>
              ) : !speedSnapshot || (!speedSnapshot.isAvailable && !hasActiveDownloads) ? (
                // During an outage the snapshot is a local copy whose rows aged out, so the panel
                // says updates stopped rather than that live activity is not tracked.
                speedSnapshot && connectionLost ? (
                  <div className="p-3">
                    <Alert color="yellow" title={t('downloads.activity.unavailableTitle')}>
                      {t('downloads.activity.unavailableDescription')}
                    </Alert>
                  </div>
                ) : (
                  <EmptyState
                    variant="panel"
                    icon={Activity}
                    title={t('downloads.activity.waitingTitle')}
                    subtitle={t('downloads.activity.waitingDescription')}
                  />
                )
              ) : hasActiveDownloads && activeGames.length > 0 ? (
                <>
                  {!speedSnapshot.isAvailable && (
                    <div className="p-3">
                      <Alert color="yellow" title={t('downloads.activity.unavailableTitle')}>
                        {t('downloads.activity.unavailableDescription')}
                      </Alert>
                    </div>
                  )}
                  {activeGames.map((game) => (
                    <ActiveDownloadItem key={game.key} game={game} t={t} />
                  ))}
                </>
              ) : (
                <EmptyState
                  variant="panel"
                  icon={Activity}
                  title={t('dashboard.downloadsPanel.emptyStates.noActive')}
                  subtitle={t('dashboard.downloadsPanel.emptyStates.noActiveDesc')}
                />
              )
            ) : (
              <>
                {/* A failed refresh keeps the recorded rows already shown, so the box sits above
                    them; with no rows it takes the empty state's place below. The inset wrapper
                    hides when the box renders nothing under the connection banner. */}
                {loadErrorBlock !== null && visibleDbItems.length > 0 && (
                  <div className="p-3 empty:hidden">{loadErrorBlock}</div>
                )}
                {/* In-progress previews stay visible even while the recorded list is
                    loading or empty - they come from the speed snapshot, not the DB. */}
                <LiveDownloadRows previews={displayedLivePreviews} />
                {loading ? (
                  <div className="recent-downloads-skeleton">
                    {Array.from({ length: 5 }).map((_, i) => (
                      <div key={i} className="recent-downloads-skeleton-row">
                        <div className="recent-downloads-skeleton-icon skeleton-shimmer" />
                        <div className="recent-downloads-skeleton-content">
                          <div className="recent-downloads-skeleton-title skeleton-shimmer" />
                          <div className="recent-downloads-skeleton-meta skeleton-shimmer" />
                        </div>
                        <div className="recent-downloads-skeleton-stats">
                          <div className="recent-downloads-skeleton-size skeleton-shimmer" />
                          <div className="recent-downloads-skeleton-date skeleton-shimmer" />
                          <div className="recent-downloads-skeleton-hit-rate skeleton-shimmer" />
                        </div>
                      </div>
                    ))}
                  </div>
                ) : visibleDbItems.length > 0 ? (
                  visibleDbItems.map((item) => {
                    const events = Array.from(
                      item.downloadIds.reduce((acc, id) => {
                        getAssociations(id).events.forEach((e) => acc.set(e.id, e));
                        return acc;
                      }, new Map<number, EventSummary>())
                    ).map(([, e]) => e);
                    return (
                      <RecentDownloadItem
                        key={item.id}
                        item={item}
                        events={events}
                        detectionLookup={detectionLookup}
                        detectionByKey={detectionByKey}
                        detectionByService={detectionByService}
                        detailed={showDetails}
                      />
                    );
                  })
                ) : loadError !== null ? (
                  loadErrorBlock !== null && (
                    <div className="p-3 empty:hidden">{loadErrorBlock}</div>
                  )
                ) : displayedLivePreviews.length === 0 ? (
                  // A selection whose rows are all older than the slice held here empties the list
                  // as soon as it is made, and the answer that refills it is a round trip away.
                  // Saying nothing was recorded would be wrong for that stretch.
                  downloadFilterFetching ? (
                    <div className="flex items-center justify-center gap-2 py-4 text-sm text-themed-muted">
                      <LoadingSpinner size="sm" inline />
                      <span>{t('dashboard.downloadsPanel.emptyStates.loading')}</span>
                    </div>
                  ) : (
                    <EmptyState
                      variant="panel"
                      icon={Clock}
                      title={t('dashboard.downloadsPanel.emptyStates.noDownloads')}
                      // "All Time" and "Custom" do not read as a period inside a sentence.
                      subtitle={
                        timeRange === 'live' || timeRange === 'custom'
                          ? t('dashboard.downloadsPanel.emptyStates.noDownloadsToShow')
                          : t('dashboard.downloadsPanel.emptyStates.noDownloadsInPeriod', {
                              period: getTimeRangeLabel.toLowerCase()
                            })
                      }
                    />
                  )
                ) : null}
              </>
            )}
          </div>
        </CustomScrollbar>
      </div>

      {/* Labeled readout strip, pinned to the card bottom to mirror Service Analytics.
          Only shown once there's real data (no placeholder strip on an empty panel). */}
      {showFooterReadout && (
        <div className="dash-readout dash-readout--footer">
          {viewMode === 'active' ? (
            <>
              <div className="dash-readout-item">
                <div className={`dash-readout-value${hasActiveDownloads ? ' is-success' : ''}`}>
                  {hasActiveDownloads ? formatSpeed(totalSpeed) : '—'}
                </div>
                <div className="caps-label caps-label--wide dash-readout-label">
                  {t('dashboard.downloadsPanel.speed')}
                </div>
              </div>
              <div className="dash-readout-item">
                <div className="dash-readout-value">{activeCount}</div>
                <div className="caps-label caps-label--wide dash-readout-label">
                  {t('dashboard.downloadsPanel.game', { count: activeCount })}
                </div>
              </div>
              <div className="dash-readout-item">
                <div className="dash-readout-value">
                  <span className="rdl-live-dot" />
                  {t('dashboard.downloadsPanel.live')}
                </div>
                <div className="caps-label caps-label--wide dash-readout-label">
                  {t('dashboard.downloadsPanel.period')}
                </div>
              </div>
            </>
          ) : (
            <>
              <div className="dash-readout-item">
                {/* The figure is the server's, computed over the whole selection, so until the new
                    answer lands it is still the previous selection's. Muted and marked busy for
                    that stretch rather than reading as the answer to the dropdown just moved. */}
                <div
                  className={`dash-readout-value${
                    downloadFilterFetching
                      ? ' is-stale'
                      : stats.totalBytes > 0
                        ? ` ${hitRateClass}`
                        : ''
                  }`}
                  aria-busy={downloadFilterFetching}
                >
                  {stats.totalBytes > 0 ? formatPercent(stats.overallHitRate) : '—'}
                  {downloadFilterFetching && <LoadingSpinner size="xs" inline />}
                </div>
                <div className="caps-label caps-label--wide dash-readout-label">
                  {t('dashboard.downloadsPanel.hitRate')}
                </div>
              </div>
              {visibleGroups.length > 0 && (
                <div className="dash-readout-item">
                  <div className="dash-readout-value">
                    {visibleDbItems.length} / {visibleGroups.length}
                  </div>
                  <div className="caps-label caps-label--wide dash-readout-label">
                    {t('dashboard.downloadsPanel.showingLabel')}
                  </div>
                </div>
              )}
            </>
          )}
        </div>
      )}
      {/* Joins the strip above when there is one, rules the card off itself when there is not. */}
      {badge ? (
        <div
          className={`dash-range-footer${showFooterReadout ? ' dash-range-footer--seamless' : ''}`}
        >
          {badge}
        </div>
      ) : null}
    </Card>
  );
};

RecentDownloadsPanel.displayName = 'RecentDownloadsPanel';

export default React.memo(RecentDownloadsPanel);
