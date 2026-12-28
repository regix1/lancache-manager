// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, {
  useState,
  useRef,
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useImperativeHandle,
  forwardRef,
  memo
} from 'react';
import { useTranslation } from 'react-i18next';
import { HardDrive, Download } from 'lucide-react';

import './VirtualizedList.css';
import type {
  RetroViewHandle,
  RetroRowData,
  RetroColumnDragState,
  HitMissFilter
} from './RetroView.types';
import { useIsDesktop } from '@hooks/useMediaQuery';
import { useListVirtualizer } from '@hooks/useListVirtualizer';
import { useAvailableGameImages } from '@hooks/useAvailableGameImages';
import { useImageErrors } from '@hooks/useImageErrors';
import { formatBytes, formatPercent, formatSpeed } from '@utils/formatters';
import type { ColumnWidths } from '@utils/textMeasurement';
import { storage } from '@utils/storage';
import { getErrorMessage } from '@utils/error';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { useDownloadAssociations } from '@contexts/useDownloadAssociations';
import { useReaderClock } from '@hooks/useReaderClock';
import { useClientGroups } from '@contexts/useClientGroups';
import { useClientHostnames } from '@contexts/useClientHostnames';
import { resolveClientLabel } from '@utils/clientLabel';
import { formatDownloadTitle, formatServiceLabel } from '@utils/serviceDisplayName';
import { downloadGameKey, resolveGameDetection } from '@utils/gameDetection';
import { bannerImageKey } from '@utils/gameBannerKey';
import { useThemeRevision } from '@components/features/dashboard/ServiceAnalyticsChart/chartTheme';
import DownloadsPageBar from './DownloadsPageBar';
import RetroRow from './RetroRow';
import { useRetroDownloads } from './useRetroDownloads';
import { cacheHitPercent } from './downloadGrouping';
import { efficiencyTier } from '@utils/efficiencyTier';
import { getGameDisplayName } from './liveDownloadPreviews';
import {
  formatTimeRangeLines,
  mapDtoToDepotGroupedData,
  type DepotGroupedData
} from './retroGrouping';
import {
  RETRO_WIDTHS_STORAGE_KEY,
  RESIZE_MIN_WIDTH,
  buildGridTemplate,
  fitMeasuredWidthsToContainer,
  getDefaultColumnWidths,
  measureAllRetroColumns,
  measureRetroColumn,
  readStoredWidths,
  type RetroColumnVisibility,
  type RetroMeasureRow
} from './retroColumnSizing';
import type { EventSummary, GameDetectionSummary } from '../../../types';

interface RetroViewProps {
  sortOrder: string;
  itemsPerPage: number;
  currentPage: number;
  onPageChange: (page: number) => void;
  showTimestamps: boolean;
  showBannerColumn: boolean;
  aestheticMode?: boolean;
  showDatasourceLabels?: boolean;
  hasMultipleDatasources?: boolean;
  groupByGame?: boolean;
  /** Server-side merge: collapses every row for the same service into one row, overriding groupByGame. Only used when serverMode is true. */
  groupByService?: boolean;
  detectionLookup?: Map<number, GameDetectionSummary> | null;
  detectionByKey?: Map<string, GameDetectionSummary> | null;
  detectionByService?: Map<
    string,
    { service_name: string; cache_files_found: number; total_size_bytes: number }
  > | null;
  /**
   * When true, RetroView fetches its server-paginated data from
   * `/api/downloads/retro`. The view stays mounted while another view mode is
   * showing, so this is false whenever it is hidden and no fetch should run.
   */
  serverMode?: boolean;
  /** Server-side filter: service name or 'all'. Only used when serverMode is true. */
  filterService?: string;
  /**
   * Server-side filter: 'all', or one or more client addresses separated by commas. A dropdown
   * entry can name a client group, which stands for several addresses; the caller expands it,
   * because a group id means nothing to the server and used to match no row at all. Only used when
   * serverMode is true.
   */
  filterClient?: string;
  /** Server-side filter: free-text search. Only used when serverMode is true. */
  filterSearch?: string;
  /** The search box as it reads now; `filterSearch` follows it when typing pauses. */
  typedSearch: string;
  /** Server-side filter: hide localhost rows. Only used when serverMode is true. */
  filterHideLocalhost?: boolean;
  /** Server-side filter: hide zero-byte rows. Only used when serverMode is true. */
  filterHideMetadata?: boolean;
  /** Server-side filter: hide rows under 1 MB. Only used when serverMode is true. */
  filterHideSmallFiles?: boolean;
  /** Server-side filter: hide evicted rows. Only used when serverMode is true. */
  filterHideEvicted?: boolean;
  /** Server-side filter: hide rows whose game name is unknown. Only used when serverMode is true. */
  filterHideUnknown?: boolean;
  /** Server-side filter: hit/miss bucket ('all' | 'hit' | 'miss'). Only used when serverMode is true. */
  filterHitMiss?: HitMissFilter;
  /** Server-side filter: Unix start time (seconds). Only used when serverMode is true. */
  filterStartTime?: number;
  /** Server-side filter: Unix end time (seconds). Only used when serverMode is true. */
  filterEndTime?: number;
  /** Server-side filter: event ID. Only used when serverMode is true. */
  filterEventId?: number;
  /**
   * How many rows the fetch below found. The page turns its own fetch off while this table is
   * showing, so its export button reads this count instead. Sent only once a request has answered:
   * before that the count on hand is a placeholder zero, not an empty table. Null while the last
   * load failed, or while an empty answer is an earlier filter's: the count is not known then.
   */
  onTotalItemsChange: (totalItems: number | null) => void;
  /** True when more than one page can come, so the page bar's place is kept until an answer. */
  pageBarExpected: boolean;
  /** What the empty table says: the page knows whether a range, an event or a filter emptied it. */
  emptyTitle: string;
}

// Empty State Component
const EmptyState: React.FC<{ title: string }> = ({ title }) => {
  return (
    <div className="flex flex-col items-center justify-center py-16 px-4">
      <div className="relative mb-6 retro-empty-float">
        {/* Animated icon container */}
        <div className="w-20 h-20 rounded-2xl flex items-center justify-center bg-gradient-to-br from-[var(--theme-bg-tertiary)] to-[var(--theme-bg-secondary)] light-card-shadow">
          <HardDrive size={36} className="text-[var(--theme-text-muted)] opacity-60" />
        </div>
        {/* Decorative elements */}
        <div className="absolute -top-2 -right-2 w-6 h-6 rounded-full flex items-center justify-center bg-[var(--theme-bg-tertiary)] border-2 border-[var(--theme-border-secondary)]">
          <Download size={12} className="text-[var(--theme-text-muted)]" />
        </div>
      </div>
      <h3 className="text-lg text-center max-w-md font-semibold mb-2 text-[var(--theme-text-primary)]">
        {title}
      </h3>
      {/* Decorative dots */}
      <div className="flex gap-1.5 mt-6">
        {[0, 1, 2].map((i) => (
          <div key={i} className="retro-empty-dot" />
        ))}
      </div>
    </div>
  );
};

// First-load placeholder: shimmer rows under the real header so the table
// frame is stable while the server page is fetched (no header-only flash,
// no external spinner pushing the layout around). Enough rows for a window 2160 px high; the box
// they stand in draws only the ones that fit whole.
const SKELETON_ROW_COUNT = 20;
const RetroSkeletonRows: React.FC<{ isDesktop: boolean; visibility: RetroColumnVisibility }> = ({
  isDesktop,
  visibility
}) => (
  <div className="retro-skeleton virtual-list-loading" aria-hidden="true">
    {Array.from({ length: SKELETON_ROW_COUNT }, (_, i) =>
      isDesktop ? (
        <div key={i} className="retro-grid-row retro-body-row items-center">
          {visibility.showTimestamps && (
            <div className="px-2">
              <div className="retro-skeleton-bar skeleton-shimmer w-4/5" />
              <div className="retro-skeleton-bar skeleton-shimmer retro-skeleton-bar-sub w-3/5" />
            </div>
          )}
          {visibility.showBanner && (
            <div className="px-2 flex justify-center">
              <div className="retro-skeleton-banner skeleton-shimmer" />
            </div>
          )}
          <div className="px-2">
            <div className="retro-skeleton-bar skeleton-shimmer w-3/4" />
            <div className="retro-skeleton-bar skeleton-shimmer retro-skeleton-bar-sub w-1/3" />
          </div>
          {visibility.showDatasource && (
            <div className="px-2 flex justify-center">
              <div className="retro-skeleton-bar skeleton-shimmer w-2/3" />
            </div>
          )}
          <div className="px-2 flex justify-center">
            <div className="retro-skeleton-bar skeleton-shimmer w-1/2" />
          </div>
          <div className="px-2 flex justify-end">
            <div className="retro-skeleton-bar skeleton-shimmer w-2/3" />
          </div>
          <div className="px-2 flex justify-end">
            <div className="retro-skeleton-bar skeleton-shimmer w-3/4" />
          </div>
          <div className="px-2 flex justify-end">
            <div className="retro-skeleton-bar skeleton-shimmer w-1/2" />
          </div>
          <div className="px-2">
            <div className="retro-skeleton-bar skeleton-shimmer w-full" />
          </div>
          <div className="px-2 flex justify-center">
            <div className="retro-skeleton-gauge skeleton-shimmer" />
          </div>
        </div>
      ) : (
        <div key={i} className="retro-body-row">
          <div className="flex items-center gap-3">
            <div className="retro-skeleton-banner skeleton-shimmer" />
            <div className="flex-1 min-w-0">
              <div className="retro-skeleton-bar skeleton-shimmer w-2/3" />
              <div className="retro-skeleton-bar skeleton-shimmer retro-skeleton-bar-sub w-1/3" />
            </div>
          </div>
          <div className="retro-skeleton-bar skeleton-shimmer w-full mt-3" />
        </div>
      )
    )}
  </div>
);

// Cheap equality guard so the auto-fit layout effect can skip no-op state
// updates instead of re-rendering every row after every fetch.
const widthsEqual = (a: ColumnWidths, b: ColumnWidths): boolean =>
  (Object.keys(a) as (keyof ColumnWidths)[]).every((key) => a[key] === b[key]);

// Keyboard resize step for a focused divider (ArrowLeft / ArrowRight).
const RESIZE_KEY_STEP = 8;

// Virtualization: RetroView rows have heavy content (banners, columns,
// tooltips). Threshold is lower (>100) because row cost is high.
const RETRO_VIRTUALIZATION_THRESHOLD = 100;

const RetroView = memo(
  forwardRef<RetroViewHandle, RetroViewProps>(
    (
      {
        sortOrder,
        itemsPerPage,
        currentPage,
        onPageChange,
        showTimestamps,
        showBannerColumn,
        aestheticMode = false,
        showDatasourceLabels = true,
        hasMultipleDatasources = false,
        groupByGame = false,
        groupByService = false,
        detectionLookup = null,
        detectionByKey = null,
        detectionByService = null,
        serverMode = false,
        filterService = 'all',
        filterClient = 'all',
        filterSearch = '',
        typedSearch,
        filterHideLocalhost = false,
        filterHideMetadata = false,
        filterHideSmallFiles = false,
        filterHideEvicted = false,
        filterHideUnknown = false,
        filterHitMiss = 'all',
        filterStartTime,
        filterEndTime,
        filterEventId,
        onTotalItemsChange,
        pageBarExpected,
        emptyTitle
      },
      ref
    ) => {
      const { t } = useTranslation();
      const { imageErrors, handleImageError } = useImageErrors();
      const availableImages = useAvailableGameImages();
      const { getGroupForIp } = useClientGroups();
      const { getHostnameForIp } = useClientHostnames();

      // Use JavaScript-based breakpoint detection for conditional rendering
      // This completely removes desktop layout from DOM on mobile, preventing width calculation conflicts
      const isDesktop = useIsDesktop();

      // Event associations for download badges
      const { fetchAssociations, getAssociations, refreshVersion } = useDownloadAssociations();

      // Server-paginated fetch via /api/downloads/retro. The hook is always
      // declared (hooks cannot be conditional), but it only fetches when
      // `serverMode` is true.
      const serverRetro = useRetroDownloads({
        enabled: serverMode,
        page: currentPage,
        pageSize: itemsPerPage,
        sort: sortOrder,
        service: filterService,
        client: filterClient,
        search: filterSearch,
        typedSearch,
        hideLocalhost: filterHideLocalhost,
        hideMetadata: filterHideMetadata,
        hideSmallFiles: filterHideSmallFiles,
        hideEvicted: filterHideEvicted,
        hideUnknown: filterHideUnknown,
        hitMiss: filterHitMiss,
        groupByGame,
        groupByService,
        startTime: filterStartTime,
        endTime: filterEndTime,
        eventId: filterEventId
      });

      // Neither an answer nor a failure yet. The busy flags cannot say this: both are false on the
      // commit this table mounts in.
      const awaitingFirstPage = !serverRetro.hasResponse && !serverRetro.error;

      // No rows, and the filters on screen have no answer yet, so the table cannot call itself empty.
      const awaitingFilters =
        serverRetro.items.length === 0 && !serverRetro.answersFilters && !serverRetro.error;

      // The page asked for is past the end of a list that has rows. The clamp below then asks for
      // the last page, so the table does not call the list empty before that answer.
      const pastLastPage =
        serverRetro.items.length === 0 && serverRetro.totalItems > 0 && !serverRetro.error;

      // Page rows: one DepotGroupedData per server DTO. The server groups,
      // merges by game, sorts and paginates, so the rows ARE the page - no
      // client-side regrouping or slicing.
      const groupedItems = useMemo(() => {
        if (!serverMode) return [] as DepotGroupedData[];
        return serverRetro.items.map(mapDtoToDepotGroupedData);
      }, [serverMode, serverRetro.items]);

      const totalPages = useMemo(
        () => Math.max(1, serverRetro.totalPages),
        [serverRetro.totalPages]
      );

      // Wiping the logs, or any filter that shrinks the set, can leave the view on a page past the
      // end. The server answers that page with no rows, and the pager below is gated on
      // `totalPages > 1`, so on the way down to a single page it unmounts and takes with it the only
      // control that could get back. Clamping against the SERVER's total is the whole point here -
      // retro is paginated server-side, and the client-side total counts a different set of rows,
      // so measuring against it would drag a legitimate deep page back to the start.
      //
      // Waiting for the response to echo the page that was asked for is what keeps a deep link
      // working: until then the total on hand is the placeholder, and page 30 would be clamped away
      // before its own rows ever arrived.
      useEffect(() => {
        if (!serverMode) return;
        if (serverRetro.currentPage === currentPage && currentPage > totalPages) {
          onPageChange(totalPages);
        }
      }, [serverMode, serverRetro.currentPage, currentPage, totalPages, onPageChange]);

      // Total items for pagination footer label.
      const totalItems = serverRetro.totalItems;

      // Reported up while this table owns the fetch. Held back until a request has answered, so the
      // page never reads the placeholder zero this hook holds before that. The busy flags cannot
      // stand in for it: both are false on the commit this table mounts in, because the fetch that
      // sets them runs in a sibling effect whose update lands on the next commit. Reported before the
      // paint, so the page's own "nothing here" notice never shows beside this table's loading rows.
      useLayoutEffect(() => {
        if (!serverMode || !serverRetro.hasResponse) return;
        onTotalItemsChange(serverRetro.error || awaitingFilters ? null : serverRetro.totalItems);
      }, [
        serverMode,
        serverRetro.hasResponse,
        serverRetro.totalItems,
        serverRetro.error,
        awaitingFilters,
        onTotalItemsChange
      ]);

      // Only show datasource column when there are multiple datasources
      const showDatasourceColumn = hasMultipleDatasources && showDatasourceLabels;
      const visibility = useMemo<RetroColumnVisibility>(
        () => ({
          showDatasource: showDatasourceColumn,
          showTimestamps,
          showBanner: showBannerColumn
        }),
        [showDatasourceColumn, showTimestamps, showBannerColumn]
      );
      const visibilityRef = useRef(visibility);
      visibilityRef.current = visibility;

      const headerLabels = useMemo<Record<keyof ColumnWidths, string>>(
        () => ({
          timestamp: t('downloads.tab.retro.headers.timestamp'),
          banner: t('downloads.tab.retro.headers.banner'),
          app: t('downloads.tab.retro.headers.app'),
          datasource: t('downloads.tab.retro.headers.source'),
          events: t('downloads.tab.retro.headers.events'),
          depot: t('downloads.tab.retro.headers.depot'),
          client: t('downloads.tab.retro.headers.client'),
          speed: t('downloads.tab.retro.headers.avgSpeed'),
          cacheHit: t('downloads.tab.retro.headers.cachePerformance'),
          overall: t('downloads.tab.retro.headers.efficiency')
        }),
        [t]
      );

      // Read from context rather than letting retroGrouping fall back to the module-level
      // preference: this component does not otherwise subscribe, so the timestamp column kept
      // showing the clock the reader had just switched away from until an unrelated re-render.
      const clock = useReaderClock();

      // Pre-formatted strings for canvas-based column measurement - mirrors
      // exactly what RetroRow renders so fitted widths match the real cells.
      // Canvas measuring avoids forced DOM reflows on every data load.
      const measureRows = useMemo<RetroMeasureRow[]>(
        () =>
          groupedItems.map((data) => {
            const totalBytes = data.totalBytes || 0;
            const hitPercent = cacheHitPercent(data.cacheHitBytes, totalBytes);
            const missPercent = totalBytes > 0 ? (data.cacheMissBytes / totalBytes) * 100 : 0;
            const tier = efficiencyTier(hitPercent);
            const detection = resolveGameDetection(
              data.steamAppId,
              downloadGameKey(data),
              detectionLookup,
              detectionByKey,
              data.service,
              detectionByService
            );
            const onDiskSizeBytes = detection?.total_size_bytes;
            return {
              timeLines: formatTimeRangeLines(data.startTimeUtc, data.endTimeUtc, clock),
              // Same rule as the grouped Downloads rows (DownloadsTab.tsx:844): an unnamed
              // Steam game is labeled by its app id in the reader's language, and unidentified
              // Steam content with no app id by the locale's Unknown/Other label.
              appName:
                data.steamAppId && !data.hasRealGameName
                  ? t('downloads.tab.groups.steamApp', { appId: data.steamAppId })
                  : data.service.toLowerCase() === 'steam' && !data.hasRealGameName
                    ? t('downloads.tab.groups.unknownOther')
                    : formatDownloadTitle(
                        getGameDisplayName(
                          data.gameName,
                          data.service,
                          formatServiceLabel(data.service)
                        ),
                        data.service
                      ),
              serviceBadge: formatServiceLabel(data.service).toUpperCase(),
              evictionLabel: data.isPartiallyEvicted
                ? t('common.partiallyEvicted')
                : data.isEvicted
                  ? t('common.evicted')
                  : '',
              onDiskLabel: onDiskSizeBytes
                ? t('dashboard.downloadsPanel.onDisk', { size: formatBytes(onDiskSizeBytes) })
                : '',
              datasourceLabel:
                data.datasource === '' ? t('downloads.tab.retro.notAvailable') : data.datasource,
              depotLabel:
                data.depotsSet.size > 1
                  ? t('downloads.tab.retro.depotCount', { count: data.depotsSet.size })
                  : data.depotId
                    ? String(data.depotId)
                    : t('downloads.tab.retro.notAvailable'),
              // Must match RetroRow, so it goes through the shared label precedence.
              clientLabel:
                data.clientsSet.size > 1
                  ? t('downloads.tab.retro.clientCount', { count: data.clientsSet.size })
                  : resolveClientLabel(
                      data.clientIp,
                      getGroupForIp(data.clientIp)?.nickname,
                      getHostnameForIp(data.clientIp)
                    ).text,
              clientSubLabel:
                data.requestCount > 1
                  ? t('downloads.tab.retro.requestCount', { count: data.requestCount })
                  : '',
              speedLabel: formatSpeed(data.averageBytesPerSecond),
              hitLabel: `${formatBytes(data.cacheHitBytes)} (${formatPercent(hitPercent)})`,
              missLabel: `${formatBytes(data.cacheMissBytes)} (${formatPercent(missPercent)})`,
              gaugeLabel:
                tier === 'success'
                  ? t('downloads.tab.retro.gauge.excellent')
                  : tier === 'warning'
                    ? t('downloads.tab.retro.gauge.partial')
                    : t('downloads.tab.retro.gauge.miss')
            };
          }),
        [
          groupedItems,
          t,
          clock,
          detectionLookup,
          detectionByKey,
          detectionByService,
          getGroupForIp,
          getHostnameForIp
        ]
      );

      // Column widths: auto-fit measured content to the available table width
      // by default; manual once the user drags a divider or double-click-fits
      // a column (persisted). The "Fit columns" toolbar action clears saved
      // widths and returns to responsive auto-fit mode.
      const [columnWidths, setColumnWidths] = useState<ColumnWidths>(
        () => readStoredWidths() ?? getDefaultColumnWidths()
      );
      const [isManualWidths, setIsManualWidths] = useState<boolean>(
        () => readStoredWidths() !== null
      );
      // Ref that mirrors columnWidths so handlers can read the current value
      // without being recreated on every width change.
      const columnWidthsRef = useRef<ColumnWidths>(columnWidths);
      columnWidthsRef.current = columnWidths;

      const persistWidths = useCallback((widths: ColumnWidths) => {
        storage.setJSON(RETRO_WIDTHS_STORAGE_KEY, widths);
      }, []);

      // Container ref for measurements
      const containerRef = useRef<HTMLDivElement>(null);
      const fadeContainerRef = useRef<HTMLDivElement>(null);

      // Live container width. The view can mount hidden (display:none keeps it
      // warm across view switches), so the real width arrives via
      // ResizeObserver when the container becomes visible - that observation
      // re-triggers auto-fit after unhide and on window/layout resizes.
      const [containerWidth, setContainerWidth] = useState(0);
      useEffect(() => {
        const el = containerRef.current;
        if (!el) return;
        const update = (width: number) =>
          setContainerWidth((prev) => (Math.abs(prev - width) < 1 ? prev : Math.round(width)));
        update(el.clientWidth);
        const observer = new ResizeObserver((entries) => {
          for (const entry of entries) {
            update(entry.contentRect.width);
          }
        });
        observer.observe(el);
        return () => observer.disconnect();
      }, []);

      // Drag handling: dragging the divider after column N resizes column N
      // only. Every track is a fixed pixel width, so columns to the right
      // keep their widths and the container's horizontal scrollbar absorbs
      // the change in total width. Pointer capture keeps fast drags attached
      // to the handle; each pointermove only rewrites the --retro-grid-cols
      // CSS variable on the container (no React re-render) and the widths
      // commit to state on pointerup.
      const dragStateRef = useRef<RetroColumnDragState | null>(null);

      const applyGridTemplate = useCallback((widths: ColumnWidths) => {
        containerRef.current?.style.setProperty(
          '--retro-grid-cols',
          buildGridTemplate(widths, visibilityRef.current)
        );
      }, []);

      const handleResizePointerDown = useCallback(
        (column: keyof ColumnWidths, e: React.PointerEvent<HTMLDivElement>) => {
          if (e.pointerType === 'mouse' && e.button !== 0) return;
          e.preventDefault();
          e.stopPropagation();
          e.currentTarget.setPointerCapture(e.pointerId);
          dragStateRef.current = {
            column,
            pointerId: e.pointerId,
            startClientX: e.clientX,
            startWidth: columnWidthsRef.current[column],
            widths: columnWidthsRef.current,
            moved: false
          };
          document.body.classList.add('retro-col-resizing');
        },
        []
      );

      const handleResizePointerMove = useCallback(
        (e: React.PointerEvent<HTMLDivElement>) => {
          const drag = dragStateRef.current;
          if (!drag || e.pointerId !== drag.pointerId) return;
          const width = Math.max(
            RESIZE_MIN_WIDTH,
            Math.round(drag.startWidth + e.clientX - drag.startClientX)
          );
          if (width === drag.widths[drag.column]) return;
          drag.widths = { ...drag.widths, [drag.column]: width };
          drag.moved = true;
          applyGridTemplate(drag.widths);
        },
        [applyGridTemplate]
      );

      const finishResize = useCallback(
        (commit: boolean) => {
          const drag = dragStateRef.current;
          if (!drag) return;
          dragStateRef.current = null;
          document.body.classList.remove('retro-col-resizing');
          if (commit && drag.moved) {
            setColumnWidths(drag.widths);
            setIsManualWidths(true);
            persistWidths(drag.widths);
            return;
          }
          applyGridTemplate(columnWidthsRef.current);
        },
        [applyGridTemplate, persistWidths]
      );

      // Also wired to lostpointercapture as a safety net; after a normal
      // finish the cleared drag state makes the second call a no-op.
      const handleResizePointerUp = useCallback(
        (e: React.PointerEvent<HTMLDivElement>) => {
          const drag = dragStateRef.current;
          if (!drag || e.pointerId !== drag.pointerId) return;
          finishResize(true);
        },
        [finishResize]
      );

      const handleResizePointerCancel = useCallback(
        (e: React.PointerEvent<HTMLDivElement>) => {
          const drag = dragStateRef.current;
          if (!drag || e.pointerId !== drag.pointerId) return;
          finishResize(false);
        },
        [finishResize]
      );

      // "Fit columns" toolbar action: drop any manual widths and fit the
      // measured content widths into the table's current rendered width.
      const handleResetWidths = useCallback(() => {
        storage.removeItem(RETRO_WIDTHS_STORAGE_KEY);
        setIsManualWidths(false);

        const measured =
          measureRows.length > 0
            ? measureAllRetroColumns(measureRows, headerLabels, visibility)
            : getDefaultColumnWidths();
        const width = containerRef.current?.clientWidth;
        if (width && width > 0) {
          setColumnWidths(fitMeasuredWidthsToContainer(measured, width, visibility));
          return;
        }

        setColumnWidths(measured);
      }, [measureRows, headerLabels, visibility]);

      // Double-click on a divider: size that one column to its widest content
      // (header included). Every other column keeps its width - the total
      // width changes and horizontal scroll absorbs it, matching spreadsheet
      // fit-to-content. An explicit per-column override, so manual mode.
      const handleAutoFitColumn = useCallback(
        (column: keyof ColumnWidths) => {
          const requiredWidth = measureRetroColumn(column, measureRows, headerLabels[column]);
          const next: ColumnWidths = { ...columnWidthsRef.current, [column]: requiredWidth };
          setColumnWidths(next);
          setIsManualWidths(true);
          persistWidths(next);
        },
        [measureRows, headerLabels, persistWidths]
      );

      // Focused divider: arrow keys nudge the column, Enter fits to content.
      const handleResizeKeyDown = useCallback(
        (column: keyof ColumnWidths, e: React.KeyboardEvent<HTMLDivElement>) => {
          if (e.key === 'Enter') {
            e.preventDefault();
            handleAutoFitColumn(column);
            return;
          }
          const delta =
            e.key === 'ArrowLeft' ? -RESIZE_KEY_STEP : e.key === 'ArrowRight' ? RESIZE_KEY_STEP : 0;
          if (delta === 0) return;
          e.preventDefault();
          const current = columnWidthsRef.current;
          const width = Math.max(RESIZE_MIN_WIDTH, current[column] + delta);
          if (width === current[column]) return;
          const next: ColumnWidths = { ...current, [column]: width };
          setColumnWidths(next);
          setIsManualWidths(true);
          persistWidths(next);
        },
        [handleAutoFitColumn, persistWidths]
      );

      const setPageFading = useCallback((fading: boolean) => {
        fadeContainerRef.current?.classList.toggle('page-fading', fading);
      }, []);

      // Column widths come from canvas text measurement, so they depend on the
      // font the browser is rendering with. A theme's custom CSS can redefine
      // --font-sans, and switching themes no longer reloads the page, so the
      // fit has to re-run on a swap or the widths stay sized for the old font.
      const themeRevision = useThemeRevision();

      // Auto-fit columns to the current rows and available width before paint.
      // Reruns on every page/filter/data change and on container resizes until
      // the user takes manual control; useLayoutEffect keeps the fit in the
      // same frame as the row update, so columns never visibly jump after
      // render.
      useLayoutEffect(() => {
        if (isManualWidths) return;
        // containerWidth 0 = mounted but hidden (display:none view switch);
        // the ResizeObserver re-fires this fit when the table becomes visible.
        // With no rows yet the header texts alone are fitted, so the table still fills its width.
        if (containerWidth <= 0) return;
        const measured = measureAllRetroColumns(measureRows, headerLabels, visibility);
        const next = fitMeasuredWidthsToContainer(measured, containerWidth, visibility);
        setColumnWidths((prev) => (widthsEqual(prev, next) ? prev : next));
      }, [isManualWidths, containerWidth, measureRows, headerLabels, visibility, themeRevision]);

      // Expose imperative helpers to parent via ref
      useImperativeHandle(
        ref,
        () => ({
          resetWidths: handleResetWidths,
          setPageFading
        }),
        [handleResetWidths, setPageFading]
      );

      // Server mode: fade the table while a follow-up page/filter fetch is in
      // flight (previous rows stay visible via keep-previous-data). A table with no
      // rows does not fade, because its loading rows would fade out with it.
      useEffect(() => {
        if (!serverMode) return;
        setPageFading(
          serverRetro.isFetching && !serverRetro.isLoading && serverRetro.items.length > 0
        );
      }, [
        serverMode,
        serverRetro.isFetching,
        serverRetro.isLoading,
        serverRetro.items.length,
        setPageFading
      ]);

      // Fetch event associations for visible downloads
      // refreshVersion triggers re-fetch when cache is invalidated (e.g., DownloadsRefresh or an event date edit)
      useEffect(() => {
        const allDownloadIds = groupedItems.flatMap((group) => group.downloadIds);
        if (allDownloadIds.length > 0) {
          fetchAssociations(allDownloadIds);
        }
      }, [groupedItems, fetchAssociations, refreshVersion]);

      // Pre-compute row data with events to avoid recalculating during render
      // This memoization prevents expensive event lookups on every render
      const rowsWithEvents = useMemo<RetroRowData[]>(() => {
        return groupedItems.map((data) => {
          // Aggregate events for this depot group
          const eventsMap = new Map<number, EventSummary>();
          data.downloadIds.forEach((id) => {
            const associations = getAssociations(id);
            associations.events.forEach((event) => {
              if (!eventsMap.has(event.id)) {
                eventsMap.set(event.id, event);
              }
            });
          });
          const events = Array.from(eventsMap.values());

          // Pre-calculate derived values
          const totalBytes = data.totalBytes || 0;
          const cacheHitBytes = data.cacheHitBytes || 0;
          const cacheMissBytes = data.cacheMissBytes || 0;
          const hitPercent = cacheHitPercent(cacheHitBytes, totalBytes);
          const timeLines = formatTimeRangeLines(data.startTimeUtc, data.endTimeUtc, clock);

          // Check if has game image
          const serviceLower = data.service.toLowerCase();
          const isSteam = serviceLower === 'steam';
          const isEpicService = serviceLower === 'epic' || serviceLower === 'epicgames';
          const hasSteamImage =
            !aestheticMode &&
            isSteam &&
            data.steamAppId &&
            availableImages.has('steam', String(data.steamAppId)) &&
            !imageErrors.has(String(data.steamAppId));
          const hasEpicImage =
            !aestheticMode &&
            isEpicService &&
            data.epicAppId &&
            availableImages.has('epicgames', data.epicAppId) &&
            !imageErrors.has(`epic-${data.epicAppId}`);
          const banner = bannerImageKey(data.service, downloadGameKey(data));
          const hasKeyedImage =
            !aestheticMode &&
            banner !== null &&
            availableImages.has(banner.service, banner.key) &&
            !imageErrors.has(`${banner.service}-${banner.key}`);
          const hasGameImage = Boolean(hasSteamImage || hasEpicImage || hasKeyedImage);

          const detection = resolveGameDetection(
            data.steamAppId,
            downloadGameKey(data),
            detectionLookup,
            detectionByKey,
            data.service,
            detectionByService
          );

          return {
            ...data,
            events,
            totalBytes,
            cacheHitBytes,
            cacheMissBytes,
            hitPercent,
            timeLines,
            hasGameImage,
            bannerService: hasKeyedImage ? banner.service : null,
            bannerKey: hasKeyedImage ? banner.key : null,
            onDiskSizeBytes: detection?.total_size_bytes ?? null
          };
        });
      }, [
        groupedItems,
        getAssociations,
        aestheticMode,
        clock,
        imageErrors,
        availableImages,
        detectionLookup,
        detectionByKey,
        detectionByService
      ]);

      // Grid template applied as a CSS variable on the table container; the
      // header and every row consume it through the .retro-grid-row class.
      const gridTemplate = useMemo(
        () => buildGridTemplate(columnWidths, visibility),
        [columnWidths, visibility]
      );

      const shouldVirtualize = rowsWithEvents.length > RETRO_VIRTUALIZATION_THRESHOLD;
      const virtualParentRef = useRef<HTMLDivElement | null>(null);
      const { virtualizer: rowVirtualizer, scrollMargin } = useListVirtualizer({
        count: shouldVirtualize ? rowsWithEvents.length : 0,
        scrollElementRef: virtualParentRef,
        estimateSize: () => (isDesktop ? 90 : 200),
        overscan: 5,
        measureElement: (el) => el?.getBoundingClientRect().height ?? (isDesktop ? 90 : 200)
      });

      const renderRow = (
        data: RetroRowData,
        rowIndex: number,
        virtualAttrs?: {
          dataIndex: number;
          measureRef: (el: Element | null) => void;
          translateY: number;
        }
      ) => (
        <RetroRow
          key={data.id}
          data={data}
          rowIndex={rowIndex}
          isDesktop={isDesktop}
          showTimestamps={showTimestamps}
          showBannerColumn={showBannerColumn}
          showDatasourceColumn={showDatasourceColumn}
          showDatasourceBadge={showDatasourceColumn}
          onImageError={handleImageError}
          dataIndex={virtualAttrs?.dataIndex}
          measureRef={virtualAttrs?.measureRef}
          translateY={virtualAttrs?.translateY}
        />
      );

      // Header cells align with their column content: text columns left,
      // numeric readouts right, badges/bars/gauge centered. Every column,
      // including the last, carries a resize divider on its right edge; the
      // last column's divider stays inside the cell so it cannot widen the
      // scrollable area.
      const headerCell = (
        column: keyof ColumnWidths,
        options: { align?: 'left' | 'center' | 'right'; isLast?: boolean } = {}
      ) => {
        const { align = 'center', isLast = false } = options;
        const justifyClass =
          align === 'left'
            ? ' justify-start'
            : align === 'right'
              ? ' justify-end'
              : ' justify-center';
        const textClass =
          align === 'left' ? ' text-left' : align === 'right' ? ' text-right' : ' text-center';
        return (
          <div
            className={`relative px-2 flex items-center h-full min-w-0${justifyClass}`}
            data-header
          >
            <span className={`min-w-0 flex-1 truncate${textClass}`}>{headerLabels[column]}</span>
            <div
              className={
                isLast ? 'retro-resize-handle retro-resize-handle-last' : 'retro-resize-handle'
              }
              role="separator"
              aria-orientation="vertical"
              aria-label={headerLabels[column]}
              aria-valuenow={Math.round(columnWidths[column])}
              aria-valuemin={RESIZE_MIN_WIDTH}
              tabIndex={0}
              onPointerDown={(e: React.PointerEvent<HTMLDivElement>) =>
                handleResizePointerDown(column, e)
              }
              onPointerMove={handleResizePointerMove}
              onPointerUp={handleResizePointerUp}
              onPointerCancel={handleResizePointerCancel}
              onLostPointerCapture={handleResizePointerUp}
              onDoubleClick={() => handleAutoFitColumn(column)}
              onKeyDown={(e: React.KeyboardEvent<HTMLDivElement>) => handleResizeKeyDown(column, e)}
            >
              <div className="retro-resize-handle-line" />
            </div>
          </div>
        );
      };

      return (
        <>
          {/* Pagination controls */}
          <DownloadsPageBar
            currentPage={currentPage}
            totalPages={totalPages}
            totalItems={totalItems}
            itemsPerPage={itemsPerPage}
            onPageChange={onPageChange}
            itemLabel={t('downloads.tab.retro.depotGroupsLabel')}
            expected={pageBarExpected && awaitingFirstPage}
          />

          {/* Surface fetch failures instead of silently showing stale rows */}
          {serverMode && serverRetro.error && (
            <ErrorBlock
              title={t('downloads.tab.errors.loadFailed')}
              message={getErrorMessage(serverRetro.error)}
              retryLabel={t('common.retry')}
              onRetry={serverRetro.reload}
              retrying={serverRetro.isRequesting}
            />
          )}

          <div ref={fadeContainerRef} className="page-content-transition relative z-0">
            <div
              ref={containerRef}
              className="rounded-lg border border-[var(--theme-border-primary)] overflow-x-auto overflow-y-hidden retro-table-container bg-[var(--theme-card-bg)]"
              style={{ '--retro-grid-cols': gridTemplate } as React.CSSProperties}
            >
              {/* min-w-fit: when the grid template is wider than the viewport
                  this wrapper grows to the content width, so row backgrounds
                  (zebra, hover, accent stripes) span the full scrolled width
                  instead of stopping at the visible edge. Desktop only: the
                  mobile stacked layout has no grid template to span, and
                  min-w-fit there just drags the container as wide as the
                  widest unshrunk child. */}
              <div className={isDesktop ? 'min-w-fit' : undefined}>
                {/* Desktop Table Header - only rendered on desktop via JS conditional */}
                {isDesktop && (
                  <div className="retro-grid-row retro-header-row select-none min-w-fit">
                    {showTimestamps && headerCell('timestamp', { align: 'left' })}
                    {showBannerColumn && headerCell('banner')}
                    {headerCell('app', { align: 'left' })}
                    {showDatasourceColumn && headerCell('datasource')}
                    {headerCell('events')}
                    {headerCell('depot', { align: 'right' })}
                    {headerCell('client', { align: 'right' })}
                    {headerCell('speed', { align: 'right' })}
                    {headerCell('cacheHit')}
                    {headerCell('overall', { isLast: true })}
                  </div>
                )}

                {/* Table Body */}
                {rowsWithEvents.length > 0 ? (
                  shouldVirtualize ? (
                    <div
                      ref={virtualParentRef}
                      className={
                        isDesktop ? 'virtual-list-parent virtual-list-parent-retro' : undefined
                      }
                    >
                      <div
                        className="virtual-list-inner"
                        style={{ height: `${rowVirtualizer.getTotalSize()}px` }}
                      >
                        {rowVirtualizer.getVirtualItems().map((virtualRow) =>
                          renderRow(rowsWithEvents[virtualRow.index], virtualRow.index, {
                            dataIndex: virtualRow.index,
                            measureRef: rowVirtualizer.measureElement,
                            translateY: virtualRow.start - scrollMargin
                          })
                        )}
                      </div>
                    </div>
                  ) : (
                    <div>{rowsWithEvents.map((data, index) => renderRow(data, index))}</div>
                  )
                ) : (
                  <div className="virtual-list-parent virtual-list-parent-retro virtual-list-held">
                    {/* With the fetch off no answer stands behind the missing rows: the addresses of
                        the picked group are still loading. */}
                    {!serverMode || awaitingFilters || pastLastPage ? (
                      <RetroSkeletonRows isDesktop={isDesktop} visibility={visibility} />
                    ) : (
                      !serverRetro.error && (
                        <div className="h-full flex items-center justify-center">
                          <EmptyState title={emptyTitle} />
                        </div>
                      )
                    )}
                  </div>
                )}
              </div>
            </div>
          </div>
        </>
      );
    }
  )
);

RetroView.displayName = 'RetroView';

export default RetroView;
