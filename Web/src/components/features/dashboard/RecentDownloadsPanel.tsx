// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useMemo, useState, useCallback, useContext, useEffect } from 'react';
import { Activity, Clock } from 'lucide-react';
import { type TFunction } from 'i18next';
import { useTranslation } from 'react-i18next';
import { formatBytes, formatPercent, formatSpeed } from '@utils/formatters';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';
import { Card } from '@components/ui/Card';
import { Button } from '@components/ui/Button';
import Badge from '@components/ui/Badge';
import { EmptyState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { Alert } from '@components/ui/Alert';
import {
  ActionMenuColumns,
  ActionMenuDivider,
  ActionMenuGroup,
  ActionMenuItem
} from '@components/ui/ActionMenu';
import { SettingsMenu } from '@components/ui/SettingsMenu';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { ClientIpDisplay } from '@components/ui/ClientIpDisplay';
import { IpChip } from '@components/ui/IpChip';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { Tooltip } from '@components/ui/Tooltip';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { HitBar } from '@components/common/HitBar';
import { ServiceIcon } from '@components/common/ServiceIcon';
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
import { useTimeFilter } from '@contexts/useTimeFilter';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { useConnectionLost } from '@hooks/useConnectionLost';
import { useMediaQuery } from '@hooks/useMediaQuery';
import { useHeldHeight } from '@hooks/useHeldHeight';
import BadgesRow from '../downloads/BadgesRow';
import EventBadge from '../downloads/EventBadge';
import { useLiveDownloadPreviews } from '../downloads/useLiveDownloadPreviews';
import {
  filterLivePreviews,
  getGameDisplayName,
  getLiveGameDisplayName,
  type LiveDownloadPreview
} from '../downloads/liveDownloadPreviews';
import { storage } from '@utils/storage';
import { APP_EVENTS, STORAGE_KEYS } from '@utils/constants';
import {
  formatDownloadTitle,
  formatServiceLabel,
  getServiceFilterKey
} from '@utils/serviceDisplayName';
import {
  activeClientFilter,
  buildClientFilterOptions,
  findClientFilterGroup
} from '@utils/clientFilterOptions';
import { resolveClientLabel } from '@utils/clientLabel';
import type { Download, EventSummary, GameSpeedInfo, GameDetectionSummary } from '@/types';
import { downloadGameKey, resolveGameDetection } from '@utils/gameDetection';

/** What the panel hands the provider back when it holds no selection of its own. */
const UNFILTERED_DOWNLOADS: DownloadFilters = { service: 'all', client: 'all' };

/** The settings menu's Service and Client lists each scroll past this height. */
const FILTER_SECTION_MAX_HEIGHT = 'min(16rem, 30vh)';

/** Opens the Downloads page on these picks alone, replacing the filters an earlier visit left there. */
const openDownloads = (search: string, service: string, client: string): void => {
  storage.setItem('lancache_downloads_search', search);
  storage.setItem(STORAGE_KEYS.SERVICE_FILTER, service);
  storage.setItem('lancache_downloads_client', client);
  storage.setItem('lancache_downloads_hit_miss_filter', 'all');
  window.dispatchEvent(
    new CustomEvent(APP_EVENTS.NAVIGATE_TO_TAB, { detail: { tab: 'downloads' } })
  );
};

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

interface DownloadRowProps {
  service: string;
  name: string;
  /** The figure column at the row's right end: the size, or a live download's speed. */
  figure: React.ReactNode;
  hitPercent: number;
  /** What the hit percent's tooltip explains; on a phone the only place the percent shows. */
  hitTooltip: string;
  /** The second line, under the name: the service and state badges. */
  details: React.ReactNode;
  /** The counts after the badges (clients, downloads, requests, a live row's client), kept together. */
  counts?: React.ReactNode;
  /** The second line, under the figure: the size on disk or the live window's traffic. */
  detailsWhen?: React.ReactNode;
  /** The second line, under the hit column: a recorded row's date. */
  hitColumnDetail?: React.ReactNode;
  /** The second line is the detailed view's; the simple view and the Active tab draw a shorter one. */
  detailed?: boolean;
  /** Opens the row's downloads; a row without it is not a control. */
  onOpen?: () => void;
}

// One row for both tabs: the service icon, the name, the hit bar with its percent, then the figure,
// the last two in fixed right-aligned columns so they line up down the list. The second line keeps
// the same columns: the badges and counts on the left, then one fact under the hit column and one
// under the figure. On a narrow card each kind of row gives each fact a fixed line of its own
// (recent-downloads.css), so rows of one kind keep one shape.
const DownloadRow: React.FC<DownloadRowProps> = ({
  service,
  name,
  figure,
  hitPercent,
  hitTooltip,
  details,
  counts,
  detailsWhen,
  hitColumnDetail,
  detailed = false,
  onOpen
}) => {
  const { t } = useTranslation();
  const hitText = t('dashboard.downloads.hitPercent', { value: formatPercent(hitPercent) });
  const hasColumnFacts = Boolean(hitColumnDetail || detailsWhen);
  // Which narrow line plan the second line takes: a recorded row with a date under the hit column,
  // or a live row whose client and window share the last line.
  const plan = hitColumnDetail ? ' rdl-lines-dated' : ' rdl-lines-window';
  const linePlan = hasColumnFacts ? plan : '';
  return (
    <div
      className={`rdl-row${onOpen ? ' rdl-row-clickable' : ''}`}
      onClick={onOpen}
      role={onOpen ? 'button' : undefined}
      tabIndex={onOpen ? 0 : undefined}
      onKeyDown={(e: React.KeyboardEvent) => {
        if (onOpen && (e.key === 'Enter' || e.key === ' ')) onOpen();
      }}
    >
      <div className="rdl-row-line">
        <ServiceIcon service={service} size={20} />
        <div className="rdl-row-name">
          <Tooltip content={name} position="top" className="flex min-w-0">
            <span className="rdl-name-text">{name}</span>
          </Tooltip>
        </div>
        <div
          className="rdl-row-hit"
          onClick={(e: React.MouseEvent) => {
            // On a touch layout the tooltip takes the tap (and marks it handled) because it is
            // the only place a phone shows the percent; that tap must not also open the page.
            if (e.isDefaultPrevented()) e.stopPropagation();
          }}
        >
          {/* The whole cell is the trigger, grown to the 44px touch floor, because on a phone the
              bar is 4px tall and its percent is hidden. */}
          <Tooltip
            content={<span className="rdl-hit-tooltip">{hitTooltip}</span>}
            className="rdl-hit-trigger pointer-target-44"
          >
            <HitBar hitPercent={hitPercent} label={hitText} />
          </Tooltip>
        </div>
        <div className="rdl-row-figure">{figure}</div>
      </div>
      <div className={`${detailed ? 'rdl-row-detail' : 'rdl-row-summary'}${linePlan}`}>
        <div className="rdl-row-detail-who">
          <span className="rdl-row-badges">{details}</span>
          {counts && <span className="rdl-row-counts">{counts}</span>}
        </div>
        <span
          className="rdl-row-hit-narrow"
          onClick={(e: React.MouseEvent) => {
            if (e.isDefaultPrevented()) e.stopPropagation();
          }}
        >
          <Tooltip
            content={<span className="rdl-hit-tooltip">{hitTooltip}</span>}
            className="rdl-hit-trigger pointer-target-44"
          >
            {hitText}
          </Tooltip>
        </span>
        {hasColumnFacts && (
          <div className="rdl-row-detail-when">
            {hitColumnDetail && <span className="rdl-row-under-hit">{hitColumnDetail}</span>}
            <span className="rdl-row-under-figure">{detailsWhen}</span>
          </div>
        )}
      </div>
    </div>
  );
};

// Active download item component using real-time speed data
const ActiveDownloadItem: React.FC<{
  game: GameSpeedInfo;
  t: TFunction;
}> = ({ game, t }) => {
  const displayName = formatDownloadTitle(
    getLiveGameDisplayName(
      game,
      game.depotId
        ? t('downloads.active.depotLabel', { depotId: game.depotId })
        : formatServiceLabel(game.service)
    ),
    game.service
  );
  return (
    <DownloadRow
      service={game.service}
      name={displayName}
      figure={formatSpeed(game.bytesPerSecond)}
      hitPercent={game.cacheHitPercent}
      hitTooltip={t('dashboard.downloadsPanel.hitTooltip', {
        percent: formatPercent(game.cacheHitPercent)
      })}
      details={<BadgesRow service={game.service} showDatasource={false} />}
      counts={
        <>
          <span>
            {game.requestCount} {t('dashboard.downloadsPanel.req')}
          </span>
          <span>{formatBytes(game.totalBytes)}</span>
        </>
      }
    />
  );
};

// Live traffic with no recorded row yet, drawn as the same row. It opens nothing; the window's
// bytes carry a tooltip saying they are the last window's traffic, never a session total.
const LiveDownloadItem: React.FC<{
  preview: LiveDownloadPreview;
  t: TFunction;
  detailed: boolean;
}> = ({ preview, t, detailed }) => {
  // displayName carries the backend's own game name, which is never translated; only the
  // placeholder labels this app supplies for unidentified traffic have a key to render.
  const displayName = preview.displayNameKey
    ? t(preview.displayNameKey, { depotId: preview.depotId })
    : formatDownloadTitle(preview.displayName, preview.service);
  return (
    <DownloadRow
      service={preview.service}
      name={displayName}
      figure={formatSpeed(preview.bytesPerSecond)}
      hitPercent={preview.cacheHitPercent}
      hitTooltip={t('dashboard.downloadsPanel.hitTooltip', {
        percent: formatPercent(preview.cacheHitPercent)
      })}
      details={
        <>
          <BadgesRow service={preview.service} showDatasource={false} />
          <Badge variant={VARIANT_BY_STATUS.running}>{t('status.words.running')}</Badge>
        </>
      }
      counts={preview.clientIp && <ClientIpDisplay clientIp={preview.clientIp} />}
      detailsWhen={
        <Tooltip
          content={t('downloads.provisional.windowTooltip', { seconds: preview.windowSeconds })}
        >
          {t('downloads.provisional.lastSeconds', { seconds: preview.windowSeconds })} ·{' '}
          {formatBytes(preview.windowBytes)}
        </Tooltip>
      }
      detailed={detailed}
    />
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
          ? t('dashboard.downloadsPanel.serviceGroup', {
              service: formatServiceLabel(item.name)
            })
          : formatDownloadTitle(
              getGameDisplayName(item.name, item.service, item.name),
              item.service
            ),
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
        name: formatDownloadTitle(
          getGameDisplayName(
            item.gameName,
            item.service,
            item.depotId
              ? t('downloads.active.depotLabel', { depotId: item.depotId })
              : formatServiceLabel(item.service)
          ),
          item.service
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
  const downloadCount = showsDownloadCount && (
    <span>{t('dashboard.downloadsPanel.downloadCount', { count: display.count })}</span>
  );

  const handleClick = useCallback(() => {
    // Service buckets use a synthesized display name ("Wsus Downloads") that the
    // downloads search can't match — search by the raw service instead.
    openDownloads(isServiceBucket ? display.service : display.name, 'all', 'all');
  }, [isServiceBucket, display.service, display.name]);

  return (
    <DownloadRow
      service={display.service}
      name={display.name}
      figure={formatBytes(display.totalBytes)}
      hitPercent={display.cacheHitPercent}
      hitTooltip={hitTooltip}
      details={
        detailed ? (
          <>
            <BadgesRow
              service={display.service}
              showDatasource={false}
              isEvicted={display.isEvicted}
              isPartiallyEvicted={display.isPartiallyEvicted}
            />
            {events.length > 0 &&
              events
                .slice(0, 1)
                .map((event) => <EventBadge key={event.id} event={event} size="sm" />)}
          </>
        ) : (
          <BadgesRow
            service={display.service}
            showDatasource={false}
            isEvicted={display.isEvicted}
          />
        )
      }
      counts={
        detailed ? (
          <>
            <span>
              {display.clientIp ? (
                <ClientIpDisplay clientIp={display.clientIp} />
              ) : (
                display.clientInfo
              )}
            </span>
            {downloadCount}
          </>
        ) : (
          downloadCount
        )
      }
      hitColumnDetail={detailed ? formattedTime : undefined}
      detailsWhen={
        detailed && diskSizeBytes
          ? t('dashboard.downloadsPanel.onDisk', { size: formatBytes(diskSizeBytes) })
          : undefined
      }
      detailed={detailed}
      onOpen={handleClick}
    />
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
  const [pickedClient, setSelectedClient] = useState<string>('all');
  const [viewMode, setViewMode] = useState<'recent' | 'active'>('recent');
  const { anchorRef, holdHeight } = useHeldHeight();
  const handleViewModeChange = useCallback(
    (next: 'recent' | 'active') => {
      if (!loading) {
        holdHeight();
      }
      setViewMode(next);
    },
    [loading, holdHeight]
  );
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
  const { getGroupForIp, nicknamesHidden } = useClientGroups();
  const selectedClient = activeClientFilter(pickedClient, nicknamesHidden);
  const { getHostnameForIp } = useClientHostnames();
  // The dropdowns list every service and client the range holds, so those two come back
  // unfiltered; the totals and the rows below them come back narrowed by the selection.
  const {
    filteredDownloadTotals,
    serviceOptions,
    clientOptions: clientAddresses,
    setDownloadFilters,
    failed,
    error
  } = useDownloads();
  const loadError = failed ? error : null;
  // A batch whose every section failed has one box at the top of the Dashboard instead.
  const { batchFailed, rangeFetching, batchRetrying, retryBatch } = useStats();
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

  // With one of these on, the range itself may hold downloads, so an empty list says "No matches".
  const hasNarrowingFilter =
    selectedService !== 'all' || selectedClient !== 'all' || selectedEventIds.length > 0;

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

  // Footer readout appears while the Recent tab loads (holding its loaded height) and once there
  // is real data to summarize; only an empty loaded panel omits the strip.
  const showFooterReadout =
    viewMode === 'active'
      ? hasActiveDownloads && activeGames.length > 0
      : !loading && visibleGroups.length > 0;
  const showLoadingFooter = viewMode === 'recent' && loading;
  const hasFooterReadout = showFooterReadout || showLoadingFooter;

  const renderDownloadSkeleton = (detailed: boolean) => (
    <div role="status" aria-live="polite" aria-busy="true" className="recent-downloads-skeleton">
      <span className="sr-only">{t('dashboard.downloadsPanel.emptyStates.loading')}</span>
      {Array.from({ length: 5 }).map((_, i) => (
        <div key={i} className="rdl-row" aria-hidden="true">
          <div className="rdl-row-line">
            <div className="rdl-active-indicator skeleton-shimmer rounded-full" />
            <div className="rdl-row-name">
              <div className={`skeleton-shimmer rounded h-3 ${i % 2 === 0 ? 'w-2/5' : 'w-1/2'}`} />
            </div>
            <div className="rdl-row-hit">
              <div className="skeleton-shimmer rounded h-2.5 w-16" />
            </div>
            <div className="rdl-row-figure">
              <div className="skeleton-shimmer rounded h-3 w-12" />
            </div>
          </div>
          <div className={detailed ? 'rdl-row-detail' : 'rdl-row-summary'}>
            <div className="skeleton-shimmer rounded h-3 w-1/3" />
          </div>
        </div>
      ))}
    </div>
  );

  const showsAllLink =
    viewMode === 'recent' && !loading && visibleGroups.length > visibleDbItems.length;
  const showAllDownloads = () => openDownloads('', selectedService, selectedClient);

  // The filters live in the menu, so a narrowed list says so outside it, one chip per filter,
  // each clearing only its own; otherwise a filtered list reads as a short one. They sit in the
  // tab row; a phone's tab row has no room beside the tabs and the gear, so there they open the
  // Recent list instead, which keeps the header one height on both views.
  const isPhone = useMediaQuery('(max-width: 639.98px)');
  const filterChips =
    selectedService === 'all' && selectedClient === 'all' ? null : (
      <>
        {selectedService !== 'all' && (
          <IpChip
            address={t('dashboard.downloadsPanel.chips.service', {
              value: formatServiceLabel(selectedService)
            })}
            state="added"
            mono={false}
            removeAriaLabel={t('dashboard.downloadsPanel.chips.removeService')}
            onRemove={() => setSelectedService('all')}
          />
        )}
        {selectedClient !== 'all' && (
          <IpChip
            address={t('dashboard.downloadsPanel.chips.client', {
              value: selectedClientGroup
                ? selectedClientGroup.nickname
                : resolveClientLabel(selectedClient, null, getHostnameForIp(selectedClient)).text
            })}
            state="added"
            mono={false}
            removeAriaLabel={t('dashboard.downloadsPanel.chips.removeClient')}
            onRemove={() => setSelectedClient('all')}
          />
        )}
      </>
    );

  const loadErrorBlock =
    loadError === null || batchFailed ? null : (
      <ErrorBlock
        title={t('dashboard.downloadsPanel.loadFailed')}
        message={loadError}
        retryLabel={t('common.retry')}
        onRetry={retryBatch}
        retrying={batchRetrying}
      />
    );

  const isActiveConnectionAlert =
    !speedLoading &&
    speedSnapshot !== null &&
    !speedSnapshot.isAvailable &&
    !hasActiveDownloads &&
    connectionLost;
  const hasActiveRows =
    !speedLoading && speedSnapshot !== null && hasActiveDownloads && activeGames.length > 0;
  const isPlaceholder =
    viewMode === 'active'
      ? !hasActiveRows && !isActiveConnectionAlert
      : displayedLivePreviews.length === 0 && (loading || visibleDbItems.length === 0);

  return (
    <Card
      glassmorphism={glassmorphism}
      className={
        isPlaceholder
          ? 'recent-downloads-panel recent-downloads-panel--placeholder'
          : 'recent-downloads-panel'
      }
    >
      {/* Header: the title owns the first row; the view switch and the settings menu share the
          second. The title and the switch land on the same baselines as the chart panel beside it. */}
      <div ref={anchorRef} className="rdl-header">
        <div className="rdl-title-row">
          <h3 className="dash-panel-title">{t('dashboard.downloadsPanel.title')}</h3>
        </div>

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
            onChange={(value) => handleViewModeChange(value as 'recent' | 'active')}
            size="md"
            showLabels={true}
          />
          {viewMode === 'recent' && !isPhone && filterChips}
          {/* One settings menu ends the switch's row: the detailed rows and, when there is
              anything to filter, the Service and Client choices. Active has none of these, so it
              draws no menu; the slot keeps its width there so the switch does not change size. */}
          <div className="rdl-settings-slot">
            {viewMode === 'recent' && (
              <SettingsMenu label={t('dashboard.downloadsPanel.settings')} width="w-[30rem]">
                {(close) => (
                  <>
                    <ActionMenuItem
                      selected={showDetails}
                      onClick={() => {
                        toggleDetails();
                        close();
                      }}
                    >
                      {t('dashboard.downloadsPanel.showDetails')}
                    </ActionMenuItem>
                    {serviceFilterOptions.length > 0 && (
                      <>
                        <ActionMenuDivider semantic />
                        <ActionMenuColumns>
                          <ActionMenuGroup
                            label={t('dashboard.downloadsPanel.serviceLabel')}
                            maxHeight={FILTER_SECTION_MAX_HEIGHT}
                          >
                            {[
                              { value: 'all', label: t('dashboard.downloadsPanel.allServices') },
                              ...serviceFilterOptions.map(({ key, service }) => ({
                                value: key,
                                label: formatServiceLabel(service)
                              }))
                            ].map((option) => (
                              <ActionMenuItem
                                key={option.value}
                                selected={option.value === selectedService}
                                onClick={() => {
                                  setSelectedService(option.value);
                                  close();
                                }}
                              >
                                {option.label}
                              </ActionMenuItem>
                            ))}
                          </ActionMenuGroup>
                          <ActionMenuGroup
                            label={t('dashboard.downloadsPanel.clientLabel')}
                            maxHeight={FILTER_SECTION_MAX_HEIGHT}
                          >
                            {clientOptions.map((option) => (
                              <ActionMenuItem
                                key={option.value}
                                selected={option.value === selectedClient}
                                onClick={() => {
                                  setSelectedClient(option.value);
                                  close();
                                }}
                              >
                                {option.label}
                              </ActionMenuItem>
                            ))}
                          </ActionMenuGroup>
                        </ActionMenuColumns>
                      </>
                    )}
                  </>
                )}
              </SettingsMenu>
            )}
          </div>
        </div>
      </div>

      {/* On phones the filter chips sit on the card above the well, as the controls do. */}
      {viewMode === 'recent' && isPhone && filterChips !== null && (
        <div className="cluster ip-chip-list rdl-filter-chips">{filterChips}</div>
      )}

      {/* Downloads list: the rows sit in the Dashboard's inner well, a hairline between each; the
          controls above and the Show all link below stay on the card. */}
      <div className="well-surface dash-well rdl-well">
        <CustomScrollbar
          maxHeight="380px"
          paddingMode="none"
          radius="none"
          className="rdl-scroll csb--flow"
        >
          <div className="rdl-list divided-list">
            {viewMode === 'active' ? (
              speedLoading ? (
                renderDownloadSkeleton(false)
              ) : isActiveConnectionAlert ? (
                // During an outage the snapshot is a local copy whose rows aged out, so the panel
                // says updates stopped rather than that live activity is not tracked.
                <div className="p-3">
                  <Alert color="warning" title={t('downloads.activity.unavailableTitle')}>
                    {t('downloads.activity.unavailableDescription')}
                  </Alert>
                </div>
              ) : !speedSnapshot || (!speedSnapshot.isAvailable && !hasActiveDownloads) ? (
                <EmptyState
                  variant="panel"
                  icon={Activity}
                  title={t('downloads.activity.waitingTitle')}
                  subtitle={t('downloads.activity.waitingDescription')}
                />
              ) : hasActiveRows ? (
                <>
                  {!speedSnapshot.isAvailable && (
                    <div className="p-3">
                      <Alert color="warning" title={t('downloads.activity.unavailableTitle')}>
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
                {displayedLivePreviews.map((preview) => (
                  <LiveDownloadItem
                    key={preview.key}
                    preview={preview}
                    t={t}
                    detailed={showDetails}
                  />
                ))}
                {loading ? (
                  renderDownloadSkeleton(showDetails)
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
                  batchFailed ? (
                    <EmptyState
                      variant="panel"
                      icon={Clock}
                      title={t('dashboard.downloadsPanel.loadFailed')}
                    />
                  ) : (
                    loadErrorBlock !== null && (
                      <div className="flex flex-1 flex-col justify-center p-3 empty:hidden">
                        {loadErrorBlock}
                      </div>
                    )
                  )
                ) : displayedLivePreviews.length === 0 ? (
                  // A selection whose rows are all older than the slice held here empties the list
                  // as soon as it is made, and the answer that refills it is a round trip away.
                  // Saying nothing was recorded would be wrong for that stretch, and so it would
                  // while a new range is read.
                  downloadFilterFetching || rangeFetching ? (
                    <div className="flex flex-1 items-center justify-center gap-2 py-4 px-3 text-sm text-themed-muted">
                      <LoadingSpinner size="sm" inline />
                      <span>{t('dashboard.downloadsPanel.emptyStates.loading')}</span>
                    </div>
                  ) : (
                    <EmptyState
                      variant="panel"
                      icon={Clock}
                      title={
                        hasNarrowingFilter
                          ? t('ui.dropdown.noMatches')
                          : t('dashboard.downloadsPanel.emptyStates.noDownloads')
                      }
                      // "All Time" and "Custom" do not read as a period inside a sentence.
                      subtitle={
                        hasNarrowingFilter
                          ? undefined
                          : timeRange === 'live' || timeRange === 'custom'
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

      {/* The rest of the range lives on the Downloads page; the list here holds the newest ten. */}
      {showsAllLink && (
        <div className="flex justify-center pt-2 shrink-0">
          <Button
            variant="transparent"
            size="sm"
            className="pointer-target-44"
            onClick={showAllDownloads}
          >
            {t('dashboard.downloads.showAll', { count: visibleGroups.length })}
          </Button>
        </div>
      )}
      {/* Labeled readout strip, pinned to the card bottom. Drawn as a placeholder while the Recent
          tab loads so the card keeps its loaded height; only an empty loaded panel omits it. */}
      {showLoadingFooter && (
        <div className="dash-readout dash-readout--footer" aria-hidden="true">
          <div className="dash-readout-item">
            <div className="dash-readout-value">
              <div className="skeleton-shimmer rounded h-4 my-[3px] w-14" />
            </div>
            <div className="caps-label caps-label--wide dash-readout-label">
              <div className="skeleton-shimmer rounded h-2.5 my-[2px] w-16" />
            </div>
          </div>
          <div className="dash-readout-item">
            <div className="dash-readout-value">
              <div className="skeleton-shimmer rounded h-4 my-[3px] w-12" />
            </div>
            <div className="caps-label caps-label--wide dash-readout-label">
              <div className="skeleton-shimmer rounded h-2.5 my-[2px] w-16" />
            </div>
          </div>
        </div>
      )}
      {showFooterReadout && (
        <div className="dash-readout dash-readout--footer">
          {viewMode === 'active' ? (
            <>
              <div className="dash-readout-item">
                <div className="dash-readout-value">{formatSpeed(totalSpeed)}</div>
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
                <div className="dash-readout-value">{t('dashboard.downloadsPanel.live')}</div>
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
                    that stretch rather than reading as the answer to the filter just changed. */}
                <div
                  className={`dash-readout-value${downloadFilterFetching ? ' is-stale' : ''}`}
                  aria-busy={downloadFilterFetching}
                >
                  {stats.totalBytes > 0 ? formatPercent(stats.overallHitRate) : '—'}
                  {downloadFilterFetching && <LoadingSpinner size="xs" inline />}
                </div>
                <div className="caps-label caps-label--wide dash-readout-label">
                  {t('dashboard.downloadsPanel.hitRate')}
                </div>
              </div>
              <div className="dash-readout-item">
                <div className="dash-readout-value">
                  {visibleDbItems.length} / {visibleGroups.length}
                </div>
                <div className="caps-label caps-label--wide dash-readout-label">
                  {t('dashboard.downloadsPanel.showingLabel')}
                </div>
              </div>
            </>
          )}
        </div>
      )}
      {/* Joins the strip above when there is one, rules the card off itself when there is not. */}
      {badge ? (
        <div
          className={`dash-range-footer${hasFooterReadout ? ' dash-range-footer--seamless' : ''}`}
        >
          {badge}
        </div>
      ) : null}
    </Card>
  );
};

RecentDownloadsPanel.displayName = 'RecentDownloadsPanel';

export default React.memo(RecentDownloadsPanel);
