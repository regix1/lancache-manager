// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  AlertTriangle,
  ChevronDown,
  CircleCheck,
  RefreshCw,
  Search,
  Trash2,
  Zap
} from 'lucide-react';
import '../managementSectionContent.css';
import ApiService from '@services/api.service';
import { type AuthMode } from '@services/auth.service';
import { useAuth } from '@contexts/useAuth';
import { useConfig } from '@contexts/useConfig';
import { useDirectoryPermissionsContext } from '@contexts/useDirectoryPermissionsContext';
import { useNotifications } from '@contexts/notifications';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type CorruptionDetectionCompleteEvent,
  type CorruptionRemovalCompleteEvent,
  type CorruptionScanDeletedEvent,
  type DatabaseResetProgressEvent,
  type ResetTableKey
} from '@contexts/SignalRContext/types';
import type { UnifiedNotification } from '@contexts/notifications/types';
import { useOperationBusy } from '@/hooks/useOperationBusy';
import { useOptimisticPending } from '@/hooks/useOptimisticPending';
import { useSelectionSet } from '@/hooks/useSelectionSet';
import { useFormattedDateTime } from '@/hooks/useFormattedDateTime';
import { useManagerLoading } from '@/hooks/useManagerLoading';
import { useDiskObjectCapability } from '@hooks/useDiskObjectCapability';
import { useCacheScanBlocked } from '@hooks/useCacheScanBlocked';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useTimeoutCallback } from '@hooks/useTimeoutCallback';
import { useRepairEnd } from '@hooks/useRepairEnd';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { DiskObjectActionGate } from '@components/features/management/DiskObjectActionGate';
import { NginxReopenActionGate } from '@components/features/management/NginxReopenActionGate';
import { useErrorHandler, useNotifySuccess } from '@/hooks/useErrorHandler';
import { useHeldValue } from '@hooks/useHeldValue';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { formatCount } from '@utils/formatters';
import { AccordionSection } from '@components/ui/AccordionSection';
import { HelpDefinition, HelpNote, HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { Checkbox } from '@components/ui/Checkbox';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import {
  SectionErrorChip,
  SectionHeaderActions,
  SectionHeaderChip
} from '@components/ui/SectionHeaderActions';
import { ActionMenuDangerItem, ActionMenuDivider, ActionMenuItem } from '@components/ui/ActionMenu';
import { EmptyState, LoadingState } from '@components/ui/ManagerCard';
import Badge from '@components/ui/Badge';
import { rowToggleHandlers } from '@utils/rowToggle';
import CorruptionChunkList from './CorruptionChunkList';
import CorruptionRemovalWarning from './CorruptionRemovalWarning';
import CorruptionScanHistory from './CorruptionScanHistory';
import { projectCorruptionCounts } from './corruptionCountProjection';
import {
  hasOnlyKeys,
  isCorruptionDetectionMethod,
  isCountMap,
  isCoverage,
  isIsoDate,
  isOptionalNonNegativeInteger,
  isPlainRecord,
  isScanId
} from './corruptionContractValidation';
import type {
  CachedCorruptionDetectionResponse,
  CorruptedChunkDetail,
  CorruptionDetectionMethod,
  CorruptionDetectionSettings,
  CorruptionScanCoverage
} from '@/types';
import type { StructuralScanMode } from '@/types/corruptionScan';
import { API_BASE } from '@utils/constants';
import { getNginxReopenGate } from '@utils/nginxReopenAvailability';
import { sessionStore } from '@utils/storage';
import { useSectionExpanded } from '@hooks/useSectionExpanded';

/** A date as long as a real one, for the hidden line of a saved scan. */
const STAND_IN_TIME = new Date();

interface CorruptionManagerProps {
  authMode: AuthMode;
  mockMode: boolean;
  onError?: (message: string) => void;
}

const corruptionRemovalRunIds = (notifications: readonly UnifiedNotification[]): Set<string> => {
  const ids = new Set<string>();
  for (const notification of notifications) {
    if (notification.type !== 'corruption_removal') continue;
    ids.add(notification.id);
    const operationId = notification.details?.operationId;
    if (operationId) ids.add(operationId);
    const operationIds = notification.details?.operationIds;
    if (operationIds) {
      for (const alias of operationIds) ids.add(alias);
    }
  }
  return ids;
};

/** The reset tables whose rows this card shows; a failed reset of any of them reads again. */
const SHOWN_TABLES: readonly ResetTableKey[] = [
  'CachedCorruptionDetections',
  'CachedCorruptionScans'
];

/** How long a failed read of an all-services removal waits before it reads again. */
const REMOVE_ALL_READ_RETRY_MS = 2000;

const isActiveCorruptionRemoval = (notification: UnifiedNotification): boolean =>
  notification.type === 'corruption_removal' &&
  (notification.status === 'running' ||
    notification.status === 'queued' ||
    notification.status === 'canceling');

const sameOperationId = (left: string, right: string): boolean =>
  left.toLowerCase() === right.toLowerCase();

// The 202 id. The completion's last service operation is a different id, so the click
// matches the id carried for that 202.
const removeAllEventOperationId = (event: CorruptionRemovalCompleteEvent): string | undefined => {
  const bulkId = event.context?.bulkOperationId;
  if (typeof bulkId === 'string' && bulkId.length > 0) return bulkId;
  if (event.operationId.length > 0) return event.operationId;
  return undefined;
};

const CorruptionManager: React.FC<CorruptionManagerProps> = ({ authMode, mockMode, onError }) => {
  const { t } = useTranslation();
  const { sessionId } = useAuth();
  const { runs, addNotification, isAnyRemovalRunning, waitForRunEnd } = useNotifications();
  const { notifyError } = useErrorHandler();
  const { notifySuccess } = useNotifySuccess();
  const { on, off, isConnected } = useSignalR();
  const { config } = useConfig();
  const datasources = config.dataSources;
  const repeatedMissNginxReopenGate = getNginxReopenGate(datasources);
  const { logsReadOnly, cacheReadOnly, logsDiskFull, logsExist, cacheExist, checkingPermissions } =
    useDirectoryPermissionsContext();
  // Corruption detection and removal map cache files back to logical objects, so every enabled
  // datasource needs one resolved cache-key scheme. Disable both actions with the backend reason.
  const { available: diskObjectsAvailable, denialMessage: diskObjectReason } =
    useDiskObjectCapability();
  const scanGate = useCacheScanBlocked();

  const isScanningFromNotification = useOperationBusy({
    types: ['corruption_detection'],
    status: ['running', 'canceling']
  });
  const isScanCanceling = useOperationBusy({
    types: ['corruption_detection'],
    status: 'canceling'
  });
  const isScanWaitingFromNotification = useOperationBusy({
    types: ['corruption_detection'],
    status: 'queued'
  });
  const [startingScanAction, setStartingScanAction] = useState<
    'repeated_miss' | StructuralScanMode | null
  >(null);
  const scanRequestInFlightRef = useRef(false);
  // Counts the scan starts, so the end of an earlier start's run never ends a newer start.
  const scanRequestRef = useRef(0);
  const isStartingScan = startingScanAction !== null;
  const isScanning = isScanningFromNotification || isStartingScan;
  const isScanBusy = isScanning || isScanWaitingFromNotification;
  const isCorruptionRemovalActive = useOperationBusy({
    types: ['corruption_removal'],
    status: ['running', 'queued', 'canceling']
  });

  const [corruptionCounts, setCorruptionCounts] = useState<Record<string, number>>({});
  const [corruptionDetails, setCorruptionDetails] = useState<
    Record<string, CorruptedChunkDetail[]>
  >({});
  const [detailErrors, setDetailErrors] = useState<Record<string, string>>({});
  const [loadingDetailsServices, setLoadingDetailsServices] = useState<Set<string>>(new Set());
  const [expandedService, setExpandedService] = useState<string | null>(null);
  const [lastDetectionTime, setLastDetectionTime] = useState<string | null>(null);
  const [scanCoverage, setScanCoverage] = useState<CorruptionScanCoverage | null>(null);
  const [hasCachedResults, setHasCachedResults] = useState(false);
  const [scanId, setScanId] = useState<string | null>(null);
  // The saved scan whose rows a picked sensitivity or time span keeps off the card.
  const [hiddenScanId, setHiddenScanId] = useState<string | null>(null);
  const [detectionMethod, setDetectionMethod] =
    useState<CorruptionDetectionMethod>('repeated_miss');
  const [missThreshold, setMissThreshold] = useState(3);
  const [lookbackDays, setLookbackDays] = useState(30);
  // The sensitivity and time span the person picked, until a scan with them is shown or Load is
  // pressed. A ref, so a pick leaves the saved-scan reads as they are and no effect reads again.
  const pickedSettingsRef = useRef<CorruptionDetectionSettings | null>(null);
  const [cachedLoadError, setCachedLoadError] = useState<string | null>(null);
  const [historyRefreshKey, setHistoryRefreshKey] = useState(0);
  const resultEpochRef = useRef(0);
  // Counts the saved-scan reads started. A scan start that answers clears the read failure it
  // was clicked over only when no read began since, so it never erases a newer read's failure.
  const cachedReadRef = useRef(0);
  const activeDetectionNotification = runs.find(
    (notification) =>
      notification.type === 'corruption_detection' &&
      (notification.status === 'running' ||
        notification.status === 'queued' ||
        notification.status === 'canceling')
  );
  const activeNotificationMethod = activeDetectionNotification?.details?.detectionMethod;
  const activeNotificationScanMode = activeDetectionNotification?.details?.scanMode;
  const displayedDetectionMethod =
    isScanBusy && isCorruptionDetectionMethod(activeNotificationMethod)
      ? activeNotificationMethod
      : detectionMethod;
  const activeRunningScanAction: 'repeated_miss' | StructuralScanMode | null = startingScanAction
    ? startingScanAction
    : activeDetectionNotification?.status === 'running'
      ? activeNotificationMethod === 'repeated_miss'
        ? 'repeated_miss'
        : activeNotificationMethod === 'structural' && activeNotificationScanMode
          ? activeNotificationScanMode
          : null
      : null;
  const activeEffectiveScanMode = activeDetectionNotification?.details?.effectiveScanMode;
  const activeScanResumed = activeDetectionNotification?.details?.resumed === true;
  // Only the effective mode says whether a baseline was found: every stateful run reports
  // baselineStatus 'building' until it commits, including incremental runs that reuse one.
  const isInitialBaselineBuild =
    activeRunningScanAction === 'incremental' && activeEffectiveScanMode === 'baseline';

  useEffect(() => {
    if (!startingScanAction || !activeDetectionNotification) return;
    setStartingScanAction(null);
    scanRequestInFlightRef.current = false;
  }, [activeDetectionNotification, startingScanAction]);

  const [sectionExpanded, setSectionExpanded] = useSectionExpanded(
    'management-corruption-expanded',
    false
  );
  useAccordionGroupItem('storage-corruption', sectionExpanded, () =>
    setSectionExpanded((expanded) => !expanded)
  );

  const {
    isLoading,
    isRefreshing,
    hasInitiallyLoaded,
    beginLoad: beginManagerLoad,
    markLoaded: markManagerLoaded,
    markFailed: markManagerFailed,
    clearLoaded
  } = useManagerLoading();
  const cachedReadPendingRef = useRef(false);
  const beginLoad = useCallback(
    (refresh = false) => {
      cachedReadPendingRef.current = true;
      beginManagerLoad(refresh);
    },
    [beginManagerLoad]
  );
  const markLoaded = useCallback(() => {
    cachedReadPendingRef.current = false;
    markManagerLoaded();
  }, [markManagerLoaded]);
  const markFailed = useCallback(() => {
    cachedReadPendingRef.current = false;
    markManagerFailed();
  }, [markManagerFailed]);
  const selection = useSelectionSet<string>();
  const clearSelection = selection.clear;

  const [pendingServiceRemoval, setPendingServiceRemoval] = useState<string | null>(null);
  const shownServiceRemoval = useHeldValue(pendingServiceRemoval);
  const pendingServiceRemovalRef = useRef(pendingServiceRemoval);
  pendingServiceRemovalRef.current = pendingServiceRemoval;
  const [serviceRemovalError, setServiceRemovalError] = useState<ChangeFailure | null>(null);
  const {
    isPending: isServiceRemovalPending,
    anyPending: anyServiceRemovalPending,
    markStarting: markServiceRemovalStarting,
    clearPending: clearServiceRemovalPending,
    clearOnNotification: clearServiceRemovalOnNotification
  } = useOptimisticPending<string>();

  const [pendingRemoveAll, setPendingRemoveAll] = useState(false);
  const pendingRemoveAllRef = useRef(pendingRemoveAll);
  pendingRemoveAllRef.current = pendingRemoveAll;
  const [removeAllError, setRemoveAllError] = useState<ChangeFailure | null>(null);
  // This click's own busy flag. It is not the shared pending set: another removal, and the
  // optimistic-pending timeout, must not drop it.
  const [startingRemoveAll, setStartingRemoveAll] = useState(false);
  const startingRemoveAllRef = useRef(false);
  const [removeAllPostPending, setRemoveAllPostPending] = useState(false);
  const removeAllPostPendingRef = useRef(false);
  const removeAllPostSettledRef = useRef(false);
  const removeAllOperationIdRef = useRef<string | null>(null);
  const removeAllSeenCompletionIdsRef = useRef<Set<string>>(new Set());
  const removeAllOperationIdsAtClickRef = useRef<Set<string> | null>(null);
  const releaseRemoveAllClick = () => {
    startingRemoveAllRef.current = false;
    setStartingRemoveAll(false);
    removeAllOperationIdRef.current = null;
    removeAllSeenCompletionIdsRef.current = new Set();
    removeAllOperationIdsAtClickRef.current = null;
    removeAllPostSettledRef.current = false;
  };

  const [pendingRemoveSelected, setPendingRemoveSelected] = useState(false);
  const pendingRemoveSelectedRef = useRef(pendingRemoveSelected);
  pendingRemoveSelectedRef.current = pendingRemoveSelected;
  const [removeSelectedError, setRemoveSelectedError] = useState<ChangeFailure | null>(null);
  const {
    anyPending: startingRemoveSelected,
    markStarting: markRemoveSelectedStarting,
    clearPending: clearRemoveSelectedPending,
    clearOnNotification: clearRemoveSelectedOnNotification
  } = useOptimisticPending<'removeSelected'>();

  const projection = useMemo(() => projectCorruptionCounts(corruptionCounts), [corruptionCounts]);
  const formattedLastDetection = useFormattedDateTime(lastDetectionTime ?? STAND_IN_TIME);
  const skippedCoverageTotal = useMemo(
    () =>
      scanCoverage
        ? Object.values(scanCoverage.skippedByReason).reduce((total, count) => total + count, 0)
        : 0,
    [scanCoverage]
  );

  const methodOptions = [
    {
      value: 'repeated_miss',
      label: t('management.corruption.methods.repeatedMiss.label'),
      shortLabel: t('management.corruption.methods.repeatedMiss.shortLabel'),
      description: t('management.corruption.methods.repeatedMiss.description')
    },
    {
      value: 'structural',
      label: t('management.corruption.methods.structural.label'),
      shortLabel: t('management.corruption.methods.structural.shortLabel'),
      description: t('management.corruption.methods.structural.description')
    }
  ];

  const thresholdOptions = [
    {
      value: '3',
      label: t('management.corruption.sensitivityHigh'),
      shortLabel: t('management.corruption.sensitivityHighShort'),
      description: t('management.corruption.sensitivityHighDesc')
    },
    {
      value: '5',
      label: t('management.corruption.sensitivityMedium'),
      shortLabel: t('management.corruption.sensitivityMediumShort'),
      description: t('management.corruption.sensitivityMediumDesc')
    },
    {
      value: '10',
      label: t('management.corruption.sensitivityLow'),
      shortLabel: t('management.corruption.sensitivityLowShort'),
      description: t('management.corruption.sensitivityLowDesc')
    }
  ];

  const lookbackOptions = [
    { days: 1, key: 'lookback1Day' },
    { days: 7, key: 'lookback7Days' },
    { days: 30, key: 'lookback30Days' },
    { days: 90, key: 'lookback90Days' },
    { days: 365, key: 'lookback365Days' }
  ].map(({ days, key }) => ({
    value: String(days),
    label: t(`management.corruption.${key}`),
    shortLabel: t(`management.corruption.${key}`),
    description: t('management.corruption.evidenceLookbackDescription', { days })
  }));

  const clearLoadedResults = useCallback(() => {
    resultEpochRef.current += 1;
    setCorruptionCounts({});
    setCorruptionDetails({});
    setDetailErrors({});
    setLoadingDetailsServices(new Set());
    setExpandedService(null);
    setLastDetectionTime(null);
    setScanCoverage(null);
    setHasCachedResults(false);
    setScanId(null);
    setPendingServiceRemoval(null);
    setPendingRemoveAll(false);
    setPendingRemoveSelected(false);
    setServiceRemovalError(null);
    setRemoveAllError(null);
    setRemoveSelectedError(null);
    clearSelection();
  }, [clearSelection]);

  const applyCachedScan = useCallback(
    (cached: CachedCorruptionDetectionResponse, expectedMethod: CorruptionDetectionMethod) => {
      setHiddenScanId(null);
      setCachedLoadError(null);
      if (!cached.hasCachedResults) {
        clearLoadedResults();
        return false;
      }

      // The selector is the authority: a populated response for another method is a
      // contract failure. Fail closed without ever moving the selector.
      if (cached.detectionMethod !== expectedMethod) {
        clearLoadedResults();
        setCachedLoadError(t('common.errors.invalidJsonResponse'));
        return false;
      }

      const settings = cached.settings;
      const cachedMethod = cached.detectionMethod;
      const detectionMethodIsValid = isCorruptionDetectionMethod(cached.detectionMethod);
      const settingsAreValid =
        isPlainRecord(settings) &&
        hasOnlyKeys(settings, [
          'threshold',
          'lookbackDays',
          'minStableAgeSeconds',
          'maxPrefixBytes'
        ]) &&
        isOptionalNonNegativeInteger(settings.threshold) &&
        isOptionalNonNegativeInteger(settings.lookbackDays) &&
        isOptionalNonNegativeInteger(settings.minStableAgeSeconds) &&
        isOptionalNonNegativeInteger(settings.maxPrefixBytes);
      const repeatedMissSettingsAreValid =
        detectionMethodIsValid &&
        cached.detectionMethod === 'repeated_miss' &&
        settingsAreValid &&
        typeof settings.threshold === 'number' &&
        [3, 5, 10].includes(settings.threshold) &&
        typeof settings.lookbackDays === 'number' &&
        Number.isInteger(settings.lookbackDays) &&
        settings.lookbackDays >= 1 &&
        settings.lookbackDays <= 365 &&
        settings.minStableAgeSeconds == null &&
        settings.maxPrefixBytes == null;
      const structuralSettingsAreValid =
        detectionMethodIsValid &&
        cached.detectionMethod === 'structural' &&
        settingsAreValid &&
        settings.threshold == null &&
        settings.lookbackDays == null &&
        typeof settings.minStableAgeSeconds === 'number' &&
        settings.minStableAgeSeconds === 600 &&
        typeof settings.maxPrefixBytes === 'number' &&
        settings.maxPrefixBytes === 65_535;
      const detectionMethodCount = isCorruptionDetectionMethod(cachedMethod)
        ? cached.detectionCounts?.[cachedMethod]
        : undefined;
      const detectionCountsAreValid =
        isCountMap(cached.detectionCounts) &&
        detectionMethodIsValid &&
        Object.keys(cached.detectionCounts).every(
          (method) => isCorruptionDetectionMethod(method) && method === cached.detectionMethod
        ) &&
        cached.totalCorruptedChunks != null &&
        detectionMethodCount === cached.totalCorruptedChunks;
      const coverageIsValid =
        detectionMethodIsValid &&
        (cached.detectionMethod === 'structural'
          ? isCoverage(cached.coverage)
          : cached.coverage == null);

      if (
        !isScanId(cached.scanId) ||
        cached.contractVersion !== 4 ||
        !detectionMethodIsValid ||
        (!repeatedMissSettingsAreValid && !structuralSettingsAreValid) ||
        !detectionCountsAreValid ||
        !coverageIsValid ||
        !isCountMap(cached.corruptionCounts) ||
        cached.totalServicesWithCorruption == null ||
        cached.totalCorruptedChunks == null ||
        !isIsoDate(cached.lastDetectionTime)
      ) {
        clearLoadedResults();
        setCachedLoadError(t('common.errors.invalidJsonResponse'));
        return false;
      }

      const nextProjection = projectCorruptionCounts(cached.corruptionCounts);
      if (
        !nextProjection.isConsistent ||
        nextProjection.serviceTotal !== cached.totalServicesWithCorruption ||
        nextProjection.total !== cached.totalCorruptedChunks
      ) {
        clearLoadedResults();
        setCachedLoadError(t('common.errors.invalidJsonResponse'));
        return false;
      }

      clearLoadedResults();
      const picked = pickedSettingsRef.current;
      if (cached.detectionMethod === 'repeated_miss' && picked) {
        // Rows found with other settings never stand beside the picked ones.
        if (
          cached.settings!.threshold !== picked.threshold ||
          cached.settings!.lookbackDays !== picked.lookbackDays
        ) {
          setHiddenScanId(cached.scanId);
          return false;
        }
        pickedSettingsRef.current = null;
      }
      setCorruptionCounts(cached.corruptionCounts);
      setLastDetectionTime(cached.lastDetectionTime ?? null);
      setHasCachedResults(true);
      setScanId(cached.scanId);
      setScanCoverage(cached.coverage ?? null);
      if (cached.detectionMethod === 'repeated_miss') {
        setMissThreshold(cached.settings!.threshold as number);
        setLookbackDays(cached.settings!.lookbackDays as number);
      }
      return true;
    },
    [clearLoadedResults, t]
  );

  const loadCachedData = useCallback(
    async (showNotification = false) => {
      // Mock mode has no scan behind it and the scan buttons are already disabled there, so the
      // card shows its empty state rather than a real machine's corruption results.
      if (mockMode) {
        markLoaded();
        return;
      }

      // Capture the selection now; the response is validated against it and a
      // method switch bumps the epoch so a late response can never repaint.
      const method = detectionMethod;
      // Load asks for the saved scan with its own settings. Forgotten before the request, so a read
      // that replaces this one, or the Retry of a failed one, shows that scan too.
      if (showNotification) pickedSettingsRef.current = null;
      // A failure on screen stays until this read answers (`applyCachedScan` writes it then), so
      // its Retry keeps the box.
      beginLoad(showNotification);
      const read = ++cachedReadRef.current;
      const requestEpoch = resultEpochRef.current;
      try {
        const cached = await ApiService.getCachedCorruptionDetection(method);
        if (read !== cachedReadRef.current) return;
        if (requestEpoch !== resultEpochRef.current) {
          setHiddenScanId(cached.scanId ?? null);
          markLoaded();
          return;
        }

        const loaded = applyCachedScan(cached, method);
        if (loaded) {
          const loadedProjection = projectCorruptionCounts(cached.corruptionCounts ?? {});
          const sessionKey = `corruptionManager_loadedNotificationShown_${method}`;
          const alreadyShown = sessionStore.getItem(sessionKey) === (sessionId ?? '');
          if (showNotification || !alreadyShown) {
            if (loadedProjection.total > 0) {
              addNotification({
                type: 'generic',
                status: 'completed',
                message: t('management.corruption.notifications.loadedResults', {
                  count: formatCount(loadedProjection.total),
                  services: loadedProjection.serviceTotal
                }),
                details: { notificationType: 'info' }
              });
            } else if (showNotification) {
              notifySuccess(t('management.corruption.notifications.noCorruptedInPrevious'));
            }
            sessionStore.setItem(sessionKey, sessionId ?? '');
          }
        } else if (showNotification && !cached.hasCachedResults) {
          addNotification({
            type: 'generic',
            status: 'completed',
            message: t('management.corruption.notifications.noPreviousResults'),
            details: { notificationType: 'info' }
          });
        }
        markLoaded();
      } catch (error: unknown) {
        if (read !== cachedReadRef.current) return;
        // Also when the results changed meanwhile: this is the newest read, so nothing else would say
        // that the saved scan is unread.
        setCachedLoadError(getErrorMessage(error));
        notifyError(t('management.corruption.errors.loadCachedData'), error, {
          silent: true,
          logLabel: '[CorruptionManager] Failed to load cached data'
        });
        markFailed();
      }
    },
    [
      addNotification,
      applyCachedScan,
      beginLoad,
      detectionMethod,
      markFailed,
      markLoaded,
      mockMode,
      notifyError,
      notifySuccess,
      sessionId,
      t
    ]
  );

  useEffect(() => {
    if (!hasInitiallyLoaded) void loadCachedData();
  }, [hasInitiallyLoaded, loadCachedData]);

  const scheduleRemoveAllRead = useTimeoutCallback(REMOVE_ALL_READ_RETRY_MS);
  const releaseRemoveAllIfEnded = async () => {
    const operationId = removeAllOperationIdRef.current;
    if (!startingRemoveAllRef.current || operationId === null) return;
    try {
      const res = await fetch(
        `${API_BASE}/cache/corruption/remove-all/${encodeURIComponent(operationId)}`,
        ApiService.getFetchOptions({ signal: AbortSignal.timeout(10000) })
      );
      if (res.ok) {
        const body = (await res.json()) as { running?: boolean };
        if (removeAllOperationIdRef.current !== operationId || !startingRemoveAllRef.current) {
          return;
        }
        // Between services and a waiting run with no row yet still answer running.
        if (body.running === false) releaseRemoveAllClick();
        return;
      }
      // The session ended, so no later read can be answered either.
      if (res.status === 401 || res.status === 403) return;
    } catch {
      // Read again below.
    }
    // The completion event this click waits for was missed, so only this read can end it: a
    // failed one reads again until the server answers.
    scheduleRemoveAllRead(() => void releaseRemoveAllIfEnded());
  };

  const resyncSnapshot = () => {
    void loadCachedData();
    setHistoryRefreshKey((key) => key + 1);
    void releaseRemoveAllIfEnded();
  };
  // A dropped socket can swallow the completion event of a scan or removal that
  // finished while it was down; resync the cached snapshot and history on reconnect.
  useReconnectRefetch(isConnected, resyncSnapshot);
  // A removal's cache repair can change the snapshot after its Complete event already reloaded it.
  useRepairEnd(['corruption_removal'], resyncSnapshot);

  // A reset sends no event of these tables' own, and a failed one can still have committed its
  // delete, so both endings read the results and the history again.
  useEffect(() => {
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (event.status !== 'completed' && !failedResetIncludes(event, SHOWN_TABLES)) return;
      void loadCachedData();
      setHistoryRefreshKey((key) => key + 1);
    };

    on('DatabaseResetProgress', handleDatabaseResetProgress);
    return () => off('DatabaseResetProgress', handleDatabaseResetProgress);
  }, [loadCachedData, off, on]);

  const handleThresholdChange = useCallback(
    (value: string) => {
      const threshold = Number(value);
      if (threshold === missThreshold) return;
      clearLoadedResults();
      // A pick sends no read, so a failure stays with its Retry unless a read is out to replace it.
      if (cachedReadPendingRef.current) setCachedLoadError(null);
      setHiddenScanId((current) => scanId ?? current);
      setMissThreshold(threshold);
      pickedSettingsRef.current = { threshold, lookbackDays };
    },
    [clearLoadedResults, lookbackDays, missThreshold, scanId]
  );

  const handleMethodChange = useCallback(
    (value: string) => {
      if (!isCorruptionDetectionMethod(value) || value === detectionMethod) return;
      clearLoadedResults();
      setHiddenScanId(null);
      setCachedLoadError(null);
      // The first-load effect reads the picked method's saved scan.
      clearLoaded();
      setDetectionMethod(value);
    },
    [clearLoaded, clearLoadedResults, detectionMethod]
  );

  const handleLookbackChange = useCallback(
    (value: string) => {
      const days = Number(value);
      if (days === lookbackDays) return;
      clearLoadedResults();
      // A pick sends no read, so a failure stays with its Retry unless a read is out to replace it.
      if (cachedReadPendingRef.current) setCachedLoadError(null);
      setHiddenScanId((current) => scanId ?? current);
      setLookbackDays(days);
      pickedSettingsRef.current = { threshold: missThreshold, lookbackDays: days };
    },
    [clearLoadedResults, lookbackDays, missThreshold, scanId]
  );

  const handleCurrentSnapshotDeleted = useCallback(
    (deletedScanId: string) => {
      // Clear the loaded actionable panel only on an exact scan-ID match. Deleting
      // the other method's current snapshot leaves this panel (and the selector)
      // untouched; clearLoadedResults bumps the epoch so late loads discard, and
      // reloading keeps a newer scan that completed before the delete from being lost.
      if (scanId === deletedScanId || hiddenScanId === deletedScanId) {
        clearLoadedResults();
        setHiddenScanId(null);
        void loadCachedData();
      }
    },
    [clearLoadedResults, hiddenScanId, loadCachedData, scanId]
  );

  // A saved scan deleted in another window. Results of any other scan stay as they are, with the
  // services ticked in them.
  useEffect(() => {
    const handleScanDeleted = (event: CorruptionScanDeletedEvent) => {
      setHistoryRefreshKey((key) => key + 1);
      // A read still out may have been answered before the delete, so it is replaced.
      if (scanId !== event.scanId && cachedReadPendingRef.current) void loadCachedData();
      handleCurrentSnapshotDeleted(event.scanId);
    };

    on('CorruptionScanDeleted', handleScanDeleted);
    return () => off('CorruptionScanDeleted', handleScanDeleted);
  }, [handleCurrentSnapshotDeleted, loadCachedData, off, on, scanId]);

  // The loaded rows belong to the selected method (changing it clears them), so the removal's
  // logs and nginx needs follow it, not the method of a scan another client is running.
  const requiresRepeatedMissResources = detectionMethod === 'repeated_miss';
  const directoryMissing = !cacheExist || (requiresRepeatedMissResources && !logsExist);
  const isReadOnly = cacheReadOnly || (requiresRepeatedMissResources && logsReadOnly);
  // A repeated-miss removal rewrites the logs, which a full logs disk refuses.
  const logsFull = requiresRepeatedMissResources && logsDiskFull;
  const hasRemovalPermissionIssue = directoryMissing || isReadOnly || logsFull;
  const nginxReopenAvailable =
    !requiresRepeatedMissResources || repeatedMissNginxReopenGate.available;
  const nginxReopenUnavailableMessage =
    requiresRepeatedMissResources && repeatedMissNginxReopenGate.messageKey
      ? t(repeatedMissNginxReopenGate.messageKey)
      : '';
  const corruptionRemovalBusy =
    anyServiceRemovalPending ||
    startingRemoveAll ||
    removeAllPostPending ||
    startingRemoveSelected ||
    isCorruptionRemovalActive;
  const scanBlocked =
    !scanGate.available ||
    isScanBusy ||
    isAnyRemovalRunning ||
    isRefreshing ||
    corruptionRemovalBusy ||
    checkingPermissions ||
    directoryMissing ||
    mockMode ||
    authMode !== 'authenticated';
  const scanActiveReason = t('management.corruption.removalActive', {
    operation: t('common.notifications.titles.corruptionDetection')
  });
  // Load is disabled only while a scan, a removal or a load runs, and these are its reasons. The
  // first load is not among them, because it does not hold up a scan, which shows the same reasons.
  const loadReason = isScanBusy
    ? scanActiveReason
    : corruptionRemovalBusy
      ? t('management.corruption.removalActive', {
          operation: t('common.notifications.titles.corruptionRemoval')
        })
      : isAnyRemovalRunning
        ? t('management.corruption.cacheRemovalRunning')
        : isRefreshing
          ? t('management.corruption.loadingCachedData')
          : '';
  // The disk-object gate around the Scan items only shows a box on hover, so every state that
  // blocks a scan, its two reasons included, says why here, where the keyboard can reach it.
  const scanReason = mockMode
    ? t('management.sections.settings.mockModeActive')
    : loadReason !== ''
      ? loadReason
      : checkingPermissions
        ? t('management.corruption.checkingPermissions')
        : directoryMissing
          ? t(
              !cacheExist
                ? 'management.directoryNotice.cacheMissingTitle'
                : 'management.directoryNotice.logsMissingTitle'
            )
          : !diskObjectsAvailable
            ? diskObjectReason
            : !scanGate.available
              ? scanGate.tooltip
              : '';

  const startScan = useCallback(
    async (scanMode?: StructuralScanMode) => {
      const action: 'repeated_miss' | StructuralScanMode =
        detectionMethod === 'repeated_miss' ? 'repeated_miss' : (scanMode ?? 'full');
      if (
        scanBlocked ||
        scanRequestInFlightRef.current ||
        (detectionMethod === 'structural' && !scanMode)
      ) {
        return;
      }

      scanRequestInFlightRef.current = true;
      const request = ++scanRequestRef.current;
      setStartingScanAction(action);
      const hadInFlightRead = cachedReadPendingRef.current;
      if (hadInFlightRead) {
        resultEpochRef.current += 1;
        setLoadingDetailsServices(new Set());
        setExpandedService((current) => (current && !corruptionDetails[current] ? null : current));
      }
      // A failed saved-scan read stays on screen until a scan of this start runs: a refused or
      // waiting start leaves it there, so the card never claims there is no saved scan when it only
      // failed to load.
      const readsAtClick = cachedReadRef.current;
      let started = false;
      try {
        // The server's run row opens the card; the starting state ends once that run is listed.
        const response = await ApiService.startCorruptionDetection(
          detectionMethod,
          missThreshold,
          lookbackDays,
          detectionMethod === 'structural' ? scanMode : undefined
        );
        started = response.status === 'running';
        if (started && cachedReadRef.current === readsAtClick) setCachedLoadError(null);
        // A run that starts and ends while the live connection is down is never listed and its
        // completion event is lost, so this start also ends with its run.
        void waitForRunEnd(response.operationId).then(() => {
          if (request !== scanRequestRef.current) return;
          setStartingScanAction(null);
          scanRequestInFlightRef.current = false;
        });
      } catch (error: unknown) {
        if (isUnansweredError(error)) {
          const corruptionTitle = t('common.notifications.titles.corruptionDetection');
          notifyError(
            action === 'repeated_miss'
              ? corruptionTitle
              : t('common.notifications.runNameWithTarget', {
                  title: t(
                    action === 'full'
                      ? 'management.corruption.fullScan'
                      : 'management.corruption.incrementalScan'
                  ),
                  target: corruptionTitle
                }),
            t('common.errors.changeNoAnswer')
          );
        } else {
          // This route answers the same 400 for a refused scan and for a fleet with unusable
          // cache-key evidence, so neither can be softened without hiding the other.
          notifyError(t('management.corruption.errors.startScan'), error, {
            logLabel: '[CorruptionManager] Failed to start scan'
          });
        }
        setStartingScanAction(null);
        scanRequestInFlightRef.current = false;
      }
      // Only a scan this start ran sends the completion event that reads the saved scan again. A
      // refused start, or one waiting behind another operation that may be canceled or declined
      // without running, replaces the read it retired, and only when no newer read has started
      // since, so an idle refusal keeps selection and open details.
      if (!started && hadInFlightRead && cachedReadRef.current === readsAtClick) {
        void loadCachedData();
      }
    },
    [
      corruptionDetails,
      detectionMethod,
      loadCachedData,
      lookbackDays,
      missThreshold,
      notifyError,
      scanBlocked,
      t,
      waitForRunEnd
    ]
  );

  useEffect(() => {
    const handleDetectionComplete = (event: CorruptionDetectionCompleteEvent) => {
      setStartingScanAction(null);
      scanRequestInFlightRef.current = false;

      // Every terminal event changes what history holds; refresh it independently.
      setHistoryRefreshKey((key) => key + 1);

      // A terminal event for another method (another client/reconnect) must never
      // repaint the selected actionable panel; the selector stays the authority.
      if (event.detectionMethod !== detectionMethod) return;

      // The backend preserves the prior authoritative result when a scan fails or is canceled.
      // Reload on every same-method terminal event so the displayed result stays authoritative.
      beginLoad(true);
      const read = ++cachedReadRef.current;
      const requestEpoch = resultEpochRef.current;
      void (async () => {
        try {
          const result = await ApiService.getCachedCorruptionDetection(detectionMethod);
          if (read !== cachedReadRef.current) return;
          if (requestEpoch !== resultEpochRef.current) {
            setHiddenScanId(result.scanId ?? null);
            return;
          }
          applyCachedScan(result, detectionMethod);
        } catch (error: unknown) {
          if (read !== cachedReadRef.current) return;
          setCachedLoadError(getErrorMessage(error));
          notifyError(t('management.corruption.errors.loadCachedData'), error, {
            silent: true,
            logLabel: '[CorruptionManager] Failed to load completed scan'
          });
        } finally {
          if (read === cachedReadRef.current) {
            markLoaded();
          }
        }
      })();
    };

    on('CorruptionDetectionComplete', handleDetectionComplete);
    return () => off('CorruptionDetectionComplete', handleDetectionComplete);
  }, [applyCachedScan, beginLoad, detectionMethod, markLoaded, notifyError, off, on, t]);

  useEffect(() => {
    const handleRemovalComplete = (event: CorruptionRemovalCompleteEvent) => {
      // Required repair can update the saved snapshot after any terminal outcome.
      setHistoryRefreshKey((key) => key + 1);

      if (event.service === 'all' && startingRemoveAllRef.current) {
        const completionId = removeAllEventOperationId(event);
        const storedId = removeAllOperationIdRef.current;
        if (
          completionId !== undefined &&
          storedId !== null &&
          sameOperationId(storedId, completionId)
        ) {
          releaseRemoveAllClick();
        } else if (completionId !== undefined && storedId === null) {
          removeAllSeenCompletionIdsRef.current.add(completionId);
        }
      }

      // Only refresh the actionable panel for the selected method. An event method
      // that differs (removal started elsewhere) updates history alone.
      if (event.detectionMethod && event.detectionMethod !== detectionMethod) return;
      beginLoad(true);
      const read = ++cachedReadRef.current;
      const requestEpoch = resultEpochRef.current;
      void (async () => {
        try {
          const result = await ApiService.getCachedCorruptionDetection(detectionMethod);
          if (read !== cachedReadRef.current) return;
          if (requestEpoch !== resultEpochRef.current) {
            setHiddenScanId(result.scanId ?? null);
            return;
          }
          applyCachedScan(result, detectionMethod);
        } catch (error: unknown) {
          if (read !== cachedReadRef.current) return;
          setCachedLoadError(getErrorMessage(error));
          notifyError(t('management.corruption.errors.loadCachedData'), error, {
            silent: true,
            logLabel: '[CorruptionManager] Failed to reload after removal'
          });
        } finally {
          if (read === cachedReadRef.current) {
            markLoaded();
          }
        }
      })();
    };

    on('CorruptionRemovalComplete', handleRemovalComplete);
    return () => off('CorruptionRemovalComplete', handleRemovalComplete);
  }, [applyCachedScan, beginLoad, detectionMethod, markLoaded, notifyError, off, on, t]);

  useEffect(() => {
    if (anyServiceRemovalPending) {
      const runningRemoval = runs.find(
        (notification) =>
          notification.type === 'corruption_removal' && notification.status === 'running'
      );
      if (runningRemoval) {
        const service = runningRemoval.details?.service ?? '';
        clearServiceRemovalOnNotification(
          service,
          runs,
          (notification, key) =>
            notification.type === 'corruption_removal' &&
            notification.status === 'running' &&
            notification.details?.service === key
        );
      }
    }
    if (startingRemoveAll && removeAllPostSettledRef.current) {
      const operationId = removeAllOperationIdRef.current;
      const knownIds = removeAllOperationIdsAtClickRef.current;
      if (operationId === null && knownIds !== null) {
        const registeredRun = runs.some((notification) => {
          if (!isActiveCorruptionRemoval(notification)) return false;
          if (!knownIds.has(notification.id)) return true;
          const detailsOperationId = notification.details?.operationId;
          if (detailsOperationId !== undefined && !knownIds.has(detailsOperationId)) {
            return true;
          }
          const aliases = notification.details?.operationIds;
          return aliases !== undefined && aliases.some((id) => !knownIds.has(id));
        });
        if (registeredRun) releaseRemoveAllClick();
      }
    }
    if (startingRemoveSelected) {
      clearRemoveSelectedOnNotification(
        'removeSelected',
        runs,
        (notification) =>
          notification.type === 'corruption_removal' && notification.status === 'running'
      );
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [removeAllPostPending, runs, startingRemoveAll]);

  useEffect(() => {
    const validServices = new Set(projection.rows.map((row) => row.service));
    const stale = [...selection.selected].filter((service) => !validServices.has(service));
    if (stale.length > 0) selection.setMany(stale, false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [projection.rows]);

  const serviceKeys = projection.rows.map((row) => row.service);
  const selectedServices = [...selection.selected].filter((service) =>
    serviceKeys.includes(service)
  );
  const selectedTotal = selectedServices.reduce(
    (total, service) => total + (corruptionCounts[service] ?? 0),
    0
  );
  const allVisibleSelected = selection.allSelected(serviceKeys);
  const selectAllLabel = allVisibleSelected
    ? t('management.batchSelect.deselectAll')
    : t('management.batchSelect.selectAll');
  const baseRemovalBlocked =
    !scanId ||
    projection.total === 0 ||
    mockMode ||
    isRefreshing ||
    isScanBusy ||
    isCorruptionRemovalActive ||
    authMode !== 'authenticated' ||
    checkingPermissions ||
    hasRemovalPermissionIssue ||
    !nginxReopenAvailable;
  const removalBlocked =
    baseRemovalBlocked ||
    anyServiceRemovalPending ||
    startingRemoveAll ||
    removeAllPostPending ||
    startingRemoveSelected;
  const selectionBlocked =
    !scanId ||
    projection.total === 0 ||
    mockMode ||
    isRefreshing ||
    anyServiceRemovalPending ||
    isCorruptionRemovalActive ||
    startingRemoveAll ||
    removeAllPostPending ||
    startingRemoveSelected ||
    authMode !== 'authenticated' ||
    checkingPermissions ||
    hasRemovalPermissionIssue;

  const loadDetails = async (service: string) => {
    if (!scanId || loadingDetailsServices.has(service)) return;
    const requestEpoch = resultEpochRef.current;
    // A failure on screen stays until this read answers, so its Retry keeps the box.
    setLoadingDetailsServices((current) => new Set(current).add(service));
    try {
      const details = await ApiService.getCorruptionDetails(service, scanId);
      if (requestEpoch !== resultEpochRef.current) return;
      if (details.length === 0) {
        setDetailErrors((current) => ({
          ...current,
          [service]: t('management.corruption.errors.unsafeDetails')
        }));
        notifyError(t('management.corruption.errors.unsafeDetails'), undefined, {
          silent: true,
          logLabel: '[CorruptionManager] Saved service detail response was empty'
        });
        return;
      }
      setCorruptionDetails((current) => ({ ...current, [service]: details }));
      setDetailErrors((current) => {
        const next = { ...current };
        delete next[service];
        return next;
      });
    } catch (error: unknown) {
      if (requestEpoch !== resultEpochRef.current) return;
      setDetailErrors((current) => ({ ...current, [service]: getErrorMessage(error) }));
      notifyError(
        t('management.corruption.errors.loadDetails', { service: formatServiceLabel(service) }),
        error,
        { silent: true, logLabel: '[CorruptionManager] Failed to load service details' }
      );
    } finally {
      if (requestEpoch === resultEpochRef.current) {
        setLoadingDetailsServices((current) => {
          const next = new Set(current);
          next.delete(service);
          return next;
        });
      }
    }
  };

  const toggleDetails = (service: string) => {
    if (expandedService === service) {
      setExpandedService(null);
      return;
    }
    setExpandedService(service);
    if (!corruptionDetails[service]) void loadDetails(service);
  };

  const requestServiceRemoval = (service: string) => {
    if (authMode !== 'authenticated') {
      onError?.(t('common.fullAuthRequired'));
      return;
    }
    if (removalBlocked || (corruptionCounts[service] ?? 0) === 0) return;
    setServiceRemovalError(null);
    setPendingServiceRemoval(service);
  };

  // The titles of the three removal dialogs. They also name the removal in the popup for one that
  // got no answer before a newer scan closed its dialog.
  const structural = detectionMethod === 'structural';
  const serviceRemovalTitle = t(
    structural
      ? 'management.corruption.modal.structuralTitle'
      : 'management.corruption.modal.repeatedMissTitle'
  );
  const removeAllTitle = t(
    structural
      ? 'management.corruption.modal.removeAllStructuralTitle'
      : 'management.corruption.modal.removeAllRepeatedMissTitle'
  );
  const removeSelectedTitle = t(
    structural
      ? 'management.corruption.modal.removeSelectedStructuralTitle'
      : 'management.corruption.modal.removeSelectedRepeatedMissTitle'
  );

  const confirmServiceRemoval = async () => {
    if (!pendingServiceRemoval || removalBlocked || !scanId) return;
    const service = pendingServiceRemoval;
    const request = ApiService.removeCorruptedChunks(service, scanId);
    markServiceRemovalStarting(service, request);
    try {
      // The server's run row opens the card.
      await request;
      setPendingServiceRemoval((current) => (current === service ? null : current));
    } catch (error: unknown) {
      console.error('[CorruptionManager] Failed to remove service findings:', error);
      const title = t('management.corruption.errors.removeCorrupted', {
        service: formatServiceLabel(service)
      });
      if (pendingServiceRemovalRef.current === service) {
        setServiceRemovalError(failedWith(changeFailure(title, error)));
      } else if (isUnansweredError(error)) {
        notifyError(serviceRemovalTitle, t('common.errors.changeNoAnswer'));
      } else {
        notifyError(title, error, {
          logLabel: '[CorruptionManager] Failed to remove service findings'
        });
      }
      clearServiceRemovalPending(service);
    }
  };

  const confirmRemoveAll = async () => {
    if (
      removalBlocked ||
      removeAllPostPendingRef.current ||
      startingRemoveAllRef.current ||
      !scanId
    ) {
      return;
    }
    removeAllOperationIdRef.current = null;
    removeAllSeenCompletionIdsRef.current = new Set();
    removeAllOperationIdsAtClickRef.current = corruptionRemovalRunIds(runs);
    removeAllPostSettledRef.current = false;
    removeAllPostPendingRef.current = true;
    startingRemoveAllRef.current = true;
    setRemoveAllPostPending(true);
    setStartingRemoveAll(true);
    try {
      const result = await ApiService.removeAllCorruptedChunks(scanId);
      setPendingRemoveAll(false);
      if (!result.started) {
        releaseRemoveAllClick();
        return;
      }
      if (result.operationId !== undefined) {
        const operationId = result.operationId;
        const alreadyEnded = [...removeAllSeenCompletionIdsRef.current].some((id) =>
          sameOperationId(id, operationId)
        );
        if (alreadyEnded) {
          releaseRemoveAllClick();
          return;
        }
        removeAllOperationIdRef.current = operationId;
        removeAllOperationIdsAtClickRef.current = null;
      }
      removeAllPostSettledRef.current = true;
    } catch (error: unknown) {
      console.error('[CorruptionManager] Failed to remove all findings:', error);
      const title = t('management.corruption.errors.removeAllCorrupted');
      if (pendingRemoveAllRef.current) {
        setRemoveAllError(failedWith(changeFailure(title, error)));
      } else if (isUnansweredError(error)) {
        notifyError(removeAllTitle, t('common.errors.changeNoAnswer'));
      } else {
        notifyError(title, error, {
          logLabel: '[CorruptionManager] Failed to remove all findings'
        });
      }
      releaseRemoveAllClick();
    } finally {
      removeAllPostPendingRef.current = false;
      setRemoveAllPostPending(false);
    }
  };

  const confirmRemoveSelected = async () => {
    if (removalBlocked || !scanId || selectedServices.length === 0) return;
    const request = ApiService.removeAllCorruptedChunks(scanId, selectedServices);
    markRemoveSelectedStarting('removeSelected', request);
    try {
      const result = await request;
      setPendingRemoveSelected(false);
      if (!result.started) clearRemoveSelectedPending('removeSelected');
    } catch (error: unknown) {
      console.error('[CorruptionManager] Failed to remove selected findings:', error);
      const title = t('management.corruption.errors.removeAllCorrupted');
      if (pendingRemoveSelectedRef.current) {
        setRemoveSelectedError(failedWith(changeFailure(title, error)));
      } else if (isUnansweredError(error)) {
        notifyError(removeSelectedTitle, t('common.errors.changeNoAnswer'));
      } else {
        notifyError(title, error, {
          logLabel: '[CorruptionManager] Failed to remove selected findings'
        });
      }
      clearRemoveSelectedPending('removeSelected');
    }
  };

  const showsLoadingRows = isLoading && !isScanning && !cachedLoadError;
  const showsScanMeta = hasCachedResults && lastDetectionTime && !isScanBusy && !isLoading;
  // With no saved scan this is drawn hidden, with stand-in values, to hold its room.
  const scanMeta = (
    <>
      {t('common.resultsFromPreviousScan')} · {formattedLastDetection} ·{' '}
      {t(
        detectionMethod === 'structural'
          ? 'management.corruption.methods.structural.label'
          : 'management.corruption.methods.repeatedMiss.label'
      )}
      {detectionMethod === 'repeated_miss' && (
        <> · {t('management.corruption.evidenceWindow', { days: lookbackDays })}</>
      )}
      {detectionMethod === 'structural' && (scanCoverage || !hasCachedResults) && (
        <>
          {' '}
          ·{' '}
          {t('management.corruption.coverageSummary', {
            checked: formatCount(scanCoverage?.filesChecked ?? 0),
            skipped: formatCount(skippedCoverageTotal),
            errors: formatCount(scanCoverage?.ioErrors ?? 0)
          })}
        </>
      )}
    </>
  );

  const controlSelectors = (
    <div className="mgmt-toolbar">
      <div className="flex flex-col gap-2 w-full sm:w-auto sm:flex-row sm:flex-wrap sm:items-center">
        <div className="w-full sm:w-60">
          <EnhancedDropdown
            variant="button"
            options={methodOptions}
            value={displayedDetectionMethod}
            onChange={handleMethodChange}
            disabled={isScanBusy || isAnyRemovalRunning || corruptionRemovalBusy}
            dropdownTitle={t('management.corruption.methodTitle')}
            triggerAriaLabel={t('management.corruption.methodAriaLabel')}
            compactMode={true}
            size="lg"
          />
        </div>
        {displayedDetectionMethod === 'repeated_miss' && (
          <div className="w-full sm:w-56">
            <EnhancedDropdown
              variant="button"
              options={thresholdOptions}
              value={String(missThreshold)}
              onChange={handleThresholdChange}
              disabled={isScanBusy || isAnyRemovalRunning || corruptionRemovalBusy}
              dropdownTitle={t('management.corruption.sensitivityTitle')}
              triggerAriaLabel={t('management.corruption.sensitivityAriaLabel')}
              compactMode={true}
              size="lg"
            />
          </div>
        )}
        {displayedDetectionMethod === 'repeated_miss' && (
          <div className="w-full sm:w-56">
            <EnhancedDropdown
              variant="button"
              options={lookbackOptions}
              value={String(lookbackDays)}
              onChange={handleLookbackChange}
              disabled={isScanBusy || isAnyRemovalRunning || corruptionRemovalBusy}
              dropdownTitle={t('management.corruption.evidenceLookbackTitle')}
              triggerAriaLabel={t('management.corruption.evidenceLookbackAriaLabel')}
              compactMode={true}
              size="lg"
            />
          </div>
        )}
      </div>
      {showsLoadingRows ? (
        <div className="mgmt-scanmeta">
          <HeldHeight loading={scanMeta}>
            <span className="text-skeleton skeleton-shimmer w-3/5" aria-hidden="true" />
          </HeldHeight>
        </div>
      ) : (
        showsScanMeta && <p className="mgmt-scanmeta">{scanMeta}</p>
      )}
    </div>
  );

  const removeAllReason = mockMode
    ? t('management.sections.settings.mockModeActive')
    : isScanBusy
      ? scanActiveReason
      : isCorruptionRemovalActive ||
          startingRemoveAll ||
          removeAllPostPending ||
          anyServiceRemovalPending ||
          startingRemoveSelected
        ? t('management.corruption.removalActive', {
            operation: t('common.notifications.titles.corruptionRemoval')
          })
        : checkingPermissions
          ? t('management.corruption.checkingPermissions')
          : directoryMissing
            ? t(
                !cacheExist
                  ? 'management.directoryNotice.cacheMissingTitle'
                  : 'management.directoryNotice.logsMissingTitle'
              )
            : isReadOnly
              ? t(
                  cacheReadOnly
                    ? 'management.directoryNotice.cacheReadOnlyTitle'
                    : 'management.directoryNotice.logsReadOnlyTitle'
                )
              : logsFull
                ? t('management.directoryNotice.logsDiskFullTitle')
                : isRefreshing
                  ? t('management.corruption.loadingCachedData')
                  : !diskObjectsAvailable
                    ? diskObjectReason
                    : !nginxReopenAvailable
                      ? nginxReopenUnavailableMessage
                      : !scanId
                        ? t(
                            isLoading
                              ? 'management.corruption.loadingCachedData'
                              : cachedLoadError !== null
                                ? 'management.corruption.errors.loadCachedData'
                                : hiddenScanId !== null
                                  ? 'management.corruption.emptyStates.hiddenScan.title'
                                  : 'management.corruption.emptyStates.noCachedData.title'
                          )
                        : projection.total === 0
                          ? t('management.corruption.history.zeroResultTitle')
                          : '';
  // A state that blocks every removal explains itself first, so an empty selection is named only
  // when choosing a service would make the item usable.
  const removeSelectedReason =
    removeAllReason === '' && selectedServices.length === 0
      ? t('management.corruption.nothingSelected')
      : removeAllReason;
  // Only this click reads Removing. A one-service removal disables the item with the reason above.
  const removeAllLabel = startingRemoveAll
    ? t('management.corruption.removing')
    : t(
        detectionMethod === 'structural'
          ? 'management.corruption.removeAllInvalid'
          : 'management.corruption.removeAllSuspects'
      );
  const removeSelectedLabel = t(
    detectionMethod === 'structural'
      ? 'management.corruption.removeSelectedInvalid'
      : 'management.corruption.removeSelectedSuspects'
  );
  const removeServiceLabel = t(
    detectionMethod === 'structural'
      ? 'management.corruption.removeInvalid'
      : 'management.corruption.removeSuspect'
  );

  const headerActions = (
    <SectionHeaderActions>
      {cachedLoadError !== null && !sectionExpanded && <SectionErrorChip />}
      {projection.total > 0 && (
        <SectionHeaderChip variant="neutral" className="badge-count badge-count-warning">
          {t('management.corruption.flaggedCount', {
            count: projection.total,
            formattedCount: formatCount(projection.total)
          })}
        </SectionHeaderChip>
      )}
      {selectedServices.length > 0 && (
        <SectionHeaderChip variant="neutral" className="badge-count">
          {selectedServices.length}
        </SectionHeaderChip>
      )}
      <SectionActionsMenu label={t('management.actions.menuLabel')} width="w-64">
        {(close) => (
          <>
            <DiskObjectActionGate
              available={diskObjectsAvailable && scanGate.available}
              tooltip={diskObjectsAvailable ? scanGate.tooltip : diskObjectReason}
              position="left"
              className="block w-full"
            >
              {displayedDetectionMethod === 'structural' ? (
                <>
                  <DisabledActionGate
                    disabled={scanBlocked || !diskObjectsAvailable}
                    reason={scanReason}
                    label={t('management.corruption.fullScan')}
                    position="left"
                    className="block w-full"
                  >
                    <ActionMenuItem
                      icon={<Search className="w-3.5 h-3.5" />}
                      disabled={scanBlocked || !diskObjectsAvailable}
                      onClick={() => {
                        void startScan('full');
                        close();
                      }}
                    >
                      {t('management.corruption.fullScan')}
                    </ActionMenuItem>
                  </DisabledActionGate>
                  <DisabledActionGate
                    disabled={scanBlocked || !diskObjectsAvailable}
                    reason={scanReason}
                    label={t('management.corruption.incrementalScan')}
                    position="left"
                    className="block w-full"
                  >
                    <ActionMenuItem
                      icon={<Zap className="w-3.5 h-3.5" />}
                      disabled={scanBlocked || !diskObjectsAvailable}
                      onClick={() => {
                        void startScan('incremental');
                        close();
                      }}
                    >
                      {t('management.corruption.incrementalScan')}
                    </ActionMenuItem>
                  </DisabledActionGate>
                </>
              ) : (
                <DisabledActionGate
                  disabled={scanBlocked || !diskObjectsAvailable}
                  reason={scanReason}
                  label={t('common.scan')}
                  position="left"
                  className="block w-full"
                >
                  <ActionMenuItem
                    icon={<Search className="w-3.5 h-3.5" />}
                    disabled={scanBlocked || !diskObjectsAvailable}
                    onClick={() => {
                      void startScan();
                      close();
                    }}
                  >
                    {t('common.scan')}
                  </ActionMenuItem>
                </DisabledActionGate>
              )}
            </DiskObjectActionGate>
            <DisabledActionGate
              disabled={
                isLoading ||
                isRefreshing ||
                isScanBusy ||
                isAnyRemovalRunning ||
                corruptionRemovalBusy
              }
              reason={
                isLoading && loadReason === ''
                  ? t('management.corruption.loadingCachedData')
                  : loadReason
              }
              label={t('common.load')}
              position="left"
              className="block w-full"
            >
              <ActionMenuItem
                icon={<RefreshCw className="w-3.5 h-3.5" />}
                disabled={
                  isLoading ||
                  isRefreshing ||
                  isScanBusy ||
                  isAnyRemovalRunning ||
                  corruptionRemovalBusy
                }
                onClick={() => {
                  void loadCachedData(true);
                  close();
                }}
              >
                {t('common.load')}
              </ActionMenuItem>
            </DisabledActionGate>
            <ActionMenuDivider />
            <DiskObjectActionGate
              available={diskObjectsAvailable}
              tooltip={diskObjectReason}
              position="left"
              className="block w-full"
            >
              <NginxReopenActionGate
                available={nginxReopenAvailable}
                tooltip={nginxReopenUnavailableMessage}
                position="left"
                className="block w-full"
              >
                <DisabledActionGate
                  disabled={
                    removalBlocked || selectedServices.length === 0 || !diskObjectsAvailable
                  }
                  reason={removeSelectedReason}
                  label={removeSelectedLabel}
                  position="left"
                  className="block w-full"
                >
                  <ActionMenuDangerItem
                    icon={<Trash2 className="w-3.5 h-3.5" />}
                    disabled={
                      removalBlocked || selectedServices.length === 0 || !diskObjectsAvailable
                    }
                    onClick={() => {
                      setRemoveSelectedError(null);
                      setPendingRemoveSelected(true);
                      close();
                    }}
                  >
                    {removeSelectedLabel}
                  </ActionMenuDangerItem>
                </DisabledActionGate>
              </NginxReopenActionGate>
            </DiskObjectActionGate>
            <DiskObjectActionGate
              available={diskObjectsAvailable}
              tooltip={diskObjectReason}
              position="left"
              className="block w-full"
            >
              <NginxReopenActionGate
                available={nginxReopenAvailable}
                tooltip={nginxReopenUnavailableMessage}
                position="left"
                className="block w-full"
              >
                <DisabledActionGate
                  disabled={removalBlocked || !diskObjectsAvailable}
                  reason={removeAllReason}
                  label={removeAllLabel}
                  position="left"
                  className="block w-full"
                >
                  <ActionMenuDangerItem
                    icon={<Trash2 className="w-3.5 h-3.5" />}
                    disabled={removalBlocked || !diskObjectsAvailable}
                    onClick={() => {
                      setRemoveAllError(null);
                      setPendingRemoveAll(true);
                      close();
                    }}
                  >
                    {removeAllLabel}
                  </ActionMenuDangerItem>
                </DisabledActionGate>
              </NginxReopenActionGate>
            </DiskObjectActionGate>
          </>
        )}
      </SectionActionsMenu>
    </SectionHeaderActions>
  );

  /* The two scan modes used to explain themselves in a pair of paragraphs above the controls,
     which is a lot of prose to read past every time the section is open. It lives here instead,
     where the rest of the section's documentation already is. */
  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.corruption.help.aboutTitle')}>
        {t('management.corruption.summary')}
      </HelpSection>
      {/* What separates the two methods is what they can prove, which is the thing to know before
          picking one. The dropdown already carries a one-line description of each, so these say
          when to reach for which instead of repeating it. */}
      <HelpSection title={t('management.corruption.help.methodsTitle')} variant="subtle">
        <HelpDefinition
          items={[
            {
              term: t('management.corruption.methods.structural.label'),
              description: t('management.corruption.help.structuralWhen')
            },
            {
              term: t('management.corruption.methods.repeatedMiss.label'),
              description: t('management.corruption.help.repeatedMissWhen')
            }
          ]}
        />
      </HelpSection>
      <HelpSection title={t('management.corruption.help.scanModesTitle')} variant="subtle">
        {t('management.corruption.structuralScanHelp')}
      </HelpSection>
      {/* Three scans look at the same cache and answer different questions, so each one says what
          it leaves to the other two. Damaged-but-owned here, owned-but-gone in eviction, and
          present-but-unclaimed in game detection. */}
      <HelpSection title={t('management.corruption.help.vsOthersTitle')} variant="subtle">
        {t('management.corruption.help.vsOthers')}
      </HelpSection>
      <HelpNote type="warning">{t('management.corruption.incrementalScanLimitation')}</HelpNote>
    </HelpPopover>
  );

  const hasRows = hasCachedResults && projection.rows.length > 0;
  const loadErrorBlock = cachedLoadError && (
    <ErrorBlock
      title={t('management.corruption.errors.loadCachedData')}
      message={cachedLoadError}
      retryLabel={t('common.retry')}
      onRetry={() => loadCachedData()}
      retrying={isLoading || isRefreshing}
    />
  );
  const loadingRows = (
    <div role="status" aria-live="polite" aria-busy="true">
      <span className="sr-only">{t('management.corruption.loadingCachedData')}</span>
      <div className="space-y-3" aria-hidden="true">
        <div className="skeleton-shimmer rounded h-5 w-28" />
        <div className="mgmt-list">
          {Array.from({ length: 4 }).map((_, i) => (
            <div key={i} className="mgmt-row flex-wrap">
              <div className="skeleton-shimmer rounded h-5 w-5 flex-shrink-0" />
              <div className="mgmt-row__body">
                <div
                  className={`skeleton-shimmer rounded h-3.5 ${i % 2 === 0 ? 'w-2/5' : 'w-1/2'}`}
                />
              </div>
              <div className="mgmt-row__actions mgmt-corruption-actions flex-wrap justify-end">
                <div className="skeleton-shimmer rounded-full h-5 w-24" />
                <div className="skeleton-shimmer rounded h-7 w-7" />
                <div className="skeleton-shimmer rounded h-7 w-20" />
              </div>
            </div>
          ))}
        </div>
      </div>
    </div>
  );

  return (
    <>
      <AccordionSection
        title={t('management.corruption.title')}
        shortTitle={t('management.corruption.titleShort')}
        titleAccessory={helpAccessory}
        icon={AlertTriangle}
        isExpanded={sectionExpanded}
        onToggle={() => setSectionExpanded((expanded) => !expanded)}
        badge={headerActions}
      >
        <div className="space-y-3">
          {controlSelectors}

          {isScanning && (
            <LoadingState
              variant="spinner"
              message={t(
                isScanCanceling
                  ? 'common.notifications.canceling'
                  : displayedDetectionMethod !== 'structural'
                    ? 'management.corruption.scanningRepeatedMissMessage'
                    : isInitialBaselineBuild
                      ? 'management.corruption.buildingStructuralBaselineMessage'
                      : activeScanResumed && activeRunningScanAction === 'incremental'
                        ? 'management.corruption.resumingStructuralIncrementalMessage'
                        : activeRunningScanAction === 'incremental'
                          ? 'management.corruption.scanningStructuralIncrementalMessage'
                          : activeRunningScanAction === 'full'
                            ? 'management.corruption.scanningStructuralFullMessage'
                            : 'management.corruption.scanningStructuralMessage'
              )}
            />
          )}

          {(isScanning || hasRows) && loadErrorBlock}

          {showsLoadingRows ? (
            loadingRows
          ) : isScanning ? null : hasRows ? (
            <div className="space-y-3">
              <div className="flex flex-wrap items-center gap-3">
                <DisabledActionGate
                  disabled={selectionBlocked}
                  reason={selectionBlocked ? removeAllReason : ''}
                  label={selectAllLabel}
                >
                  <Checkbox
                    checked={allVisibleSelected}
                    onChange={() => selection.setMany(serviceKeys, !allVisibleSelected)}
                    disabled={selectionBlocked || serviceKeys.length === 0}
                    label={selectAllLabel}
                  />
                </DisabledActionGate>
              </div>
              <div className="mgmt-list">
                {projection.rows.map(({ service, count }) => {
                  const isExpanded = expandedService === service;
                  // Each active removal names its own row, so a waiting one keeps its spinner
                  // beside a running one.
                  const isRemoving =
                    runs.some(
                      (removal) =>
                        isActiveCorruptionRemoval(removal) && removal.details?.service === service
                    ) || isServiceRemovalPending(service);
                  const selectLabel = t('management.batchSelect.selectItem', {
                    name: formatServiceLabel(service)
                  });
                  return (
                    <div key={`corruption-${service}`}>
                      <div
                        className="mgmt-row mgmt-row--interactive focus-ring--inset flex-wrap cursor-pointer"
                        {...rowToggleHandlers(() => toggleDetails(service))}
                      >
                        {/* Missing disk objects and a closed reopen gate block removal only, so
                            their reasons never reach a checkbox that is still usable. */}
                        <DisabledActionGate
                          disabled={selectionBlocked || isRemoving}
                          reason={selectionBlocked ? removeAllReason : ''}
                          label={selectLabel}
                          className="inline-flex flex-shrink-0"
                        >
                          <Checkbox
                            checked={selection.isSelected(service)}
                            onChange={() => selection.toggle(service)}
                            disabled={selectionBlocked || isRemoving}
                            aria-label={selectLabel}
                            className="flex-shrink-0"
                          />
                        </DisabledActionGate>
                        <div className="mgmt-row__body">
                          <p className="mgmt-row__title mgmt-row__title--service truncate">
                            {formatServiceLabel(service)}
                          </p>
                        </div>
                        <div className="mgmt-row__actions mgmt-corruption-actions flex-wrap justify-end">
                          <Badge variant="neutral" className="badge-count badge-count-warning">
                            {t('management.corruption.flaggedCount', {
                              count,
                              formattedCount: formatCount(count)
                            })}
                          </Badge>
                          <DiskObjectActionGate
                            available={diskObjectsAvailable}
                            tooltip={diskObjectReason}
                          >
                            <NginxReopenActionGate
                              available={nginxReopenAvailable}
                              tooltip={nginxReopenUnavailableMessage}
                            >
                              <DisabledActionGate
                                disabled={
                                  removalBlocked ||
                                  loadingDetailsServices.has(service) ||
                                  !diskObjectsAvailable
                                }
                                reason={
                                  isRemoving
                                    ? ''
                                    : removeAllReason !== ''
                                      ? removeAllReason
                                      : loadingDetailsServices.has(service)
                                        ? t('management.corruption.loadingDetails')
                                        : ''
                                }
                                label={removeServiceLabel}
                              >
                                <Button
                                  onClick={() => requestServiceRemoval(service)}
                                  awaitPermissions
                                  loading={isRemoving}
                                  disabled={
                                    removalBlocked ||
                                    loadingDetailsServices.has(service) ||
                                    !diskObjectsAvailable
                                  }
                                  variant="filled"
                                  color="destructive"
                                  size="xs"
                                >
                                  {removeServiceLabel}
                                </Button>
                              </DisabledActionGate>
                            </NginxReopenActionGate>
                          </DiskObjectActionGate>
                          {/* Ends the row: the expander is the quietest control here, and sitting
                              between the count and the remove button it split the pair that belong
                              together. */}
                          <Button
                            type="button"
                            variant="accordion"
                            size="sm"
                            open={isExpanded}
                            className="btn-icon-square btn-icon-square--sm pointer-target-44"
                            onClick={() => toggleDetails(service)}
                            aria-label={
                              isExpanded
                                ? t('management.corruption.collapseDetails', {
                                    service: formatServiceLabel(service)
                                  })
                                : t('management.corruption.expandDetails', {
                                    service: formatServiceLabel(service)
                                  })
                            }
                            aria-expanded={isExpanded}
                          >
                            <ChevronDown
                              className={`w-4 h-4 transition duration-200 ease-out${
                                isExpanded
                                  ? ' rotate-180 text-themed-accent'
                                  : ' rotate-0 text-themed-muted'
                              }`}
                            />
                          </Button>
                        </div>
                      </div>
                      <CollapsibleRegion open={isExpanded} contentClassName="mgmt-row-detail">
                        {detailErrors[service] !== undefined ? (
                          <ErrorBlock
                            title={t('management.corruption.errors.loadDetails', {
                              service: formatServiceLabel(service)
                            })}
                            message={detailErrors[service]}
                            retryLabel={t('common.retry')}
                            onRetry={() => loadDetails(service)}
                            retrying={loadingDetailsServices.has(service)}
                          />
                        ) : loadingDetailsServices.has(service) ? (
                          <LoadingState
                            variant="spinner"
                            message={t('management.corruption.loadingDetails')}
                          />
                        ) : corruptionDetails[service]?.length > 0 ? (
                          <CorruptionChunkList
                            chunks={corruptionDetails[service]}
                            className="csb--flow"
                          />
                        ) : (
                          <EmptyState
                            variant="text"
                            title={t('management.corruption.noDetailsAvailable')}
                          />
                        )}
                      </CollapsibleRegion>
                    </div>
                  );
                })}
              </div>
            </div>
          ) : (
            <HeldHeight
              loading={
                showsScanMeta ? (
                  loadingRows
                ) : (
                  <div className="flex flex-col gap-2">
                    <p className="mgmt-scanmeta">{scanMeta}</p>
                    {loadingRows}
                  </div>
                )
              }
            >
              {loadErrorBlock}
              {hasCachedResults ? (
                <EmptyState
                  icon={CircleCheck}
                  title={t(
                    detectionMethod === 'structural'
                      ? 'management.corruption.emptyStates.noCorrupted.structuralTitle'
                      : 'management.corruption.emptyStates.noCorrupted.repeatedMissTitle'
                  )}
                  subtitle={t(
                    detectionMethod === 'structural'
                      ? 'management.corruption.emptyStates.noCorrupted.structuralSubtitle'
                      : 'management.corruption.emptyStates.noCorrupted.repeatedMissSubtitle'
                  )}
                />
              ) : !isScanBusy && !cachedLoadError ? (
                <EmptyState
                  icon={Search}
                  title={t(
                    hiddenScanId !== null
                      ? 'management.corruption.emptyStates.hiddenScan.title'
                      : 'management.corruption.emptyStates.noCachedData.title'
                  )}
                  subtitle={t(
                    hiddenScanId !== null
                      ? 'management.corruption.emptyStates.hiddenScan.subtitle'
                      : detectionMethod === 'structural'
                        ? 'management.corruption.emptyStates.noCachedData.structuralSubtitle'
                        : 'management.corruption.emptyStates.noCachedData.repeatedMissSubtitle'
                  )}
                />
              ) : null}
            </HeldHeight>
          )}

          <CorruptionScanHistory
            authMode={authMode}
            mockMode={mockMode}
            refreshKey={historyRefreshKey}
            deletionLocked={isScanBusy || isAnyRemovalRunning || corruptionRemovalBusy}
            onCurrentSnapshotDeleted={handleCurrentSnapshotDeleted}
          />
        </div>
      </AccordionSection>

      <ConfirmationModal
        opened={pendingRemoveAll}
        onClose={() => setPendingRemoveAll(false)}
        onConfirm={() => void confirmRemoveAll()}
        title={removeAllTitle}
        confirmLabel={t(
          detectionMethod === 'structural'
            ? 'management.corruption.modal.removeAllStructuralConfirm'
            : 'management.corruption.modal.removeAllRepeatedMissConfirm'
        )}
        loading={removeAllPostPending}
        confirmDisabled={baseRemovalBlocked || anyServiceRemovalPending || startingRemoveSelected}
      >
        <p className="text-themed-secondary">
          {t(
            detectionMethod === 'structural'
              ? 'management.corruption.modal.confirmRemoveAllStructural'
              : 'management.corruption.modal.confirmRemoveAllRepeatedMiss',
            {
              services: projection.serviceTotal,
              candidates: formatCount(projection.total)
            }
          )}
        </p>
        <CorruptionRemovalWarning
          detectionMethod={detectionMethod}
          scopeNote={t('management.corruption.modal.removalScopeAllServices')}
        />
        {removeAllError !== null && (
          <Alert
            key={removeAllError.attempt}
            color="error"
            icon={null}
            title={removeAllError.title}
          >
            {removeAllError.text}
          </Alert>
        )}
      </ConfirmationModal>

      <ConfirmationModal
        opened={pendingRemoveSelected}
        onClose={() => setPendingRemoveSelected(false)}
        onConfirm={() => void confirmRemoveSelected()}
        title={removeSelectedTitle}
        confirmLabel={t(
          detectionMethod === 'structural'
            ? 'management.corruption.modal.removeSelectedStructuralConfirm'
            : 'management.corruption.modal.removeSelectedRepeatedMissConfirm',
          { count: selectedServices.length }
        )}
        loading={startingRemoveSelected}
        confirmDisabled={
          baseRemovalBlocked ||
          anyServiceRemovalPending ||
          startingRemoveAll ||
          removeAllPostPending ||
          selectedServices.length === 0
        }
      >
        <p className="text-themed-secondary">
          {t(
            detectionMethod === 'structural'
              ? 'management.corruption.modal.confirmRemoveSelectedStructural'
              : 'management.corruption.modal.confirmRemoveSelectedRepeatedMiss',
            {
              services: selectedServices.length,
              candidates: formatCount(selectedTotal)
            }
          )}
        </p>
        <CorruptionRemovalWarning detectionMethod={detectionMethod} />
        {removeSelectedError !== null && (
          <Alert
            key={removeSelectedError.attempt}
            color="error"
            icon={null}
            title={removeSelectedError.title}
          >
            {removeSelectedError.text}
          </Alert>
        )}
      </ConfirmationModal>

      <ConfirmationModal
        opened={pendingServiceRemoval !== null}
        onClose={() => setPendingServiceRemoval(null)}
        onConfirm={() => void confirmServiceRemoval()}
        title={serviceRemovalTitle}
        confirmLabel={t(
          detectionMethod === 'structural'
            ? 'management.corruption.modal.removeInvalidFiles'
            : 'management.corruption.modal.removeSuspects'
        )}
        loading={shownServiceRemoval !== null && isServiceRemovalPending(shownServiceRemoval)}
        confirmDisabled={
          baseRemovalBlocked ||
          startingRemoveAll ||
          removeAllPostPending ||
          startingRemoveSelected ||
          !pendingServiceRemoval
        }
      >
        <p className="text-themed-secondary">
          {t(
            detectionMethod === 'structural'
              ? 'management.corruption.modal.confirmRemoveStructural'
              : 'management.corruption.modal.confirmRemoveRepeatedMiss',
            {
              service: shownServiceRemoval ? formatServiceLabel(shownServiceRemoval) : undefined
            }
          )}
        </p>
        <CorruptionRemovalWarning
          detectionMethod={detectionMethod}
          scopeNote={t('management.corruption.modal.removalScopeService', {
            count: corruptionCounts[shownServiceRemoval ?? ''] ?? 0,
            service: shownServiceRemoval ? formatServiceLabel(shownServiceRemoval) : undefined
          })}
        />
        {serviceRemovalError !== null && (
          <Alert
            key={serviceRemovalError.attempt}
            color="error"
            icon={null}
            title={serviceRemovalError.title}
          >
            {serviceRemovalError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </>
  );
};

export default CorruptionManager;
