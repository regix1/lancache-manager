// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useRef, useCallback, useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import {
  HardDrive,
  Database,
  Server,
  RefreshCw,
  Search,
  Zap,
  ChevronsDownUp,
  ChevronsUpDown,
  Trash2,
  FileQuestion
} from 'lucide-react';
import ApiService from '@services/api.service';
import MockDataService from '@/test/mockData.service';
import { Button } from '@components/ui/Button';
import { Alert } from '@components/ui/Alert';
import { ProgressBar } from '@components/ui/ProgressBar';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import {
  SectionErrorChip,
  SectionHeaderActions,
  SectionHeaderChip
} from '@components/ui/SectionHeaderActions';
import { ActionMenuItem, ActionMenuDangerItem, ActionMenuDivider } from '@components/ui/ActionMenu';
import { AccordionSection } from '@components/ui/AccordionSection';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { EnhancedDropdown, type DropdownOption } from '@components/ui/EnhancedDropdown';
import { useNotifications } from '@contexts/notifications';
import { FAILED_TO_REMOVE_GAME_I18N_KEY } from '@contexts/notifications/constants';
import { labelService } from '@contexts/notifications/detailMessageFormatters';
import type { StageContext } from '@contexts/notifications/types';
import { useErrorHandler } from '@/hooks/useErrorHandler';
import {
  getChangeErrorMessage,
  getErrorMessage,
  isAbortError,
  isUnansweredError
} from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';
import { ApiError } from '@services/apiError';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  isSkippedRun,
  type DatabaseResetCompleteEvent,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId,
  type GameDetectionCompleteEvent,
  type LogProcessingCompleteEvent
} from '@contexts/SignalRContext/types';
import type { OperationStatus } from '@/types/operations';
import { useBulkRemoval, type BulkQueueEntry } from '@contexts/BulkRemovalContext';
import { useOperationBusy } from '@/hooks/useOperationBusy';
import { useCacheRemovalActive } from '@hooks/useCacheRemovalActive';
import { useDiskObjectCapability } from '@hooks/useDiskObjectCapability';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useRepairEnd } from '@hooks/useRepairEnd';
import { DiskObjectActionGate } from '@components/features/management/DiskObjectActionGate';
import { useSelectionSet, type SelectionSet } from '@/hooks/useSelectionSet';
import { useTimeoutCallback } from '@/hooks/useTimeoutCallback';
import { useAuth } from '@contexts/useAuth';
import { useConfig } from '@contexts/useConfig';
import { useSetupStatus } from '@contexts/useSetupStatus';
import { useCacheScanBlocked } from '@hooks/useCacheScanBlocked';
import { useDirectoryPermissionsContext } from '@contexts/useDirectoryPermissionsContext';
import { useInvalidateImages } from '@components/common/ImageCacheContext';
import { useActiveExpiry } from '@hooks/useActiveExpiry';
import { useHeldValue } from '@hooks/useHeldValue';
import { useFormattedDateTime } from '@hooks/useFormattedDateTime';
import { formatBytes, formatPercent } from '@utils/formatters';
import { MANAGEMENT_STORAGE_KEYS } from '../sections/managementStorageKeys';
import { LoadingState, EmptyState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import '../managementSectionContent.css';
import GamesList from './GamesList';
import ServicesList from './ServicesList';
import UnmappedServicesList from './UnmappedServicesList';
import CacheRemovalModal from '@components/modals/cache/CacheRemovalModal';
import UnmappedRemovalModal from '@components/modals/cache/UnmappedRemovalModal';
import UnmappedCountServicesList from '@components/modals/cache/UnmappedCountServicesList';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { NginxReopenActionGate } from '@components/features/management/NginxReopenActionGate';
import { getActiveGames, getActiveServices } from './cacheEntityFilters';
import { getGameUniqueId } from './gameUtils';
import { classifyGameFromCacheInfo } from './gameRemovalEntity';
import {
  buildLoadedResultsSummary,
  CACHED_DETECTION_RELOAD_DELAY_MS,
  LOADED_RESULTS_SESSION_KEY,
  loadCachedDetectionSnapshot
} from './cacheDetectionData';
import {
  runTrackedGameRemoval,
  runTrackedServiceRemoval,
  useCompletedRemovalPruning,
  useScheduledRemovalRefresh
} from './cacheRemovalHelpers';
import type { GameCacheInfo, ServiceCacheInfo, UnmappedService } from '../../../../types';
import { isCardDiskActionBlocked } from '@utils/cardDirectoryNotice';
import { APP_EVENTS } from '@utils/constants';
import { getNginxReopenGate, getNginxReopenGateForEntities } from '@utils/nginxReopenAvailability';
import { clearRemoveJump, readRemoveJump, type RemoveJumpKind } from '@utils/removeJump';
import { sessionStore } from '@utils/storage';
import { translateRecoveryStage } from '@utils/stageKeyMessage';
import { useSectionExpanded } from '@hooks/useSectionExpanded';

interface GameCacheDetectorProps {
  mockMode?: boolean;
  isAdmin?: boolean;
  onDataRefresh?: () => void;
  refreshKey?: number;
}

/** How often the removal confirmation asks the running cache-file count where it has got to. */
const COUNT_POLL_INTERVAL_MS = 1000;

/** How long a failed count cancel waits before its one retry. */
const COUNT_CANCEL_RETRY_MS = 2000;

/** The reset tables whose rows these lists hold; a failed reset of any of them reads them again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = [
  'CachedGameDetections',
  'CachedServiceDetections'
];

/** Canonical typed scope for a game or service row, matching ConflictScope on the server. */
const targetScopeOf = (
  game: GameCacheInfo | null,
  service: ServiceCacheInfo | null
): { kind: RemoveJumpKind; key: string } | null => {
  if (game) {
    const classification = classifyGameFromCacheInfo(game);
    if (classification.kind === 'epicGame') {
      return classification.epicAppId ? { kind: 'epic', key: classification.epicAppId } : null;
    }
    if (classification.kind === 'namedGame') {
      return {
        kind: 'named',
        key: `${classification.service.toLowerCase()}:${classification.gameKey ?? ''}`
      };
    }
    return { kind: 'steam', key: String(classification.steamAppId) };
  }
  if (service) {
    return { kind: 'service', key: service.service_name.toLowerCase() };
  }
  return null;
};

const GameCacheDetector: React.FC<GameCacheDetectorProps> = ({
  mockMode = false,
  isAdmin = false,
  onDataRefresh,
  refreshKey = 0
}) => {
  const { t } = useTranslation();
  const { sessionId } = useAuth();
  const { addNotification, runs } = useNotifications();
  const { notifyError } = useErrorHandler();
  const { on, off, isConnected } = useSignalR();
  const { config } = useConfig();
  const {
    cacheReadOnly,
    logsReadOnly,
    cacheDiskFull,
    logsDiskFull,
    cacheExist,
    logsExist,
    checkingPermissions
  } = useDirectoryPermissionsContext();
  const invalidateImageCache = useInvalidateImages();
  const {
    setupStatus,
    isSetupStatusKnown,
    isLoading: setupStatusLoading,
    refreshSetupStatus
  } = useSetupStatus();
  // A failed status call falls back to a placeholder whose hasProcessedLogs is false, so the
  // context's own flag is the only way to tell "no logs yet" from "nobody has managed to ask".
  // Only a server that said so puts the scans out of reach or tells a person to process logs
  // first; a call that settled without an answer leaves both alone.
  const noProcessedLogs = isSetupStatusKnown && setupStatus?.hasProcessedLogs === false;
  // A scan walks the cache while a download is still writing into it, so its file counts and
  // sizes are stale before the report is written. Both scans wait for the transfer to finish.
  const scanGate = useCacheScanBlocked();
  // An eviction scan runs its own hidden full detection, and a scan started here would only wait
  // behind it, so the buttons stay off until the eviction scan ends. The run list holds the scan
  // itself, Hidden ones included.
  const evictionScanActive = useOperationBusy({
    types: ['eviction_scan'],
    status: ['running', 'queued', 'canceling']
  });

  // Game detection state from the server's run list. The eviction scan's own detection phase is
  // folded under that scan, so it never lands here.
  const isDetectionFromNotification = useOperationBusy({
    types: ['game_detection'],
    status: ['running', 'canceling']
  });
  const isDetectionCanceling = useOperationBusy({ types: ['game_detection'], status: 'canceling' });
  // A WAITING detection scan also disables the scan buttons (re-click would only
  // join it), without flipping the blocking body loader that the
  // running flag drives.
  const isDetectionWaiting = useOperationBusy({ types: ['game_detection'], status: 'queued' });

  // Any running/waiting removal in the game-cache domain (single, evicted, or bulk)
  // disables Remove All - single removes and Remove All gate together. Removals
  // from unrelated cards (corruption/logs/cache) still enqueue.
  const isCacheRemovalActive = useCacheRemovalActive();
  // Bulk removal needs one resolved cache-key scheme for every enabled datasource so a
  // cross-datasource request cannot partially succeed.
  const { available: diskObjectsAvailable, denialMessage: diskObjectDenialMessage } =
    useDiskObjectCapability();

  // Track local starting state for immediate UI feedback before SignalR events arrive
  const [isStartingDetection, setIsStartingDetection] = useState(false);
  // Track explicit "Load" button presses (handleLoadData). Init false so the initial
  // mount fetch (loadCachedGames) does NOT trigger the "Scanning database and cache files…"
  // banner - EvictedItemsList renders straight from props with no banner, and we mirror
  // that here for a simultaneous-paint UX. The Load button still flips this true on click.
  const [isLoadingData, setIsLoadingData] = useState(false);
  // Ref to prevent duplicate API calls (handles rapid button clicks before state updates)
  const detectionInFlightRef = useRef(false);
  // Combined loading state: notification says running, starting phase, or explicit Load click.
  const loading = isDetectionFromNotification || isStartingDetection || isLoadingData;
  const [games, setGames] = useState<GameCacheInfo[]>([]);
  const [services, setServices] = useState<ServiceCacheInfo[]>([]);
  // null until a full detection scan reports a bucket. An incremental scan never sends one, so
  // there is nothing to show rather than a total to carry forward from an older full scan.
  const [unmappedServices, setUnmappedServices] = useState<UnmappedService[] | null>(null);
  const [gameToRemove, setGameToRemove] = useState<GameCacheInfo | null>(null);
  const [serviceToRemove, setServiceToRemove] = useState<ServiceCacheInfo | null>(null);

  // The removal confirmation states what the removal will actually delete, counted against the
  // disk while the dialog is open. Null means there is no number to confirm against yet.
  const [cacheFileCount, setCacheFileCount] = useState<number | null>(null);
  const [countPercent, setCountPercent] = useState<number | null>(null);
  const [countStage, setCountStage] = useState<{
    key: string;
    context: Record<string, string | number | boolean | null>;
  } | null>(null);
  const [countFailed, setCountFailed] = useState(false);
  // Moves on every failed count, so a Retry that fails the same way draws a new failure box.
  const [countFailures, setCountFailures] = useState(0);
  // True while a count's start request is out, so a failed count's Retry shows the run.
  const [countStarting, setCountStarting] = useState(false);
  const [cacheFileBytes, setCacheFileBytes] = useState<number | null>(null);
  const [countRemovalPath, setCountRemovalPath] = useState<'logged' | 'noLog' | null>(null);
  // Last server-reported expiry per typed target key, kept across closes so a reopen past it warns.
  const [countExpiryByTarget, setCountExpiryByTarget] = useState<Record<string, string>>({});
  const [removeJumpVersion, setRemoveJumpVersion] = useState(0);
  // Queued or running, non-joined count id eligible for "Count in background".
  const [backgroundableCountId, setBackgroundableCountId] = useState<string | null>(null);
  const [countBackgroundBusy, setCountBackgroundBusy] = useState<string | null>(null);
  const countBackgroundBusyRef = useRef<string | null>(null);
  // Holds the id handed off to the background so the count effect cleanup does not cancel it.
  const backgroundedCountRef = useRef<string | null>(null);
  // Lets the background handler poll on 409 or cancel a count whose dialog closed before failure.
  const pollCountRef = useRef<{
    poll: (operationId: string) => Promise<void>;
    cancel: (operationId: string) => void;
  } | null>(null);
  // The unmapped dialog shares the count flow above. Its per-service breakdown comes with the same
  // answer as the file count, and a Retry bumps the attempt to start the count again.
  const [unmappedRemovalOpen, setUnmappedRemovalOpen] = useState(false);
  const [countedUnmappedServices, setCountedUnmappedServices] = useState<UnmappedService[]>([]);
  const [countAttempt, setCountAttempt] = useState(0);
  const [unmappedRemovalError, setUnmappedRemovalError] = useState<FailureAttempt | null>(null);
  const [unmappedRemoving, setUnmappedRemoving] = useState(false);
  // The game and service removal dialogs: the request in flight, and why the server refused it.
  const [removalConfirming, setRemovalConfirming] = useState(false);
  const [removalError, setRemovalError] = useState<FailureAttempt | null>(null);
  // undefined until a read first answers or fails; null when no scan time is known.
  const [lastDetectionTime, setLastDetectionTime] = useState<string | null | undefined>(undefined);
  const [scanType, setScanType] = useState<'full' | 'incremental' | 'load' | null>(null);
  const datasources = config.dataSources;
  const [selectedDatasource, setSelectedDatasource] = useState<string | null>(null);

  // Accordion state for Services, Games, and Evicted Games sections
  const [sectionExpanded, setSectionExpanded] = useSectionExpanded(
    MANAGEMENT_STORAGE_KEYS.GAME_CACHE_EXPANDED,
    false
  );
  useAccordionGroupItem('storage-game-detection', sectionExpanded, () =>
    setSectionExpanded((prev) => !prev)
  );
  const [servicesExpanded, setServicesExpanded] = useState(true);
  useAccordionGroupItem('storage-game-detection-services', servicesExpanded, () =>
    setServicesExpanded(!servicesExpanded)
  );
  const [gamesExpanded, setGamesExpanded] = useState(true);
  useAccordionGroupItem('storage-game-detection-games', gamesExpanded, () =>
    setGamesExpanded(!gamesExpanded)
  );
  const [unmappedExpanded, setUnmappedExpanded] = useState(true);
  useAccordionGroupItem('storage-game-detection-unmapped', unmappedExpanded, () =>
    setUnmappedExpanded(!unmappedExpanded)
  );

  // "Remove All" state - sequential full-removal of every cached game and
  // service. Mirrors the per-item Remove button flow so each entity gets its
  // own log rewrite + cache-file delete + DB cleanup; a single failure does
  // not abort the remaining queue.
  const [showRemoveAllConfirm, setShowRemoveAllConfirm] = useState(false);
  const [confirmRemoveSelected, setConfirmRemoveSelected] = useState(false);
  // Snapshotted when a bulk confirmation opens so refreshes never restart an active count.
  const [bulkCheckedServices, setBulkCheckedServices] = useState<string[] | null>(null);
  const [bulkNoLogServices, setBulkNoLogServices] = useState<string[] | null>(null);
  const [bulkPathCheckError, setBulkPathCheckError] = useState<FailureAttempt | null>(null);
  const [bulkPathChecking, setBulkPathChecking] = useState(false);
  const [bulkPathCheckAttempt, setBulkPathCheckAttempt] = useState(0);
  const [bulkCountExpiresAt, setBulkCountExpiresAt] = useState<string | null>(null);
  const [removeAllRunning, setRemoveAllRunning] = useState(false);
  const [isLoadingInitialCache, setIsLoadingInitialCache] = useState(() => !mockMode);
  // A Retry or a refresh leaves what the section shows in place. A read that a newer one replaced does
  // not end this, because its answer is dropped.
  const firstReadOut = lastDetectionTime === undefined;
  const [loadError, setLoadError] = useState<string | null>(null);
  const [initialLoadRetry, setInitialLoadRetry] = useState(0);
  // The first load, Retry, "Load previous results", the reconnect reload and the scheduled
  // reloads can overlap; only the newest read writes the results and the section error.
  const cachedDetectionRequestRef = useRef(0);
  // A scan asked for new game pictures and no read has asked for them yet. Another event can replace
  // the scan's timer, so the wish outlives it.
  const imagesOwedRef = useRef(false);
  // The newest read started with invalidateImages, so an older one failing cannot re-mark pictures owed.
  const imagesRequestRef = useRef(0);

  // Format last detection time with timezone awareness
  const formattedLastDetectionTime = useFormattedDateTime(lastDetectionTime);

  // Filter games and services by selected datasource.
  // The main list shows every entity that still has cache files on disk. Fully-
  // evicted entities (is_evicted=true OR zero cache files) are hidden here -
  // the Evicted Items card owns those. Partially-evicted entities (some
  // downloads evicted but cache files still present) MUST appear in BOTH
  // lists: the main card shows what's still on disk; Evicted Items shows the
  // evicted downloads so the user can clean them up without losing the cached
  // portion.
  // Note: Items with empty/missing datasources (legacy data) are shown regardless of filter.
  const activeGames = getActiveGames(games);
  const filteredGames = selectedDatasource
    ? activeGames.filter((g) => !g.datasources.length || g.datasources.includes(selectedDatasource))
    : activeGames;
  const activeServices = getActiveServices(services);
  const filteredServices = selectedDatasource
    ? activeServices.filter(
        (s) => !s.datasources.length || s.datasources.includes(selectedDatasource)
      )
    : activeServices;
  const removalScopeNote = selectedDatasource
    ? t('management.gameDetection.removalScope.filtered', { datasource: selectedDatasource })
    : datasources.length > 1
      ? t('management.gameDetection.removalScope.allSources')
      : null;

  // Auto-collapse sections only on the empty→populated transition (fresh scan or
  // initial load). This avoids overriding the user's manual toggle when subsequent
  // updates (game removals, SignalR reloads, partial refreshes) change the counts.
  const prevServicesLenRef = useRef(0);
  const prevGamesLenRef = useRef(0);
  useEffect(() => {
    if (prevServicesLenRef.current === 0 && filteredServices.length > 0) {
      setServicesExpanded(filteredServices.length <= 10);
    }
    if (prevGamesLenRef.current === 0 && filteredGames.length > 0) {
      setGamesExpanded(filteredGames.length <= 10);
    }
    prevServicesLenRef.current = filteredServices.length;
    prevGamesLenRef.current = filteredGames.length;
  }, [filteredServices.length, filteredGames.length]);

  const applyCachedDetectionSnapshot = useCallback(
    (snapshot: {
      games: GameCacheInfo[];
      services: ServiceCacheInfo[];
      unmappedServices: UnmappedService[] | null;
      lastDetectionTime: string | null;
    }) => {
      setGames(snapshot.games);
      setServices(snapshot.services);
      setUnmappedServices(snapshot.unmappedServices);
      setLastDetectionTime(snapshot.lastDetectionTime);
    },
    []
  );

  const clearCachedDetectionSnapshot = useCallback(() => {
    setGames([]);
    setServices([]);
    setUnmappedServices(null);
    setLastDetectionTime(null);
  }, []);

  const syncCachedDetection = useCallback(
    async (
      errorContext: string,
      options?: {
        invalidateImages?: boolean;
        onError?: (error: unknown) => void;
        changedAt?: number;
      }
    ) => {
      const request = ++cachedDetectionRequestRef.current;
      // Taken as the read starts, so a scan that ends while it is out asks the next read.
      if (options?.invalidateImages) {
        imagesOwedRef.current = false;
        imagesRequestRef.current = request;
      }
      try {
        const snapshot = await loadCachedDetectionSnapshot(options?.changedAt);

        // A superseded read still answers its caller, but the newer read owns the list.
        if (request === cachedDetectionRequestRef.current) {
          if (snapshot.hasCachedResults) {
            applyCachedDetectionSnapshot(snapshot);
          } else {
            clearCachedDetectionSnapshot();
          }
          setLoadError(null);
        }

        if (options?.invalidateImages) {
          invalidateImageCache?.();
        }

        return snapshot;
      } catch (err) {
        if (options?.invalidateImages && imagesRequestRef.current === request) {
          imagesOwedRef.current = true;
        }
        if (request === cachedDetectionRequestRef.current) {
          setLastDetectionTime((shown) => shown ?? null);
          options?.onError?.(err);
        }
        // The caller's onError shows the failure; this line keeps the console record.
        notifyError(t('management.gameDetection.errors.syncFailed'), err, {
          silent: true,
          logLabel: `[GameCacheDetector] ${errorContext}`
        });
        return null;
      }
    },
    [
      applyCachedDetectionSnapshot,
      clearCachedDetectionSnapshot,
      invalidateImageCache,
      notifyError,
      t
    ]
  );
  const scheduleCachedDetectionReload = useTimeoutCallback(CACHED_DETECTION_RELOAD_DELAY_MS);
  const scheduleRemovalRefresh = useScheduledRemovalRefresh();

  const scheduleCachedDetectionSync = useCallback(
    (errorContext: string, invalidateImages = false) => {
      // Taken now and not in the timer: Evicted Items hears the same event and reads from a timer
      // of its own, and the two reads share one request.
      const changedAt = performance.now();
      if (invalidateImages) imagesOwedRef.current = true;
      scheduleCachedDetectionReload(() => {
        void syncCachedDetection(errorContext, {
          changedAt,
          invalidateImages: imagesOwedRef.current,
          onError: (error) => setLoadError(getErrorMessage(error))
        });
      });
    },
    [scheduleCachedDetectionReload, syncCachedDetection]
  );

  // Load cached games and services from backend on mount and when refreshKey changes
  useEffect(() => {
    const loadCachedGames = async () => {
      if (mockMode) {
        setLoadError(null);
        // The same detection the Dashboard's Games on Disk card shows in mock mode, widened to
        // the fuller shape this tab renders: the summary the dashboard reads carries no depot
        // ids, sample URLs or datasources.
        const detection = MockDataService.generateMockGameDetection();
        setGames(
          (detection.games ?? []).map((game) => ({
            ...game,
            is_unresolved_depot: false,
            depot_ids: [],
            sample_urls: [],
            datasources: ['Default']
          }))
        );
        setServices(
          (detection.services ?? []).map((service) => ({
            ...service,
            sample_urls: [],
            datasources: ['Default']
          }))
        );
        setLastDetectionTime(detection.lastDetectionTime ?? null);
        setIsLoadingInitialCache(false);
        return;
      }

      // The error box stays drawn until the read answers; `syncCachedDetection` clears it then.
      setIsLoadingInitialCache(true);
      try {
        const snapshot = await syncCachedDetection('Failed to load cached games and services', {
          // Also for the first read: one still out from a page that was left may hold what was true
          // before a change this page never heard of.
          changedAt: performance.now(),
          // A Retry after a scan's read failed brings the pictures that read owed.
          invalidateImages: imagesOwedRef.current,
          onError: (error) => setLoadError(getErrorMessage(error))
        });
        if (!snapshot?.hasCachedResults) {
          return;
        }

        const alreadyShownThisSession =
          sessionStore.getItem(LOADED_RESULTS_SESSION_KEY) === (sessionId ?? '');
        const isActivelyScanning = loading || scanType === 'full' || scanType === 'incremental';
        const resultsSummary = buildLoadedResultsSummary(snapshot);

        if (!isActivelyScanning && !alreadyShownThisSession && resultsSummary) {
          addNotification({
            type: 'generic',
            status: 'completed',
            message: t('management.gameDetection.loadedPreviousResults', {
              results: resultsSummary
            }),
            details: { notificationType: 'info' }
          });
          sessionStore.setItem(LOADED_RESULTS_SESSION_KEY, sessionId ?? '');
        }
      } finally {
        setIsLoadingInitialCache(false);
      }
    };

    void loadCachedGames();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mockMode, refreshKey, initialLoadRetry]); // Re-run when mockMode or refreshKey changes

  // A dropped socket can swallow the completion event of a scan or removal that
  // finished while it was down; resync the cached detection snapshot on reconnect.
  // Skip in mock mode: the global socket stays connected there, so a resync would pull
  // real cache data into the mock view.
  useReconnectRefetch(isConnected, () => {
    if (!mockMode) {
      void syncCachedDetection('Failed to refresh cached results after reconnect', {
        changedAt: performance.now(),
        invalidateImages: true,
        onError: (error) => setLoadError(getErrorMessage(error))
      });
    }
  });

  // A read out when a removal ends holds the removed entry; the prune drops it.
  const dropOlderDetectionReads = useCallback(() => {
    cachedDetectionRequestRef.current += 1;
    setLoadError(null);
  }, []);
  useCompletedRemovalPruning({
    setGames,
    setServices,
    dropOlderReads: dropOlderDetectionReads
  });

  useEffect(() => {
    const readAfterReset = () => {
      if (mockMode) return;
      void syncCachedDetection('Failed to refresh cached results after a database reset', {
        changedAt: performance.now(),
        onError: (error) => setLoadError(getErrorMessage(error))
      });
    };

    // A finished reset does not say which tables it cleared, so the list is read again rather than
    // kept or emptied. The answer of a read sent before the reset is dropped.
    const handleDatabaseResetComplete = (event: DatabaseResetCompleteEvent) => {
      if (!event.success) return;
      readAfterReset();
      refreshSetupStatus();
    };

    // A reset can fail after its delete was committed. It names its tables, so the list is read again
    // only when it shows one of them.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (failedResetIncludes(event, SHOWN_TABLES)) readAfterReset();
    };

    const handleLogProcessingComplete = (event: LogProcessingCompleteEvent) => {
      if (!event.success) return;
      refreshSetupStatus();
    };

    on('DatabaseResetComplete', handleDatabaseResetComplete);
    on('DatabaseResetProgress', handleDatabaseResetProgress);
    on('LogProcessingComplete', handleLogProcessingComplete);
    return () => {
      off('DatabaseResetComplete', handleDatabaseResetComplete);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
      off('LogProcessingComplete', handleLogProcessingComplete);
    };
  }, [on, off, refreshSetupStatus, mockMode, syncCachedDetection]);

  // Reloads results whoever started the scan: this page, a schedule or another browser tab.
  useEffect(() => {
    const handleDetectionComplete = (event: GameDetectionCompleteEvent) => {
      if (isSkippedRun(event)) return;
      scheduleCachedDetectionSync('Failed to load detection results', true);
    };

    on('GameDetectionComplete', handleDetectionComplete);
    return () => {
      off('GameDetectionComplete', handleDetectionComplete);
    };
  }, [on, off, scheduleCachedDetectionSync]);

  // Listen for the removal completions to immediately drop the removed entries from the lists
  useEffect(() => {
    const handleGameRemovalComplete = () => {
      scheduleCachedDetectionSync('Failed to reload after game removal');
    };

    on('GameRemovalComplete', handleGameRemovalComplete);
    on('ServiceRemovalComplete', handleGameRemovalComplete);
    on('EvictionRemovalComplete', handleGameRemovalComplete);
    on('UnmappedFileRemovalComplete', handleGameRemovalComplete);
    return () => {
      off('GameRemovalComplete', handleGameRemovalComplete);
      off('ServiceRemovalComplete', handleGameRemovalComplete);
      off('EvictionRemovalComplete', handleGameRemovalComplete);
      off('UnmappedFileRemovalComplete', handleGameRemovalComplete);
    };
  }, [on, off, scheduleCachedDetectionSync]);

  // Reload after an eviction scan or successful cache clear so newly evicted games surface
  // immediately without requiring a full Game Cache Detection scan or service restart.
  useEffect(() => {
    // Also bound to CacheClearingComplete. A cache clear never ends Skipped, so every clear
    // ending reloads.
    const handleEvictionStateChanged = (event: { status?: OperationStatus }) => {
      if (isSkippedRun(event)) return;
      scheduleCachedDetectionSync('Failed to reload after cache eviction state changed');
    };

    on('CacheClearingComplete', handleEvictionStateChanged);
    on('EvictionScanComplete', handleEvictionStateChanged);
    return () => {
      off('CacheClearingComplete', handleEvictionStateChanged);
      off('EvictionScanComplete', handleEvictionStateChanged);
    };
  }, [on, off, scheduleCachedDetectionSync]);

  // The cache repair those jobs owe can change the cached results after their Complete events. The
  // repair of a canceled removal marks the files it already deleted as evicted, and a corruption
  // removal's repair reconciles the cache, which marks the games whose files are gone as evicted.
  useRepairEnd(
    [
      'game_detection',
      'game_removal',
      'service_removal',
      'eviction_removal',
      'corruption_removal',
      'cache_clearing',
      'cache_repair',
      'eviction_scan'
    ],
    () => scheduleCachedDetectionSync('Failed to reload after cache repair')
  );

  const startDetection = useCallback(
    async (forceRefresh: boolean, scanTypeLabel: 'full' | 'incremental') => {
      if (mockMode) {
        const errorMsg = t('management.gameDetection.detectionDisabledMockMode');
        addNotification({
          type: 'generic',
          status: 'failed',
          message: errorMsg,
          details: { notificationType: 'error' }
        });
        return;
      }

      // Prevent duplicate API calls - check ref first (handles rapid clicks before state updates)
      if (detectionInFlightRef.current || loading) {
        console.warn('[GameCacheDetector] Detection already in progress, ignoring duplicate call');
        return;
      }

      // Set ref immediately to block any concurrent calls
      detectionInFlightRef.current = true;
      setIsStartingDetection(true);
      setScanType(scanTypeLabel);

      try {
        // The server's run row opens the scan's card and keeps the buttons busy until it ends;
        // the GameDetectionComplete listener reloads the results.
        await ApiService.startGameCacheDetection(forceRefresh);
      } catch (err: unknown) {
        // With no answer the scan may still have started, so the notice does not say it failed.
        if (isUnansweredError(err))
          notifyError(
            t('common.notifications.runNameWithTarget', {
              title: t(
                scanTypeLabel === 'full'
                  ? 'management.gameDetection.fullScanButton'
                  : 'management.gameDetection.quick'
              ),
              target: t('management.gameDetection.titleShort')
            }),
            t('common.errors.changeNoAnswer')
          );
        else if (!isAbortError(err))
          notifyError(t('management.gameDetection.errors.startFailed'), err);
      } finally {
        detectionInFlightRef.current = false;
        setIsStartingDetection(false);
        setScanType(null);
      }
    },
    [mockMode, loading, t, addNotification, notifyError]
  );

  const handleFullScan = useCallback(() => startDetection(true, 'full'), [startDetection]);
  const handleIncrementalScan = useCallback(
    () => startDetection(false, 'incremental'),
    [startDetection]
  );

  const handleLoadData = async () => {
    if (mockMode) return;

    setScanType('load');
    setIsLoadingData(true);

    let loadFailure: unknown;
    try {
      const snapshot = await syncCachedDetection('Failed to load previous results', {
        onError: (error) => {
          loadFailure = error;
        }
      });
      if (!snapshot) {
        notifyError(t('management.gameDetection.failedToLoadPreviousResults'), loadFailure);
        return;
      }

      const resultsSummary = buildLoadedResultsSummary(snapshot);

      addNotification({
        type: 'generic',
        status: 'completed',
        message: resultsSummary
          ? t('management.gameDetection.loadedFromPreviousScan', {
              results: resultsSummary
            })
          : t('management.gameDetection.noPreviousResults'),
        details: { notificationType: resultsSummary ? 'success' : 'info' }
      });
    } catch (err) {
      notifyError(t('management.gameDetection.failedToLoadPreviousResults'), err);
    } finally {
      setIsLoadingData(false);
      setScanType(null);
    }
  };

  const handleRemoveClick = useCallback(
    (game: GameCacheInfo) => {
      if (!isAdmin) {
        addNotification({
          type: 'generic',
          status: 'failed',
          message: t('common.fullAuthRequired'),
          details: { notificationType: 'error' }
        });
        return;
      }
      setRemovalError(null);
      setGameToRemove(game);
    },
    [isAdmin, addNotification, t]
  );

  // The dialog closes only once the server accepts the removal; a refusal stays inside it with its
  // reason, and the removal's card shows the progress from there.
  const confirmRemoval = async () => {
    if (!gameToRemove || removalConfirming || cacheFileCount === null) return;

    const game = gameToRemove;
    let refused = false;
    setRemovalConfirming(true);
    try {
      await runTrackedGameRemoval({
        game,
        notifyError: (_message: string, err?: unknown) => {
          refused = true;
          setRemovalError(failedAttempt(getChangeErrorMessage(err)));
        },
        t,
        scheduleRemovalRefresh,
        onDataRefresh
      });
    } finally {
      setRemovalConfirming(false);
    }
    if (!refused) {
      setGameToRemove((current) => (current === game ? null : current));
    }
  };

  const handleServiceRemoveClick = useCallback(
    (service: ServiceCacheInfo) => {
      if (!isAdmin) {
        addNotification({
          type: 'generic',
          status: 'failed',
          message: t('common.fullAuthRequired'),
          details: { notificationType: 'error' }
        });
        return;
      }
      setRemovalError(null);
      setServiceToRemove(service);
    },
    [isAdmin, addNotification, t]
  );

  const bulkDialogOpen = showRemoveAllConfirm || confirmRemoveSelected;
  const bulkNeedsUnmappedCount =
    bulkDialogOpen && bulkNoLogServices !== null && bulkNoLogServices.length > 0;

  useEffect(() => {
    if (!bulkDialogOpen || !bulkCheckedServices || bulkCheckedServices.length === 0) {
      setBulkPathChecking(false);
      return;
    }

    const controller = new AbortController();
    setBulkPathChecking(true);
    setBulkNoLogServices(null);

    ApiService.getNoLogServices(bulkCheckedServices, controller.signal).then(
      (services) => {
        if (controller.signal.aborted) return;
        setBulkPathChecking(false);
        setBulkPathCheckError(null);
        setBulkNoLogServices(services);
      },
      (err: unknown) => {
        if (controller.signal.aborted || isAbortError(err)) return;
        setBulkPathChecking(false);
        setBulkPathCheckError(failedAttempt(getErrorMessage(err)));
      }
    );

    return () => controller.abort();
  }, [bulkDialogOpen, bulkCheckedServices, bulkPathCheckAttempt]);

  // Counting walks every URL the service ever logged and stat-probes each slice, so it runs as a
  // tracked operation with progress rather than a request that blocks. Closing the dialog cancels
  // it, and the confirm button stays disabled until the real number lands, so the number a user
  // answers is the number the removal will delete rather than the last scan's snapshot.
  // The server gives every start its own count, so a dialog cancels only the count it started and
  // a Retry or reopen never waits on the one it replaced.
  useEffect(() => {
    // A closed dialog drops the last count's failure, so the next dialog opens without it; a dialog
    // fading out keeps drawing what it showed. A Retry keeps the failure until its start answers.
    if (!gameToRemove && !serviceToRemove && !unmappedRemovalOpen && !bulkNeedsUnmappedCount) {
      setCountStage(null);
      setCountPercent(null);
      setCountFailed(false);
      setCountStarting(false);
      setBackgroundableCountId(null);
      pollCountRef.current = null;
      return;
    }

    // One start call per removal route, chosen the same way the removal itself is routed, so the
    // count always walks the entity the confirm button will delete.
    const startCount = (game: GameCacheInfo | null) => {
      if (unmappedRemovalOpen || bulkNeedsUnmappedCount) {
        return ApiService.startUnmappedCacheFileCount();
      }
      if (!game) {
        return ApiService.startServiceCacheFileCount(serviceToRemove!.service_name);
      }

      const entity = classifyGameFromCacheInfo(game);
      if (entity.kind === 'epicGame') {
        // Rejected, not thrown: the rejection handler below shows the failure in the open dialog.
        // The reason is the key, untranslated, so a language switch cannot restart the count.
        if (!entity.epicAppId) {
          return Promise.reject(new Error(FAILED_TO_REMOVE_GAME_I18N_KEY));
        }
        return ApiService.startEpicGameCacheFileCount(game.game_name, entity.epicAppId);
      }
      if (entity.kind === 'namedGame') {
        return ApiService.startNamedGameCacheFileCount(
          entity.service,
          entity.gameName,
          entity.gameKey
        );
      }
      return ApiService.startGameCacheFileCount(entity.steamAppId);
    };

    let stopped = false;
    // True once the server reported the count over. A count whose last status request failed is
    // not finished, so closing the dialog still cancels it.
    let finished = false;
    // True once this count delivered a file count; a later empty poll from a 409 race is ignored.
    let answered = false;
    let joined = false;
    let inFlightPolls = 0;
    let pollTimer: ReturnType<typeof setTimeout> | null = null;

    setCacheFileCount(null);
    setCountPercent(null);
    setCountStarting(true);
    setCacheFileBytes(null);
    setCountRemovalPath(null);
    setCountedUnmappedServices([]);
    setUnmappedRemovalError(null);
    setBackgroundableCountId(null);

    const poll = async (operationId: string) => {
      inFlightPolls += 1;
      try {
        let status: Awaited<ReturnType<typeof ApiService.getCacheFileCountStatus>>;
        try {
          status = await ApiService.getCacheFileCountStatus(operationId);
        } finally {
          inFlightPolls -= 1;
        }
        if (stopped || answered) return;

        if (status.isProcessing) {
          setCountPercent(status.percentComplete);
          if (status.stageKey) {
            setCountStage({ key: status.stageKey, context: status.context ?? {} });
            if (!unmappedRemovalOpen && !bulkNeedsUnmappedCount && !joined) {
              setBackgroundableCountId(operationId);
            }
          }
          if (pollTimer) clearTimeout(pollTimer);
          pollTimer = setTimeout(() => void poll(operationId), COUNT_POLL_INTERVAL_MS);
          return;
        }

        if (inFlightPolls > 0 && status.cacheFilesFound === undefined && !status.stageKey) {
          return;
        }

        finished = true;
        setBackgroundableCountId(null);
        // Only the count this dialog started can answer for it. A number left behind by an
        // earlier count is exactly the stale figure this whole change exists to stop showing.
        if (
          status.operationId === operationId &&
          status.cacheFilesFound !== undefined &&
          status.bytesFound !== undefined
        ) {
          answered = true;
          if (pollTimer) {
            clearTimeout(pollTimer);
            pollTimer = null;
          }
          setCountFailed(false);
          setCountPercent(null);
          setCacheFileCount(status.cacheFilesFound);
          setCacheFileBytes(status.bytesFound);
          setCountRemovalPath(status.removalPath ?? null);
          setCountedUnmappedServices(status.unmappedServices ?? []);
          if (bulkNeedsUnmappedCount || unmappedRemovalOpen) {
            setBulkCountExpiresAt(status.expiresAt ?? null);
          }
          const answeredScope = targetScopeOf(gameToRemove, serviceToRemove);
          if (answeredScope) {
            const scopeKey = `${answeredScope.kind}:${answeredScope.key}`;
            setCountExpiryByTarget((prev) => {
              if (status.expiresAt) {
                return { ...prev, [scopeKey]: status.expiresAt };
              }
              if (!(scopeKey in prev)) return prev;
              const next = { ...prev };
              delete next[scopeKey];
              return next;
            });
          }
        } else {
          // A failed count answers with its reason key; the last progress key is not a reason.
          setCountPercent(null);
          setCountStage(
            status.stageKey ? { key: status.stageKey, context: status.context ?? {} } : null
          );
          setCountFailed(true);
          setCountFailures((failures: number) => failures + 1);
        }
      } catch (err) {
        console.error('[GameCacheDetector] Cache file count failed:', err);
        if (!stopped && !answered && inFlightPolls === 0) {
          setBackgroundableCountId(null);
          setCountPercent(null);
          setCountStage(null);
          setCountFailed(true);
          setCountFailures((failures: number) => failures + 1);
        }
      }
    };

    // A count draws no card, so a cancel that fails twice leaves a walk running that nobody can
    // stop; the second try waits out a brief drop. Every cancel is of a count its dialog already
    // left (closed, or replaced by a Retry), so a failure goes to the notification bar, not to a
    // dialog about another count.
    const cancelCount = (operationId: string) => {
      void ApiService.stopCacheFileCount(operationId)
        .catch(() =>
          new Promise((resolve) => setTimeout(resolve, COUNT_CANCEL_RETRY_MS)).then(() =>
            ApiService.stopCacheFileCount(operationId)
          )
        )
        .catch((err: unknown) => {
          if (isUnansweredError(err))
            notifyError(
              t('common.notifications.cancelCacheFileCount'),
              t('common.errors.changeNoAnswer')
            );
          else notifyError(t('common.notifications.cancelOperationFailed'), err);
        });
    };

    pollCountRef.current = {
      poll,
      cancel: (operationId: string) => {
        if (!finished && !joined) {
          cancelCount(operationId);
        }
      }
    };

    let startedOperationId: string | null = null;
    startCount(gameToRemove).then(
      (started) => {
        if (stopped) {
          // The dialog closed before the start answered. A joined background count stays running.
          if (!started.background) {
            cancelCount(started.operationId);
          }
          return;
        }
        startedOperationId = started.operationId;
        joined = started.background === true;
        setCountStarting(false);
        setCountStage(null);
        setCountFailed(false);
        setBackgroundableCountId(
          !unmappedRemovalOpen && !bulkNeedsUnmappedCount && !joined ? started.operationId : null
        );
        void poll(started.operationId);
      },
      (err: unknown) => {
        console.error('[GameCacheDetector] Could not start the cache file count:', err);
        if (!stopped) {
          setCountStarting(false);
          setCountPercent(null);
          setCountStage(null);
          setCountFailed(true);
          setCountFailures((failures: number) => failures + 1);
        }
      }
    );

    return () => {
      stopped = true;
      pollCountRef.current = null;
      if (pollTimer) clearTimeout(pollTimer);
      if (
        startedOperationId &&
        !finished &&
        !joined &&
        backgroundedCountRef.current !== startedOperationId
      ) {
        cancelCount(startedOperationId);
      }
    };
    // A language change must not restart or cancel the count; its stop notice uses this render's t.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [gameToRemove, serviceToRemove, unmappedRemovalOpen, bulkNeedsUnmappedCount, countAttempt]);

  const keepCountInBackground = async () => {
    const operationId = backgroundableCountId;
    if (!operationId || countBackgroundBusyRef.current === operationId) return;

    const targetGame = gameToRemove;
    const targetService = serviceToRemove;
    const countSession = pollCountRef.current;
    countBackgroundBusyRef.current = operationId;
    setCountBackgroundBusy(operationId);
    backgroundedCountRef.current = operationId;
    const isCountNotRunningError = (error: unknown) =>
      error instanceof ApiError &&
      error.status === 409 &&
      error.body?.stageKey === 'errors.cache.countNotRunning';
    try {
      try {
        await ApiService.keepCacheFileCountInBackground(operationId);
      } catch (firstErr: unknown) {
        if (
          (firstErr instanceof ApiError && firstErr.kind === 'network') ||
          firstErr instanceof TypeError
        ) {
          await ApiService.keepCacheFileCountInBackground(operationId);
        } else {
          throw firstErr;
        }
      }
      if (countSession !== null && pollCountRef.current === countSession) {
        if (targetGame) {
          setGameToRemove((current) => (current === targetGame ? null : current));
        } else if (targetService) {
          setServiceToRemove((current) => (current === targetService ? null : current));
        }
      }
    } catch (err: unknown) {
      if (backgroundedCountRef.current === operationId) {
        backgroundedCountRef.current = null;
      }
      if (countSession === null || pollCountRef.current !== countSession) {
        if (!isCountNotRunningError(err)) {
          countSession?.cancel(operationId);
        }
        return;
      }
      if (isCountNotRunningError(err)) {
        setRemovalError(null);
        await countSession.poll(operationId);
      } else {
        setRemovalError(failedAttempt(getChangeErrorMessage(err)));
      }
    } finally {
      if (countBackgroundBusyRef.current === operationId) {
        countBackgroundBusyRef.current = null;
      }
      setCountBackgroundBusy((current) => (current === operationId ? null : current));
    }
  };

  const openTargetScope = targetScopeOf(gameToRemove, serviceToRemove);
  const openTargetKey = openTargetScope ? `${openTargetScope.kind}:${openTargetScope.key}` : null;
  const dialogCountExpiresAt = openTargetKey ? (countExpiryByTarget[openTargetKey] ?? null) : null;
  const latestCardExpiresAt = openTargetScope
    ? (runs ?? []).reduce<string | null>((latest, run) => {
        if (
          run.type !== 'cache_file_count' ||
          run.status !== 'completed' ||
          run.details?.canceled ||
          run.targetKind !== openTargetScope.kind ||
          run.targetKey !== openTargetScope.key ||
          !run.resultExpiresAt
        ) {
          return latest;
        }
        const candidateMs = Date.parse(run.resultExpiresAt);
        if (!Number.isFinite(candidateMs)) return latest;
        const latestMs = latest ? Date.parse(latest) : Number.NEGATIVE_INFINITY;
        return candidateMs > latestMs ? run.resultExpiresAt : latest;
      }, null)
    : null;
  const latestSeenExpiresAt = (() => {
    if (dialogCountExpiresAt && latestCardExpiresAt) {
      return Date.parse(dialogCountExpiresAt) >= Date.parse(latestCardExpiresAt)
        ? dialogCountExpiresAt
        : latestCardExpiresAt;
    }
    return dialogCountExpiresAt ?? latestCardExpiresAt;
  })();
  const currentCountExpiresAt = useActiveExpiry(dialogCountExpiresAt, cacheFileCount !== null);
  const formattedCountTime = useFormattedDateTime(currentCountExpiresAt);
  const formattedCountExpiresAt = currentCountExpiresAt !== null ? formattedCountTime : '';
  const activeEarlierCountExpiresAt = useActiveExpiry(
    latestSeenExpiresAt,
    cacheFileCount === null && !countFailed
  );
  const lastExpiryMs = latestSeenExpiresAt ? Date.parse(latestSeenExpiresAt) : Number.NaN;
  // Without a count on screen, an earlier kept result expired and a new count runs; with one, the
  // shown count's own kept time passed while the dialog stayed open.
  const countResultExpired =
    cacheFileCount === null
      ? !countFailed && Number.isFinite(lastExpiryMs) && activeEarlierCountExpiresAt === null
      : dialogCountExpiresAt !== null && currentCountExpiresAt === null;

  // Translated at render rather than inside the effect, so switching language cannot restart a
  // walk that has been running for minutes.
  const countStatusMessage = translateRecoveryStage(
    countStage?.key,
    labelService(countStage?.context ?? {}) as StageContext,
    countFailed ? 'modals.cacheRemoval.countFailed' : 'modals.cacheRemoval.counting'
  );

  // The caps are the figures the person just read, so the server deletes nothing beyond them. The
  // dialog closes only when the server accepts; a refusal stays inside it with its reason.
  const confirmUnmappedRemoval = async () => {
    if (unmappedRemoving || cacheFileCount === null || cacheFileBytes === null) return;

    setUnmappedRemoving(true);
    try {
      await ApiService.removeUnmappedFiles(cacheFileCount, cacheFileBytes);
      setUnmappedRemovalOpen(false);
    } catch (err) {
      setUnmappedRemovalError(failedAttempt(getChangeErrorMessage(err)));
    } finally {
      setUnmappedRemoving(false);
    }
  };

  const confirmServiceRemoval = async () => {
    if (!serviceToRemove || removalConfirming || cacheFileCount === null) return;

    const service = serviceToRemove;
    const limits =
      countRemovalPath === 'noLog' && cacheFileCount !== null && cacheFileBytes !== null
        ? { maxFiles: cacheFileCount, maxBytes: cacheFileBytes }
        : undefined;
    let refused = false;
    setRemovalConfirming(true);
    try {
      await runTrackedServiceRemoval({
        service,
        limits,
        notifyError: (_message: string, err?: unknown) => {
          refused = true;
          setRemovalError(failedAttempt(getChangeErrorMessage(err)));
        },
        t,
        scheduleRemovalRefresh,
        onDataRefresh
      });
    } finally {
      setRemovalConfirming(false);
    }
    if (!refused) {
      setServiceToRemove((current) => (current === service ? null : current));
    }
  };

  // Expand/Collapse all handler
  const handleExpandCollapseAll = () => {
    const allExpanded = servicesExpanded && gamesExpanded && unmappedExpanded;
    setServicesExpanded(!allExpanded);
    setGamesExpanded(!allExpanded);
    setUnmappedExpanded(!allExpanded);
  };

  const hasResults =
    filteredGames.length > 0 || filteredServices.length > 0 || (unmappedServices?.length ?? 0) > 0;
  const actionsPending =
    isLoadingInitialCache || (filteredGames.length === 0 && filteredServices.length === 0);
  const showBlockingLoader =
    isDetectionFromNotification || isStartingDetection || (isLoadingData && !hasResults);
  // True when the section draws a body: the scan spinner, or the room of a cache that can be listed.
  const hasBodyContent = showBlockingLoader || cacheExist;
  const loadErrorBlock = loadError && (
    <ErrorBlock
      title={t('management.gameDetection.errors.syncFailed')}
      message={loadError}
      retryLabel={t('common.retry')}
      onRetry={() => setInitialLoadRetry((current) => current + 1)}
      retrying={isLoadingInitialCache}
      className={hasResults || (!cacheExist && hasBodyContent) ? 'mb-3' : undefined}
    />
  );
  const scanSpinner = showBlockingLoader && (
    <LoadingState
      variant="spinner"
      message={
        isDetectionCanceling
          ? t('common.notifications.canceling')
          : datasources.length > 1
            ? t('management.gameDetection.scanningMultipleDatasources', {
                count: datasources.length
              })
            : t('management.gameDetection.scanningSingle')
      }
      submessage={t('management.gameDetection.scanningNote')}
    />
  );
  const allExpanded = servicesExpanded && gamesExpanded && unmappedExpanded;

  // Sequential per-item cache-removal queue. The app-root BulkRemovalProvider
  // owns the run loop, per-item API/SignalR pipeline (capturing each op's id for
  // cascade cancel), AbortController plumbing, and the finalize transition; this
  // component only builds the item list. Progress lives on the bulk_removal
  // notification. The run survives an in-app tab switch because the provider
  // never unmounts.
  const { runCacheRemoval } = useBulkRemoval();

  // Client-only multi-select for the Services (S3) and Games (S4) lists. Keyed
  // by the same list keys CacheEntityList uses (service_name / getGameUniqueId).
  const servicesSelection: SelectionSet<string> = useSelectionSet<string>();
  const gamesSelection: SelectionSet<string> = useSelectionSet<string>();

  // Selected items derived from the CURRENTLY FILTERED lists, so a stale key can
  // never contribute to the count or the removal batch even before the prune
  // effect below runs.
  const selectedServiceItems = useMemo(
    () => filteredServices.filter((s) => servicesSelection.isSelected(s.service_name)),
    [filteredServices, servicesSelection]
  );
  const selectedGameItems = useMemo(
    () => filteredGames.filter((g) => gamesSelection.isSelected(getGameUniqueId(g))),
    [filteredGames, gamesSelection]
  );
  // Services + games remove TOGETHER in one confirmed run (mirrors Remove All),
  // so the shared Remove Selected control counts and clears both sets at once.
  const selectedCombinedCount = selectedServiceItems.length + selectedGameItems.length;
  const selectedNginxReopenGate = getNginxReopenGateForEntities(datasources, [
    ...selectedServiceItems,
    ...selectedGameItems
  ]);
  const allNginxReopenGate = getNginxReopenGateForEntities(datasources, [
    ...filteredServices,
    ...filteredGames
  ]);
  const selectedNginxReopenMessage = selectedNginxReopenGate.messageKey
    ? t(selectedNginxReopenGate.messageKey)
    : '';
  const allNginxReopenMessage = allNginxReopenGate.messageKey
    ? t(allNginxReopenGate.messageKey)
    : '';
  const directoryNoticeConditions = {
    cacheWrite: true,
    cacheRead: false,
    logsWrite: true,
    nginx: true
  };
  const directoryNoticeLiveState = {
    cacheReadOnly,
    logsReadOnly,
    cacheDiskFull,
    logsDiskFull,
    cacheExist,
    logsExist,
    checkingPermissions,
    nginxReopenGate: allNginxReopenGate
  };
  const diskActionBlocked = isCardDiskActionBlocked(
    directoryNoticeConditions,
    directoryNoticeLiveState
  );

  // Re-check any queued jump from a finished count card when Management > Storage is already open.
  useEffect(() => {
    const handleOpenRemove = () => {
      setRemoveJumpVersion((version) => version + 1);
    };
    globalThis.addEventListener(APP_EVENTS.OPEN_REMOVE_FOR_TARGET, handleOpenRemove);
    return () =>
      globalThis.removeEventListener(APP_EVENTS.OPEN_REMOVE_FOR_TARGET, handleOpenRemove);
  }, []);

  // Open the matching game or service Remove dialog once the initial cached list and permissions
  // have settled; when the row's own Remove button would be disabled, leave the section open with
  // no dialog.
  useEffect(() => {
    if (isLoadingInitialCache || checkingPermissions) return;
    const jump = readRemoveJump();
    if (!jump) return;

    setSectionExpanded(true);
    const canOpenRow = (itemDatasources: readonly string[]) =>
      isAdmin &&
      !mockMode &&
      !diskActionBlocked &&
      getNginxReopenGate(datasources, itemDatasources).available &&
      !isCacheRemovalActive &&
      diskObjectsAvailable;

    if (jump.kind === 'service') {
      const matchedService = getActiveServices(services).find(
        (service) => targetScopeOf(null, service)?.key === jump.key
      );
      if (matchedService && canOpenRow(matchedService.datasources)) {
        handleServiceRemoveClick(matchedService);
      }
    } else {
      const matchedGame = getActiveGames(games).find((game) => {
        const scope = targetScopeOf(game, null);
        return scope !== null && scope.kind === jump.kind && scope.key === jump.key;
      });
      if (matchedGame && canOpenRow(matchedGame.datasources)) {
        handleRemoveClick(matchedGame);
      }
    }

    clearRemoveJump();
  }, [
    isLoadingInitialCache,
    checkingPermissions,
    removeJumpVersion,
    games,
    services,
    isAdmin,
    mockMode,
    diskActionBlocked,
    datasources,
    isCacheRemovalActive,
    diskObjectsAvailable,
    setSectionExpanded,
    handleRemoveClick,
    handleServiceRemoveClick
  ]);

  // Prune selection keys that dropped out of the visible list on refresh/scan so
  // a removed item never lingers in the set (plan §6). Keyed on a stable
  // signature of the visible keys to avoid running the effect every render
  // (filteredServices/filteredGames are recomputed fresh each render).
  const serviceKeySignature = filteredServices.map((s) => s.service_name).join('|');
  const gameKeySignature = filteredGames.map((g) => getGameUniqueId(g)).join('|');
  useEffect(() => {
    const valid = new Set(filteredServices.map((s) => s.service_name));
    const stale = [...servicesSelection.selected].filter((k) => !valid.has(k));
    if (stale.length > 0) servicesSelection.setMany(stale, false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [serviceKeySignature]);
  useEffect(() => {
    const valid = new Set(filteredGames.map((g) => getGameUniqueId(g)));
    const stale = [...gamesSelection.selected].filter((k) => !valid.has(k));
    if (stale.length > 0) gamesSelection.setMany(stale, false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [gameKeySignature]);

  // Adapter objects passed to CacheEntityList (via ServicesList/GamesList). The
  // select-all checkbox uses allSelected/setMany over the filtered keys.
  const servicesSelectionProp = useMemo(
    () => ({
      isSelected: servicesSelection.isSelected,
      onToggle: servicesSelection.toggle,
      allSelected: servicesSelection.allSelected,
      setMany: servicesSelection.setMany
    }),
    [
      servicesSelection.isSelected,
      servicesSelection.toggle,
      servicesSelection.allSelected,
      servicesSelection.setMany
    ]
  );
  const gamesSelectionProp = useMemo(
    () => ({
      isSelected: gamesSelection.isSelected,
      onToggle: gamesSelection.toggle,
      allSelected: gamesSelection.allSelected,
      setMany: gamesSelection.setMany
    }),
    [
      gamesSelection.isSelected,
      gamesSelection.toggle,
      gamesSelection.allSelected,
      gamesSelection.setMany
    ]
  );

  const bulkCheckingPaths =
    bulkDialogOpen && bulkNoLogServices === null && bulkPathCheckError === null;
  const bulkCounting = bulkNeedsUnmappedCount && cacheFileCount === null && !countFailed;
  const bulkFailed = bulkPathCheckError !== null || (bulkNeedsUnmappedCount && countFailed);
  const bulkConfirmBusy = bulkCheckingPaths || bulkCounting;
  const bulkConfirmDisabled = bulkConfirmBusy || bulkFailed;
  // The unmapped count's expiry, read by the bulk dialogs and the unmapped files dialog.
  const unmappedCountShown =
    (bulkNeedsUnmappedCount || unmappedRemovalOpen) && cacheFileCount !== null;
  const activeBulkCountExpiresAt = useActiveExpiry(bulkCountExpiresAt, unmappedCountShown);
  const formattedBulkCountTime = useFormattedDateTime(activeBulkCountExpiresAt);
  const formattedBulkCountExpiresAt =
    activeBulkCountExpiresAt !== null ? formattedBulkCountTime : '';
  const bulkCountExpired =
    unmappedCountShown && bulkCountExpiresAt !== null && activeBulkCountExpiresAt === null;

  const bulkCountedRows = useMemo<UnmappedService[]>(() => {
    if (!bulkNeedsUnmappedCount || cacheFileCount === null || !bulkNoLogServices) return [];
    const byService = new Map<string, UnmappedService>(
      countedUnmappedServices.map((row) => [row.service.toLowerCase(), row])
    );
    return bulkNoLogServices.map((serviceKey) => {
      const matched = byService.get(serviceKey.toLowerCase());
      return matched ?? { service: serviceKey, file_count: 0, total_bytes: 0, sample_urls: [] };
    });
  }, [bulkNeedsUnmappedCount, cacheFileCount, bulkNoLogServices, countedUnmappedServices]);

  const liveBulkDialogState = useMemo(
    () => ({
      checkingPaths: bulkCheckingPaths,
      counting: bulkCounting,
      pathCheckError: bulkPathCheckError,
      pathChecking: bulkPathChecking,
      countFailed: bulkNeedsUnmappedCount && countFailed,
      countFailures,
      countStarting,
      countStatusMessage,
      countPercent: bulkCounting ? countPercent : null,
      countedRows: bulkCountedRows,
      keptUntilTime: formattedBulkCountExpiresAt,
      countExpired: bulkCountExpired
    }),
    [
      bulkCheckingPaths,
      bulkCounting,
      bulkPathCheckError,
      bulkPathChecking,
      bulkNeedsUnmappedCount,
      countFailed,
      countFailures,
      countStarting,
      countStatusMessage,
      countPercent,
      bulkCountedRows,
      formattedBulkCountExpiresAt,
      bulkCountExpired
    ]
  );
  const heldBulkDialogState =
    useHeldValue(bulkDialogOpen ? liveBulkDialogState : null) ?? liveBulkDialogState;

  const closeBulkConfirm = useCallback(() => {
    setShowRemoveAllConfirm(false);
    setConfirmRemoveSelected(false);
    setBulkCheckedServices(null);
    setBulkNoLogServices(null);
    setBulkPathCheckError(null);
    setBulkPathChecking(false);
    setBulkCountExpiresAt(null);
  }, []);

  const openBulkConfirm = useCallback(
    (mode: 'selected' | 'all', serviceList: ServiceCacheInfo[]) => {
      const names = serviceList.map((service) => service.service_name);
      setBulkCheckedServices(names);
      setBulkNoLogServices(names.length === 0 ? [] : null);
      setBulkPathCheckError(null);
      setBulkCountExpiresAt(null);
      if (mode === 'selected') {
        setConfirmRemoveSelected(true);
      } else {
        setShowRemoveAllConfirm(true);
      }
    },
    []
  );

  const buildBulkServiceEntries = useCallback(
    (servicesToQueue: ServiceCacheInfo[]): BulkQueueEntry[] => {
      const noLogKeys = new Set(
        (bulkNoLogServices ?? []).map((serviceKey) => serviceKey.toLowerCase())
      );
      const countedByKey = new Map<string, UnmappedService>(
        countedUnmappedServices.map((row) => [row.service.toLowerCase(), row])
      );
      return servicesToQueue.map((service) => {
        const key = service.service_name.toLowerCase();
        if (!noLogKeys.has(key)) {
          return { kind: 'service' as const, service };
        }
        const matched = countedByKey.get(key);
        return {
          kind: 'service' as const,
          service,
          limits: matched
            ? { maxFiles: matched.file_count, maxBytes: matched.total_bytes }
            : { maxFiles: 0, maxBytes: 0 }
        };
      });
    },
    [bulkNoLogServices, countedUnmappedServices]
  );

  // Remove the selected services AND games in ONE runCacheRemoval batch (one
  // confirm, one progress card), exactly like Remove All but scoped to the
  // selected subset. Both sets clear on settle.
  const handleRemoveSelected = useCallback(async () => {
    if (bulkConfirmDisabled) return;
    const serviceEntries = buildBulkServiceEntries(selectedServiceItems);
    const gameEntries = selectedGameItems.map((game) => ({ kind: 'game' as const, game }));
    closeBulkConfirm();
    if (!isAdmin || !selectedNginxReopenGate.available) return;
    const items: BulkQueueEntry[] = [...serviceEntries, ...gameEntries];
    if (items.length === 0) return;
    await runCacheRemoval(items, {
      onRunningChange: setRemoveAllRunning,
      onSettled: () => {
        servicesSelection.clear();
        gamesSelection.clear();
        onDataRefresh?.();
      }
    });
  }, [
    bulkConfirmDisabled,
    buildBulkServiceEntries,
    closeBulkConfirm,
    isAdmin,
    selectedServiceItems,
    selectedGameItems,
    runCacheRemoval,
    servicesSelection,
    gamesSelection,
    onDataRefresh,
    selectedNginxReopenGate.available
  ]);

  const handleRemoveAllCached = useCallback(async () => {
    if (bulkConfirmDisabled) return;
    const services = [...filteredServices];
    const games = [...filteredGames];
    const serviceEntries = buildBulkServiceEntries(services);
    const gameEntries = games.map((game) => ({ kind: 'game' as const, game }));
    closeBulkConfirm();
    if (!isAdmin || !allNginxReopenGate.available) return;

    const total = services.length + games.length;
    if (total === 0) return;

    const items: BulkQueueEntry[] = [...serviceEntries, ...gameEntries];

    await runCacheRemoval(items, {
      onRunningChange: setRemoveAllRunning,
      onSettled: () => {
        onDataRefresh?.();
      }
    });
  }, [
    bulkConfirmDisabled,
    buildBulkServiceEntries,
    closeBulkConfirm,
    allNginxReopenGate.available,
    filteredGames,
    filteredServices,
    isAdmin,
    runCacheRemoval,
    onDataRefresh
  ]);

  // Help content
  // Header actions - scan buttons + expand/collapse all
  const headerActions = (
    <SectionHeaderActions>
      {loadError !== null && !sectionExpanded && <SectionErrorChip />}
      {selectedCombinedCount > 0 && (
        <SectionHeaderChip variant="neutral" className="badge-count">
          {selectedCombinedCount}
        </SectionHeaderChip>
      )}
      <SectionActionsMenu label={t('management.actions.menuLabel')}>
        {(close) => (
          <>
            <ActionMenuItem
              icon={
                allExpanded ? (
                  <ChevronsDownUp className="w-3.5 h-3.5" />
                ) : (
                  <ChevronsUpDown className="w-3.5 h-3.5" />
                )
              }
              disabled={isLoadingInitialCache || !hasResults || !sectionExpanded}
              onClick={() => {
                handleExpandCollapseAll();
                close();
              }}
            >
              {allExpanded
                ? t('management.gameDetection.collapseAll')
                : t('management.gameDetection.expandAll')}
            </ActionMenuItem>

            <ActionMenuItem
              icon={<RefreshCw className="w-3.5 h-3.5" />}
              disabled={loading || mockMode}
              onClick={() => {
                handleLoadData();
                close();
              }}
            >
              {t('common.load')}
            </ActionMenuItem>

            <DiskObjectActionGate
              available={scanGate.available && !setupStatusLoading}
              tooltip={
                scanGate.available
                  ? t('management.gameDetection.checkingProcessedLogs')
                  : scanGate.tooltip
              }
              position="left"
              className="block w-full"
            >
              <ActionMenuItem
                icon={<Zap className="w-3.5 h-3.5" />}
                disabled={
                  loading ||
                  isDetectionWaiting ||
                  evictionScanActive ||
                  mockMode ||
                  setupStatusLoading ||
                  noProcessedLogs ||
                  !scanGate.available
                }
                onClick={() => {
                  handleIncrementalScan();
                  close();
                }}
              >
                {t('management.gameDetection.quick')}
              </ActionMenuItem>
            </DiskObjectActionGate>

            <DiskObjectActionGate
              available={scanGate.available && !setupStatusLoading}
              tooltip={
                scanGate.available
                  ? t('management.gameDetection.checkingProcessedLogs')
                  : scanGate.tooltip
              }
              position="left"
              className="block w-full"
            >
              <ActionMenuItem
                icon={<Search className="w-3.5 h-3.5" />}
                disabled={
                  loading ||
                  isDetectionWaiting ||
                  evictionScanActive ||
                  mockMode ||
                  setupStatusLoading ||
                  noProcessedLogs ||
                  !scanGate.available
                }
                onClick={() => {
                  handleFullScan();
                  close();
                }}
              >
                {t('management.gameDetection.fullScanButton')}
              </ActionMenuItem>
            </DiskObjectActionGate>

            {isAdmin && (
              <>
                <ActionMenuDivider />
                <DiskObjectActionGate
                  available={diskObjectsAvailable}
                  tooltip={diskObjectDenialMessage}
                  position="left"
                  className="block w-full"
                >
                  <NginxReopenActionGate
                    available={selectedNginxReopenGate.available}
                    tooltip={selectedNginxReopenMessage}
                    position="left"
                    className="block w-full"
                  >
                    <ActionMenuDangerItem
                      icon={<Trash2 className="w-3.5 h-3.5" />}
                      disabled={
                        selectedCombinedCount === 0 ||
                        loading ||
                        mockMode ||
                        diskActionBlocked ||
                        checkingPermissions ||
                        isCacheRemovalActive ||
                        !diskObjectsAvailable ||
                        !selectedNginxReopenGate.available
                      }
                      onClick={() => {
                        openBulkConfirm('selected', selectedServiceItems);
                        close();
                      }}
                    >
                      {t('management.batchSelect.removeSelectedLabel')}
                    </ActionMenuDangerItem>
                  </NginxReopenActionGate>
                </DiskObjectActionGate>

                <DiskObjectActionGate
                  available={diskObjectsAvailable}
                  tooltip={diskObjectDenialMessage}
                  position="left"
                  className="block w-full"
                >
                  <NginxReopenActionGate
                    available={allNginxReopenGate.available}
                    tooltip={allNginxReopenMessage}
                    position="left"
                    className="block w-full"
                  >
                    <ActionMenuDangerItem
                      icon={<Trash2 className="w-3.5 h-3.5" />}
                      disabled={
                        actionsPending ||
                        loading ||
                        mockMode ||
                        diskActionBlocked ||
                        checkingPermissions ||
                        isCacheRemovalActive ||
                        removeAllRunning ||
                        !diskObjectsAvailable ||
                        !allNginxReopenGate.available
                      }
                      onClick={() => {
                        openBulkConfirm('all', filteredServices);
                        close();
                      }}
                    >
                      {t('management.sections.data.gameCacheRemoveAll')}
                    </ActionMenuDangerItem>
                  </NginxReopenActionGate>
                </DiskObjectActionGate>
              </>
            )}
          </>
        )}
      </SectionActionsMenu>
    </SectionHeaderActions>
  );

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.gameDetection.help.aboutTitle')}>
        {t('management.gameDetection.subtitle')}
      </HelpSection>
    </HelpPopover>
  );

  return (
    <>
      <AccordionSection
        title={t('management.gameDetection.title')}
        shortTitle={t('management.gameDetection.titleShort')}
        titleAccessory={helpAccessory}
        icon={HardDrive}
        isExpanded={sectionExpanded}
        onToggle={() => setSectionExpanded((prev) => !prev)}
        badge={headerActions}
      >
        {(hasResults || !cacheExist) && loadErrorBlock}

        {hasBodyContent && (
          <div className="space-y-3">
            {/* Datasource Filter */}
            {cacheExist && datasources.length > 1 && (
              <div className="flex justify-end">
                <EnhancedDropdown
                  variant="button"
                  options={[
                    {
                      value: '',
                      label: t('management.gameDetection.placeholders.allDatasources')
                    },
                    ...datasources.map(
                      (ds): DropdownOption => ({
                        value: ds.name,
                        label: ds.name
                      })
                    )
                  ]}
                  value={selectedDatasource || ''}
                  onChange={(value) => setSelectedDatasource(value || null)}
                  placeholder={t('management.gameDetection.placeholders.allDatasources')}
                  cleanStyle
                  size="sm"
                  prefix={t('management.gameDetection.filterPrefix')}
                />
              </div>
            )}

            {/* Above the results, or alone when there is no cache to list */}
            {(hasResults || !cacheExist) && scanSpinner}

            {cacheExist && (
              <div className={hasResults ? 'space-y-3' : 'detection-placeholder'}>
                {/* Previous Results Summary */}
                {lastDetectionTime && hasResults && (
                  <div className="space-y-2">
                    <p className="mgmt-scanmeta">
                      {t('common.resultsFromPreviousScan')} · {formattedLastDetectionTime}
                    </p>
                    <div className="mgmt-stat-grid">
                      <div className="mgmt-stat">
                        <p className="mgmt-stat__label caps-label caps-label--sm">
                          {t('management.gameDetection.servicesSection')}
                        </p>
                        <p className="mgmt-stat__value">{filteredServices.length}</p>
                        <p className="mgmt-stat__sub">
                          {formatBytes(
                            filteredServices.reduce((sum, s) => sum + s.total_size_bytes, 0)
                          )}
                        </p>
                      </div>
                      <div className="mgmt-stat">
                        <p className="mgmt-stat__label caps-label caps-label--sm">
                          {t('management.gameDetection.gamesSection')}
                        </p>
                        <p className="mgmt-stat__value">{filteredGames.length}</p>
                        <p className="mgmt-stat__sub">
                          {formatBytes(
                            filteredGames.reduce((sum, g) => sum + g.total_size_bytes, 0)
                          )}
                        </p>
                      </div>
                      {unmappedServices !== null && (
                        <div className="mgmt-stat">
                          <p className="mgmt-stat__label caps-label caps-label--sm">
                            {t('management.gameDetection.unmappedSection')}
                          </p>
                          <p className="mgmt-stat__value">{unmappedServices.length}</p>
                          <p className="mgmt-stat__sub">
                            {formatBytes(
                              unmappedServices.reduce((sum, u) => sum + u.total_bytes, 0)
                            )}
                          </p>
                        </div>
                      )}
                    </div>
                  </div>
                )}

                {/* Filter indicator */}
                {selectedDatasource &&
                  (filteredGames.length > 0 || filteredServices.length > 0) && (
                    <Alert color="info">
                      <div className="flex items-center justify-between">
                        <span className="text-sm">
                          {t('management.gameDetection.filteredBy', {
                            datasource: selectedDatasource,
                            gameCount: filteredGames.length,
                            serviceCount: filteredServices.length
                          })}
                        </span>
                        <Button
                          variant="filled"
                          color="secondary"
                          size="xs"
                          onClick={() => setSelectedDatasource(null)}
                        >
                          {t('management.gameDetection.clearFilter')}
                        </Button>
                      </div>
                    </Alert>
                  )}

                {/* Services Section (Accordion) */}
                {filteredServices.length > 0 && (
                  <AccordionSection
                    title={t('management.gameDetection.servicesSection')}
                    count={filteredServices.length}
                    icon={Server}
                    isExpanded={servicesExpanded}
                    onToggle={() => setServicesExpanded(!servicesExpanded)}
                    surface="well"
                  >
                    <ServicesList
                      services={filteredServices}
                      isAdmin={isAdmin}
                      datasourceConfigs={datasources}
                      onRemoveService={handleServiceRemoveClick}
                      diskActionBlocked={diskActionBlocked}
                      selection={servicesSelectionProp}
                    />
                  </AccordionSection>
                )}

                {/* Games Section (Accordion) */}
                {filteredGames.length > 0 && (
                  <AccordionSection
                    title={t('management.gameDetection.gamesSection')}
                    count={filteredGames.length}
                    icon={Database}
                    isExpanded={gamesExpanded}
                    onToggle={() => setGamesExpanded(!gamesExpanded)}
                    surface="well"
                  >
                    <GamesList
                      games={filteredGames}
                      isAdmin={isAdmin}
                      datasourceConfigs={datasources}
                      onRemoveGame={handleRemoveClick}
                      diskActionBlocked={diskActionBlocked}
                      selection={gamesSelectionProp}
                    />
                  </AccordionSection>
                )}

                {/* Unmapped Section (Accordion). Absent means the last scan was
                    incremental and measured no unmapped set, so there is nothing to show. */}
                {unmappedServices !== null && (
                  <AccordionSection
                    title={t('management.gameDetection.unmappedSection')}
                    count={unmappedServices.length}
                    icon={FileQuestion}
                    isExpanded={unmappedExpanded}
                    onToggle={() => setUnmappedExpanded(!unmappedExpanded)}
                    surface="well"
                  >
                    <UnmappedServicesList
                      services={unmappedServices}
                      isAdmin={isAdmin}
                      diskActionBlocked={diskActionBlocked}
                      onRemove={() => setUnmappedRemovalOpen(true)}
                    />
                  </AccordionSection>
                )}

                {/* Until the first read answers, nobody knows whether there are results */}
                {!hasResults && !loading && !loadError && firstReadOut && (
                  <LoadingState shape="rows" rows={5} />
                )}

                {/* Empty State - shown only when the scan has no mapped or unmapped results */}
                {!hasResults && !loading && !loadError && !firstReadOut && (
                  <EmptyState
                    title={
                      selectedDatasource
                        ? t('management.gameDetection.emptyState.noGamesServicesDatasource', {
                            datasource: selectedDatasource
                          })
                        : t('management.gameDetection.emptyState.noGamesServices')
                    }
                    subtitle={
                      noProcessedLogs
                        ? t('management.gameDetection.emptyState.processLogsFirst')
                        : t('management.gameDetection.emptyState.clickFullScan')
                    }
                    action={
                      selectedDatasource ? (
                        <Button
                          variant="filled"
                          color="secondary"
                          size="sm"
                          onClick={() => setSelectedDatasource(null)}
                        >
                          {t('management.gameDetection.clearFilter')}
                        </Button>
                      ) : undefined
                    }
                  />
                )}

                {/* Without results the failure and the spinner stand where the text does */}
                {!hasResults && loadErrorBlock}
                {!hasResults && scanSpinner}
              </div>
            )}
          </div>
        )}
      </AccordionSection>

      {/* Game Removal Confirmation Modal */}
      <CacheRemovalModal
        target={gameToRemove ? { type: 'game', data: gameToRemove } : null}
        onClose={() => setGameToRemove(null)}
        onConfirm={confirmRemoval}
        onRetry={countFailed ? () => setCountAttempt(countAttempt + 1) : undefined}
        retryBusy={countStarting}
        onBackground={
          backgroundableCountId !== null && cacheFileCount === null && !countFailed
            ? keepCountInBackground
            : undefined
        }
        backgroundBusy={
          backgroundableCountId !== null && countBackgroundBusy === backgroundableCountId
        }
        fileCount={cacheFileCount ?? undefined}
        fileBytes={cacheFileBytes}
        statusMessage={countStatusMessage}
        countPercent={cacheFileCount === null && !countFailed ? countPercent : null}
        keptUntilTime={formattedCountExpiresAt !== '' ? formattedCountExpiresAt : undefined}
        countExpired={countResultExpired}
        // Disabled until a count exists, including after a failed count; spins only while counting.
        confirmDisabled={cacheFileCount === null}
        confirmBusy={cacheFileCount === null && !countFailed}
        confirming={removalConfirming}
        error={removalError}
      />

      {/* Service Removal Confirmation Modal */}
      <CacheRemovalModal
        target={serviceToRemove ? { type: 'service', data: serviceToRemove } : null}
        onClose={() => setServiceToRemove(null)}
        onConfirm={confirmServiceRemoval}
        onRetry={countFailed ? () => setCountAttempt(countAttempt + 1) : undefined}
        retryBusy={countStarting}
        onBackground={
          backgroundableCountId !== null && cacheFileCount === null && !countFailed
            ? keepCountInBackground
            : undefined
        }
        backgroundBusy={
          backgroundableCountId !== null && countBackgroundBusy === backgroundableCountId
        }
        fileCount={cacheFileCount ?? undefined}
        fileBytes={cacheFileBytes}
        statusMessage={countStatusMessage}
        countPercent={cacheFileCount === null && !countFailed ? countPercent : null}
        keptUntilTime={formattedCountExpiresAt !== '' ? formattedCountExpiresAt : undefined}
        countExpired={countResultExpired}
        // Disabled until a count exists, including after a failed count; spins only while counting.
        confirmDisabled={cacheFileCount === null}
        confirmBusy={cacheFileCount === null && !countFailed}
        confirming={removalConfirming}
        error={removalError}
      />

      {/* Unmapped Files Removal Confirmation Modal */}
      <UnmappedRemovalModal
        opened={unmappedRemovalOpen}
        onClose={() => setUnmappedRemovalOpen(false)}
        onConfirm={confirmUnmappedRemoval}
        onRetry={() => setCountAttempt(countAttempt + 1)}
        retryBusy={countStarting}
        files={cacheFileCount}
        bytes={cacheFileBytes}
        services={countedUnmappedServices}
        failed={countFailed}
        failures={countFailures}
        statusMessage={countStatusMessage}
        countPercent={cacheFileCount === null && !countFailed ? countPercent : null}
        keptUntilTime={formattedBulkCountExpiresAt !== '' ? formattedBulkCountExpiresAt : undefined}
        countExpired={bulkCountExpired}
        failureReason={countFailed && countStage !== null ? countStatusMessage : null}
        confirming={unmappedRemoving}
        error={unmappedRemovalError}
      />

      {/* Remove All Cached Games/Services Confirmation Modal */}
      <ConfirmationModal
        opened={showRemoveAllConfirm}
        onClose={closeBulkConfirm}
        onConfirm={handleRemoveAllCached}
        title={t('management.sections.data.gameCacheRemoveAllConfirmTitle')}
        confirmLabel={t('management.sections.data.gameCacheRemoveAll')}
        confirmDisabled={bulkConfirmDisabled}
        confirmBusy={bulkConfirmBusy}
      >
        <p className="text-themed-secondary">
          {t('management.sections.data.gameCacheRemoveAllConfirmMessage', {
            count: filteredGames.length + filteredServices.length
          })}
        </p>
        {removalScopeNote && <p className="text-themed-secondary">{removalScopeNote}</p>}
        {heldBulkDialogState.pathCheckError !== null ? (
          <Alert
            color="error"
            icon={null}
            key={heldBulkDialogState.pathCheckError.attempt}
            action={
              <Button
                type="button"
                size="sm"
                variant="default"
                onClick={() => setBulkPathCheckAttempt((attempt) => attempt + 1)}
                loading={heldBulkDialogState.pathChecking}
              >
                {t('common.retry')}
              </Button>
            }
          >
            <p className="text-sm">{heldBulkDialogState.pathCheckError.text}</p>
          </Alert>
        ) : heldBulkDialogState.countFailed ? (
          <Alert
            color="error"
            icon={null}
            key={heldBulkDialogState.countFailures}
            action={
              <Button
                type="button"
                size="sm"
                variant="default"
                onClick={() => setCountAttempt(countAttempt + 1)}
                loading={heldBulkDialogState.countStarting}
              >
                {t('common.retry')}
              </Button>
            }
          >
            <p className="text-sm">{heldBulkDialogState.countStatusMessage}</p>
          </Alert>
        ) : heldBulkDialogState.checkingPaths ? (
          <div className="flex items-center gap-2 text-sm text-themed-secondary" role="status">
            <LoadingSpinner inline size="sm" className="text-themed-accent flex-shrink-0" />
            <span>{t('modals.cacheRemoval.checkingNoLogServices')}</span>
          </div>
        ) : heldBulkDialogState.counting ? (
          <div className="space-y-2" role="status">
            <div className="flex items-center gap-2 text-sm text-themed-secondary">
              <LoadingSpinner inline size="sm" className="text-themed-accent flex-shrink-0" />
              <span>{heldBulkDialogState.countStatusMessage}</span>
            </div>
            {heldBulkDialogState.countPercent !== null && heldBulkDialogState.countPercent > 0 && (
              <ProgressBar
                value={heldBulkDialogState.countPercent}
                height="sm"
                label={t('aria.progressLabel')}
                caption={
                  <p className="text-xs mt-1 text-right text-themed-muted tabular-nums">
                    {formatPercent(heldBulkDialogState.countPercent, 1)}
                  </p>
                }
              />
            )}
          </div>
        ) : heldBulkDialogState.countedRows.length > 0 ? (
          <div className="unmapped-removal-count space-y-2">
            <p className="text-sm font-medium text-themed-primary">
              {t('modals.cacheRemoval.bulkNoLogHeading')}
            </p>
            <UnmappedCountServicesList services={heldBulkDialogState.countedRows} />
            {heldBulkDialogState.keptUntilTime !== '' && (
              <p className="text-xs text-themed-muted tabular-nums">
                {t('modals.cacheRemoval.keptUntil', { time: heldBulkDialogState.keptUntilTime })}
              </p>
            )}
            {heldBulkDialogState.countExpired && (
              <p className="text-xs text-themed-muted">{t('modals.cacheRemoval.countOutOfDate')}</p>
            )}
          </div>
        ) : null}
        <Alert color="warning" icon={null}>
          <p className="text-sm">
            {t('management.sections.data.gameCacheRemoveAllConfirmWarning')}
          </p>
        </Alert>
      </ConfirmationModal>

      {/* Remove Selected (combined services + games) Confirmation Modal */}
      <ConfirmationModal
        opened={confirmRemoveSelected}
        onClose={closeBulkConfirm}
        onConfirm={handleRemoveSelected}
        title={t('management.batchSelect.confirmTitle')}
        confirmLabel={t('management.batchSelect.removeSelected', {
          count: selectedCombinedCount
        })}
        confirmColor="red"
        confirmDisabled={bulkConfirmDisabled}
        confirmBusy={bulkConfirmBusy}
      >
        <p className="text-themed-secondary">
          {t('management.batchSelect.confirmBodyCacheFiles', { count: selectedCombinedCount })}
        </p>
        {removalScopeNote && <p className="text-themed-secondary">{removalScopeNote}</p>}
        {heldBulkDialogState.pathCheckError !== null ? (
          <Alert
            color="error"
            icon={null}
            key={heldBulkDialogState.pathCheckError.attempt}
            action={
              <Button
                type="button"
                size="sm"
                variant="default"
                onClick={() => setBulkPathCheckAttempt((attempt) => attempt + 1)}
                loading={heldBulkDialogState.pathChecking}
              >
                {t('common.retry')}
              </Button>
            }
          >
            <p className="text-sm">{heldBulkDialogState.pathCheckError.text}</p>
          </Alert>
        ) : heldBulkDialogState.countFailed ? (
          <Alert
            color="error"
            icon={null}
            key={heldBulkDialogState.countFailures}
            action={
              <Button
                type="button"
                size="sm"
                variant="default"
                onClick={() => setCountAttempt(countAttempt + 1)}
                loading={heldBulkDialogState.countStarting}
              >
                {t('common.retry')}
              </Button>
            }
          >
            <p className="text-sm">{heldBulkDialogState.countStatusMessage}</p>
          </Alert>
        ) : heldBulkDialogState.checkingPaths ? (
          <div className="flex items-center gap-2 text-sm text-themed-secondary" role="status">
            <LoadingSpinner inline size="sm" className="text-themed-accent flex-shrink-0" />
            <span>{t('modals.cacheRemoval.checkingNoLogServices')}</span>
          </div>
        ) : heldBulkDialogState.counting ? (
          <div className="space-y-2" role="status">
            <div className="flex items-center gap-2 text-sm text-themed-secondary">
              <LoadingSpinner inline size="sm" className="text-themed-accent flex-shrink-0" />
              <span>{heldBulkDialogState.countStatusMessage}</span>
            </div>
            {heldBulkDialogState.countPercent !== null && heldBulkDialogState.countPercent > 0 && (
              <ProgressBar
                value={heldBulkDialogState.countPercent}
                height="sm"
                label={t('aria.progressLabel')}
                caption={
                  <p className="text-xs mt-1 text-right text-themed-muted tabular-nums">
                    {formatPercent(heldBulkDialogState.countPercent, 1)}
                  </p>
                }
              />
            )}
          </div>
        ) : heldBulkDialogState.countedRows.length > 0 ? (
          <div className="unmapped-removal-count space-y-2">
            <p className="text-sm font-medium text-themed-primary">
              {t('modals.cacheRemoval.bulkNoLogHeading')}
            </p>
            <UnmappedCountServicesList services={heldBulkDialogState.countedRows} />
            {heldBulkDialogState.keptUntilTime !== '' && (
              <p className="text-xs text-themed-muted tabular-nums">
                {t('modals.cacheRemoval.keptUntil', { time: heldBulkDialogState.keptUntilTime })}
              </p>
            )}
            {heldBulkDialogState.countExpired && (
              <p className="text-xs text-themed-muted">{t('modals.cacheRemoval.countOutOfDate')}</p>
            )}
          </div>
        ) : null}
      </ConfirmationModal>
    </>
  );
};

export default GameCacheDetector;
