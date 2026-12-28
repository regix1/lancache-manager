// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useState, useEffect, useMemo, useCallback, useRef } from 'react';
import {
  HardDrive,
  Download,
  Users,
  Database,
  TrendingUp,
  Zap,
  Server,
  Activity,
  Files,
  Boxes,
  Eye,
  EyeOff,
  Search,
  GripVertical,
  LayoutGrid,
  X,
  Move,
  Check,
  Sparkles
} from 'lucide-react';
import { useTranslation, Trans } from 'react-i18next';
import {
  useStats,
  useDownloads,
  useGameDetection,
  useSparklines,
  useCacheSnapshot
} from '@contexts/DashboardDataContext/hooks';
import { useTimeFilter } from '@contexts/useTimeFilter';
import { useSpeed } from '@contexts/SpeedContext/useSpeed';
import { useMockMode } from '@contexts/useMockMode';
import { useAuth } from '@contexts/useAuth';
import { useConnectionLost } from '@hooks/useConnectionLost';
import { useEvictionMode } from '@hooks/useEvictionMode';
import { useDraggableCards } from '@hooks/useDraggableCards';
import { useExitPresence, DROPDOWN_EXIT_MS } from '@hooks/useExitPresence';
import { formatBytes, formatCount, formatPercent } from '@utils/formatters';
import { buildGamesOnDiskDisplayStats } from '@utils/gameDetection';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { APP_EVENTS, STORAGE_KEYS } from '@utils/constants';
import { requestScanJump, type ScanJumpTarget } from '@utils/scanJump';
import { type StatCardData } from '../../../types';
import { storage } from '@utils/storage';
import { getFocusable } from '@utils/focus';
import StatCard from '@components/common/StatCard';
import { Button } from '@components/ui/Button';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { Tooltip } from '@components/ui/Tooltip';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { HelpSection, HelpDefinition, HelpNote } from '@components/ui/HelpPopover';
import ServiceAnalyticsChart from './ServiceAnalyticsChart';
import RecentDownloadsPanel from './RecentDownloadsPanel';
import TopClientsTable from './TopClientsTable';
// Widget imports
import PeakUsageHours from './widgets/PeakUsageHours';
import CacheGrowthTrend from './widgets/CacheGrowthTrend';
import BandwidthTrend from './widgets/BandwidthTrend';
import Badge from '@components/ui/Badge';

type CardLayout = 'balanced' | '4-column' | '3-column';
type CacheFilesValue = 'files' | 'size';
type CardVisibility = Record<string, boolean>;
type AllStatCards = Record<string, StatCardData>;

const DEFAULT_CARD_VISIBILITY: CardVisibility = {
  totalCache: true,
  usedSpace: true,
  bandwidthSaved: true,
  addedToCache: true,
  totalServed: true,
  activeDownloads: true,
  activeClients: true,
  cacheHitRatio: true,
  cacheFiles: false,
  gamesOnDisk: false,
  servicesOnDisk: false
};

const DEFAULT_CARD_ORDER: string[] = [
  'bandwidthSaved',
  'cacheHitRatio',
  'activeDownloads',
  'usedSpace',
  'totalCache',
  'addedToCache',
  'totalServed',
  'activeClients',
  'cacheFiles',
  'gamesOnDisk',
  'servicesOnDisk'
];

const getStatTooltips = (
  t: (key: string) => string,
  // The Cache Files card explains whichever figure it is showing: the count and the size come
  // from one scan but answer different questions, and only the size has a relationship to
  // Games on Disk worth spelling out.
  cacheFilesValue: CacheFilesValue,
  // Read from the totals themselves, so a refresh that keeps the earlier totals keeps the line
  // that explains them.
  prefillSeparated: boolean
): Record<string, React.ReactNode> => ({
  totalCache: (
    <HelpSection title={t('dashboard.statCards.totalCache.term')}>
      {t('dashboard.statCards.totalCache.description')}
    </HelpSection>
  ),
  usedSpace: (
    <HelpSection title={t('dashboard.statCards.usedSpace.term')}>
      {t('dashboard.statCards.usedSpace.description')}
    </HelpSection>
  ),
  bandwidthSaved: (
    <HelpSection title={t('dashboard.statCards.bandwidthSaved.term')}>
      {t('dashboard.statCards.bandwidthSaved.description')}
    </HelpSection>
  ),
  // The only stat card whose figure never reconciles with the ones beside it, so the help text
  // carries the two directions it can drift as terms rather than as one long sentence.
  addedToCache: (
    <>
      <HelpSection title={t('dashboard.statCards.addedToCache.term')}>
        {t('dashboard.statCards.addedToCache.description')}
      </HelpSection>
      <HelpSection title={t('dashboard.statCards.addedToCache.differsTitle')} variant="subtle">
        <HelpDefinition
          items={[
            {
              term: t('dashboard.statCards.addedToCache.belowTerm'),
              description: t('dashboard.statCards.addedToCache.belowDescription')
            },
            {
              term: t('dashboard.statCards.addedToCache.aboveTerm'),
              description: t('dashboard.statCards.addedToCache.aboveDescription')
            }
          ]}
        />
      </HelpSection>
      <HelpNote type="info">{t('dashboard.statCards.addedToCache.note')}</HelpNote>
      {prefillSeparated && <HelpNote type="info">{t('dashboard.help.prefillSeparated')}</HelpNote>}
    </>
  ),
  totalServed: (
    <HelpSection title={t('dashboard.statCards.totalServed.term')}>
      {t('dashboard.statCards.totalServed.description')}
    </HelpSection>
  ),
  activeDownloads: (
    <HelpSection title={t('dashboard.statCards.activeDownloads.term')}>
      {t('dashboard.statCards.activeDownloads.description')}
    </HelpSection>
  ),
  activeClients: (
    <HelpSection title={t('dashboard.statCards.activeClients.term')}>
      {t('dashboard.statCards.activeClients.description')}
    </HelpSection>
  ),
  cacheHitRatio: (
    <HelpSection title={t('dashboard.statCards.cacheHitRatio.term')}>
      {t('dashboard.statCards.cacheHitRatio.description')}
    </HelpSection>
  ),
  cacheFiles:
    cacheFilesValue === 'size' ? (
      <HelpSection title={t('dashboard.statCards.cacheSize.term')}>
        {t('dashboard.statCards.cacheSize.description')}
      </HelpSection>
    ) : (
      <HelpSection title={t('dashboard.statCards.cacheFiles.term')}>
        {t('dashboard.statCards.cacheFiles.description')}
      </HelpSection>
    ),
  gamesOnDisk: (
    <HelpSection title={t('dashboard.statCards.gamesOnDisk.term')}>
      {t('dashboard.statCards.gamesOnDisk.description')}
    </HelpSection>
  ),
  servicesOnDisk: (
    <HelpSection title={t('dashboard.statCards.servicesOnDisk.term')}>
      {t('dashboard.statCards.servicesOnDisk.description')}
    </HelpSection>
  )
});

const Dashboard: React.FC = () => {
  const { t } = useTranslation();
  const {
    cacheInfo: fetchedCacheInfo,
    clientStats,
    serviceStats,
    dashboardStats: fetchedDashboardStats,
    loading,
    failedSections,
    batchFailed,
    error,
    rangeFetching,
    batchRetrying,
    retryBatch
  } = useStats();
  const { latestDownloads, downloadGroups } = useDownloads();
  const {
    gameDetectionData,
    detectionLookup,
    detectionByKey,
    detectionByService,
    failed: detectionFailed
  } = useGameDetection();
  // A failed section keeps the previous fetch's slice, so the flag is read before the data.
  const cacheInfo = failedSections.cache ? null : fetchedCacheInfo;
  const dashboardStats = failedSections.dashboard ? null : fetchedDashboardStats;
  const { timeRange, getTimeRangeParams, customStartDate, customEndDate, selectedEventIds } =
    useTimeFilter();
  const { speedSnapshot, isLoading: speedLoading } = useSpeed();
  const { mockMode } = useMockMode();
  const { isAdmin, sessionType } = useAuth();
  const canJumpToStorage = isAdmin && sessionType !== 'user';
  // While the connection banner is up it is the one message, so a card still marked failed (a range
  // the outage never let load) shows a blank subtitle, the way the widgets stay blank. A batch whose
  // every section failed (the request itself failed) gets one box at the top of the page instead,
  // and the cards and widgets stay blank under it.
  const connectionLost = useConnectionLost();
  const failedToLoadSubtitle = connectionLost || batchFailed ? undefined : t('common.failedToLoad');

  // Eviction mode - determines whether evicted games are included in "Games on Disk". Null until a
  // read, a save here or another browser's save answers, so a failed read shows no "evicted
  // included" badge. Mock mode has no stored setting behind it, so it goes back to 'show' rather
  // than narrowing the generated games list by a real server's mode.
  const { mode: evictionMode } = useEvictionMode();
  const evictedDataMode = mockMode ? 'show' : evictionMode;

  // Derive evicted count directly from gameDetectionData (is_evicted === true OR partial eviction via evicted_downloads_count > 0)
  const evictedGamesCount = useMemo(
    () =>
      gameDetectionData?.games?.filter(
        (game) => game.is_evicted === true || (game.evicted_downloads_count ?? 0) > 0
      ).length ?? 0,
    [gameDetectionData]
  );

  const [cardLayout, setCardLayout] = useState<CardLayout>(() => {
    const savedLayout = storage.getItem('dashboard-card-layout') as CardLayout | null;
    return savedLayout === 'balanced' || savedLayout === '3-column' || savedLayout === '4-column'
      ? savedLayout
      : 'balanced';
  });
  const handleCardLayoutChange = (value: string) => {
    setCardLayout(value as CardLayout);
    storage.setItem('dashboard-card-layout', value);
  };

  // Which figure the Cache Files card puts in its value. Persisted the same way the card layout
  // above is, so the choice survives a reload without a new storage mechanism.
  const [cacheFilesValue, setCacheFilesValue] = useState<CacheFilesValue>(() =>
    storage.getItem('dashboard-cache-files-value') === 'size' ? 'size' : 'files'
  );
  const handleCacheFilesValueChange = (value: string) => {
    setCacheFilesValue(value as CacheFilesValue);
    storage.setItem('dashboard-cache-files-value', value);
  };

  // Built after the toggle it reads, since the Cache Files help text changes with it.
  const prefillSeparated = dashboardStats?.prefillSeparated === true;
  const statTooltips = useMemo(
    () => getStatTooltips(t, cacheFilesValue, prefillSeparated),
    [t, cacheFilesValue, prefillSeparated]
  );

  const getStatCardsGridClass = useCallback((layout: CardLayout, visibleCount: number) => {
    if (layout === '3-column') {
      return 'stat-cards-3col';
    }

    if (layout === '4-column') {
      return 'stat-cards-4col';
    }

    if (visibleCount === 2) {
      return 'stat-cards-2col';
    }

    if (visibleCount > 0 && visibleCount % 5 === 0) {
      return 'stat-cards-5col';
    }

    if (visibleCount > 0 && visibleCount % 3 === 0) {
      return 'stat-cards-3col';
    }

    return 'stat-cards-flow';
  }, []);

  // In the balanced flow grid, the short last row's cards widen so every row spans the
  // full width. The md classes cover the 2-per-row breakpoint, the lg ones 4-per-row.
  const getFlowSpanClass = (index: number, count: number) => {
    const classes: string[] = [];
    if (count % 2 === 1 && index === count - 1) {
      classes.push('stat-card-md-full');
    }
    const remainder = count % 4;
    if (remainder > 0 && index >= count - remainder) {
      classes.push(remainder === 1 ? 'stat-card-lg-full' : 'stat-card-lg-third');
    }
    return classes.join(' ');
  };

  // Determine if we're viewing historical/filtered data (not live)
  // Any non-live mode should disable real-time only stats
  const isHistoricalView = timeRange !== 'live' || selectedEventIds.length > 0;

  // Sparkline and cache snapshot data from context (batched endpoint)
  const { sparklines: sparklineData, failed: sparklinesFailed } = useSparklines();
  const { cacheSnapshot: fetchedCacheSnapshot, failed: cacheSnapshotFailed } = useCacheSnapshot();
  const cacheSnapshot = cacheSnapshotFailed ? null : fetchedCacheSnapshot;

  // Filter out evicted games when eviction mode is 'hide' (server may still return them until
  // refetch). A partially evicted group still has members on disk, so only a wholly evicted one
  // is hidden.
  const filteredDownloadGroups = useMemo(() => {
    if (evictedDataMode !== 'hide') {
      return downloadGroups;
    }
    return downloadGroups.filter((group) => !group.isEvicted);
  }, [downloadGroups, evictedDataMode]);

  // Filter client stats based on date range
  const filteredClientStats = useMemo(() => {
    if (clientStats.length === 0) {
      return [];
    }

    // For 'live' mode, show all clients
    if (timeRange === 'live') {
      return clientStats;
    }

    // Get the time range parameters
    const { startTime, endTime } = getTimeRangeParams();

    // Filter clients based on lastActivityUtc date
    return clientStats.filter((client) => {
      if (!client.lastActivityUtc) {
        return false;
      }

      // Parse the lastActivityUtc date
      const lastActivityDate = new Date(client.lastActivityUtc);
      const lastActivityTimestamp = Math.floor(lastActivityDate.getTime() / 1000);

      // Check if lastActivity is within the selected range
      if (startTime && endTime) {
        // The server selected downloads active in the window. A download still running after the
        // window ended reports later activity and remains part of that selection.
        return lastActivityTimestamp >= startTime;
      }

      return true;
    });
  }, [clientStats, timeRange, getTimeRangeParams]);
  const [dropdownOpen, setDropdownOpen] = useState(false);
  const { present: dropdownPresent, closing: dropdownClosing } = useExitPresence(
    dropdownOpen,
    DROPDOWN_EXIT_MS
  );
  const [searchQuery, setSearchQuery] = useState('');
  const [isChartExpanded, setIsChartExpanded] = useState<boolean>(true);
  const dropdownRef = useRef<HTMLDivElement>(null);
  const isInitialVisibilityMount = useRef(true);

  // Use drag-and-drop hook for card reordering
  const {
    cardOrder,
    draggedCard,
    dragOverCard,
    isDragMode,
    isEditMode,
    showDragHint,
    dragHandlers,
    swapCardOrder,
    resetCardOrder,
    hideDragHint,
    toggleEditMode,
    exitEditMode
  } = useDraggableCards({
    defaultOrder: DEFAULT_CARD_ORDER,
    storageKey: STORAGE_KEYS.DASHBOARD_CARD_ORDER,
    dragHintStorageKey: 'dashboard-hide-drag-hint'
  });
  const [cardMoveText, setCardMoveText] = useState('');

  // The chip on a stale card is the way back to the card that reruns the scan; both of those live
  // in the Management tab's Storage section. It goes inert while cards are being rearranged or for
  // accounts that cannot access Storage, since a tap there must not land on the Admin only card.
  const staleScanBadge = useCallback(
    (target: ScanJumpTarget) => {
      const destination =
        target === 'cacheFiles' ? t('management.cache.title') : t('management.gameDetection.title');
      const canJump = canJumpToStorage && !isEditMode;
      const jump = () => {
        requestScanJump(target);
        window.dispatchEvent(
          new CustomEvent(APP_EVENTS.NAVIGATE_TO_TAB, { detail: { tab: 'management' } })
        );
      };

      return (
        <Badge
          variant="warning"
          ariaLabel={canJump ? t('dashboard.cards.staleScanDataJump', { destination }) : undefined}
          onClick={canJump ? jump : undefined}
        >
          {t('dashboard.cards.staleScanData')}
        </Badge>
      );
    },
    [t, isEditMode, canJumpToStorage]
  );

  /* The chip form of the range: "24h", not "Last 24 hours". The long sentence pushed a stat
     card's title onto a second line on any narrow column, so badged cards sat a line lower than
     the ones beside them. These are the same short codes the range picker shows against each
     option, so the chip repeats a word the reader has already met. */
  const getTimeRangeChip = useCallback(() => {
    if (timeRange === 'custom') return t('dashboard.timeRanges.customShort');
    if (timeRange === 'live') return t('dashboard.timeRanges.liveShort');
    return t(`common.timeFilter.options.${timeRange}.rightLabel`);
  }, [timeRange, t]);

  const [cardVisibility, setCardVisibility] = useState<CardVisibility>(() => {
    const saved = storage.getItem(STORAGE_KEYS.DASHBOARD_CARD_VISIBILITY);
    if (saved) {
      try {
        const parsed = JSON.parse(saved) as CardVisibility;
        const merged = { ...DEFAULT_CARD_VISIBILITY, ...parsed };
        // Force hidden-by-default cards to stay hidden unless the user
        // explicitly saved a value for them (i.e. the key exists in their
        // persisted state).  This prevents stale localStorage from a
        // previous version from overriding a new card's default.
        for (const key of Object.keys(DEFAULT_CARD_VISIBILITY)) {
          if (!DEFAULT_CARD_VISIBILITY[key] && !(key in parsed)) {
            merged[key] = false;
          }
        }
        return merged;
      } catch (e) {
        // Corrupt/stale localStorage - explicit silent fallback to defaults. This runs inside a
        // useState lazy initializer (no hooks available), and re-rendering with the safe default
        // is the correct outcome; nothing here is worth interrupting the user for.
        console.error('Failed to parse card visibility settings:', e);
        return DEFAULT_CARD_VISIBILITY;
      }
    }
    return DEFAULT_CARD_VISIBILITY;
  });

  useEffect(() => {
    if (isInitialVisibilityMount.current) {
      isInitialVisibilityMount.current = false;
      return;
    }
    storage.setItem(STORAGE_KEYS.DASHBOARD_CARD_VISIBILITY, JSON.stringify(cardVisibility));
  }, [cardVisibility]);

  useEffect(() => {
    if (!dropdownOpen) return;

    const handleClickOutside = (event: MouseEvent) => {
      if (dropdownRef.current && !dropdownRef.current.contains(event.target as Node)) {
        setDropdownOpen(false);
        setSearchQuery('');
      }
    };

    // Escape closes the hidden-cards menu the way a click outside does, caught before anything
    // under it reacts to the same key, and puts focus back on the button that opened it.
    const handleEscape = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape') return;
      event.stopPropagation();
      setDropdownOpen(false);
      setSearchQuery('');
      requestAnimationFrame(() => {
        if (dropdownRef.current) getFocusable(dropdownRef.current)[0]?.focus();
      });
    };

    document.addEventListener('mousedown', handleClickOutside);
    document.addEventListener('keydown', handleEscape, true);
    return () => {
      document.removeEventListener('mousedown', handleClickOutside);
      document.removeEventListener('keydown', handleEscape, true);
    };
  }, [dropdownOpen]);

  // Dashboard stats now come from the context which fetches them from the API with proper time filtering

  const toggleCardVisibility = useCallback((cardKey: string) => {
    setCardVisibility((prev: CardVisibility) => ({
      ...prev,
      [cardKey]: !prev[cardKey]
    }));
  }, []);

  const formattedCacheScanTime = useFormattedDateTime(cacheInfo?.cacheScanTimestampUtc);

  /* The range the card's number covers, for the four cards whose value is period-scoped. It reads
     as a chip like the staleness markers beside it and the resolution chip on the bandwidth chart,
     rather than the loose lowercase line it used to be. Dropped when the section failed to load,
     because the subtitle carries the failure instead.
     Memoized so the card list below keeps a stable dependency: a fresh element every render would
     rebuild every card on every render. */
  /* The two live-only cards said "Live now" in their subtitle while every other card carried a
     chip. Same marker, same corner of the card, and the count beside it keeps the words it needs. */
  const liveBadge = useMemo(
    () => <Badge variant="neutral">{t('dashboard.timeRanges.liveShort')}</Badge>,
    [t]
  );

  // A failed read has no range to name, but the chip's row keeps its room so no card gets shorter.
  const periodBadge = useMemo(
    () => (
      <Badge variant="neutral" className={failedSections.dashboard ? 'invisible' : undefined}>
        {getTimeRangeChip()}
      </Badge>
    ),
    [failedSections.dashboard, getTimeRangeChip]
  );

  // Panels and widgets read their own sections, so their chip stays unless the whole batch failed.
  const sectionPeriodBadge = useMemo(
    () => (
      <Badge variant="neutral" className={batchFailed ? 'invisible' : undefined}>
        {getTimeRangeChip()}
      </Badge>
    ),
    [batchFailed, getTimeRangeChip]
  );

  const stats = useMemo(() => {
    // The titles already read the new range, so a missing batch yields null and renders an em dash
    // rather than pairing the new range with the old range's bytes.
    const hasPeriodData = dashboardStats?.period != null;

    // Active stats read SpeedContext directly: the tracker's activity window now
    // follows real log-delivery cadence, so a reported value needs no extra smoothing here.
    const speedUnknown =
      !speedSnapshot || (!speedSnapshot.hasActiveDownloads && !speedSnapshot.isAvailable);
    const activeClients = speedUnknown ? null : speedSnapshot.clientSpeeds.length;
    const totalActiveDownloads = speedUnknown ? null : speedSnapshot.gameSpeeds.length;

    return {
      activeClients,
      totalActiveDownloads,
      bandwidthSaved: hasPeriodData ? dashboardStats.period.bandwidthSaved : null,
      addedToCache: hasPeriodData ? dashboardStats.period.addedToCache : null,
      totalServed: hasPeriodData ? dashboardStats.period.totalServed : null,
      cacheHitRatio: hasPeriodData ? dashboardStats.period.hitRatio : null,
      uniqueClients: hasPeriodData ? dashboardStats.uniqueClients : null,
      periodDownloads: hasPeriodData ? dashboardStats.period.downloads : null
    };
  }, [dashboardStats, speedSnapshot]);

  // Compute "Games on Disk" aggregate from detection data.
  // Hold the previous stable value in a ref so the card doesn't jump
  // while game detection is running and returning intermediate results.
  const formattedLastDetectionTime = useFormattedDateTime(gameDetectionData?.lastDetectionTime);
  const hasCacheScan = cacheInfo?.hasCacheScan === true;
  const diskNote = cacheInfo?.datasourcesNotAnswering?.length
    ? t('dashboard.cards.diskNotAnswering', {
        datasources: cacheInfo.datasourcesNotAnswering.join(', ')
      })
    : undefined;
  const gamesOnDiskStats = useMemo(() => {
    if (detectionFailed || !gameDetectionData?.hasCachedResults) {
      return null;
    }

    const includeEvicted = evictedDataMode === 'show' || evictedDataMode === 'showClean';
    return buildGamesOnDiskDisplayStats(gameDetectionData, {
      showEvictedBadge: includeEvicted,
      evictedCount: evictedGamesCount
    });
  }, [gameDetectionData, evictedDataMode, evictedGamesCount, detectionFailed]);

  // Every card carries the same accent. `color` drives the icon chip and the sparkline, and a tile's
  // identity is not a status, so varying it by card made bytes read as three different kinds of number.
  // Color on this page is reserved for something that changed: `tone: 'warning'` and the stale badge.
  const allStatCards = useMemo<AllStatCards>(
    () => ({
      totalCache: {
        key: 'totalCache',
        title: t('dashboard.cards.totalCache'),
        value: cacheInfo ? formatBytes(cacheInfo.totalCacheSize) : '—',
        subtitle: failedSections.cache
          ? failedToLoadSubtitle
          : diskNote !== undefined
            ? diskNote
            : [
                cacheInfo?.configuredCacheSize && cacheInfo.configuredCacheSize > 0
                  ? t('dashboard.cards.driveCapacityValue', {
                      size: formatBytes(cacheInfo.driveCapacity)
                    })
                  : t('dashboard.cards.fullDiskLimit'),
                t('dashboard.cards.onDiskNow')
              ].join(' • '),
        tone: diskNote !== undefined ? 'warning' : undefined,
        icon: Database,
        color: 'blue' as const,
        visible: cardVisibility.totalCache,
        tooltip: statTooltips.totalCache
      },
      usedSpace: {
        key: 'usedSpace',
        title:
          isHistoricalView && cacheSnapshot?.hasData
            ? t('dashboard.cards.usedSpaceEnd')
            : t('dashboard.cards.usedSpace'),
        // A range with no window returns HasData = false, so the branch is chosen by the snapshot
        // rather than by isHistoricalView, which would read "No data available" over a live picker.
        value: cacheSnapshot?.hasData
          ? formatBytes(cacheSnapshot.endUsedSize)
          : cacheInfo
            ? formatBytes(cacheInfo.usedCacheSize)
            : '—',
        subtitle: cacheSnapshot?.hasData
          ? t('dashboard.cards.startedAt', { size: formatBytes(cacheSnapshot.startUsedSize) }) +
            ' • ' +
            t('dashboard.cards.snapshots', { count: cacheSnapshot.snapshotCount })
          : cacheInfo
            ? diskNote !== undefined
              ? diskNote
              : cacheInfo.configuredCacheSize > 0 &&
                  cacheInfo.usedCacheSize > cacheInfo.totalCacheSize
                ? t('dashboard.cards.overConfiguredLimit', {
                    percent: formatPercent(cacheInfo.usagePercent)
                  })
                : formatPercent(cacheInfo.usagePercent)
            : failedSections.cache || cacheSnapshotFailed
              ? failedToLoadSubtitle
              : '—',
        tone: diskNote !== undefined && !cacheSnapshot?.hasData ? 'warning' : undefined,
        icon: HardDrive,
        color: 'blue' as const,
        visible: cardVisibility.usedSpace,
        tooltip: statTooltips.usedSpace
      },
      bandwidthSaved: {
        key: 'bandwidthSaved',
        title: t('dashboard.cards.bandwidthSaved'),
        value: stats.bandwidthSaved != null && !loading ? formatBytes(stats.bandwidthSaved) : '—',
        subtitle: failedSections.dashboard ? failedToLoadSubtitle : undefined,
        badge: periodBadge,
        icon: TrendingUp,
        color: 'blue' as const,
        visible: cardVisibility.bandwidthSaved,
        tooltip: statTooltips.bandwidthSaved
      },
      addedToCache: {
        key: 'addedToCache',
        title: t('dashboard.cards.addedToCache'),
        value: stats.addedToCache != null && !loading ? formatBytes(stats.addedToCache) : '—',
        subtitle: failedSections.dashboard ? failedToLoadSubtitle : undefined,
        badge: periodBadge,
        icon: Zap,
        color: 'blue' as const,
        visible: cardVisibility.addedToCache,
        tooltip: statTooltips.addedToCache
      },
      totalServed: {
        key: 'totalServed',
        title: t('dashboard.cards.totalServed'),
        value: stats.totalServed != null && !loading ? formatBytes(stats.totalServed) : '—',
        subtitle: failedSections.dashboard ? failedToLoadSubtitle : undefined,
        badge: periodBadge,
        icon: Server,
        color: 'blue' as const,
        visible: cardVisibility.totalServed,
        tooltip: statTooltips.totalServed
      },
      activeDownloads: {
        key: 'activeDownloads',
        title: t('dashboard.cards.activeDownloads'),
        value: stats.totalActiveDownloads ?? '—',
        subtitle:
          !isHistoricalView && stats.periodDownloads != null
            ? t('dashboard.cards.downloadsInRange', { count: stats.periodDownloads })
            : undefined,
        badge: liveBadge,
        icon: Download,
        color: 'blue' as const,
        visible: cardVisibility.activeDownloads,
        tooltip: statTooltips.activeDownloads
      },
      activeClients: {
        key: 'activeClients',
        title: t('dashboard.cards.activeClients'),
        value: stats.activeClients ?? '—',
        subtitle:
          !isHistoricalView && stats.uniqueClients != null
            ? t('dashboard.cards.uniqueClientsInRange', { count: stats.uniqueClients })
            : undefined,
        badge: liveBadge,
        icon: Users,
        color: 'blue' as const,
        visible: cardVisibility.activeClients,
        tooltip: statTooltips.activeClients
      },
      cacheHitRatio: {
        key: 'cacheHitRatio',
        title: t('dashboard.cards.cacheHitRatio'),
        value: stats.cacheHitRatio != null && !loading ? formatPercent(stats.cacheHitRatio) : '—',
        subtitle: failedSections.dashboard ? failedToLoadSubtitle : undefined,
        badge: periodBadge,
        icon: Activity,
        color: 'blue' as const,
        visible: cardVisibility.cacheHitRatio,
        tooltip: statTooltips.cacheHitRatio
      },
      cacheFiles: {
        key: 'cacheFiles',
        // The title names whichever figure the value is showing, so a card reading 396.98 GB is
        // not headed "Cache Files". The card picker in edit mode reads the same title, which
        // keeps the list matching what is on the dashboard.
        title:
          cacheFilesValue === 'size'
            ? t('dashboard.cards.cacheFilesSize')
            : t('dashboard.cards.cacheFiles'),
        value:
          cacheInfo && hasCacheScan
            ? cacheFilesValue === 'size'
              ? formatBytes(cacheInfo.cacheScanTotalBytes ?? 0)
              : formatCount(cacheInfo.totalFiles)
            : '—',
        // Both figures come from one disk walk, so the card carries both: whichever one is not
        // in the value stays in the subtitle. The segments go inert while cards are being
        // rearranged, since a tap there is meant to pick the card up, not change what it reads.
        footerControl: hasCacheScan ? (
          <div role="group" aria-label={t('dashboard.cards.cacheFilesValueLabel')}>
            <SegmentedControl
              options={[
                {
                  value: 'files',
                  label: t('dashboard.cards.cacheFilesValueFiles'),
                  disabled: isEditMode
                },
                {
                  value: 'size',
                  label: t('dashboard.cards.cacheFilesValueSize'),
                  disabled: isEditMode
                }
              ]}
              value={cacheFilesValue}
              onChange={handleCacheFilesValueChange}
              size="sm"
              activeColor="neutral"
            />
          </div>
        ) : undefined,
        subtitle: failedSections.cache
          ? failedToLoadSubtitle
          : cacheInfo && !hasCacheScan
            ? t(canJumpToStorage ? 'dashboard.cards.noCacheScanData' : 'dashboard.cards.noScanData')
            : [
                cacheFilesValue === 'size'
                  ? t('dashboard.cards.scanTotalFiles', {
                      files: formatCount(cacheInfo?.totalFiles ?? 0)
                    })
                  : t('dashboard.cards.filesOnDisk'),
                // The byte total from the same walk that produced the file count. Games on Disk,
                // Services on Disk and unmapped cache are shares of this figure, so without it
                // on screen there is nothing for those three to be checked against.
                cacheFilesValue === 'files' && cacheInfo?.cacheScanTotalBytes !== undefined
                  ? t('dashboard.cards.scanTotalSize', {
                      size: formatBytes(cacheInfo.cacheScanTotalBytes)
                    })
                  : null,
                formattedCacheScanTime
                  ? t('dashboard.cards.scannedAt', { time: formattedCacheScanTime })
                  : null,
                t('dashboard.cards.onDiskNow')
              ]
                .filter(Boolean)
                .join(' • '),
        badge: hasCacheScan && cacheInfo.scanStale ? staleScanBadge('cacheFiles') : undefined,
        tone: hasCacheScan && cacheInfo.scanStale ? 'warning' : undefined,
        icon: Files,
        color: 'blue' as const,
        visible: cardVisibility.cacheFiles,
        tooltip: statTooltips.cacheFiles
      },
      gamesOnDisk: {
        key: 'gamesOnDisk',
        title: t('dashboard.cards.gamesOnDisk'),
        value: gamesOnDiskStats ? formatBytes(gamesOnDiskStats.totalSize) : '-',
        subtitle: gamesOnDiskStats
          ? [
              t('dashboard.cards.gamesDetected', { count: gamesOnDiskStats.gameCount }),
              formattedLastDetectionTime
                ? t('dashboard.cards.scannedAt', { time: formattedLastDetectionTime })
                : null,
              t('dashboard.cards.onDiskNow')
            ]
              .filter(Boolean)
              .join(' • ')
          : detectionFailed
            ? failedToLoadSubtitle
            : t('dashboard.cards.noScanData'),
        // Games on disk owns its own freshness: isStale compares live cache usage against
        // the baseline captured when detection last ran, so a download after detection flags
        // this card and re-running detection clears it. It never borrows the cache-file scan's
        // staleness, so neither card's scan can flag or clear the other. The staleness badge
        // outranks the evicted badge: it prompts the rerun that also refreshes evicted state.
        badge: gamesOnDiskStats?.isStale ? (
          staleScanBadge('gameDetection')
        ) : gamesOnDiskStats?.includesEvicted ? (
          <Badge variant="warning">
            {t('dashboard.cards.evictedIncluded', { count: gamesOnDiskStats.evictedCount })}
          </Badge>
        ) : undefined,
        tone: gamesOnDiskStats?.isStale ? 'warning' : undefined,
        icon: HardDrive,
        color: 'blue' as const,
        visible: cardVisibility.gamesOnDisk,
        tooltip: statTooltips.gamesOnDisk
      },
      // The other half of the identified footprint: bytes the scan matched to a service rather
      // than to a named game, which is mostly Windows Update, Xbox, Blizzard and Epic content.
      // It shares Games on Disk's detection run, so it shares that card's staleness.
      servicesOnDisk: {
        key: 'servicesOnDisk',
        title: t('dashboard.cards.servicesOnDisk'),
        value: gamesOnDiskStats ? formatBytes(gamesOnDiskStats.serviceSize) : '-',
        subtitle: gamesOnDiskStats
          ? [
              formattedLastDetectionTime
                ? t('dashboard.cards.scannedAt', { time: formattedLastDetectionTime })
                : null,
              t('dashboard.cards.onDiskNow')
            ]
              .filter(Boolean)
              .join(' • ')
          : detectionFailed
            ? failedToLoadSubtitle
            : t('dashboard.cards.noScanData'),
        badge: gamesOnDiskStats?.isStale ? staleScanBadge('gameDetection') : undefined,
        tone: gamesOnDiskStats?.isStale ? 'warning' : undefined,
        icon: Boxes,
        color: 'blue' as const,
        visible: cardVisibility.servicesOnDisk,
        tooltip: statTooltips.servicesOnDisk
      }
    }),
    [
      t,
      cacheInfo,
      cacheSnapshot,
      cardVisibility,
      stats,
      loading,
      periodBadge,
      liveBadge,
      isHistoricalView,
      statTooltips,
      gamesOnDiskStats,
      formattedLastDetectionTime,
      formattedCacheScanTime,
      hasCacheScan,
      diskNote,
      cacheFilesValue,
      isEditMode,
      staleScanBadge,
      failedSections,
      cacheSnapshotFailed,
      detectionFailed,
      failedToLoadSubtitle,
      canJumpToStorage
    ]
  );

  const orderedStatCards = useMemo(() => {
    return cardOrder
      .map((key: string) => allStatCards[key])
      .filter((card: StatCardData | undefined): card is StatCardData => card !== undefined);
  }, [cardOrder, allStatCards]);

  const visibleCards = orderedStatCards.filter((card: StatCardData) => card.visible);
  const handleCardKeyDown = (
    event: React.KeyboardEvent<HTMLDivElement>,
    card: StatCardData,
    cardIndex: number
  ): void => {
    let step = 0;
    if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') step = -1;
    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') step = 1;
    if (step === 0) return;
    event.preventDefault();
    const neighborIndex = cardIndex + step;
    if (neighborIndex < 0 || neighborIndex >= visibleCards.length) return;
    swapCardOrder(card.key, visibleCards[neighborIndex].key);
    setCardMoveText(
      t('dashboard.cardMoved', {
        card: card.title,
        position: neighborIndex + 1,
        total: visibleCards.length
      })
    );
  };
  const hiddenCards = orderedStatCards.filter((card: StatCardData) => !card.visible);
  const hiddenCardsCount = hiddenCards.length;

  const filteredHiddenCards = hiddenCards.filter(
    (card: StatCardData) =>
      card.title.toLowerCase().includes(searchQuery.toLowerCase()) ||
      (card.subtitle && card.subtitle.toLowerCase().includes(searchQuery.toLowerCase()))
  );

  return (
    <div className={`space-y-4 ${isEditMode ? 'edit-mode-active' : ''}`}>
      {/* Dashboard Header */}
      <div className="flex flex-col sm:flex-row sm:justify-end sm:items-center gap-4">
        <div className="flex flex-row items-center gap-2">
          {/* Mobile Edit Mode Toggle */}
          <div className="md:hidden">
            {isEditMode ? (
              <Button
                variant="filled"
                color="primary"
                size="md"
                onClick={exitEditMode}
                leftSection={<Check className="w-4 h-4" />}
              >
                {t('dashboard.done')}
              </Button>
            ) : (
              <Tooltip content={t('tooltips.rearrangeCards')} strategy="overlay">
                <Button
                  variant="filled"
                  color="secondary"
                  size="md"
                  onClick={toggleEditMode}
                  leftSection={<Move className="w-4 h-4" />}
                >
                  {t('dashboard.edit')}
                </Button>
              </Tooltip>
            )}
          </div>

          {/* Card Layout Toggle - hidden on mobile since cards are always single column */}
          <div className="hidden md:block">
            <SegmentedControl
              options={[
                { value: 'balanced', label: t('dashboard.cardLayout.balanced') },
                { value: '4-column', label: t('dashboard.cardLayout.fourColumn') },
                { value: '3-column', label: t('dashboard.cardLayout.threeColumn') }
              ]}
              value={cardLayout}
              onChange={handleCardLayoutChange}
              size="md"
            />
          </div>

          {/* Hidden Cards Button - only shows when cards are hidden */}
          {hiddenCardsCount > 0 && (
            // Below sm the button sits mid-row, too far right for the 18rem menu to open from
            // it, so the wrapper stops being the menu's anchor there and the menu keeps to the
            // page's 8px gutter, still directly under the button.
            <div className="sm:relative" ref={dropdownRef}>
              <Tooltip
                content={t('dashboard.hiddenCardsTooltip', { count: hiddenCardsCount })}
                strategy="overlay"
              >
                {/* min-h-10 (2.5rem) so this icon-only button stays 40px to match the
                    md Card Layout toggle on its left and the Reset Layout button on its
                    right - with no text child, px-4 py-2 + a 16px icon alone only reaches
                    ~32px. */}
                <Button
                  variant="filled"
                  color="secondary"
                  size="md"
                  onClick={() => setDropdownOpen(!dropdownOpen)}
                  aria-label={t('dashboard.hidden')}
                  leftSection={<EyeOff className="w-4 h-4" />}
                  className="min-h-10"
                />
              </Tooltip>

              {/* Hidden Cards Dropdown */}
              {dropdownPresent && (
                <div
                  data-closing={dropdownClosing ? '' : undefined}
                  className={`dash-hidden-dropdown absolute left-2 sm:left-auto sm:right-0 mt-2 w-72 max-w-[calc(100vw-1rem)] sm:w-80 themed-border-radius-sm border shadow-xl z-50 themed-card${dropdownClosing ? ' dash-hidden-dropdown--closing' : ''}`}
                >
                  {/* Search - only show if more than 3 hidden cards */}
                  {hiddenCardsCount > 3 && (
                    <div className="p-3">
                      <div className="relative">
                        <Search className="absolute left-3 top-1/2 transform -translate-y-1/2 w-4 h-4 text-themed-muted" />
                        <input
                          {...noAutofill}
                          type="search"
                          value={searchQuery}
                          onChange={(e) => setSearchQuery(e.target.value)}
                          placeholder={t('dashboard.searchHiddenCards')}
                          aria-label={t('dashboard.searchHiddenCards')}
                          className="themed-input w-full pl-10 pr-3 py-2 text-sm"
                          autoFocus
                        />
                      </div>
                    </div>
                  )}

                  {/* Show All Button */}
                  <div className="p-2">
                    <Button
                      type="button"
                      variant="transparent"
                      fullWidth
                      onClick={() => {
                        setCardVisibility((prev: CardVisibility) => {
                          const allVisible: CardVisibility = { ...prev };
                          for (const key of Object.keys(allVisible)) {
                            allVisible[key] = true;
                          }
                          return allVisible;
                        });
                        setDropdownOpen(false);
                        setSearchQuery('');
                      }}
                      className="hover-btn w-full px-3 py-2 text-sm themed-border-radius-sm text-left flex items-center gap-2 text-themed-accent"
                    >
                      <Eye className="w-4 h-4" />
                      {t('dashboard.showAllCards')}
                    </Button>
                  </div>

                  {/* Hidden Cards List */}
                  <CustomScrollbar maxHeight="16rem" paddingMode="compact" contentClassName="py-2">
                    {filteredHiddenCards.length > 0 ? (
                      filteredHiddenCards.map((card: StatCardData) => {
                        const Icon = card.icon;
                        return (
                          <Button
                            key={card.key}
                            type="button"
                            variant="transparent"
                            fullWidth
                            onClick={() => {
                              toggleCardVisibility(card.key);
                              if (hiddenCardsCount === 1) {
                                setDropdownOpen(false);
                                setSearchQuery('');
                              }
                            }}
                            className="hover-btn w-full p-2.5 themed-border-radius-sm flex items-center gap-3 group"
                          >
                            <div
                              className="stat-card-icon p-1.5 themed-border-radius"
                              data-color={card.color}
                            >
                              <Icon className="w-4 h-4 text-[var(--theme-button-text)]" />
                            </div>
                            <div className="flex-1 text-left min-w-0">
                              <div className="text-sm text-themed-primary font-medium truncate">
                                {card.title}
                              </div>
                            </div>
                            <Eye className="w-4 h-4 text-themed-muted group-hover:text-themed-primary transition-colors flex-shrink-0" />
                          </Button>
                        );
                      })
                    ) : (
                      <div className="px-3 py-4 text-center text-themed-muted text-sm">
                        {t('dashboard.noCardsMatch', { query: searchQuery })}
                      </div>
                    )}
                  </CustomScrollbar>
                </div>
              )}
            </div>
          )}

          {/* Reset Layout Button */}
          <Tooltip content={t('tooltips.resetCardLayout')} strategy="overlay">
            {/* min-h-10 (2.5rem) so this stays 40px on mobile once its label collapses to
                icon-only (hidden below sm) - without it, padding+icon alone only reaches ~32px,
                shorter than the Edit/Done button next to it which always shows text. */}
            <Button
              variant="filled"
              color="secondary"
              size="md"
              onClick={resetCardOrder}
              leftSection={<LayoutGrid className="w-4 h-4" />}
              className="min-h-10"
            >
              <span className="hidden sm:inline">{t('dashboard.resetLayout')}</span>
            </Button>
          </Tooltip>
        </div>
      </div>

      {/* Edit mode instruction banner for mobile */}
      {isEditMode && (
        <div className="md:hidden edit-mode-banner">
          <div className="edit-mode-instruction-banner flex items-center justify-between py-3 px-4 themed-border-radius text-sm">
            <div className="edit-mode-instruction-text flex items-center gap-2">
              {draggedCard ? (
                <>
                  <Move className="w-4 h-4 flex-shrink-0" />
                  <span>{t('dashboard.editModeInstructions.dragging')}</span>
                </>
              ) : (
                <>
                  <Sparkles className="w-4 h-4 flex-shrink-0" />
                  <span>{t('dashboard.editModeInstructions.initial')}</span>
                </>
              )}
            </div>
          </div>
        </div>
      )}

      {/* First-time hint for mobile (only shows once) */}
      {showDragHint && !isEditMode && (
        <div className="md:hidden">
          <div className="flex items-center justify-between py-3 px-4 themed-border-radius bg-themed-secondary text-themed-muted text-sm">
            <div className="flex items-center gap-2">
              <span>💡</span>
              <span>
                <Trans i18nKey="dashboard.dragHint" components={{ strong: <strong /> }} />
              </span>
            </div>
            <Tooltip
              content={t('dashboard.hideThisHint')}
              position="top"
              className="inline-flex flex-shrink-0"
            >
              <Button
                type="button"
                variant="transparent"
                className="btn-icon-square ml-2 flex-shrink-0 text-themed-muted"
                onClick={hideDragHint}
                aria-label={t('dashboard.hideThisHint')}
              >
                <X className="w-4 h-4" />
              </Button>
            </Tooltip>
          </div>
        </div>
      )}

      {batchFailed && error !== null && (
        <ErrorBlock
          title={t('dashboard.errors.loadFailed')}
          message={error}
          retryLabel={t('common.retry')}
          onRetry={retryBatch}
          retrying={batchRetrying}
        />
      )}

      {/* Stats Grid */}
      <div className={getStatCardsGridClass(cardLayout, visibleCards.length)}>
        {visibleCards.map((card: StatCardData, cardIndex: number) => {
          const flowSpanClass =
            cardLayout === 'balanced' ? getFlowSpanClass(cardIndex, visibleCards.length) : '';
          const isCurrentCard = card.key === 'activeDownloads' || card.key === 'activeClients';
          // A failed sparkline section keeps the previous window's series, so nothing is drawn.
          const rangeSeries = sparklinesFailed
            ? undefined
            : card.key === 'bandwidthSaved'
              ? sparklineData?.bandwidthSaved.data
              : card.key === 'cacheHitRatio'
                ? sparklineData?.cacheHitRatio.data
                : card.key === 'totalServed'
                  ? sparklineData?.totalServed.data
                  : card.key === 'addedToCache'
                    ? sparklineData?.addedToCache.data
                    : undefined;
          // The card writes "No data in this range" for a series too short to draw. While a new
          // range is read, that says nothing about it. A series that draws stays on screen.
          const cardSparklineData =
            rangeFetching && (rangeSeries?.length ?? 0) < 2 ? undefined : rangeSeries;

          return (
            <div
              key={card.key}
              data-card-key={card.key}
              className={`relative group h-full edit-mode-card ${flowSpanClass} ${
                isDragMode && draggedCard === card.key ? 'scale-105 shadow-lg card-selected' : ''
              } ${isDragMode && dragOverCard === card.key ? 'translate-y-1' : ''} ${
                dragOverCard === card.key ? 'drag-over' : ''
              } ${isEditMode ? 'cursor-edit' : draggedCard === card.key ? 'cursor-grabbing' : ''} ${
                isDragMode && draggedCard === card.key ? 'card-dragging' : ''
              }`}
              draggable={!isDragMode && !isEditMode}
              onDragStart={(e) => dragHandlers.onDragStart(e, card.key)}
              onDragEnd={dragHandlers.onDragEnd}
              onDragOver={dragHandlers.onDragOver}
              onDragEnter={(e) => dragHandlers.onDragEnter(e, card.key)}
              onDragLeave={dragHandlers.onDragLeave}
              onDrop={(e) => dragHandlers.onDrop(e, card.key)}
              onClick={() => dragHandlers.onCardTap(card.key)}
            >
              {/* Desktop drag handle - smaller, hover-triggered, in the free strip under the icon box */}
              {
                <Tooltip
                  content={t('tooltips.dragToReorder')}
                  strategy="overlay"
                  className="absolute top-[3.8125rem] right-[1.5625rem] opacity-0 group-hover:opacity-100 focus-within:opacity-100 transition-opacity hidden md:block z-[5]"
                >
                  <div
                    role="button"
                    tabIndex={0}
                    aria-label={t('dashboard.moveCard', { card: card.title })}
                    onKeyDown={(event) => handleCardKeyDown(event, card, cardIndex)}
                    className="p-1 themed-border-radius-sm cursor-grab hover:bg-themed-hover focus-ring"
                  >
                    <GripVertical className="drag-handle-icon w-4 h-4" />
                  </div>
                </Tooltip>
              }

              {/* Mobile edit mode indicator - shows grab handle in edit mode, in the same strip */}
              {isEditMode && (
                <div className="absolute top-[3.6875rem] right-[1.4375rem] md:hidden z-[5] edit-mode-handle">
                  <div
                    role="button"
                    tabIndex={0}
                    aria-label={t('dashboard.moveCard', { card: card.title })}
                    onKeyDown={(event) => handleCardKeyDown(event, card, cardIndex)}
                    className={`edit-mode-handle-inner p-1.5 themed-border-radius-sm focus-ring ${
                      draggedCard === card.key ? 'handle-active' : ''
                    }`}
                  >
                    <GripVertical
                      className={`edit-mode-handle-icon w-4 h-4 transition-colors ${
                        draggedCard === card.key ? 'handle-icon-active' : ''
                      }`}
                    />
                  </div>
                </div>
              )}

              {/* Selected card overlay in edit mode */}
              {isEditMode && draggedCard === card.key && (
                <div className="edit-mode-selected-overlay absolute inset-0 themed-border-radius md:hidden pointer-events-none" />
              )}

              <StatCard
                title={card.title}
                value={card.value}
                subtitle={card.subtitle}
                badge={card.badge}
                tone={card.tone}
                icon={card.icon}
                color={card.color}
                tooltip={card.tooltip}
                footerControl={card.footerControl}
                loading={isCurrentCard ? speedLoading : loading}
                animateValue={!loading}
                sparklineData={cardSparklineData}
              />

              <Tooltip
                content={t('tooltips.hideThisCard')}
                strategy="overlay"
                className="absolute top-[15px] right-[3.75rem] sm:top-2 sm:right-2 z-20 sm:opacity-0 sm:group-hover:opacity-100 sm:focus-within:opacity-100 transition-opacity"
              >
                <Button
                  type="button"
                  variant="transparent"
                  className="btn-icon-square focus-visible:opacity-100"
                  onClick={(event) => {
                    event.stopPropagation();
                    toggleCardVisibility(card.key);
                  }}
                  aria-label={t('tooltips.hideThisCard')}
                >
                  <EyeOff className="w-3.5 h-3.5 text-themed-muted" />
                </Button>
              </Tooltip>
            </div>
          );
        })}
      </div>

      <div className="sr-only" aria-live="polite">
        {cardMoveText}
      </div>

      {/* Charts Row - Pass the actual data arrays */}
      <div className="dashboard-analytics-row">
        <div
          className={`dashboard-analytics-pane transition-[width] duration-300 ${isChartExpanded ? 'dashboard-analytics-pane-chart-expanded' : 'dashboard-analytics-pane-chart-collapsed'}`}
        >
          <div className="w-full h-full">
            <ServiceAnalyticsChart
              serviceStats={serviceStats}
              badge={sectionPeriodBadge}
              loading={loading}
              onExpandedChange={setIsChartExpanded}
            />
          </div>
        </div>
        <div
          className={`dashboard-analytics-pane transition-[width] duration-300 ${isChartExpanded ? 'dashboard-analytics-pane-downloads-expanded' : 'dashboard-analytics-pane-downloads-collapsed'}`}
        >
          <div className="w-full h-full">
            <RecentDownloadsPanel
              groups={filteredDownloadGroups}
              downloads={latestDownloads}
              badge={sectionPeriodBadge}
              loading={loading}
              timeRange={timeRange}
              detectionLookup={detectionLookup}
              detectionByKey={detectionByKey}
              detectionByService={detectionByService}
            />
          </div>
        </div>
      </div>

      <div className="dashboard-widget-grid">
        <BandwidthTrend badge={sectionPeriodBadge} />
        <PeakUsageHours badge={sectionPeriodBadge} />
        <CacheGrowthTrend
          usedCacheSize={cacheInfo?.usedCacheSize || 0}
          totalCacheSize={cacheInfo?.totalCacheSize || 0}
          diskNote={diskNote}
          badge={sectionPeriodBadge}
        />
      </div>

      {/* Top Clients */}
      <div>
        <TopClientsTable
          clientStats={filteredClientStats}
          badge={sectionPeriodBadge}
          timeRange={timeRange}
          customStartDate={customStartDate}
          customEndDate={customEndDate}
          loading={loading}
        />
      </div>
    </div>
  );
};

export default Dashboard;
