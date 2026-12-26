import React, { useState, useCallback, useEffect, useRef, useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Archive,
  Sliders,
  Database,
  Search,
  RotateCcw,
  Trash2,
  FileQuestion,
  ChevronsDownUp,
  ChevronsUpDown
} from 'lucide-react';
import { Button } from '@components/ui/Button';
import { Alert } from '@components/ui/Alert';
import { LoadingState } from '@components/ui/ManagerCard';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { AccordionSection } from '@components/ui/AccordionSection';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { AccordionGroupToggle } from '@components/ui/AccordionGroupToggle';
import { GroupHeading } from '@components/ui/GroupHeading';
import { TabPanel } from '@components/features/management/TabPanel';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import {
  SectionErrorChip,
  SectionHeaderActions,
  SectionHeaderChip
} from '@components/ui/SectionHeaderActions';
import { ActionMenuItem, ActionMenuDangerItem, ActionMenuDivider } from '@components/ui/ActionMenu';
import HighlightGlow from '@components/ui/HighlightGlow';
import { type AuthMode } from '@services/auth.service';
import { DirectoryPermissionsProvider } from '@contexts/DirectoryPermissionsProvider';
import { useDirectoryPermissionsContext } from '@contexts/useDirectoryPermissionsContext';
import { useTimeoutCallback } from '@/hooks/useTimeoutCallback';
import { useConfig } from '@contexts/useConfig';
import LoadingSpinner from '@components/common/LoadingSpinner';
import ApiService from '@services/api.service';
import { getChangeErrorMessage, getErrorMessage, isAbortError, isTimeoutError } from '@utils/error';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { useNotifications } from '@contexts/notifications';
import { useErrorHandler } from '@/hooks/useErrorHandler';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { isSkippedRun } from '@contexts/SignalRContext/types';
import type { OperationStatus } from '@/types/operations';
import { useOperationBusy } from '@/hooks/useOperationBusy';
import { useCacheRemovalActive } from '@hooks/useCacheRemovalActive';
import { useHeldValue } from '@hooks/useHeldValue';
import { useDiskObjectCapability } from '@hooks/useDiskObjectCapability';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useEvictionMode } from '@hooks/useEvictionMode';
import { useRepairEnd } from '@hooks/useRepairEnd';
import { useCacheScanBlocked } from '@hooks/useCacheScanBlocked';
import { DiskObjectActionGate } from '@components/features/management/DiskObjectActionGate';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { NginxReopenActionGate } from '@components/features/management/NginxReopenActionGate';
import CardDirectoryNotice from '@components/features/management/CardDirectoryNotice';
import { useSelectionSet, type SelectionSet, type SelectionAdapter } from '@/hooks/useSelectionSet';
import { useBulkRemoval, type EvictedQueueEntry } from '@contexts/BulkRemovalContext';
import CacheRemovalModal from '@components/modals/cache/CacheRemovalModal';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import EvictedItemsList from '../game-detection/EvictedItemsList';
import OrphanedDownloadsList from '../game-detection/OrphanedDownloadsList';
import DatasourcesManager from '../datasources/DatasourcesInfo';
import LogRemovalManager from '../log-processing/LogRemovalManager';
import CacheManager from '../cache/CacheManager';
import CacheSettings from '../cache/CacheSettings';
import CorruptionManager from '../cache/CorruptionManager';
import GameCacheDetector from '../game-detection/GameCacheDetector';
import {
  MANAGEMENT_STORAGE_KEYS,
  EVICTION_SETTINGS_CHANGED_EVENT,
  type EvictionSettingsChangedDetail
} from './managementStorageKeys';
import { getEvictedGames, getEvictedServices } from '../game-detection/cacheEntityFilters';
import { getGameUniqueId } from '../game-detection/gameUtils';
import { classifyGameFromCacheInfo } from '../game-detection/gameRemovalEntity';
import {
  CACHED_DETECTION_RELOAD_DELAY_MS,
  loadCachedDetectionSnapshot,
  type CacheRemovalTarget
} from '../game-detection/cacheDetectionData';
import {
  useCompletedRemovalPruning,
  useScheduledRemovalRefresh
} from '../game-detection/cacheRemovalHelpers';
import type { GameCacheInfo, ServiceCacheInfo, OrphanedDownloadGroup } from '../../../../types';
import { FAILED_TO_REMOVE_GAME_I18N_KEY } from '@contexts/notifications/constants';
import { getNginxReopenGate, getNginxReopenGateForEntities } from '@utils/nginxReopenAvailability';
import { isCardDiskActionBlocked, resolveCardNotice } from '@utils/cardDirectoryNotice';
import { detectionGameKey } from '@utils/gameDetection';
import { useSectionExpanded } from '@hooks/useSectionExpanded';

// Adapts the combined evicted selection set (prefixed keyspace) into the raw-keyed
// SelectionAdapter each list expects, translating keys through the given prefix.
function scopedSelection(selection: SelectionSet<string>, prefix: string): SelectionAdapter {
  return {
    isSelected: (key: string) => selection.isSelected(`${prefix}${key}`),
    onToggle: (key: string) => selection.toggle(`${prefix}${key}`),
    allSelected: (keys: string[]) =>
      keys.length > 0 && keys.every((k) => selection.isSelected(`${prefix}${k}`)),
    setMany: (keys: string[], selected: boolean) =>
      selection.setMany(
        keys.map((k) => `${prefix}${k}`),
        selected
      )
  };
}

interface StorageSectionProps {
  isAdmin: boolean;
  authMode: AuthMode;
  mockMode: boolean;
  gameCacheRefreshKey: number;
  highlightEviction?: boolean;
  highlightCacheScan?: boolean;
  highlightGameDetection?: boolean;
  onError: (message: string, error?: unknown) => void;
  onSuccess: (message: string) => void;
  onDataRefresh: () => void;
}

const StorageSectionContent: React.FC<StorageSectionProps> = ({
  isAdmin,
  authMode,
  mockMode,
  gameCacheRefreshKey,
  highlightEviction = false,
  highlightCacheScan = false,
  highlightGameDetection = false,
  onError,
  onSuccess,
  onDataRefresh
}) => {
  const { t } = useTranslation();
  const {
    logsReadOnly,
    cacheReadOnly,
    logsDiskFull,
    cacheDiskFull,
    logsExist,
    cacheExist,
    checkingPermissions,
    reload: reloadPermissions
  } = useDirectoryPermissionsContext();
  const { config } = useConfig();
  const datasources = config.dataSources;
  const [isRechecking, setIsRechecking] = useState(false);

  // Eviction Settings State
  const [evictionMode, setEvictionMode] = useState<string>('show');
  const [savedEvictionMode, setSavedEvictionMode] = useState<string>('show');
  const {
    mode: serverEvictionMode,
    loading: evictionLoading,
    error: evictionLoadError,
    reload: reloadEvictionMode,
    requestRef: evictionModeRequestRef
  } = useEvictionMode();
  const [evictionSaving, setEvictionSaving] = useState(false);
  const evictionSaveInFlightRef = useRef(false);
  const [showRemoveConfirm, setShowRemoveConfirm] = useState(false);
  const showRemoveConfirmRef = useRef(showRemoveConfirm);
  showRemoveConfirmRef.current = showRemoveConfirm;
  const [removeConfirmError, setRemoveConfirmError] = useState<FailureAttempt | null>(null);
  const [isStartingEvictionScan, setIsStartingEvictionScan] = useState(false);
  const evictionScanInFlightRef = useRef(false);
  const [resettingEvictions, setResettingEvictions] = useState(false);
  const isEvictionDirty = evictionMode !== savedEvictionMode;
  const isEvictionDirtyRef = useRef(isEvictionDirty);
  isEvictionDirtyRef.current = isEvictionDirty;

  const { addNotification } = useNotifications();
  const { notifyError } = useErrorHandler();

  // Local state for evicted items - same pattern as GameCacheDetector's games/services.
  // Items only disappear when explicitly filtered by notification completion.
  // StorageSection needs the FULL GameCacheInfo shape (depot_ids, sample_urls,
  // datasources) to render cards correctly, so we fetch directly from
  // /api/games/cached-detection instead of the slim dashboard batch context.
  const [evictedGames, setEvictedGames] = useState<GameCacheInfo[]>([]);
  const [evictedServices, setEvictedServices] = useState<ServiceCacheInfo[]>([]);
  const [evictedItemsLoading, setEvictedItemsLoading] = useState(true);
  const [evictedItemsError, setEvictedItemsError] = useState<string | null>(null);
  // A reload an event starts replaces the Retry's read, so Retry stays busy until the newest settles.
  const [evictedItemsRetrying, setEvictedItemsRetrying] = useState(false);
  const allEvictedNginxReopenGate = getNginxReopenGateForEntities(datasources, [
    ...evictedServices,
    ...evictedGames
  ]);
  const allEvictedNginxReopenMessage = allEvictedNginxReopenGate.messageKey
    ? t(allEvictedNginxReopenGate.messageKey)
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
    nginxReopenGate: allEvictedNginxReopenGate
  };
  const diskActionBlocked = isCardDiskActionBlocked(
    directoryNoticeConditions,
    directoryNoticeLiveState
  );

  const isAnyEvictedRemovalRunning = useCacheRemovalActive();
  const isAnyEvictedRemovalRunningRef = useRef(isAnyEvictedRemovalRunning);
  isAnyEvictedRemovalRunningRef.current = isAnyEvictedRemovalRunning;
  // Eviction removal can span cache roots, so every enabled datasource needs one resolved
  // cache-key scheme before these actions are safe.
  const { available: diskObjectsAvailable, denialMessage: diskObjectDenialMessage } =
    useDiskObjectCapability();
  const scanGate = useCacheScanBlocked();

  // Managed setTimeout for post-SignalR eviction refetch; cancels on unmount.
  const scheduleEvictedItemsRefresh = useTimeoutCallback(CACHED_DETECTION_RELOAD_DELAY_MS);
  const scheduleRemovalRefresh = useScheduledRemovalRefresh();

  // Fetch full detection data (fat shape) for evicted items rendering. Only the very first
  // call shows the loading skeleton - later calls are silent background refreshes (post-removal,
  // post-scan) that should update the list in place rather than blanking it back to a skeleton.
  const hasLoadedEvictedItemsRef = useRef(false);
  // The refresh-key effect, the scan and removal completions and the reconnect read can overlap;
  // only the newest one writes.
  const evictedItemsRequestRef = useRef(0);
  const fetchEvictedItems = useCallback(
    async (changedAt?: number) => {
      const request = ++evictedItemsRequestRef.current;
      // The generated detection carries no evicted entries, so mock mode has an empty list to show
      // and no reason to ask the server for a real one.
      if (mockMode) {
        setEvictedGames([]);
        setEvictedServices([]);
        setEvictedItemsError(null);
        hasLoadedEvictedItemsRef.current = true;
        setEvictedItemsLoading(false);
        setEvictedItemsRetrying(false);
        return;
      }
      if (!hasLoadedEvictedItemsRef.current) {
        setEvictedItemsLoading(true);
      }
      try {
        const snapshot = await loadCachedDetectionSnapshot(changedAt);
        if (request !== evictedItemsRequestRef.current) return;
        const games = getEvictedGames(snapshot.games);
        const services = getEvictedServices(snapshot.services);
        setEvictedGames(games);
        setEvictedServices(services);
        setEvictedItemsError(null);
      } catch (err) {
        if (request !== evictedItemsRequestRef.current) return;
        // The Evicted Items section shows this failure in its own box; the silent line keeps the
        // console record.
        setEvictedItemsError(getErrorMessage(err));
        notifyError(t('management.storage.errors.fetchEvictedItems'), err, {
          silent: true,
          logLabel: 'Failed to fetch evicted items'
        });
      } finally {
        hasLoadedEvictedItemsRef.current = true;
        if (request === evictedItemsRequestRef.current) {
          setEvictedItemsLoading(false);
          setEvictedItemsRetrying(false);
        }
      }
    },
    [mockMode, notifyError, t]
  );

  // Sync from API when refresh key changes - but NOT during active removal, once the list was read
  useEffect(() => {
    if (isAnyEvictedRemovalRunning && hasLoadedEvictedItemsRef.current) return;
    // Also for the first read: one still out from a page that was left may hold what was true before
    // a change this page never heard of.
    void fetchEvictedItems(performance.now());
  }, [fetchEvictedItems, gameCacheRefreshKey, isAnyEvictedRemovalRunning]);

  // StorageSection owns independent evictedGames/evictedServices state from
  // GameCacheDetector, so the GameCacheDetector SignalR listener does not
  // refresh this list. Without a listener here, an eviction scan that flips
  // Downloads.IsEvicted would update the DB (and evicted_downloads_count on
  // the detection response), but the Evicted Items card would keep showing
  // whatever it loaded at mount - hence "14 newly evicted" in the logs with
  // no visible UI change. A successful cache clear now performs trusted eviction
  // reconciliation too, so refetch on clear / scan / detection completion.
  const { on, off, isConnected } = useSignalR();
  useEffect(() => {
    // Also bound to CacheClearingComplete, whose payload carries no status; the check reads it
    // as undefined and lets a real clear through.
    const handleScanDone = (event: { status?: OperationStatus }) => {
      if (isSkippedRun(event) || isAnyEvictedRemovalRunning) return;
      // Small delay so the backend finishes its post-scan recovery + cache
      // invalidation before we refetch. The hook owns cleanup on unmount.
      const changedAt = performance.now();
      scheduleEvictedItemsRefresh(() => void fetchEvictedItems(changedAt));
    };
    on('CacheClearingComplete', handleScanDone);
    on('EvictionScanComplete', handleScanDone);
    on('GameDetectionComplete', handleScanDone);
    return () => {
      off('CacheClearingComplete', handleScanDone);
      off('EvictionScanComplete', handleScanDone);
      off('GameDetectionComplete', handleScanDone);
    };
  }, [on, off, fetchEvictedItems, isAnyEvictedRemovalRunning, scheduleEvictedItemsRefresh]);

  // The cache repair those jobs owe can change the evicted items after their Complete events. The
  // repair of a canceled removal marks the files it already deleted as evicted, and the repair of a
  // stopped eviction removal finishes removing the evicted items it had started on.
  useRepairEnd(
    [
      'cache_clearing',
      'cache_repair',
      'eviction_scan',
      'game_detection',
      'game_removal',
      'service_removal',
      'eviction_removal',
      'corruption_removal'
    ],
    () => {
      if (isAnyEvictedRemovalRunning) return;
      const changedAt = performance.now();
      scheduleEvictedItemsRefresh(() => void fetchEvictedItems(changedAt));
    }
  );

  // Track the eviction target so we know which item to filter on eviction_removal completion
  const removalTargetRef = useRef<CacheRemovalTarget | null>(null);

  // A read out when a removal ends holds the removed entry; the prune drops it and ends the
  // loading, Retry and failure that read would have ended. Re-schedule a reload when no removal
  // is running so a read started right before the terminal event is not dropped with nothing
  // behind it, and also while another removal runs when the dropped read was the first one.
  const dropOlderEvictedReads = useCallback(() => {
    evictedItemsRequestRef.current += 1;
    setEvictedItemsLoading(false);
    setEvictedItemsRetrying(false);
    setEvictedItemsError(null);
    if (!isAnyEvictedRemovalRunningRef.current || !hasLoadedEvictedItemsRef.current) {
      const changedAt = performance.now();
      scheduleEvictedItemsRefresh(() => void fetchEvictedItems(changedAt));
    }
  }, [fetchEvictedItems, scheduleEvictedItemsRefresh]);

  // Remove evicted items from local state when the server reports the removal done
  useCompletedRemovalPruning({
    setGames: setEvictedGames,
    setServices: setEvictedServices,
    removalTargetRef,
    dropOlderReads: dropOlderEvictedReads
  });

  // Evicted removal state (migrated from GameCacheDetector)
  const [evictedTarget, setEvictedTarget] = useState<GameCacheInfo | ServiceCacheInfo | null>(null);
  // The dialog closes when `evictedTarget` clears; the held copy keeps its text on screen while
  // it fades.
  const shownEvicted = useHeldValue(evictedTarget);
  const [evictedConfirming, setEvictedConfirming] = useState(false);
  const [evictedError, setEvictedError] = useState<FailureAttempt | null>(null);
  const shownEvictedCount = shownEvicted?.evicted_downloads_count ?? 0;
  const shownEvictedBytes = shownEvicted?.evicted_bytes ?? 0;

  // Both handlers route to the same evicted-records removal whatever is_evicted says. A row
  // flagged fully evicted is not proof its files are gone: the flag and the file count come from
  // the last detection scan, and a stale pair once sent a "0 files" row down the full cache wipe.
  // This panel removes records; deleting cached files is the Game Cache Detection list's job.
  const handleEvictedGameRemoveClick = (game: GameCacheInfo) => {
    if (!isAdmin) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('common.fullAuthRequired'),
        details: { notificationType: 'error' }
      });
      return;
    }
    setEvictedError(null);
    setEvictedTarget(game);
  };

  const handleEvictedServiceRemoveClick = (service: ServiceCacheInfo) => {
    if (!isAdmin) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('common.fullAuthRequired'),
        details: { notificationType: 'error' }
      });
      return;
    }
    setEvictedError(null);
    setEvictedTarget(service);
  };

  // "Remove All evicted" is ONE batched backend operation (single access.log
  // rewrite covering every evicted entity + one DB transaction + one disk-summary
  // refresh) — not a per-entity loop. Progress, cancel, and page-refresh recovery
  // flow through the standard eviction_removal notification (bulk scope), so this
  // component only kicks the operation off. Post-run refreshes are event-driven:
  // EvictionRemovalComplete fires GameCacheDetector's listener (stats +
  // gameCacheRefreshKey bump), and the busy-flip of isAnyEvictedRemovalRunning
  // re-runs the fetchEvictedItems effect above.
  const [showRemoveAllConfirm, setShowRemoveAllConfirm] = useState(false);
  const [removeAllRunning, setRemoveAllRunning] = useState(false);
  const [removeAllEvictedError, setRemoveAllEvictedError] = useState<FailureAttempt | null>(null);
  const handleRemoveAllEvicted = useCallback(async () => {
    if (removeAllRunning) return;
    if (
      !isAdmin ||
      !allEvictedNginxReopenGate.available ||
      evictedServices.length + evictedGames.length === 0
    ) {
      setShowRemoveAllConfirm(false);
      return;
    }

    setRemoveAllRunning(true);
    try {
      // The server's run row opens the eviction_removal card. The dialog closes only once the
      // server accepts; a refusal stays inside it with its reason.
      await ApiService.removeAllEvicted();
      setShowRemoveAllConfirm(false);
    } catch (err: unknown) {
      setRemoveAllEvictedError(failedAttempt(getChangeErrorMessage(err)));
    } finally {
      // The eviction_removal run owns busy-tracking from here
      // (isAnyEvictedRemovalRunning); the local flag only covers the kick-off.
      setRemoveAllRunning(false);
    }
  }, [
    allEvictedNginxReopenGate.available,
    evictedGames.length,
    evictedServices.length,
    isAdmin,
    removeAllRunning
  ]);

  // The dialog closes only once the server accepts the removal; a refusal stays inside it with its
  // reason, and the removal's card shows the progress from there.
  const confirmEvictedRemoval = async () => {
    if (!evictedTarget || evictedConfirming) return;

    const target = evictedTarget;
    setEvictedConfirming(true);
    try {
      if ('service_name' in target) {
        removalTargetRef.current = { serviceName: target.service_name };
        await ApiService.removeEvictedForService(target.service_name);
      } else {
        const classified = classifyGameFromCacheInfo(target);
        if (classified.kind === 'epicGame' && !target.epic_app_id) {
          setEvictedError(failedAttempt(t(FAILED_TO_REMOVE_GAME_I18N_KEY)));
          return;
        }
        removalTargetRef.current =
          classified.kind === 'epicGame'
            ? { epicAppId: target.epic_app_id ?? undefined }
            : classified.kind === 'namedGame'
              ? {
                  serviceName: classified.service,
                  gameKey: classified.gameKey ?? undefined
                }
              : { steamAppId: target.steam_app_id };
        if (classified.kind === 'epicGame') {
          await ApiService.removeEvictedForEpicGame(target.epic_app_id!);
        } else if (classified.kind === 'namedGame') {
          await ApiService.removeEvictedForNamedGame(
            target.service!,
            target.game_name,
            classified.gameKey
          );
        } else {
          await ApiService.removeEvictedForGame(target.steam_app_id);
        }
      }
      setEvictedTarget((current) => (current === target ? null : current));
      scheduleRemovalRefresh(onDataRefresh);
    } catch (err: unknown) {
      // No removal started, so no completion will prune this target.
      removalTargetRef.current = null;
      setEvictedError(failedAttempt(getChangeErrorMessage(err)));
    } finally {
      setEvictedConfirming(false);
    }
  };

  // A canceling scan still holds the button: it stays busy until the run has ended.
  const isEvictionScanNotificationRunning = useOperationBusy({
    types: ['eviction_scan'],
    status: ['running', 'queued', 'canceling']
  });
  const isEvictionRemovalRunning = useOperationBusy({
    types: ['eviction_removal'],
    status: ['running', 'queued', 'canceling']
  });
  // Wait-queue model: an eviction REMOVAL no longer disables the scan button (the scan
  // queues behind it - purple card feedback). Same-op only: scan already running or the
  // kick-off request in flight.
  const isEvictionScanRunning = isEvictionScanNotificationRunning || isStartingEvictionScan;
  // The server refuses an orphan removal for the whole time an unmapped removal runs or is being
  // stopped.
  const isUnmappedRemovalRunning = useOperationBusy({
    types: ['unmapped_file_removal'],
    status: ['running', 'canceling']
  });
  const unmappedRemovalReason = isUnmappedRemovalRunning
    ? t('management.storage.unmappedRemovalRunning')
    : '';

  const [evictedDataExpanded, setEvictedDataExpanded] = useSectionExpanded(
    MANAGEMENT_STORAGE_KEYS.EVICTED_DATA_EXPANDED,
    false
  );
  useAccordionGroupItem('storage-eviction', evictedDataExpanded, () =>
    setEvictedDataExpanded((prev) => !prev)
  );

  const [evictionSettingsExpanded, setEvictionSettingsExpanded] = useSectionExpanded(
    MANAGEMENT_STORAGE_KEYS.EVICTION_SETTINGS_EXPANDED,
    true
  );
  useAccordionGroupItem('storage-eviction-settings', evictionSettingsExpanded, () =>
    setEvictionSettingsExpanded((prev) => !prev)
  );

  const [evictedItemsExpanded, setEvictedItemsExpanded] = useSectionExpanded(
    MANAGEMENT_STORAGE_KEYS.EVICTED_ITEMS_EXPANDED,
    true
  );
  useAccordionGroupItem('storage-evicted-items', evictedItemsExpanded, () =>
    setEvictedItemsExpanded((prev) => !prev)
  );

  const [orphanedDownloadsExpanded, setOrphanedDownloadsExpanded] = useSectionExpanded(
    MANAGEMENT_STORAGE_KEYS.ORPHANED_DOWNLOADS_EXPANDED,
    false
  );
  useAccordionGroupItem('storage-orphaned-downloads', orphanedDownloadsExpanded, () =>
    setOrphanedDownloadsExpanded((prev) => !prev)
  );

  // Download records the eviction scan can never verify: no log entries back them, so it neither
  // flags nor removes them. Listed for the user to remove by choice, keyed by the group key the
  // server builds.
  const [orphanedGroups, setOrphanedGroups] = useState<OrphanedDownloadGroup[]>([]);
  const [orphanedLoading, setOrphanedLoading] = useState(true);
  const [orphanedLoadError, setOrphanedLoadError] = useState<string | null>(null);
  // A reload an event starts replaces the Retry's read, so Retry stays busy until the newest settles.
  const [orphanedRetrying, setOrphanedRetrying] = useState(false);
  const [removingOrphaned, setRemovingOrphaned] = useState(false);
  const [confirmRemoveOrphaned, setConfirmRemoveOrphaned] = useState(false);
  const [removeOrphanedError, setRemoveOrphanedError] = useState<FailureAttempt | null>(null);
  const orphanedSelection: SelectionSet<string> = useSelectionSet<string>();

  // Kick-off flag for the "Remove Selected" evicted batch, kept separate from the
  // "Remove All" kick-off flag so a selected run does not spin the Remove All button.
  const [removeSelectedEvictedRunning, setRemoveSelectedEvictedRunning] = useState(false);

  // Client-only multi-select for the combined evicted games + services list.
  // ONE set covers both kinds via collision-safe prefixes ('svc::' service_name,
  // 'game::' getGameUniqueId) so a single "Remove Selected" removes any mix.
  const evictedSelection: SelectionSet<string> = useSelectionSet<string>();
  const { runEvictedRemoval, isEvictedRemovalRunning } = useBulkRemoval();
  const [confirmRemoveSelectedEvicted, setConfirmRemoveSelectedEvicted] = useState(false);

  // Selected items derived from the current evicted lists so a stale key never
  // contributes to the count or the batch (the prune effect below is hygiene).
  const selectedEvictedServices = useMemo(
    () => evictedServices.filter((s) => evictedSelection.isSelected(`svc::${s.service_name}`)),
    [evictedServices, evictedSelection]
  );
  const selectedEvictedGames = useMemo(
    () => evictedGames.filter((g) => evictedSelection.isSelected(`game::${getGameUniqueId(g)}`)),
    [evictedGames, evictedSelection]
  );
  const selectedEvictedCount = selectedEvictedServices.length + selectedEvictedGames.length;
  const selectedEvictedNginxReopenGate = getNginxReopenGateForEntities(datasources, [
    ...selectedEvictedServices,
    ...selectedEvictedGames
  ]);
  const selectedEvictedNginxReopenMessage = selectedEvictedNginxReopenGate.messageKey
    ? t(selectedEvictedNginxReopenGate.messageKey)
    : '';

  // Prune selection keys that dropped out of the evicted lists on refresh (plan §6).
  const evictedKeySignature = [
    ...evictedServices.map((s) => `svc::${s.service_name}`),
    ...evictedGames.map((g) => `game::${getGameUniqueId(g)}`)
  ].join('|');
  useEffect(() => {
    const valid = new Set([
      ...evictedServices.map((s) => `svc::${s.service_name}`),
      ...evictedGames.map((g) => `game::${getGameUniqueId(g)}`)
    ]);
    const stale = [...evictedSelection.selected].filter((k) => !valid.has(k));
    if (stale.length > 0) evictedSelection.setMany(stale, false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [evictedKeySignature]);

  // Prefixed adapters: CacheEntityList keys rows by raw service_name /
  // getGameUniqueId, so translate to the combined set's prefixed keyspace.
  const evictedServicesSelectionProp = useMemo(
    () => scopedSelection(evictedSelection, 'svc::'),
    [evictedSelection]
  );
  const evictedGamesSelectionProp = useMemo(
    () => scopedSelection(evictedSelection, 'game::'),
    [evictedSelection]
  );

  const handleRemoveSelectedEvicted = useCallback(async () => {
    setConfirmRemoveSelectedEvicted(false);
    if (!isAdmin || !selectedEvictedNginxReopenGate.available) return;
    const items: EvictedQueueEntry[] = [
      ...selectedEvictedServices.map((service) => ({ kind: 'service' as const, service })),
      ...selectedEvictedGames.map((game) => ({ kind: 'game' as const, game }))
    ];
    if (items.length === 0) return;
    await runEvictedRemoval(items, {
      onRunningChange: setRemoveSelectedEvictedRunning,
      onSettled: () => {
        evictedSelection.clear();
        onDataRefresh();
      }
    });
  }, [
    isAdmin,
    selectedEvictedServices,
    selectedEvictedGames,
    runEvictedRemoval,
    evictedSelection,
    onDataRefresh,
    selectedEvictedNginxReopenGate.available
  ]);

  const selectedOrphanedGroups = useMemo(
    () => orphanedGroups.filter((group) => orphanedSelection.isSelected(group.key)),
    [orphanedGroups, orphanedSelection]
  );
  const selectedOrphanedCount = selectedOrphanedGroups.length;
  const selectedOrphanedRecordCount = selectedOrphanedGroups.reduce(
    (total, group) => total + group.downloadCount,
    0
  );

  const orphanedSelectionProp: SelectionAdapter = useMemo(
    () => ({
      isSelected: orphanedSelection.isSelected,
      onToggle: orphanedSelection.toggle,
      setMany: orphanedSelection.setMany
    }),
    [orphanedSelection]
  );

  // The id moves forward for every fetch and when these effects clean up. A response,
  // error, or loading write from an older id is dropped, including one that finishes after
  // unmount. A failed current fetch keeps the rows already shown.
  const orphanedFetchIdRef = useRef(0);

  const fetchOrphanedDownloads = useCallback(
    async (signal?: AbortSignal) => {
      const fetchId = ++orphanedFetchIdRef.current;
      const isCurrentFetch = () => fetchId === orphanedFetchIdRef.current;
      if (mockMode) {
        if (isCurrentFetch()) {
          setOrphanedLoading(false);
          setOrphanedLoadError(null);
          setOrphanedRetrying(false);
        }
        return;
      }
      try {
        const response = await ApiService.getOrphanedDownloads(signal);
        if (!isCurrentFetch()) return;
        setOrphanedGroups(response.groups);
        setOrphanedLoadError(null);
      } catch (err: unknown) {
        if (!isCurrentFetch() || isAbortError(err)) return;
        setOrphanedLoadError(getErrorMessage(err));
      } finally {
        if (isCurrentFetch()) {
          setOrphanedLoading(false);
          setOrphanedRetrying(false);
        }
      }
    },
    [mockMode]
  );

  useEffect(() => {
    const controller = new AbortController();
    void fetchOrphanedDownloads(controller.signal);
    return () => {
      orphanedFetchIdRef.current += 1;
      controller.abort();
    };
  }, [fetchOrphanedDownloads]);

  // A scan, log removal, or completed log import can change which records still have history
  // behind them. Interactive imports emit LogProcessingComplete; silent imports and mapping
  // follow-ups emit DownloadsRefresh.
  useEffect(() => {
    const handleRefreshed = () => void fetchOrphanedDownloads();
    on('EvictionScanComplete', handleRefreshed);
    on('LogRemovalComplete', handleRefreshed);
    on('LogProcessingComplete', handleRefreshed);
    on('DownloadsRefresh', handleRefreshed);
    return () => {
      orphanedFetchIdRef.current += 1;
      off('EvictionScanComplete', handleRefreshed);
      off('LogRemovalComplete', handleRefreshed);
      off('LogProcessingComplete', handleRefreshed);
      off('DownloadsRefresh', handleRefreshed);
    };
  }, [on, off, fetchOrphanedDownloads]);

  const handleRemoveSelectedOrphaned = useCallback(async () => {
    if (!isAdmin || selectedOrphanedGroups.length === 0) return;
    setRemovingOrphaned(true);
    try {
      const ids = selectedOrphanedGroups.flatMap((group) => group.downloadIds);
      const result = await ApiService.removeOrphanedDownloads(ids);
      setConfirmRemoveOrphaned(false);
      orphanedSelection.clear();
      await fetchOrphanedDownloads();
      onSuccess(
        t('management.sections.data.orphanedDownloadsRemoveSuccess', { count: result.removed })
      );
      onDataRefresh();
    } catch (err: unknown) {
      // The dialog stays open, so the failure shows beside the removal the person confirmed.
      setRemoveOrphanedError(failedAttempt(getChangeErrorMessage(err)));
    } finally {
      setRemovingOrphaned(false);
    }
  }, [
    isAdmin,
    selectedOrphanedGroups,
    orphanedSelection,
    fetchOrphanedDownloads,
    onSuccess,
    onDataRefresh,
    t
  ]);

  const evictionAllExpanded =
    evictionSettingsExpanded && evictedItemsExpanded && orphanedDownloadsExpanded;

  const handleEvictionExpandCollapseAll = () => {
    const next = !evictionAllExpanded;
    setEvictionSettingsExpanded(next);
    setEvictedItemsExpanded(next);
    setOrphanedDownloadsExpanded(next);
  };

  // The server's mode is the saved mode. It replaces the radio too, unless the admin holds an
  // unsaved pick; during a save it always does, since a push that lands then carries the mode the
  // server ended on. Mock mode has no stored mode, so the defaults stand. The pick and the save
  // are read through refs, so starting or ending a save rewrites nothing.
  useEffect(() => {
    if (serverEvictionMode === null) return;
    setSavedEvictionMode(serverEvictionMode);
    if (!isEvictionDirtyRef.current || evictionSaveInFlightRef.current) {
      setEvictionMode(serverEvictionMode);
    }
  }, [serverEvictionMode]);

  const performEvictionSave = async (fromConfirmModal = false): Promise<boolean> => {
    if (evictionSaveInFlightRef.current) return false;
    evictionSaveInFlightRef.current = true;
    setEvictionSaving(true);
    try {
      // Read before this card raises its own event below, which the hook counts like a push.
      const pushesBefore = evictionModeRequestRef.current;
      const response = await ApiService.updateEvictionSettings(evictionMode);
      // A push that landed meanwhile already set both modes; this answer may be older than it.
      if (evictionModeRequestRef.current === pushesBefore) {
        setEvictionMode(response.evictedDataMode);
        const detail: EvictionSettingsChangedDetail = {
          evictedDataMode: response.evictedDataMode
        };
        window.dispatchEvent(
          new CustomEvent<EvictionSettingsChangedDetail>(EVICTION_SETTINGS_CHANGED_EVENT, {
            detail
          })
        );
      }
      onSuccess(t('management.sections.data.evictionSaveSuccess'));
      onDataRefresh();
      return true;
    } catch (err: unknown) {
      console.error('Failed to save eviction settings:', err);
      if (fromConfirmModal && showRemoveConfirmRef.current) {
        setRemoveConfirmError(failedAttempt(getChangeErrorMessage(err)));
      } else if (isTimeoutError(err)) {
        onError(t('common.errors.changeNoAnswer'));
      } else {
        onError(t('management.sections.data.evictionSaveError'), err);
      }
      return false;
    } finally {
      evictionSaveInFlightRef.current = false;
      setEvictionSaving(false);
    }
  };

  const handleSaveEviction = async () => {
    if (evictionMode === 'remove' && savedEvictionMode !== 'remove') {
      setRemoveConfirmError(null);
      setShowRemoveConfirm(true);
      return;
    }
    await performEvictionSave();
  };

  const handleConfirmRemove = async () => {
    const saved = await performEvictionSave(true);
    if (saved) {
      setShowRemoveConfirm(false);
    }
  };

  // A dropped socket can swallow a scan/clear completion event; refresh the data when the
  // connection returns.
  useReconnectRefetch(isConnected, () => {
    if (!isAnyEvictedRemovalRunning) void fetchEvictedItems(performance.now());
    void fetchOrphanedDownloads();
  });

  const handleStartEvictionScan = async () => {
    if (evictionScanInFlightRef.current) return;
    evictionScanInFlightRef.current = true;
    setIsStartingEvictionScan(true);

    try {
      // The server's run row opens the scan's card and keeps the button busy until it ends.
      await ApiService.startEvictionScan();
    } catch (err: unknown) {
      if (isTimeoutError(err)) onError(t('common.errors.changeNoAnswer'));
      else if (!isAbortError(err))
        onError(t('management.sections.data.evictionScanStartFailed'), err);
    } finally {
      evictionScanInFlightRef.current = false;
      setIsStartingEvictionScan(false);
    }
  };

  const handleResetEvictions = async () => {
    setResettingEvictions(true);
    try {
      const result = await ApiService.resetEvictions();
      onSuccess(
        t('management.sections.data.resetEvictionsSuccess', {
          count: result.reset
        })
      );
      onDataRefresh();
    } catch (err: unknown) {
      if (isTimeoutError(err)) onError(t('common.errors.changeNoAnswer'));
      else onError(t('management.sections.data.resetEvictionsFailed'), err);
    } finally {
      setResettingEvictions(false);
    }
  };

  const handleRecheckPermissions = async () => {
    setIsRechecking(true);
    try {
      await reloadPermissions();
    } finally {
      setIsRechecking(false);
    }
  };

  // Only show the recheck button when at least one directory is read-only or full
  const hasPermissionIssues = logsReadOnly || cacheReadOnly || logsDiskFull || cacheDiskFull;

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.sections.data.help.evictedCacheTitle')}>
        {t('management.sections.data.evictedCacheSummary')}
      </HelpSection>
      {/* This scan is download-driven, so a file nothing claims never enters its loop. Saying so
          here stops it reading as a gap, and points at the scan that does cover that case. */}
      <HelpSection title={t('management.sections.data.help.evictedVsOthersTitle')} variant="subtle">
        {t('management.sections.data.help.evictedVsOthers')}
      </HelpSection>
    </HelpPopover>
  );

  return (
    <TabPanel tabId="storage">
      {/* Recheck-permissions action. Only rendered when a directory is read-only or full -
          otherwise this wrapper left an empty margin-box above the first group header, so
          Storage sat lower than the other sections. */}
      {hasPermissionIssues && (
        <div className="mb-4 sm:mb-6">
          <div className="flex flex-wrap items-center justify-end gap-3">
            <Button
              variant="filled"
              color="secondary"
              size="md"
              onClick={handleRecheckPermissions}
              loading={isRechecking}
            >
              {t('management.sections.storage.recheckPermissions')}
            </Button>
          </div>
        </div>
      )}

      {/* Each directory or nginx problem is told once here for every card on this tab; the cards
          still disable the actions it blocks. */}
      <CardDirectoryNotice
        notice={resolveCardNotice(
          { cacheWrite: true, cacheRead: false, logsWrite: false, nginx: false },
          directoryNoticeLiveState
        )}
      />
      <CardDirectoryNotice
        notice={resolveCardNotice(
          { cacheWrite: false, cacheRead: false, logsWrite: true, nginx: false },
          directoryNoticeLiveState
        )}
      />
      <CardDirectoryNotice
        notice={resolveCardNotice(
          { cacheWrite: false, cacheRead: false, logsWrite: false, nginx: true },
          { ...directoryNoticeLiveState, nginxReopenGate: getNginxReopenGate(datasources) }
        )}
      />

      {/* ==================== LOG OPERATIONS ==================== */}
      <div className="mb-6 sm:mb-8">
        <GroupHeading
          label={t('management.sections.storage.logOperations')}
          actions={<AccordionGroupToggle />}
        />

        <div className="space-y-4">
          {/* Log Processing */}
          <DatasourcesManager
            isAdmin={isAdmin}
            mockMode={mockMode}
            onError={onError}
            onSuccess={onSuccess}
            onDataRefresh={onDataRefresh}
          />

          {/* Log Removal */}
          <LogRemovalManager authMode={authMode} mockMode={mockMode} onError={onError} />
        </div>
      </div>

      {/* ==================== CACHE OPERATIONS ==================== */}
      <div>
        <GroupHeading label={t('management.sections.storage.cacheOperations')} />

        <div className="space-y-4">
          <CacheSettings authMode={authMode} mockMode={mockMode} onError={onError} />

          {/* Cache Clearing. HighlightGlow scrolls to and glows this card when the user jumps
            here from the dashboard's stale Cache Files chip, which this card's scan refreshes. */}
          <HighlightGlow enabled={highlightCacheScan} scrollIntoView>
            <CacheManager
              isAdmin={isAdmin}
              authMode={authMode}
              mockMode={mockMode}
              onError={onError}
              onSuccess={onSuccess}
            />
          </HighlightGlow>

          {/* Corruption Detection */}
          <CorruptionManager authMode={authMode} mockMode={mockMode} onError={onError} />

          {/* Game Detection. Refreshes both the Games on Disk and Services on Disk cards, so the
            stale chip on either of them jumps here. */}
          <HighlightGlow enabled={highlightGameDetection} scrollIntoView>
            <GameCacheDetector
              mockMode={mockMode}
              isAdmin={isAdmin}
              onDataRefresh={onDataRefresh}
              refreshKey={gameCacheRefreshKey}
            />
          </HighlightGlow>

          {/* Eviction Detection and Removal (outer card with two inner sub-accordions: settings + items).
            HighlightGlow scrolls to and glows this card when the user jumps here from the
            Eviction Scan schedule card. */}
          <HighlightGlow enabled={highlightEviction} scrollIntoView>
            <AccordionSection
              title={t('management.sections.data.evictedCacheData')}
              shortTitle={t('management.sections.data.evictedCacheDataShort')}
              titleAccessory={helpAccessory}
              icon={Archive}
              isExpanded={evictedDataExpanded}
              onToggle={() => setEvictedDataExpanded((prev) => !prev)}
              badge={
                <SectionHeaderActions>
                  {(evictionLoadError !== null ||
                    evictedItemsError !== null ||
                    orphanedLoadError !== null) &&
                    !evictedDataExpanded && <SectionErrorChip />}
                  {selectedEvictedCount > 0 && (
                    <SectionHeaderChip variant="neutral" className="badge-count">
                      {selectedEvictedCount}
                    </SectionHeaderChip>
                  )}
                  <SectionActionsMenu label={t('management.actions.menuLabel')}>
                    {(close) => (
                      <>
                        <ActionMenuItem
                          icon={
                            evictionAllExpanded ? (
                              <ChevronsDownUp className="w-3.5 h-3.5" />
                            ) : (
                              <ChevronsUpDown className="w-3.5 h-3.5" />
                            )
                          }
                          disabled={!evictedDataExpanded}
                          onClick={() => {
                            handleEvictionExpandCollapseAll();
                            close();
                          }}
                        >
                          {evictionAllExpanded
                            ? t('management.gameDetection.collapseAll')
                            : t('management.gameDetection.expandAll')}
                        </ActionMenuItem>

                        {/* A scan started during a download waits on a card and starts by itself,
                            so the item stays clickable and the hover only says so. */}
                        <DisabledActionGate
                          disabled={mockMode}
                          reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                          label={t('management.sections.data.runEvictionScan')}
                          position="left"
                          className="block w-full"
                        >
                          <DiskObjectActionGate
                            available={!scanGate.blocked}
                            tooltip={t('management.sections.data.runEvictionScanWaitsForDownload')}
                            position="left"
                            className="block w-full"
                          >
                            <ActionMenuItem
                              icon={
                                isStartingEvictionScan ? (
                                  <LoadingSpinner inline size="xs" />
                                ) : (
                                  <Search className="w-3.5 h-3.5" />
                                )
                              }
                              disabled={isEvictionScanRunning || resettingEvictions || mockMode}
                              onClick={() => {
                                handleStartEvictionScan();
                                close();
                              }}
                            >
                              {t('management.sections.data.runEvictionScan')}
                            </ActionMenuItem>
                          </DiskObjectActionGate>
                        </DisabledActionGate>

                        <ActionMenuDivider />

                        <DisabledActionGate
                          disabled={mockMode}
                          reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                          label={t('management.sections.data.resetEvictions')}
                          position="left"
                          className="block w-full"
                        >
                          <ActionMenuDangerItem
                            icon={<RotateCcw className="w-3.5 h-3.5" />}
                            disabled={
                              resettingEvictions ||
                              isEvictionScanRunning ||
                              isEvictionRemovalRunning ||
                              mockMode
                            }
                            onClick={() => {
                              handleResetEvictions();
                              close();
                            }}
                          >
                            {t('management.sections.data.resetEvictions')}
                          </ActionMenuDangerItem>
                        </DisabledActionGate>

                        {isAdmin && (
                          <>
                            <DiskObjectActionGate
                              available={diskObjectsAvailable}
                              tooltip={diskObjectDenialMessage}
                              position="left"
                              className="block w-full"
                            >
                              <NginxReopenActionGate
                                available={selectedEvictedNginxReopenGate.available}
                                tooltip={selectedEvictedNginxReopenMessage}
                                position="left"
                                className="block w-full"
                              >
                                <ActionMenuDangerItem
                                  icon={<Trash2 className="w-3.5 h-3.5" />}
                                  disabled={
                                    selectedEvictedCount === 0 ||
                                    removeAllRunning ||
                                    removeSelectedEvictedRunning ||
                                    isEvictedRemovalRunning ||
                                    isAnyEvictedRemovalRunning ||
                                    diskActionBlocked ||
                                    checkingPermissions ||
                                    !diskObjectsAvailable ||
                                    !selectedEvictedNginxReopenGate.available
                                  }
                                  onClick={() => {
                                    setConfirmRemoveSelectedEvicted(true);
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
                                available={allEvictedNginxReopenGate.available}
                                tooltip={allEvictedNginxReopenMessage}
                                position="left"
                                className="block w-full"
                              >
                                <ActionMenuDangerItem
                                  icon={<Trash2 className="w-3.5 h-3.5" />}
                                  disabled={
                                    evictedGames.length + evictedServices.length === 0 ||
                                    removeAllRunning ||
                                    removeSelectedEvictedRunning ||
                                    isEvictionRemovalRunning ||
                                    isAnyEvictedRemovalRunning ||
                                    diskActionBlocked ||
                                    checkingPermissions ||
                                    !diskObjectsAvailable ||
                                    !allEvictedNginxReopenGate.available
                                  }
                                  onClick={() => {
                                    setRemoveAllEvictedError(null);
                                    setShowRemoveAllConfirm(true);
                                    close();
                                  }}
                                >
                                  {t('management.sections.data.evictionRemoveAll')}
                                </ActionMenuDangerItem>
                              </NginxReopenActionGate>
                            </DiskObjectActionGate>
                          </>
                        )}
                      </>
                    )}
                  </SectionActionsMenu>
                </SectionHeaderActions>
              }
            >
              <div className="space-y-4">
                {/* Sub-accordion 1: Eviction Scan & Settings */}
                <AccordionSection
                  title={t('management.sections.data.evictionSettingsHeading')}
                  icon={Sliders}
                  isExpanded={evictionSettingsExpanded}
                  onToggle={() => setEvictionSettingsExpanded((prev) => !prev)}
                  surface="well"
                  badge={
                    evictionLoadError !== null && !evictionSettingsExpanded && <SectionErrorChip />
                  }
                >
                  {evictionLoadError !== null ? (
                    <ErrorBlock
                      title={t('management.sections.data.evictionLoadError')}
                      message={evictionLoadError}
                      retryLabel={t('common.retry')}
                      onRetry={reloadEvictionMode}
                      retrying={evictionLoading}
                    />
                  ) : evictionLoading ? (
                    <LoadingState
                      message={t('management.sections.data.evictionLoadingSettings')}
                      shape="settings"
                    />
                  ) : (
                    <div className="space-y-3">
                      <div className="space-y-2">
                        {(['show', 'showClean', 'hide', 'remove'] as const).map((mode) => (
                          <label
                            key={mode}
                            className={`eviction-mode-option p-3 rounded-lg cursor-pointer flex items-start gap-3 transition duration-150${evictionMode === mode ? ' eviction-mode-option-selected' : ''}`}
                          >
                            <input
                              type="radio"
                              name="evictionMode"
                              value={mode}
                              checked={evictionMode === mode}
                              aria-disabled={evictionSaving || undefined}
                              onChange={() => {
                                if (!evictionSaveInFlightRef.current) setEvictionMode(mode);
                              }}
                              className="eviction-radio mt-1"
                            />
                            <div className="flex-1 min-w-0">
                              <div className="font-medium text-themed-primary">
                                {t(`management.sections.data.evictionModes.${mode}`)}
                              </div>
                              <div className="text-sm text-themed-secondary mt-1">
                                {t(`management.sections.data.evictionModes.${mode}Description`)}
                              </div>
                            </div>
                          </label>
                        ))}
                      </div>

                      <div className="flex justify-end pt-1">
                        <DisabledActionGate
                          disabled={mockMode}
                          reason={mockMode ? t('management.sections.settings.mockModeActive') : ''}
                          label={t('management.sections.clients.saveChanges')}
                          className="block w-full sm:w-40"
                        >
                          <Button
                            onClick={handleSaveEviction}
                            variant="filled"
                            color="primary"
                            disabled={!isEvictionDirty || mockMode}
                            loading={evictionSaving}
                            className="w-full"
                          >
                            {t('management.sections.clients.saveChanges')}
                          </Button>
                        </DisabledActionGate>
                      </div>
                    </div>
                  )}
                </AccordionSection>

                {/* Sub-accordion 2: Evicted Items */}
                <AccordionSection
                  title={t('management.sections.data.evictedItemsHeading')}
                  count={
                    evictedGames.length + evictedServices.length > 0
                      ? evictedGames.length + evictedServices.length
                      : undefined
                  }
                  surface="well"
                  icon={Database}
                  isExpanded={evictedItemsExpanded}
                  onToggle={() => setEvictedItemsExpanded((prev) => !prev)}
                  badge={
                    evictedItemsError !== null && !evictedItemsExpanded && <SectionErrorChip />
                  }
                >
                  {/* No spacing wrapper: the section body hides itself only when nothing renders
                      in it, and this box renders nothing under the connection banner. */}
                  <>
                    {evictedItemsError !== null && (
                      <ErrorBlock
                        title={t('management.storage.errors.fetchEvictedItems')}
                        message={evictedItemsError}
                        retryLabel={t('common.retry')}
                        onRetry={() => {
                          setEvictedItemsRetrying(true);
                          return fetchEvictedItems();
                        }}
                        retrying={evictedItemsRetrying}
                        className={
                          evictedGames.length + evictedServices.length > 0 ? 'mb-3' : undefined
                        }
                      />
                    )}
                    {(evictedItemsError === null ||
                      evictedGames.length + evictedServices.length > 0) && (
                      <EvictedItemsList
                        games={evictedGames}
                        services={evictedServices}
                        isAdmin={isAdmin}
                        datasourceConfigs={datasources}
                        onRemoveGame={handleEvictedGameRemoveClick}
                        onRemoveService={handleEvictedServiceRemoveClick}
                        diskActionBlocked={diskActionBlocked}
                        servicesSelection={evictedServicesSelectionProp}
                        gamesSelection={evictedGamesSelectionProp}
                        loading={evictedItemsLoading}
                      />
                    )}
                  </>
                </AccordionSection>

                {/* Sub-accordion 3: records the scan cannot verify, removed by choice */}
                <AccordionSection
                  title={t('management.sections.data.orphanedDownloadsHeading')}
                  count={orphanedGroups.length > 0 ? orphanedGroups.length : undefined}
                  surface="well"
                  icon={FileQuestion}
                  isExpanded={orphanedDownloadsExpanded}
                  onToggle={() => setOrphanedDownloadsExpanded((prev) => !prev)}
                  badge={
                    orphanedLoadError !== null && !orphanedDownloadsExpanded && <SectionErrorChip />
                  }
                >
                  <div className="space-y-3">
                    <p className="text-sm text-themed-secondary">
                      {t('management.sections.data.orphanedDownloadsHelp')}
                    </p>
                    {orphanedLoadError !== null && (
                      <ErrorBlock
                        title={t('management.sections.data.orphanedDownloadsLoadError')}
                        message={orphanedLoadError}
                        retryLabel={t('common.retry')}
                        onRetry={() => {
                          setOrphanedRetrying(true);
                          return fetchOrphanedDownloads();
                        }}
                        retrying={orphanedRetrying}
                      />
                    )}
                    {(orphanedLoadError === null || orphanedGroups.length > 0) && (
                      <OrphanedDownloadsList
                        groups={orphanedGroups}
                        isAdmin={isAdmin}
                        loading={orphanedLoading}
                        selection={orphanedSelectionProp}
                      />
                    )}
                    {isAdmin && selectedOrphanedCount > 0 && (
                      <div className="flex justify-end">
                        <DisabledActionGate
                          disabled={isUnmappedRemovalRunning}
                          reason={unmappedRemovalReason}
                          label={t('management.sections.data.orphanedDownloadsRemoveSelected', {
                            count: selectedOrphanedCount
                          })}
                        >
                          <Button
                            onClick={() => {
                              setRemoveOrphanedError(null);
                              setConfirmRemoveOrphaned(true);
                            }}
                            variant="filled"
                            color="red"
                            loading={removingOrphaned}
                            disabled={isUnmappedRemovalRunning}
                          >
                            {t('management.sections.data.orphanedDownloadsRemoveSelected', {
                              count: selectedOrphanedCount
                            })}
                          </Button>
                        </DisabledActionGate>
                      </div>
                    )}
                  </div>
                </AccordionSection>
              </div>
            </AccordionSection>
          </HighlightGlow>
        </div>
      </div>

      {/* Eviction Remove Confirmation Modal */}
      <ConfirmationModal
        opened={showRemoveConfirm}
        onClose={() => setShowRemoveConfirm(false)}
        onConfirm={handleConfirmRemove}
        title={t('management.sections.data.evictionRemoveConfirmTitle')}
        confirmLabel={t('management.sections.data.evictionRemoveConfirmButton')}
        loading={evictionSaving}
      >
        <p className="text-themed-secondary">
          {t('management.sections.data.evictionRemoveConfirmMessage')}
        </p>
        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('management.sections.data.evictionRemoveConfirmWarning')}</p>
        </Alert>
        {removeConfirmError !== null && (
          <Alert
            color="error"
            title={t('management.sections.data.evictionSaveError')}
            key={removeConfirmError.attempt}
          >
            {removeConfirmError.text}
          </Alert>
        )}
      </ConfirmationModal>

      {/* Orphaned Download Records Confirmation Modal */}
      <ConfirmationModal
        opened={confirmRemoveOrphaned}
        onClose={() => setConfirmRemoveOrphaned(false)}
        onConfirm={handleRemoveSelectedOrphaned}
        title={t('management.sections.data.orphanedDownloadsRemoveConfirmTitle')}
        confirmLabel={t('management.sections.data.orphanedDownloadsRemoveSelected', {
          count: selectedOrphanedCount
        })}
        loading={removingOrphaned}
        confirmDisabled={selectedOrphanedCount === 0 || isUnmappedRemovalRunning}
      >
        <p className="text-themed-secondary">
          {t('management.sections.data.orphanedDownloadsRemoveConfirmMessage', {
            count: selectedOrphanedRecordCount
          })}
        </p>
        <Alert color="warning" icon={null}>
          <p className="text-sm">
            {t('management.sections.data.orphanedDownloadsRemoveConfirmWarning')}
          </p>
        </Alert>
        {/* A removal that starts while the dialog is already open. */}
        {isUnmappedRemovalRunning && (
          <Alert color="warning">
            <p className="text-sm">{unmappedRemovalReason}</p>
          </Alert>
        )}
        {removeOrphanedError !== null && (
          <Alert
            color="error"
            title={t('management.sections.data.orphanedDownloadsRemoveFailed')}
            key={removeOrphanedError.attempt}
          >
            {removeOrphanedError.text}
          </Alert>
        )}
      </ConfirmationModal>

      {/* Remove All Evicted Confirmation Modal */}
      <ConfirmationModal
        opened={showRemoveAllConfirm}
        onClose={() => setShowRemoveAllConfirm(false)}
        onConfirm={handleRemoveAllEvicted}
        title={t('management.sections.data.evictionRemoveAllConfirmTitle')}
        confirmLabel={t('management.sections.data.evictionRemoveAll')}
        loading={removeAllRunning}
      >
        <p className="text-themed-secondary">
          {t('management.sections.data.evictionRemoveAllConfirmMessage', {
            count: evictedGames.length + evictedServices.length
          })}
        </p>
        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('management.sections.data.evictionRemoveAllConfirmWarning')}</p>
        </Alert>
        {removeAllEvictedError !== null && (
          <Alert
            color="error"
            title={t('management.sections.data.removeAllEvictedFailed')}
            key={removeAllEvictedError.attempt}
          >
            {removeAllEvictedError.text}
          </Alert>
        )}
      </ConfirmationModal>

      {/* Remove Selected Evicted Confirmation Modal */}
      <ConfirmationModal
        opened={confirmRemoveSelectedEvicted}
        onClose={() => setConfirmRemoveSelectedEvicted(false)}
        onConfirm={handleRemoveSelectedEvicted}
        title={t('management.batchSelect.confirmTitle')}
        confirmLabel={t('management.batchSelect.removeSelected', { count: selectedEvictedCount })}
        confirmColor="red"
      >
        <p className="text-themed-secondary">
          {t('management.batchSelect.confirmBodyEvicted', { count: selectedEvictedCount })}
        </p>
      </ConfirmationModal>

      {/* Evicted Records Removal Confirmation Modal */}
      <CacheRemovalModal
        target={
          evictedTarget === null
            ? null
            : 'service_name' in evictedTarget
              ? { type: 'service', data: evictedTarget }
              : { type: 'game', data: evictedTarget }
        }
        onClose={() => setEvictedTarget(null)}
        onConfirm={confirmEvictedRemoval}
        titleOverride={t('modals.cacheRemoval.titleEvicted')}
        descriptionOverride={
          shownEvicted === null
            ? undefined
            : 'service_name' in shownEvicted
              ? t('modals.cacheRemoval.confirmEvicted', {
                  name: formatServiceLabel(shownEvicted.service_name),
                  count: shownEvictedCount
                })
              : detectionGameKey(shownEvicted)
                ? t('modals.cacheRemoval.confirmEvictedKeyed', {
                    name: shownEvicted.game_name,
                    gameKey: detectionGameKey(shownEvicted),
                    count: shownEvictedCount
                  })
                : t('modals.cacheRemoval.confirmEvicted', {
                    name: shownEvicted.game_name,
                    count: shownEvictedCount
                  })
        }
        evictedCount={shownEvictedCount}
        evictedBytes={shownEvictedBytes}
        fileBytes={null}
        confirming={evictedConfirming}
        error={evictedError}
      />
    </TabPanel>
  );
};

const StorageSection: React.FC<StorageSectionProps> = (props) => (
  <DirectoryPermissionsProvider>
    <StorageSectionContent {...props} />
  </DirectoryPermissionsProvider>
);

export default StorageSection;
