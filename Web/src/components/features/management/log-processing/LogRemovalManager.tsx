// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { useOptimisticPending } from '@/hooks/useOptimisticPending';
import { useOperationBusy } from '@/hooks/useOperationBusy';
import { useSelectionSet } from '@/hooks/useSelectionSet';
import { useHeldValue } from '@hooks/useHeldValue';
import { useTranslation } from 'react-i18next';
import { FileText, RefreshCw, Trash2 } from 'lucide-react';
import '../managementSectionContent.css';
import ApiService from '@services/api.service';
import { ApiError } from '@services/apiError';
import { type AuthMode } from '@services/auth.service';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { useNotifications } from '@contexts/notifications';
import { NOTIFICATION_TITLE_KEYS } from '@contexts/notifications/notificationTitleKeys';
import { REMOVAL_TYPES } from '@contexts/notifications/constants';
import { useBulkRemoval, type LogBatchEntry } from '@contexts/BulkRemovalContext';
import { useConfig } from '@contexts/useConfig';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useManagerLoading } from '@/hooks/useManagerLoading';
import { useReconnectRefetch } from '@/hooks/useReconnectRefetch';
import { AccordionSection } from '@components/ui/AccordionSection';
import Badge from '@components/ui/Badge';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { Button } from '@components/ui/Button';
import { Checkbox } from '@components/ui/Checkbox';
import { Alert } from '@components/ui/Alert';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { DatasourceListItem, DatasourceListSkeleton } from '@components/ui/DatasourceListItem';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import {
  SectionErrorChip,
  SectionHeaderActions,
  SectionHeaderChip
} from '@components/ui/SectionHeaderActions';
import { ActionMenuItem, ActionMenuDangerItem, ActionMenuDivider } from '@components/ui/ActionMenu';
import { formatCount } from '@utils/formatters';
import { EmptyState } from '@components/ui/ManagerCard';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import type { DatasourceInfo, DatasourceServiceCounts } from '@/types';
import { getNginxReopenGate } from '@utils/nginxReopenAvailability';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';
import { useSectionExpanded } from '@hooks/useSectionExpanded';

// Main services that should always be shown first
const MAIN_SERVICES = [
  'steam',
  'epicgames',
  'riot',
  'blizzard',
  'origin',
  'uplay',
  'gog',
  'wsus',
  'microsoft',
  'sony',
  'nintendo',
  'apple'
];

const ServiceRow: React.FC<{
  service: string;
  count: number;
  isRemoving: boolean;
  isDisabled: boolean;
  onClick: () => void;
  clearLabel: string;
  entriesLabel: string;
  selected: boolean;
  onSelectToggle: () => void;
  selectLabel: string;
  selectDisabled: boolean;
  selectDisabledReason: string;
  clearTooltip: string;
}> = ({
  service,
  count,
  isRemoving,
  isDisabled,
  onClick,
  clearLabel,
  entriesLabel,
  selected,
  onSelectToggle,
  selectLabel,
  selectDisabled,
  selectDisabledReason,
  clearTooltip
}) => {
  // No row-level click or keyboard action exists here - only the nested Checkbox and the
  // clear Button are interactive - so the row carries no hover/focus affordance suggesting
  // otherwise.
  return (
    <div className="mgmt-row">
      <DisabledActionGate
        disabled={selectDisabled}
        reason={selectDisabledReason}
        label={selectLabel}
      >
        <Checkbox
          checked={selected}
          onChange={onSelectToggle}
          disabled={selectDisabled}
          aria-label={selectLabel}
          className="flex-shrink-0"
        />
      </DisabledActionGate>
      <div className="mgmt-row__body">
        {/* Display-only fold (xboxlive -> Xbox): the raw LogEntries.Service tag stays on keys
            and API calls - on-disk cache filenames are md5(tag+url), so the tag itself must
            never be relabeled. */}
        <p className="mgmt-row__title capitalize truncate">{formatServiceLabel(service)}</p>
        <p className="mgmt-row__meta">
          {formatCount(count)} {entriesLabel}
        </p>
      </div>
      <div className="mgmt-row__actions">
        <DisabledActionGate disabled={isDisabled} reason={clearTooltip} label={clearLabel}>
          <Button
            onClick={onClick}
            awaitPermissions
            disabled={isDisabled}
            variant="filled"
            color="destructive"
            size="sm"
            loading={isRemoving}
          >
            {clearLabel}
          </Button>
        </DisabledActionGate>
      </div>
    </div>
  );
};

interface CountsRead {
  countEventArrived: boolean;
  permissionsEventArrived: boolean;
}

type ShownDatasourceCounts = DatasourceServiceCounts & {
  hasEmptyAnswer?: boolean;
};

interface LogRemovalManagerProps {
  authMode: AuthMode;
  mockMode: boolean;
  onError?: (message: string, error?: unknown) => void;
}

const LogRemovalManager: React.FC<LogRemovalManagerProps> = ({ authMode, mockMode, onError }) => {
  const { t } = useTranslation();
  const { runs, isAnyRemovalRunning, addNotification } = useNotifications();
  const { runLogRemoval, isLogRemovalRunning: isBatchRunning } = useBulkRemoval();
  const isUnmappedRemovalRunning = useOperationBusy({
    types: ['unmapped_file_removal'],
    status: ['running', 'canceling']
  });
  const unmappedRemovalReason = t('management.storage.unmappedRemovalRunning');
  const { on, off, isConnected } = useSignalR();
  const { config } = useConfig();

  // The per-datasource service-count endpoint does not carry the source layout, so join it
  // from the config datasource list by name to drive the bare-metal displays below.
  const configuredDatasources = config.dataSources;
  const datasourceInfoByName = useMemo<Map<string, DatasourceInfo>>(
    () => new Map(configuredDatasources.map((ds) => [ds.name, ds])),
    [configuredDatasources]
  );

  // State
  const [datasourceCounts, setDatasourceCounts] = useState<ShownDatasourceCounts[]>([]);
  const [expandedDatasources, setExpandedDatasources] = useState<Set<string>>(new Set());
  const [pendingServiceRemoval, setPendingServiceRemoval] = useState<{
    datasource: string;
    service: string;
  } | null>(null);
  const shownServiceRemoval = useHeldValue(pendingServiceRemoval);
  const pendingServiceRemovalRef = useRef(pendingServiceRemoval);
  pendingServiceRemovalRef.current = pendingServiceRemoval;
  const [serviceRemovalError, setServiceRemovalError] = useState<ChangeFailure | null>(null);
  const [pendingLogFileDeletion, setPendingLogFileDeletion] = useState<string | null>(null);
  // Datasources whose log file delete is in flight; each busies only its own Delete button.
  const deletingLogFiles = useSelectionSet<string>();
  const deletingLogFileRef = useRef(new Set<string>());
  const shownLogFileDeletion = useHeldValue(pendingLogFileDeletion);
  // Read when a delete answers, to learn whether the person closed the dialog while it waited.
  const pendingLogFileDeletionRef = useRef(pendingLogFileDeletion);
  pendingLogFileDeletionRef.current = pendingLogFileDeletion;
  const [logFileDeleteError, setLogFileDeleteError] = useState<ChangeFailure | null>(null);
  const [showMoreServices, setShowMoreServices] = useState<Record<string, boolean>>({});
  const [showBatchConfirm, setShowBatchConfirm] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const countsRequestRef = useRef<CountsRead | null>(null);

  // Client-only selection of (datasource::service) pairs for the "Remove Selected"
  // batch. Toggling a checkbox never hits the network - the batch runs only on confirm.
  const selection = useSelectionSet<string>();
  const selectionRef = useRef(selection);
  selectionRef.current = selection;
  const { isLoading, isRefreshing, hasInitiallyLoaded, beginLoad, markLoaded, markFailed } =
    useManagerLoading(true);
  const {
    isPending: isServiceRemovalPending,
    anyPending: anyServiceRemovalPending,
    markStarting: markServiceRemovalStarting,
    clearPending: clearServiceRemovalPending,
    clearOnNotification: clearServiceRemovalOnNotification
  } = useOptimisticPending<string>();
  const [sectionExpanded, setSectionExpanded] = useSectionExpanded(
    'management-log-removal-expanded',
    false
  );
  useAccordionGroupItem('storage-log-removal', sectionExpanded, () =>
    setSectionExpanded((prev) => !prev)
  );

  // Derive active log removal from the server's run list. A canceling run still names the service
  // it is removing, and every datasource's row for that service shows it; a waiting one names none.
  const activeLogRemovalNotification = runs.find(
    (n) => n.type === 'log_removal' && (n.status === 'running' || n.status === 'canceling')
  );
  const activeLogRemoval =
    (activeLogRemovalNotification?.details?.service as string | null) ?? null;
  // Own-card gate: any running OR waiting log removal disables every remove button
  // in this card (per-service rows and log-file deletion gate together).
  const isLogRemovalActive = useOperationBusy({
    types: ['log_removal'],
    status: ['running', 'queued']
  });
  // Canceling leaves `running`. The batch queue stays busy, and Select all has to keep the
  // same sentence it showed while the run was running.
  const isLogRemovalCanceling = useOperationBusy({
    types: ['log_removal'],
    status: ['canceling']
  });
  const logRemovalRowBusy = isLogRemovalActive || isLogRemovalCanceling;
  // A Clear the server has not listed yet disables the same controls, so it gives the same reason.
  const logRemovalActiveReason =
    logRemovalRowBusy || anyServiceRemovalPending ? t('management.logRemoval.removalRunning') : '';
  const activeOtherRemoval = runs.find(
    (n) => REMOVAL_TYPES.includes(n.type) && (n.status === 'running' || n.status === 'canceling')
  );
  const otherRemovalTitleKey = activeOtherRemoval
    ? NOTIFICATION_TITLE_KEYS[activeOtherRemoval.type]
    : null;
  const otherRemovalReason =
    otherRemovalTitleKey !== null
      ? t('management.logRemoval.otherRemovalRunning', {
          operation: t(otherRemovalTitleKey)
        })
      : '';
  const selectAllLogRemovalBusy =
    isLogRemovalActive || isLogRemovalCanceling || isBatchRunning || anyServiceRemovalPending;
  // Another kind of removal does not block selecting: Remove selected queues behind it, so Select
  // all stays open like the row checkboxes.
  const selectAllDisabled = mockMode || authMode !== 'authenticated' || selectAllLogRemovalBusy;
  const selectAllDisabledReason = selectAllLogRemovalBusy
    ? t('management.logRemoval.removalRunning')
    : '';

  useEffect(() => {
    if (!hasInitiallyLoaded) {
      void loadData();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [hasInitiallyLoaded]);

  // Refetch whenever the backend invalidates the per-service counts cache. This is the
  // single live-update signal covering every log writer (manual clear, eviction log
  // purge, partial cache removals) - the backend broadcasts it from the one invalidation
  // choke point, so this panel never needs a manual refresh after a removal. A log folder
  // answering again after a mount stall also clears a failed count via DirectoryPermissionsChanged.
  // One event read stays open at a time; events arriving meanwhile mark that read, and its answer
  // is followed by one more read. Re-subscribe once hasInitiallyLoaded turns true so event reads
  // refresh in place instead of showing the initial scanning state.
  useEffect(() => {
    const requestCountsFromEvent = (isPermissionsEvent: boolean) => {
      const active = countsRequestRef.current;
      if (active !== null) {
        active.countEventArrived = true;
        if (isPermissionsEvent) {
          active.permissionsEventArrived = true;
        }
        return;
      }
      void loadData(true);
    };
    const handleServiceCountsChanged = () => {
      requestCountsFromEvent(false);
    };
    const handleDirectoryPermissionsChanged = () => {
      requestCountsFromEvent(true);
    };
    // A canceled removal has usually already deleted some entries, so it must reload the
    // list exactly like a completed or failed one.
    const handleLogRemovalComplete = () => {
      requestCountsFromEvent(false);
    };
    on('ServiceCountsChanged', handleServiceCountsChanged);
    on('DirectoryPermissionsChanged', handleDirectoryPermissionsChanged);
    on('LogRemovalComplete', handleLogRemovalComplete);
    return () => {
      off('ServiceCountsChanged', handleServiceCountsChanged);
      off('DirectoryPermissionsChanged', handleDirectoryPermissionsChanged);
      off('LogRemovalComplete', handleLogRemovalComplete);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [on, off, hasInitiallyLoaded, mockMode]);

  // A ServiceCountsChanged broadcast during a socket drop is missed, leaving the per-service
  // counts stale until remount. Refetch once the connection re-establishes.
  useReconnectRefetch(isConnected, () => void loadData(true));

  // Clear optimistic pending as soon as the matching running removal appears
  useEffect(() => {
    if (anyServiceRemovalPending && activeLogRemoval) {
      datasourceCounts.forEach((ds) => {
        const key = `${ds.datasource}:${activeLogRemoval}`;
        clearServiceRemovalOnNotification(key, runs, (n, k) => {
          const [, svc] = k.split(':');
          return n.type === 'log_removal' && n.status === 'running' && n.details?.service === svc;
        });
      });
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [runs]);

  const loadData = async (forceRefresh = false) => {
    // Mock mode has no logs behind it and every remove button in this card is already disabled
    // there, so the per-service counts stay empty rather than reporting a real machine's.
    if (mockMode) {
      markLoaded();
      return;
    }
    const request: CountsRead = {
      countEventArrived: false,
      permissionsEventArrived: false
    };
    countsRequestRef.current = request;
    // A failure on screen stays until this read answers, so its Retry keeps the box.
    beginLoad(forceRefresh);
    while (true) {
      try {
        const dsCounts = await ApiService.getServiceLogCountsByDatasource();
        if (countsRequestRef.current !== request) return;
        setDatasourceCounts((previous) => {
          const previousByName = new Map(previous.map((row) => [row.datasource, row]));
          return dsCounts.map((row) => {
            if (!row.countQueued) return row;
            const prior = previousByName.get(row.datasource);
            if (!prior || prior.countFailed) return row;
            const priorHasEntries = Object.values(prior.serviceCounts).some((count) => count > 0);
            if (priorHasEntries) {
              return {
                ...row,
                serviceCounts: prior.serviceCounts,
                unreadableLogs: prior.unreadableLogs
              };
            }
            if (!prior.countQueued || prior.hasEmptyAnswer) {
              return {
                ...row,
                unreadableLogs: prior.unreadableLogs,
                hasEmptyAnswer: true
              };
            }
            return row;
          });
        });
        setLoadError(null);
        markLoaded();
        // The log can have changed after these counts were taken. A row whose count failed shows
        // no counts, so it waits for Retry or a permissions event.
        const rerunForCounts = request.countEventArrived && dsCounts.some((ds) => !ds.countFailed);
        const rerunForPermissions =
          request.permissionsEventArrived && dsCounts.some((ds) => ds.countFailed);
        if (rerunForCounts || rerunForPermissions) {
          request.countEventArrived = false;
          request.permissionsEventArrived = false;
          continue;
        }
        countsRequestRef.current = null;
        return;
      } catch (err: unknown) {
        if (countsRequestRef.current !== request) return;
        if (request.permissionsEventArrived) {
          request.countEventArrived = false;
          request.permissionsEventArrived = false;
          continue;
        }
        countsRequestRef.current = null;
        // markFailed only stops the spinner, which on its own reads as "this card has no logs".
        console.error('Failed to load log data:', getErrorMessage(err));
        setLoadError(getErrorMessage(err));
        markFailed();
        return;
      }
    }
  };

  const executeRemoveServiceLogs = async (datasourceName: string, serviceName: string) => {
    if (authMode !== 'authenticated') {
      onError?.(t('common.fullAuthRequired'));
      return;
    }

    const key = `${datasourceName}:${serviceName}`;
    if (isServiceRemovalPending(key)) return;
    const request = ApiService.removeServiceFromDatasourceLogs(datasourceName, serviceName);
    markServiceRemovalStarting(key, request);
    const title = t('management.logRemoval.errors.removeServiceFailed', {
      service: formatServiceLabel(serviceName)
    });

    try {
      const result = await request;
      if (result?.status === 'queued' || result?.status === 'alreadyRunning') {
        // Wait-queue model: a waiting/deduplicated response is a SUCCESS, not an error - the
        // run's purple waiting card owns the UI until promotion. Release the button's
        // optimistic pending now: the waiting card carries no per-service details, so the
        // running-notification matcher would never clear it.
        setPendingServiceRemoval((current) =>
          current?.datasource === datasourceName && current?.service === serviceName
            ? null
            : current
        );
        clearServiceRemovalPending(key);
      } else if (result && (result.status === 'running' || result.operationId)) {
        // Accepted: the server's run row opens the card.
        setPendingServiceRemoval((current) =>
          current?.datasource === datasourceName && current?.service === serviceName
            ? null
            : current
        );
      } else {
        const message = t('management.logRemoval.errors.unexpectedResponse', {
          service: formatServiceLabel(serviceName)
        });
        if (
          pendingServiceRemovalRef.current?.datasource === datasourceName &&
          pendingServiceRemovalRef.current?.service === serviceName
        ) {
          setServiceRemovalError(failedWith({ title, text: message }));
        } else {
          onError?.(message);
        }
        clearServiceRemovalPending(key);
      }
    } catch (err: unknown) {
      // A read-only refusal carries its own stage key, translated with the datasource it names.
      console.error('Failed to remove service logs:', getErrorMessage(err));
      if (
        pendingServiceRemovalRef.current?.datasource === datasourceName &&
        pendingServiceRemovalRef.current?.service === serviceName
      ) {
        setServiceRemovalError(failedWith(changeFailure(title, err)));
      } else if (isUnansweredError(err)) {
        onError?.(
          t('management.logRemoval.modal.removeServiceLogs'),
          t('common.errors.changeNoAnswer')
        );
      } else {
        onError?.(title, err);
      }
      clearServiceRemovalPending(key);
    }
  };

  const handleRemoveServiceLogs = useCallback(
    (datasourceName: string, serviceName: string) => {
      if (authMode !== 'authenticated') {
        onError?.(t('common.fullAuthRequired'));
        return;
      }
      setServiceRemovalError(null);
      setPendingServiceRemoval({ datasource: datasourceName, service: serviceName });
    },
    [authMode, onError, t]
  );

  const executeDeleteLogFile = async (datasourceName: string) => {
    if (authMode !== 'authenticated') {
      onError?.(t('common.fullAuthRequired'));
      return;
    }

    // A repeat press for a log whose delete runs is ignored; another datasource's delete is sent.
    // The ref answers for a press handled before the busy state reaches a render.
    if (deletingLogFileRef.current.has(datasourceName)) return;
    deletingLogFileRef.current.add(datasourceName);
    deletingLogFiles.setMany([datasourceName], true);

    try {
      const result = await ApiService.deleteLogFile(datasourceName);
      // Only this delete's own dialog closes; one opened for another datasource stays.
      setPendingLogFileDeletion((current) => (current === datasourceName ? null : current));
      if (result.reopenError) {
        addNotification({
          type: 'generic',
          status: 'completed',
          message: t('common.notifications.warnings.nginxReopenFailed', {
            error: result.reopenError
          }),
          details: { notificationType: 'warning' }
        });
      }
      if (result.warningStageKey) {
        addNotification({
          type: 'generic',
          status: 'completed',
          message: t(result.warningStageKey),
          details: { notificationType: 'warning' }
        });
      }
    } catch (err: unknown) {
      // A delete refused after its files were gone still names the state it could not save.
      const warningStageKey =
        err instanceof ApiError ? err.body?.context?.warningStageKey : undefined;
      if (typeof warningStageKey === 'string') {
        addNotification({
          type: 'generic',
          status: 'completed',
          message: t(warningStageKey),
          details: { notificationType: 'warning' }
        });
      }
      // This delete's dialog, still open, shows the failure beside the delete the person
      // confirmed; once closed, or replaced by another datasource's dialog, it is reported as a
      // notification.
      if (pendingLogFileDeletionRef.current === datasourceName) {
        setLogFileDeleteError(
          failedWith(changeFailure(t('management.logRemoval.errors.deleteFailed'), err))
        );
      } else if (isUnansweredError(err)) {
        onError?.(
          t('management.logRemoval.modal.deleteEntireLogFile'),
          t('common.errors.changeNoAnswer')
        );
      } else {
        onError?.(t('management.logRemoval.errors.deleteFailed'), err);
      }
    } finally {
      // A delete that fails partway has still removed files, so the counts reload either way.
      await loadData(true);
      deletingLogFiles.setMany([datasourceName], false);
      deletingLogFileRef.current.delete(datasourceName);
    }
  };

  const getServicesForDatasource = useCallback(
    (ds: DatasourceServiceCounts) => {
      const allServices = Object.keys(ds.serviceCounts).filter((s) => ds.serviceCounts[s] > 0);
      const main = allServices.filter((s) => MAIN_SERVICES.includes(s.toLowerCase())).sort();
      const other = allServices.filter((s) => !MAIN_SERVICES.includes(s.toLowerCase())).sort();
      const showMore = showMoreServices[ds.datasource] ?? false;
      const displayed = showMore ? [...main, ...other] : main;
      return { main, other, displayed };
    },
    [showMoreServices]
  );

  // All currently visible + writable (datasource::service) pairs - the scope of both
  // the select-all checkbox and prune-on-reload. Mirrors "Remove All" semantics: only
  // rows the user can actually see and act on.
  const selectableKeys = useMemo<string[]>(() => {
    const keys: string[] = [];
    datasourceCounts.forEach((ds) => {
      if (!ds.logsWritable) return;
      // Scope is EVERY writable service with entries, independent of the per-datasource
      // show-more/less UI state. Keying off `displayed` would drop a selected "other"
      // service the moment its datasource collapsed (prune effect) and would leave
      // select-all unable to reach the hidden rows.
      Object.keys(ds.serviceCounts).forEach((service) => {
        if ((ds.serviceCounts[service] || 0) > 0) {
          keys.push(`${ds.datasource}::${service}`);
        }
      });
    });
    return keys;
  }, [datasourceCounts]);

  const allVisibleSelected = selectableKeys.length > 0 && selection.allSelected(selectableKeys);

  // Prune selection keys that disappear from the visible list on refresh so a stale
  // (datasource, service) pair can never survive a reload into a batch.
  useEffect(() => {
    const valid = new Set(selectableKeys);
    const sel = selectionRef.current;
    const stale = [...sel.selected].filter((key) => !valid.has(key));
    if (stale.length > 0) {
      sel.setMany(stale, false);
    }
  }, [selectableKeys]);

  const runBatchRemoval = useCallback(async () => {
    setShowBatchConfirm(false);
    if (authMode !== 'authenticated') {
      onError?.(t('common.fullAuthRequired'));
      return;
    }

    // Snapshot the selection, dropping any pair that is no longer removable.
    const valid = new Set(selectableKeys);
    const items: LogBatchEntry[] = [...selection.selected]
      .filter((key) => valid.has(key))
      .map((key) => {
        const sep = key.indexOf('::');
        return { datasource: key.slice(0, sep), service: key.slice(sep + 2) };
      });
    if (items.length === 0) return;

    await runLogRemoval(items, {
      // Counts refresh via the existing ServiceCountsChanged subscription; here we
      // only drop the selection so the next batch starts clean.
      onSettled: () => selectionRef.current.clear()
    });
  }, [authMode, onError, t, selectableKeys, selection, runLogRemoval]);

  const toggleDatasourceExpanded = (name: string) => {
    setExpandedDatasources((prev) => {
      const next = new Set(prev);
      if (next.has(name)) next.delete(name);
      else next.add(name);
      return next;
    });
  };

  const hasAnyLogEntries = datasourceCounts.some((ds) =>
    Object.values(ds.serviceCounts).some((count) => count > 0)
  );
  // A datasource whose counts could not be read has no entries to show, but it is not empty.
  const hasCountFailure = datasourceCounts.some((ds) => ds.countFailed);
  const hasCountQueued = datasourceCounts.some((ds) => ds.countQueued);
  const hasUnreadLog = datasourceCounts.some((ds) => ds.unreadableLogs.length > 0);

  const selectedDatasourceNames = [...selection.selected].map((key) =>
    key.slice(0, key.indexOf('::'))
  );
  const selectedNginxReopenGate = getNginxReopenGate(
    configuredDatasources,
    selectedDatasourceNames
  );
  const selectedNginxReopenMessage = selectedNginxReopenGate.messageKey
    ? t(selectedNginxReopenGate.messageKey)
    : '';
  const removeSelectedDisabled =
    selection.count === 0 ||
    mockMode ||
    authMode !== 'authenticated' ||
    !selectedNginxReopenGate.available ||
    isUnmappedRemovalRunning ||
    logRemovalRowBusy ||
    anyServiceRemovalPending ||
    isBatchRunning;

  // Header action cluster: everything lives in one overflow menu now (the count
  // still shows on the "Remove Selected" item's own label). flex-wrap keeps the
  // trigger from overflowing at 390px.
  const headerBadge = (
    <SectionHeaderActions>
      {(loadError !== null || hasCountFailure) && !sectionExpanded && <SectionErrorChip />}
      {selection.count > 0 && (
        <SectionHeaderChip variant="neutral" className="badge-count">
          {selection.count}
        </SectionHeaderChip>
      )}
      <SectionActionsMenu label={t('management.actions.menuLabel')}>
        {(close) => (
          <>
            <ActionMenuItem
              icon={<RefreshCw className="w-3.5 h-3.5" />}
              disabled={isLoading || isRefreshing || isAnyRemovalRunning}
              onClick={() => {
                loadData(true);
                close();
              }}
            >
              {t('common.refresh')}
            </ActionMenuItem>
            <ActionMenuDivider />
            <DisabledActionGate
              disabled={removeSelectedDisabled}
              reason={
                isUnmappedRemovalRunning
                  ? unmappedRemovalReason
                  : logRemovalActiveReason || selectedNginxReopenMessage
              }
              label={t('management.batchSelect.removeSelectedLabel')}
              position="left"
              className="block w-full"
            >
              <ActionMenuDangerItem
                icon={<Trash2 className="w-3.5 h-3.5" />}
                disabled={removeSelectedDisabled}
                onClick={() => {
                  setShowBatchConfirm(true);
                  close();
                }}
              >
                {t('management.batchSelect.removeSelectedLabel')}
              </ActionMenuDangerItem>
            </DisabledActionGate>
          </>
        )}
      </SectionActionsMenu>
    </SectionHeaderActions>
  );

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.logRemoval.help.aboutTitle')}>
        {t('management.logRemoval.summary')}
      </HelpSection>
    </HelpPopover>
  );

  const hasList = hasAnyLogEntries || hasCountFailure || hasCountQueued || hasUnreadLog;
  const loadErrorBlock = loadError && (
    <ErrorBlock
      title={t('management.logRemoval.errors.loadFailed')}
      message={loadError}
      retryLabel={t('common.retry')}
      onRetry={() => loadData(true)}
      retrying={isLoading || isRefreshing}
      className={hasList ? 'mb-4' : undefined}
    />
  );
  const loadingRows = (
    <DatasourceListSkeleton
      message={t('management.logRemoval.loading.scanning')}
      count={configuredDatasources.length}
      note={
        <div className="flex items-center gap-2 text-sm text-themed-secondary">
          <LoadingSpinner inline size="xs" />
          <span>{t('management.logRemoval.loading.mayTakeMinutes')}</span>
        </div>
      }
    />
  );

  return (
    <>
      <AccordionSection
        title={t('management.logRemoval.title')}
        titleAccessory={helpAccessory}
        icon={FileText}
        isExpanded={sectionExpanded}
        onToggle={() => setSectionExpanded((prev) => !prev)}
        badge={headerBadge}
      >
        <>
          {hasList && loadErrorBlock}

          {/* Content */}
          <>
            {isLoading && !loadError ? (
              loadingRows
            ) : hasList ? (
              <div className="space-y-3">
                {selectableKeys.length > 0 && (
                  <div className="flex flex-wrap items-center gap-2">
                    {/* Select-all only. The selected count shows once in the section
                            header badge, so it is not repeated here. */}
                    <DisabledActionGate
                      disabled={selectAllDisabled}
                      reason={selectAllDisabledReason}
                      label={t(
                        allVisibleSelected
                          ? 'management.batchSelect.deselectAll'
                          : 'management.batchSelect.selectAll'
                      )}
                    >
                      <Checkbox
                        checked={allVisibleSelected}
                        onChange={() => selection.setMany(selectableKeys, !allVisibleSelected)}
                        disabled={selectAllDisabled}
                        label={t(
                          allVisibleSelected
                            ? 'management.batchSelect.deselectAll'
                            : 'management.batchSelect.selectAll'
                        )}
                      />
                    </DisabledActionGate>
                  </div>
                )}
                {datasourceCounts.map((ds) => {
                  const { other, displayed } = getServicesForDatasource(ds);
                  const isExpanded = expandedDatasources.has(ds.datasource);
                  const totalEntries = Object.values(ds.serviceCounts).reduce((a, b) => a + b, 0);
                  const hasEntries = totalEntries > 0;
                  const layout = datasourceInfoByName.get(ds.datasource)?.layout;
                  const nginxReopenGate = getNginxReopenGate(configuredDatasources, [
                    ds.datasource
                  ]);
                  const nginxReopenMessage = nginxReopenGate.messageKey
                    ? t(nginxReopenGate.messageKey)
                    : '';
                  const deleteLogFileDisabled =
                    mockMode ||
                    isAnyRemovalRunning ||
                    isUnmappedRemovalRunning ||
                    isLogRemovalActive ||
                    anyServiceRemovalPending ||
                    authMode !== 'authenticated' ||
                    // A delete frees space, so a full logs disk keeps it available.
                    (!ds.logsWritable && !ds.logsDiskFull) ||
                    !nginxReopenGate.available;
                  const isBareMetalLayout = layout === 'bare_metal' || layout === 'mixed';
                  const layoutLabel =
                    layout === 'bare_metal'
                      ? t('management.datasources.layout.bareMetal')
                      : layout === 'mixed'
                        ? t('management.datasources.layout.mixed')
                        : null;

                  const queuedBadge = ds.countQueued ? (
                    <Badge variant={VARIANT_BY_STATUS.queued}>{t('status.words.queued')}</Badge>
                  ) : null;
                  const layoutPill = layoutLabel ? (
                    <span
                      className={`text-xs inline-flex items-center px-2.5 py-1 rounded-full transition duration-300 ${
                        isExpanded
                          ? 'bg-[var(--theme-accent-subtle)] text-themed-primary'
                          : 'bg-themed-tertiary text-themed-muted'
                      }`}
                    >
                      {layoutLabel}
                    </span>
                  ) : null;
                  const statusIcons =
                    queuedBadge || layoutPill ? (
                      <>
                        {queuedBadge}
                        {layoutPill}
                      </>
                    ) : undefined;
                  const unreadLogsAlert =
                    ds.unreadableLogs.length > 0 ? (
                      <Alert color="warning">
                        <p className="text-sm">
                          {t('management.logRemoval.errors.unreadLogs', {
                            logs: ds.unreadableLogs.join(', '),
                            count: ds.unreadableLogs.length
                          })}
                        </p>
                      </Alert>
                    ) : null;

                  return (
                    <DatasourceListItem
                      key={ds.datasource}
                      name={ds.datasource}
                      path={ds.logsPath}
                      isExpanded={isExpanded}
                      onToggle={() => toggleDatasourceExpanded(ds.datasource)}
                      enabled={ds.enabled}
                      statusBadge={
                        ds.countQueued
                          ? undefined
                          : ds.countFailed || (unreadLogsAlert && !hasEntries)
                            ? t('management.logRemoval.labels.countUnavailable')
                            : `${formatCount(totalEntries)} ${t('management.logRemoval.labels.entries')}`
                      }
                      statusIcons={statusIcons}
                    >
                      {ds.countQueued &&
                      !hasEntries &&
                      !ds.hasEmptyAnswer ? null : ds.countFailed ? (
                        <div className="space-y-3 pt-3">
                          {unreadLogsAlert}
                          <ErrorBlock
                            title={t('management.logRemoval.errors.countFailedTitle')}
                            message={t('management.logRemoval.errors.countFailedForDatasource')}
                            retryLabel={t('common.retry')}
                            onRetry={() => loadData(true)}
                            retrying={isRefreshing}
                          />
                        </div>
                      ) : hasEntries ? (
                        <div className="space-y-3 pt-3">
                          {unreadLogsAlert}
                          {isBareMetalLayout && (
                            <Alert color="info">
                              <p className="text-sm">{t('management.logRemoval.bareMetal.note')}</p>
                            </Alert>
                          )}
                          <div className="mgmt-list">
                            {displayed.map((service) => {
                              const key = `${ds.datasource}:${service}`;
                              const selectKey = `${ds.datasource}::${service}`;
                              const selectionDisabled =
                                mockMode ||
                                anyServiceRemovalPending ||
                                logRemovalRowBusy ||
                                authMode !== 'authenticated' ||
                                !ds.logsWritable ||
                                isBatchRunning;
                              // Selecting stays open during an unmapped removal; only the
                              // removal itself is refused by the server.
                              const rowDisabled =
                                selectionDisabled ||
                                isUnmappedRemovalRunning ||
                                !nginxReopenGate.available;
                              // The row being removed shows its spinner and label, never a reason.
                              const rowRemoving =
                                activeLogRemoval === service || isServiceRemovalPending(key);
                              return (
                                <ServiceRow
                                  key={key}
                                  service={service}
                                  count={ds.serviceCounts[service] || 0}
                                  isRemoving={rowRemoving}
                                  isDisabled={rowDisabled}
                                  onClick={() => handleRemoveServiceLogs(ds.datasource, service)}
                                  clearLabel={t('management.logRemoval.buttons.clear')}
                                  entriesLabel={t('management.logRemoval.labels.entries')}
                                  selected={selection.isSelected(selectKey)}
                                  onSelectToggle={() => selection.toggle(selectKey)}
                                  selectLabel={t('management.batchSelect.selectItem', {
                                    name: formatServiceLabel(service)
                                  })}
                                  selectDisabled={selectionDisabled}
                                  selectDisabledReason={selectAllDisabledReason}
                                  clearTooltip={
                                    rowRemoving
                                      ? ''
                                      : !ds.logsWritable
                                        ? ds.logsDiskFull
                                          ? t('errors.cache.diskFull')
                                          : t('management.directoryNotice.logsReadOnlyTitle')
                                        : isUnmappedRemovalRunning
                                          ? unmappedRemovalReason
                                          : logRemovalActiveReason ||
                                            (nginxReopenGate.messageKey
                                              ? nginxReopenMessage
                                              : isBareMetalLayout
                                                ? t('management.logRemoval.bareMetal.clearTooltip')
                                                : '')
                                  }
                                />
                              );
                            })}
                          </div>

                          {other.length > 0 && (
                            <div>
                              <Button
                                variant="filled"
                                color="secondary"
                                size="sm"
                                onClick={(e) => {
                                  e.stopPropagation();
                                  setShowMoreServices((prev) => ({
                                    ...prev,
                                    [ds.datasource]: !prev[ds.datasource]
                                  }));
                                }}
                              >
                                {showMoreServices[ds.datasource] ? (
                                  <>
                                    {t('management.logRemoval.buttons.showLess', {
                                      count: other.length
                                    })}
                                  </>
                                ) : (
                                  <>
                                    {t('management.logRemoval.buttons.showMore', {
                                      count: other.length
                                    })}
                                  </>
                                )}
                              </Button>
                            </div>
                          )}

                          {/* Delete entire log file button */}
                          <div className="flex justify-end mt-3">
                            <DisabledActionGate
                              disabled={deleteLogFileDisabled}
                              reason={
                                !ds.logsWritable && !ds.logsDiskFull
                                  ? t('management.directoryNotice.logsReadOnlyTitle')
                                  : isUnmappedRemovalRunning
                                    ? unmappedRemovalReason
                                    : logRemovalActiveReason ||
                                      otherRemovalReason ||
                                      nginxReopenMessage
                              }
                              label={t('management.logRemoval.buttons.deleteLogFile')}
                            >
                              <Button
                                variant="filled"
                                size="sm"
                                color="destructive"
                                onClick={(e) => {
                                  e.stopPropagation();
                                  setLogFileDeleteError(null);
                                  setPendingLogFileDeletion(ds.datasource);
                                }}
                                awaitPermissions
                                loading={deletingLogFiles.isSelected(ds.datasource)}
                                disabled={deleteLogFileDisabled}
                                className="w-full sm:w-auto"
                              >
                                {t('management.logRemoval.buttons.deleteLogFile')}
                              </Button>
                            </DisabledActionGate>
                          </div>
                        </div>
                      ) : unreadLogsAlert ? (
                        <div className="pt-3">{unreadLogsAlert}</div>
                      ) : (
                        <div className="py-6 text-center text-sm text-themed-muted">
                          {t('management.logRemoval.noEntriesForDatasource')}
                        </div>
                      )}
                    </DatasourceListItem>
                  );
                })}
              </div>
            ) : (
              <HeldHeight loading={loadingRows}>
                {loadErrorBlock || (
                  <EmptyState
                    title={t('management.logRemoval.emptyState.title')}
                    subtitle={t('management.logRemoval.emptyState.subtitle')}
                  />
                )}
              </HeldHeight>
            )}
          </>
        </>
      </AccordionSection>

      {/* Log Removal Confirmation Modal */}
      <ConfirmationModal
        opened={pendingServiceRemoval !== null}
        onClose={() => setPendingServiceRemoval(null)}
        onConfirm={() => {
          if (pendingServiceRemoval) {
            void executeRemoveServiceLogs(
              pendingServiceRemoval.datasource,
              pendingServiceRemoval.service
            );
          }
        }}
        title={t('management.logRemoval.modal.removeServiceLogs')}
        confirmLabel={t('management.logRemoval.buttons.removeLogs')}
        loading={
          shownServiceRemoval !== null &&
          isServiceRemovalPending(
            `${shownServiceRemoval.datasource}:${shownServiceRemoval.service}`
          )
        }
        confirmDisabled={isUnmappedRemovalRunning}
      >
        <p className="text-themed-secondary">
          {t('management.logRemoval.modal.removeQuestion', {
            service: shownServiceRemoval
              ? formatServiceLabel(shownServiceRemoval.service)
              : undefined,
            datasource: shownServiceRemoval?.datasource
          })}
        </p>

        <Alert color="warning" icon={null}>
          <p className="text-sm">
            {t('management.logRemoval.modal.serviceSummary', {
              service: shownServiceRemoval
                ? formatServiceLabel(shownServiceRemoval.service)
                : undefined
            })}
          </p>
        </Alert>

        {isUnmappedRemovalRunning && (
          <Alert color="warning">
            <p className="text-sm">{unmappedRemovalReason}</p>
          </Alert>
        )}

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

      {/* Delete Log File Confirmation Modal - a red trash marks this as the harsher of the two
          removals: it drops the whole log file, not one service's entries. */}
      <ConfirmationModal
        opened={pendingLogFileDeletion !== null}
        onClose={() => setPendingLogFileDeletion(null)}
        onConfirm={() => {
          if (pendingLogFileDeletion) {
            void executeDeleteLogFile(pendingLogFileDeletion);
          }
        }}
        title={t('management.logRemoval.modal.deleteEntireLogFile')}
        icon={<Trash2 className="w-6 h-6 text-themed-error" />}
        confirmLabel={t('management.logRemoval.buttons.deleteLogFile')}
        // Close stays live while the delete waits on the log lock; the answer still lands.
        confirmBusy={
          shownLogFileDeletion !== null && deletingLogFiles.isSelected(shownLogFileDeletion)
        }
        confirmDisabled={isUnmappedRemovalRunning}
      >
        <p className="text-themed-secondary">
          {t('management.logRemoval.modal.deleteQuestion', { datasource: shownLogFileDeletion })}
        </p>

        <Alert color="error" icon={null}>
          <p className="text-sm">{t('management.logRemoval.modal.fileSummary')}</p>
        </Alert>

        {/* A removal that starts while the dialog is already open. */}
        {isUnmappedRemovalRunning && (
          <Alert color="warning">
            <p className="text-sm">{unmappedRemovalReason}</p>
          </Alert>
        )}

        {logFileDeleteError !== null && (
          <Alert
            key={logFileDeleteError.attempt}
            color="error"
            icon={null}
            title={logFileDeleteError.title}
          >
            {logFileDeleteError.text}
          </Alert>
        )}
      </ConfirmationModal>

      {/* Batch Remove Selected Confirmation Modal */}
      <ConfirmationModal
        opened={showBatchConfirm}
        onClose={() => setShowBatchConfirm(false)}
        onConfirm={() => {
          void runBatchRemoval();
        }}
        title={t('management.batchSelect.confirmTitle')}
        confirmLabel={t('management.batchSelect.removeSelected', { count: selection.count })}
        loading={isBatchRunning}
        confirmDisabled={isUnmappedRemovalRunning}
      >
        <p className="text-themed-secondary">
          {t('management.batchSelect.confirmBody', { count: selection.count })}
        </p>

        <Alert color="warning" icon={null}>
          <p className="text-sm">{t('management.logRemoval.modal.batchSummary')}</p>
        </Alert>

        {isUnmappedRemovalRunning && (
          <Alert color="warning">
            <p className="text-sm">{unmappedRemovalReason}</p>
          </Alert>
        )}
      </ConfirmationModal>
    </>
  );
};

export default LogRemovalManager;
