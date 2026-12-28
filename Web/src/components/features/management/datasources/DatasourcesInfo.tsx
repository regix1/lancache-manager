// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { noAutofill } from '@utils/autofill';
import React, { useState, useEffect, useCallback, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Logs, PlayCircle, RotateCcw } from 'lucide-react';
import '../managementSectionContent.css';
import ApiService from '@services/api.service';
import { Button } from '@components/ui/Button';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { Modal } from '@components/ui/Modal';
import { HelpPopover, HelpSection, HelpNote, HelpDefinition } from '@components/ui/HelpPopover';
import { DatasourceListItem, DatasourceListSkeleton } from '@components/ui/DatasourceListItem';
import { Alert } from '@components/ui/Alert';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { Tooltip } from '@components/ui/Tooltip';
import Badge from '@components/ui/Badge';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import { SectionErrorChip, SectionHeaderActions } from '@components/ui/SectionHeaderActions';
import { ActionMenuItem } from '@components/ui/ActionMenu';
import { DisabledActionGate } from '@components/features/management/DisabledActionGate';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { API_BASE } from '@utils/constants';
import type { LogProcessingCompleteEvent } from '@contexts/SignalRContext/types';
import { useConfig } from '@contexts/useConfig';
import { useDirectoryPermissionsContext } from '@contexts/useDirectoryPermissionsContext';
import { useSelectionSet } from '@hooks/useSelectionSet';
import { useHeldValue } from '@hooks/useHeldValue';
import {
  changeFailure,
  getChangeErrorMessage,
  getErrorMessage,
  isUnansweredError
} from '@utils/error';
import {
  failedAttempt,
  failedWith,
  type ChangeFailure,
  type FailureAttempt
} from '@utils/failureAttempt';
import { useOperationBusy } from '@/hooks/useOperationBusy';
import { useReconnectRefetch } from '@/hooks/useReconnectRefetch';
import { EmptyState } from '@components/ui/ManagerCard';
import { AccordionSection } from '@components/ui/AccordionSection';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { formatBytes, formatCount } from '@utils/formatters';
import type { DatasourceInfo, DatasourceLogPosition } from '../../../../types';
import { useSectionExpanded } from '@hooks/useSectionExpanded';

interface DatasourcesManagerProps {
  isAdmin: boolean;
  mockMode: boolean;
  onError?: (message: string, error?: unknown) => void;
  onSuccess?: (message: string) => void;
  onDataRefresh?: () => void;
}

// A row persisting a cache-size change, and through which button, so only the
// pressed button shows its spinner while that row's other button disables.
interface CacheSizeSaveState {
  name: string;
  action: 'save' | 'reset';
  cachePath: string;
  logsPath: string;
}

// A failed cache-size save. After no answer it also holds what the row showed when the save was
// sent, because that save can still land.
interface CacheSizeFailure extends FailureAttempt {
  unanswered: { overrideBytes: number | null | undefined; draft: string | undefined } | null;
}

// Fetch log positions
const fetchLogPositions = async (): Promise<DatasourceLogPosition[]> => {
  return await ApiService.getLogPositions();
};

const DatasourcesManager: React.FC<DatasourcesManagerProps> = ({
  isAdmin,
  mockMode,
  onError,
  onSuccess,
  onDataRefresh
}) => {
  const { t } = useTranslation();
  const { config, refreshConfig, updateConfig } = useConfig();
  const { checkingPermissions } = useDirectoryPermissionsContext();
  const [logPositions, setLogPositions] = useState<DatasourceLogPosition[]>([]);
  const [loading, setLoading] = useState(!mockMode);
  const [loadError, setLoadError] = useState<string | null>(null);
  // The first load, Retry, the processing-complete refresh and the reconnect refresh can overlap;
  // only the newest read decides the screen.
  const positionsRequestRef = useRef(0);
  const [actionLoading, setActionLoading] = useState<string | null>(null);
  const { selected: expandedDatasources, toggle: toggleExpanded } = useSelectionSet<string>();
  const [resetModal, setResetModal] = useState<{ datasource: string | null; all: boolean } | null>(
    null
  );
  const shownResetModal = useHeldValue(resetModal);
  // Read when a reset answers, to learn whether the person closed the dialog while it waited.
  const resetModalRef = useRef(resetModal);
  resetModalRef.current = resetModal;
  // Resets in flight as `<target>:<position>`, the target being a datasource name or 'all'. Each
  // target busies only its own opener, so a reset waiting on the log lock locks nothing else.
  const runningResets = useSelectionSet<string>();
  const isResetRunning = (target: string): boolean =>
    runningResets.isSelected(`${target}:top`) || runningResets.isSelected(`${target}:bottom`);
  const shownResetTarget = shownResetModal?.datasource || 'all';
  const [resetError, setResetError] = useState<ChangeFailure | null>(null);
  // The server refuses a log action for the whole time an unmapped removal runs or is being stopped.
  const isUnmappedRemovalRunning = useOperationBusy({
    types: ['unmapped_file_removal'],
    status: ['running', 'canceling']
  });
  const unmappedRemovalReason = isUnmappedRemovalRunning
    ? t('management.storage.unmappedRemovalRunning')
    : '';
  const [isExpanded, setIsExpanded] = useSectionExpanded(
    'management-datasources-expanded-v2',
    false
  );
  useAccordionGroupItem('storage-datasources', isExpanded, () => setIsExpanded((prev) => !prev));

  // Per-datasource manual cache-size limit. A blank value clears the override and falls
  // back to auto-detect, so the input drives an explicit save rather than editing state live.
  const [cacheSizeDraft, setCacheSizeDraft] = useState<Record<string, string>>({});
  // Keyed by datasource name: each row saves on its own, so one row's wait never blocks another.
  const [cacheSizeSaving, setCacheSizeSaving] = useState<Record<string, CacheSizeSaveState>>({});
  const [cacheSizeError, setCacheSizeError] = useState<
    Record<string, CacheSizeFailure | undefined>
  >({});
  // A save without an answer landed once its row shows another limit, so its failure and its typed
  // value go, as after a save that answered.
  const landed = config.dataSources.filter((datasource) => {
    const unanswered = cacheSizeError[datasource.name]?.unanswered;
    return unanswered && datasource.cacheSizeOverrideBytes !== unanswered.overrideBytes;
  });
  if (landed.length > 0) {
    setCacheSizeError((prev) => ({
      ...prev,
      ...Object.fromEntries(landed.map(({ name }) => [name, undefined]))
    }));
    setCacheSizeDraft((prev) => ({
      ...prev,
      ...Object.fromEntries(
        landed
          .filter(({ name }) => prev[name] === cacheSizeError[name]?.unanswered?.draft)
          .map(({ name }) => [name, ''])
      )
    }));
  }
  // The newest save per row; an answer whose token is no longer stored for its row writes nothing.
  const cacheSizeSaveRequestRef = useRef(new Map<string, object>());
  const cacheSizeSaveAllowedRef = useRef(isAdmin && !mockMode);
  const configRef = useRef(config);
  cacheSizeSaveAllowedRef.current = isAdmin && !mockMode;
  configRef.current = config;

  useEffect(
    () => () => {
      cacheSizeSaveRequestRef.current.clear();
    },
    []
  );
  useEffect(() => {
    const stale = Object.values(cacheSizeSaving).filter((saving) => {
      const currentSource = config.dataSources.find(
        (datasource) => datasource.name === saving.name
      );
      return !(
        isAdmin &&
        !mockMode &&
        currentSource?.cachePath === saving.cachePath &&
        currentSource?.logsPath === saving.logsPath
      );
    });
    if (stale.length === 0) return;
    for (const saving of stale) cacheSizeSaveRequestRef.current.delete(saving.name);
    setCacheSizeSaving((prev) => {
      const next = { ...prev };
      for (const saving of stale) {
        if (next[saving.name] === saving) delete next[saving.name];
      }
      return next;
    });
  }, [cacheSizeSaving, config.dataSources, isAdmin, mockMode]);

  const saveCacheSize = async (name: string, raw: string, action: CacheSizeSaveState['action']) => {
    // One save per row: a repeat Enter or click on a row that is saving is ignored.
    if (cacheSizeSaving[name] !== undefined || !isAdmin || mockMode) return;
    const source = config.dataSources.find((datasource) => datasource.name === name);
    if (!source) return;

    const request = {};
    cacheSizeSaveRequestRef.current.set(name, request);
    // The box stays editable while the save runs; a value typed meanwhile is kept, not wiped.
    const draft = cacheSizeDraft[name];
    const cachePath = source.cachePath;
    const logsPath = source.logsPath;
    const saving: CacheSizeSaveState = { name, action, cachePath, logsPath };
    const saveCurrent = (): boolean => {
      const currentSource = configRef.current.dataSources.find(
        (datasource) => datasource.name === name
      );
      return (
        cacheSizeSaveRequestRef.current.get(name) === request &&
        cacheSizeSaveAllowedRef.current &&
        currentSource?.cachePath === cachePath &&
        currentSource?.logsPath === logsPath
      );
    };

    setCacheSizeSaving((prev) => ({ ...prev, [name]: saving }));
    setCacheSizeError((prev) => ({ ...prev, [name]: undefined }));
    try {
      const result = await ApiService.setDatasourceCacheSize(name, raw.length > 0 ? raw : null);
      if (!saveCurrent()) return;
      updateConfig((current) => {
        const currentSource = current.dataSources.find((datasource) => datasource.name === name);
        if (
          cacheSizeSaveRequestRef.current.get(name) !== request ||
          !cacheSizeSaveAllowedRef.current ||
          currentSource?.cachePath !== cachePath ||
          currentSource?.logsPath !== logsPath
        ) {
          return null;
        }

        return {
          dataSources: current.dataSources.map((datasource) =>
            datasource.name === name
              ? {
                  ...datasource,
                  cacheSizeOverrideBytes: result.cacheSizeOverrideBytes,
                  resolvedCacheSizeBytes: result.resolvedCacheSizeBytes,
                  cacheSizeSource: result.cacheSizeSource
                }
              : datasource
          )
        };
      });
      if (!saveCurrent()) return;
      setCacheSizeDraft((prev) => (prev[name] === draft ? { ...prev, [name]: '' } : prev));
      onSuccess?.(
        action === 'reset'
          ? t('management.datasources.cacheSize.resetDone')
          : t('management.datasources.cacheSize.saved')
      );
      // Reconcile with the server: refresh the datasource config and the dashboard cache total.
      if (!saveCurrent()) return;
      await refreshConfig();
      if (!saveCurrent()) return;
      onDataRefresh?.();
    } catch (err: unknown) {
      if (!saveCurrent()) return;
      setCacheSizeError((prev) => ({
        ...prev,
        [name]: {
          ...failedAttempt(getChangeErrorMessage(err))(prev[name] ?? null),
          unanswered: isUnansweredError(err)
            ? { overrideBytes: source.cacheSizeOverrideBytes, draft }
            : null
        }
      }));
    } finally {
      if (saveCurrent()) {
        cacheSizeSaveRequestRef.current.delete(name);
        setCacheSizeSaving((prev) => {
          const next = { ...prev };
          delete next[name];
          return next;
        });
      }
    }
  };

  const handleSaveCacheSize = async (name: string) => {
    await saveCacheSize(name, (cacheSizeDraft[name] ?? '').trim(), 'save');
  };

  const handleResetCacheSize = async (name: string) => {
    await saveCacheSize(name, '', 'reset');
  };
  const signalR = useSignalR();
  const [serverLogResetRunning, setServerLogResetRunning] = useState(false);
  const [logResetRunningKnown, setLogResetRunningKnown] = useState(mockMode);
  const logResetRunningPollRef = useRef(0);
  const logResetRunningAppliedRef = useRef(0);

  // Check if processing is running, waiting behind another operation, or still stopping: the
  // server refuses a log position reset until a stopped pass has ended
  const isProcessing = useOperationBusy({
    types: ['log_processing'],
    status: ['running', 'queued', 'canceling']
  });
  // A Start from End count runs as a hidden log processing run that starts once the log files
  // are free, so this reason covers it as well as a processing pass.
  const logsInUseReason = isProcessing ? t('management.datasources.logsInUse') : '';
  // A pass started now would only wait for the reset. The running requests of this page cover the
  // time until the next timed read.
  const logResetRunning = serverLogResetRunning || runningResets.count > 0;
  const logResetReason = logResetRunning ? t('management.datasources.resetRunning') : '';
  const resetAllRunningReason = isResetRunning('all')
    ? t('management.datasources.resetRunning')
    : '';
  const repositionRowReason =
    (mockMode ? t('management.sections.settings.mockModeActive') : '') ||
    (isUnmappedRemovalRunning ? unmappedRemovalReason : logsInUseReason);
  const repositionAllReason =
    (mockMode ? t('management.sections.settings.mockModeActive') : '') ||
    (isUnmappedRemovalRunning
      ? unmappedRemovalReason
      : resetAllRunningReason ||
        (logResetRunningKnown && serverLogResetRunning
          ? t('management.datasources.resetRunning')
          : '') ||
        logsInUseReason ||
        (!logResetRunningKnown ? t('management.datasources.resetRunningUnknown') : '') ||
        (loading || checkingPermissions ? t('management.datasources.repositionLoading') : ''));
  const processAllReason =
    (mockMode ? t('management.sections.settings.mockModeActive') : '') ||
    logResetReason ||
    logsInUseReason ||
    (loading || checkingPermissions ? t('management.datasources.repositionLoading') : '') ||
    (actionLoading !== null ? t('management.datasources.processStarting') : '');
  const repositionAllDisabled =
    loading ||
    isResetRunning('all') ||
    serverLogResetRunning ||
    (!logResetRunningKnown && !mockMode) ||
    isProcessing ||
    isUnmappedRemovalRunning ||
    mockMode ||
    !isAdmin ||
    checkingPermissions;
  const processAllDisabled =
    loading ||
    actionLoading !== null ||
    isProcessing ||
    logResetRunning ||
    mockMode ||
    !isAdmin ||
    checkingPermissions;

  const refreshLogResetRunning = useCallback(async () => {
    if (mockMode) {
      setServerLogResetRunning(false);
      setLogResetRunningKnown(true);
      return;
    }
    const request = ++logResetRunningPollRef.current;
    try {
      const res = await fetch(
        `${API_BASE}/logs/reset-running`,
        ApiService.getFetchOptions({ signal: AbortSignal.timeout(10000) })
      );
      if (!res.ok) return;
      const body = (await res.json()) as { running?: boolean };
      if (request <= logResetRunningAppliedRef.current) return;
      logResetRunningAppliedRef.current = request;
      setLogResetRunningKnown(true);
      setServerLogResetRunning(body.running === true);
    } catch {
      // A failed or non-OK read does not retire an older success.
    }
  }, [mockMode]);

  const readPositions = useCallback(
    async (showSkeleton = true) => {
      const request = ++positionsRequestRef.current;
      if (showSkeleton) {
        // A failure on screen stays until this read answers, so its Retry keeps the box.
        setLoading(true);
      }
      try {
        const [positions] = await Promise.all([fetchLogPositions(), refreshLogResetRunning()]);
        if (request !== positionsRequestRef.current) return;
        setLogPositions(positions);
        setLoadError(null);
        setLoading(false);
      } catch (err: unknown) {
        if (request !== positionsRequestRef.current) return;
        setLoadError(getErrorMessage(err));
        setLoading(false);
      }
    },
    [refreshLogResetRunning]
  );

  const loadData = useCallback(() => readPositions(true), [readPositions]);

  // Load log positions
  useEffect(() => {
    if (!mockMode) {
      void loadData();
    } else {
      setLoading(false);
      setLoadError(null);
    }
  }, [loadData, mockMode]);

  // Re-reads positions with the rows kept on screen. It never throws: a failure lands in the
  // section's own box, so an action that calls it reports only its own failure.
  const refreshPositions = useCallback(() => readPositions(false), [readPositions]);

  // Listen for processing complete events to refresh positions
  useEffect(() => {
    // The socket stays connected in mock mode, so a real processing run would otherwise pull real
    // log positions into the mock view.
    if (mockMode) return;

    const handleProcessingComplete = (_result: LogProcessingCompleteEvent) => {
      void refreshPositions();
    };
    // A log delete, removal, purge, or a log mount answering again after a stall moves the
    // positions too: log mutations send ServiceCountsChanged and stall changes send
    // DirectoryPermissionsChanged.
    const handleLogsChanged = () => {
      void refreshPositions();
    };

    signalR.on('LogProcessingComplete', handleProcessingComplete);
    signalR.on('ServiceCountsChanged', handleLogsChanged);
    signalR.on('DirectoryPermissionsChanged', handleLogsChanged);

    return () => {
      signalR.off('LogProcessingComplete', handleProcessingComplete);
      signalR.off('ServiceCountsChanged', handleLogsChanged);
      signalR.off('DirectoryPermissionsChanged', handleLogsChanged);
    };
  }, [mockMode, signalR, refreshPositions]);

  // Recover a stale snapshot after a reconnect: a processing-complete event can be missed while
  // the socket is down, so resync log positions whenever the connection returns.
  useReconnectRefetch(signalR.isConnected, () => {
    if (mockMode) return;
    void refreshPositions();
  });

  // The header action is on screen for the whole time this section is mounted, collapsed or not.
  // A reset started on another page sets no event this section listens for, so the flag has to
  // be read on a timer before it has ever been true. A failed read leaves the last answer.
  useEffect(() => {
    if (mockMode) return;
    void refreshLogResetRunning();
    const id = setInterval(() => {
      void refreshLogResetRunning();
    }, 2000);
    return () => clearInterval(id);
  }, [mockMode, refreshLogResetRunning]);

  const handleProcessAll = async () => {
    if (!isAdmin || isProcessing) return;

    setActionLoading('all');
    try {
      // The server's run row opens the card.
      await ApiService.processAllLogs();
      onDataRefresh?.();
    } catch (err: unknown) {
      if (isUnansweredError(err))
        onError?.(
          t('initialization.logProcessing.processAllLogs'),
          t('common.errors.changeNoAnswer')
        );
      else onError?.(t('management.datasources.errors.processingFailed'), err);
    } finally {
      setActionLoading(null);
    }
  };

  const handleProcessDatasource = async (datasourceName: string) => {
    if (!isAdmin || isProcessing) return;

    setActionLoading(`access-${datasourceName}`);
    try {
      await ApiService.processDatasourceLogs(datasourceName);
      onDataRefresh?.();
    } catch (err: unknown) {
      if (isUnansweredError(err))
        onError?.(
          t('common.notifications.runNameWithTarget', {
            title: t('common.notifications.titles.logProcessing'),
            target: datasourceName
          }),
          t('common.errors.changeNoAnswer')
        );
      else onError?.(t('management.datasources.errors.processingFailed'), err);
    } finally {
      setActionLoading(null);
    }
  };

  // A press during the dialog's fade has no datasource to read (resetModal is already null) and
  // must not fall through to resetting every datasource. A repeat press for a target whose reset
  // runs is ignored. A reset of another target is sent, and the server's refusal shows like any
  // other.
  const handleResetPosition = async (position: 'top' | 'bottom') => {
    if (!isAdmin || resetModal === null) return;

    const datasourceName = resetModal.datasource;
    const targetName = datasourceName || 'all';
    if (isResetRunning(targetName)) return;
    const resetKey = `${targetName}:${position}`;
    runningResets.setMany([resetKey], true);
    try {
      if (datasourceName) {
        await ApiService.resetDatasourceLogPosition(datasourceName, position);
        onSuccess?.(
          t('management.datasources.messages.positionReset', { datasource: datasourceName })
        );
      } else {
        await ApiService.resetLogPosition(position);
        onSuccess?.(t('management.datasources.messages.positionResetAll'));
      }
      // Only this reset's own dialog closes; one opened for another target stays.
      setResetModal((current) => (current?.datasource === datasourceName ? null : current));
      // Refresh positions
      await refreshPositions();
      onDataRefresh?.();
    } catch (err: unknown) {
      // This reset's dialog, still open, shows the refusal beside the choice the person made; once
      // closed, or replaced by another target's dialog, it is reported the way the success is.
      if (resetModalRef.current?.datasource === datasourceName) {
        setResetError(
          failedWith(changeFailure(t('management.datasources.errors.resetFailed'), err))
        );
      } else if (isUnansweredError(err)) {
        onError?.(
          datasourceName
            ? t('management.datasources.modal.repositionSingle', { datasource: datasourceName })
            : t('management.datasources.modal.repositionAll'),
          t('common.errors.changeNoAnswer')
        );
      } else {
        onError?.(t('management.datasources.errors.resetFailed'), err);
      }
      // A failed reset can still have moved some positions, so the list is read again.
      await refreshPositions();
    } finally {
      runningResets.setMany([resetKey], false);
    }
  };

  // Closing never waits on the request: the server can hold it on the log lock for a whole
  // import pass, and the opener for that target shows the reset busy until it answers.
  const closeResetModal = () => {
    setResetModal(null);
  };

  const getPositionForDatasource = (name: string): DatasourceLogPosition | undefined => {
    return logPositions.find((p) => p.datasource === name);
  };

  const formatPosition = (pos: DatasourceLogPosition | undefined): string => {
    if (!pos || pos.totalLinesUnknown) return t('management.datasources.position.unknown');
    if (pos.totalLines === 0) {
      // Distinguish "there are no log sources on disk" from "sources exist but haven't
      // produced any lines yet" so the empty state reflects reality instead of implying a
      // missing file.
      return (pos.sourceCount ?? 0) === 0
        ? t('management.datasources.position.noSources')
        : t('management.datasources.position.noData');
    }

    // When position equals or exceeds totalLines, we're "caught up" to where the log was
    // when last checked. The log may have grown since, so avoid showing misleading 100%.
    if (pos.position >= pos.totalLines) {
      return t('management.datasources.position.caughtUp', {
        position: formatCount(pos.position)
      });
    }

    // Cap at 99% when not fully caught up to avoid misleading 100% display
    const rawPercent = (pos.position / pos.totalLines) * 100;
    const percent = Math.min(Math.round(rawPercent), 99);
    return t('management.datasources.position.progress', {
      position: formatCount(pos.position),
      total: formatCount(pos.totalLines),
      percent
    });
  };

  const datasources = config.dataSources;

  const hasMultiple = datasources.length > 1;

  // Help content
  const helpContent = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.datasources.help.aboutTitle')}>
        {t('management.datasources.summary')}
      </HelpSection>

      <HelpSection title={t('management.datasources.help.title')} variant="subtle">
        <HelpDefinition
          items={[
            {
              term: t('management.datasources.help.process.term'),
              description: t('management.datasources.help.process.description')
            },
            {
              term: t('management.datasources.help.reposition.term'),
              description: t('management.datasources.help.reposition.description')
            },
            ...(hasMultiple
              ? [
                  {
                    term: t('management.datasources.help.datasource.term'),
                    description: t('management.datasources.help.datasource.description')
                  }
                ]
              : [])
          ]}
        />
      </HelpSection>

      <HelpNote type="info">{t('management.datasources.help.note')}</HelpNote>
    </HelpPopover>
  );

  const headerActions = (
    <SectionHeaderActions>
      {loadError !== null && !isExpanded && <SectionErrorChip />}
      <SectionActionsMenu label={t('management.actions.menuLabel')}>
        {(close) => (
          <>
            <DisabledActionGate
              disabled={repositionAllDisabled}
              reason={repositionAllReason}
              label={t('management.datasources.reposition')}
              position="left"
              className="block w-full"
            >
              <ActionMenuItem
                icon={
                  isResetRunning('all') ? (
                    <LoadingSpinner inline size="xs" />
                  ) : (
                    <RotateCcw className="w-3.5 h-3.5" />
                  )
                }
                disabled={repositionAllDisabled}
                onClick={() => {
                  setResetError(null);
                  setResetModal({ datasource: null, all: true });
                  close();
                }}
              >
                {t('management.datasources.reposition')}
              </ActionMenuItem>
            </DisabledActionGate>
            <DisabledActionGate
              disabled={processAllDisabled}
              reason={processAllReason}
              label={t('common.processAll')}
              position="left"
              className="block w-full"
            >
              <ActionMenuItem
                icon={<PlayCircle className="w-3.5 h-3.5" />}
                disabled={processAllDisabled}
                onClick={() => {
                  handleProcessAll();
                  close();
                }}
              >
                {t('common.processAll')}
              </ActionMenuItem>
            </DisabledActionGate>
          </>
        )}
      </SectionActionsMenu>
    </SectionHeaderActions>
  );

  const loadErrorBlock = loadError && (
    <ErrorBlock
      title={t('management.datasources.errors.loadFailed')}
      message={loadError}
      retryLabel={t('common.retry')}
      onRetry={() => loadData()}
      retrying={loading}
    />
  );
  const loadingRows = (
    <DatasourceListSkeleton
      message={t('management.datasources.loadingDatasources')}
      count={datasources.length}
    />
  );
  const firstReadOut = loading && !loadError;
  // The rows come from the config, so after a first read that failed they stand under its box and
  // their settings can still be changed.
  const rows = firstReadOut ? [] : datasources;
  const holdsLoadingHeight = !firstReadOut && datasources.length === 0;

  return (
    <>
      <AccordionSection
        title={t('management.datasources.title')}
        titleAccessory={helpContent}
        icon={Logs}
        isExpanded={isExpanded}
        onToggle={() => setIsExpanded((prev) => !prev)}
        badge={headerActions}
      >
        <HeldHeight loading={holdsLoadingHeight ? loadingRows : null}>
          <div className={rows.length > 0 ? 'space-y-3 flex-1' : undefined}>
            {firstReadOut ? loadingRows : loadErrorBlock}

            {!firstReadOut && !loadError && datasources.length === 0 && (
              <EmptyState variant="text" title={t('management.datasources.noActiveDatasources')} />
            )}

            {rows.map((ds: DatasourceInfo) => {
              const position = getPositionForDatasource(ds.name);
              const isDatasourceExpanded = expandedDatasources.has(ds.name);
              const schemeOverride = ds.schemeOverride ?? 'auto';
              const cacheKeyScheme =
                ds.cacheKeyScheme ??
                (ds.layout === 'bare_metal'
                  ? 'bare_metal'
                  : ds.layout === 'mixed'
                    ? 'mixed'
                    : 'monolithic');
              const schemeOverrideLabel = t(
                'management.datasources.scheme.values.' + schemeOverride
              );
              const cacheKeySchemeLabel = t(
                'management.datasources.scheme.values.' + cacheKeyScheme
              );
              const layoutBadge =
                ds.layout === 'bare_metal'
                  ? t('management.datasources.layout.bareMetal')
                  : ds.layout === 'mixed'
                    ? t('management.datasources.layout.mixed')
                    : undefined;
              const unparsed = position?.unparsedLines ?? 0;
              const hintless = position?.hintlessHttpDetailedLines ?? 0;
              const hasDiagnostics =
                Boolean(position?.missingSourcesMessage) || unparsed > 0 || hintless > 0;
              // Bare-metal and mixed datasources read several per-service logs, so a single
              // "access.log" title is inaccurate. Show the source-set count instead.
              const isMultiSource = ds.layout === 'bare_metal' || ds.layout === 'mixed';
              const sourceCount = position?.sourceCount ?? ds.sourceCount ?? 0;
              const repositionDisabled =
                isProcessing || isUnmappedRemovalRunning || mockMode || !isAdmin;
              const processDisabled =
                actionLoading !== null ||
                isProcessing ||
                logResetRunning ||
                mockMode ||
                !isAdmin ||
                (position?.totalLines === 0 && !position.totalLinesUnknown);

              return (
                <DatasourceListItem
                  key={ds.name}
                  name={ds.name}
                  path={ds.logsPath}
                  isExpanded={isDatasourceExpanded}
                  onToggle={() => toggleExpanded(ds.name)}
                  enabled={ds.enabled}
                  statusBadge={layoutBadge}
                >
                  {/* Expanded content - Position info */}
                  <div className="mgmt-list mt-3 datasource-list">
                    <div className="mgmt-row flex-wrap">
                      <div className="mgmt-row__body">
                        <div className="flex items-center gap-1.5">
                          <p className="mgmt-row__title">
                            {t('management.datasources.scheme.title')}
                          </p>
                          <Tooltip
                            content={t('management.datasources.scheme.tooltip')}
                            position="top"
                          />
                        </div>
                        <p className="mgmt-row__meta">
                          {t('management.datasources.scheme.configured', {
                            scheme: schemeOverrideLabel
                          })}
                        </p>
                      </div>
                      <div className="mgmt-row__actions">
                        <Badge variant="neutral">
                          {t('management.datasources.scheme.effective', {
                            scheme: cacheKeySchemeLabel
                          })}
                        </Badge>
                      </div>
                    </div>

                    {/* Cache size limit row */}
                    <div className="mgmt-row flex-wrap">
                      <div className="mgmt-row__body">
                        <div className="flex items-center gap-1.5">
                          <p className="mgmt-row__title">
                            {t('management.datasources.cacheSize.title')}
                          </p>
                          <Tooltip
                            content={t('management.datasources.cacheSize.tooltip')}
                            position="top"
                          />
                        </div>
                        <p className="mgmt-row__meta">
                          {(ds.cacheSizeSource ?? 'fullDisk') === 'fullDisk'
                            ? t('management.datasources.cacheSize.currentFullDisk')
                            : t('management.datasources.cacheSize.current', {
                                value: formatBytes(ds.resolvedCacheSizeBytes ?? 0),
                                source: t(
                                  'management.datasources.cacheSize.source.' +
                                    (ds.cacheSizeSource ?? 'fullDisk')
                                )
                              })}
                        </p>
                        {cacheSizeError[ds.name] && (
                          <p
                            key={cacheSizeError[ds.name]?.attempt}
                            className="mgmt-row__meta text-themed-error"
                            role="alert"
                          >
                            {cacheSizeError[ds.name]?.text}
                          </p>
                        )}
                      </div>
                      {isAdmin && !mockMode && (
                        <div className="mgmt-row__actions">
                          <input
                            {...noAutofill}
                            type="text"
                            className="themed-input themed-border-radius-sm min-h-8 w-28 px-3 py-1.5 text-sm"
                            placeholder={t('management.datasources.cacheSize.placeholder')}
                            aria-label={t('management.datasources.cacheSize.title')}
                            value={cacheSizeDraft[ds.name] ?? ''}
                            onClick={(e) => e.stopPropagation()}
                            onChange={(e) =>
                              setCacheSizeDraft((prev) => ({
                                ...prev,
                                [ds.name]: e.target.value
                              }))
                            }
                            onKeyDown={(e) => {
                              if (e.key === 'Enter') {
                                e.preventDefault();
                                handleSaveCacheSize(ds.name);
                              }
                            }}
                          />
                          <Button
                            variant="filled"
                            color="primary"
                            size="sm"
                            className="datasource-row-btn"
                            onClick={(e) => {
                              e.stopPropagation();
                              handleSaveCacheSize(ds.name);
                            }}
                            loading={cacheSizeSaving[ds.name]?.action === 'save'}
                          >
                            {t('common.save')}
                          </Button>
                          {ds.cacheSizeSource === 'manual' && (
                            <Button
                              variant="filled"
                              color="secondary"
                              size="sm"
                              className="datasource-row-btn"
                              onClick={(e) => {
                                e.stopPropagation();
                                handleResetCacheSize(ds.name);
                              }}
                              disabled={cacheSizeSaving[ds.name]?.action === 'save'}
                              loading={cacheSizeSaving[ds.name]?.action === 'reset'}
                            >
                              {t('common.reset')}
                            </Button>
                          )}
                        </div>
                      )}
                    </div>

                    {/* Access Log row */}
                    <div className="mgmt-row flex-wrap">
                      <div className="mgmt-row__body">
                        {isMultiSource ? (
                          <p className="mgmt-row__title">
                            {t('management.datasources.sourceSet', { count: sourceCount })}
                          </p>
                        ) : (
                          <p className="mgmt-row__title font-mono">access.log</p>
                        )}
                        <p className="mgmt-row__meta">{formatPosition(position)}</p>
                      </div>
                      <div className="mgmt-row__actions">
                        <DisabledActionGate
                          disabled={repositionDisabled}
                          reason={repositionRowReason}
                          label={t('management.datasources.reposition')}
                        >
                          <Button
                            variant="filled"
                            color="run"
                            size="sm"
                            className="datasource-row-btn"
                            onClick={(e) => {
                              e.stopPropagation();
                              setResetError(null);
                              setResetModal({ datasource: ds.name, all: false });
                            }}
                            awaitPermissions
                            loading={isResetRunning(ds.name)}
                            disabled={repositionDisabled}
                          >
                            {t('management.datasources.reposition')}
                          </Button>
                        </DisabledActionGate>
                        <DisabledActionGate
                          disabled={processDisabled}
                          reason={
                            (mockMode ? t('management.sections.settings.mockModeActive') : '') ||
                            logResetReason ||
                            logsInUseReason ||
                            (position?.totalLines === 0 && !position.totalLinesUnknown
                              ? t('management.datasources.noLogLines')
                              : '') ||
                            (actionLoading !== null
                              ? t('management.datasources.processStarting')
                              : '')
                          }
                          label={t('common.process')}
                        >
                          <Button
                            variant="filled"
                            color="run"
                            size="sm"
                            className="datasource-row-btn"
                            onClick={(e) => {
                              e.stopPropagation();
                              handleProcessDatasource(ds.name);
                            }}
                            awaitPermissions
                            disabled={processDisabled}
                            loading={actionLoading === `access-${ds.name}`}
                          >
                            {t('common.process')}
                          </Button>
                        </DisabledActionGate>
                      </div>
                    </div>
                  </div>

                  {ds.capabilityDenialReason && (
                    <Alert color="warning" className="mt-3">
                      <p>
                        <strong>{t('management.datasources.scheme.unavailable')}:</strong>{' '}
                        {ds.capabilityDenialReason}
                      </p>
                    </Alert>
                  )}

                  {ds.logsNotAnswering && (
                    <Alert color="warning" className="mt-3">
                      <p>{t('management.datasources.logsNotAnswering', { datasource: ds.name })}</p>
                    </Alert>
                  )}

                  {hasDiagnostics && (
                    <Alert color="warning" className="mt-3">
                      <div className="space-y-1">
                        {position?.missingSourcesMessage && <p>{position.missingSourcesMessage}</p>}
                        {hintless > 0 && (
                          <p>
                            {t('management.datasources.diagnostics.hintless', { count: hintless })}
                          </p>
                        )}
                        {unparsed > 0 && (
                          <p>
                            {t('management.datasources.diagnostics.unparsed', { count: unparsed })}
                          </p>
                        )}
                      </div>
                    </Alert>
                  )}
                </DatasourceListItem>
              );
            })}
          </div>
        </HeldHeight>
      </AccordionSection>

      {/* Reposition Log Modal */}
      <Modal
        opened={resetModal !== null}
        onClose={closeResetModal}
        title={
          shownResetModal?.all
            ? t('management.datasources.modal.repositionAll')
            : t('management.datasources.modal.repositionSingle', {
                datasource: shownResetModal?.datasource
              })
        }
      >
        <div className="space-y-4">
          <p className="text-themed-secondary">
            {t('management.datasources.modal.choosePosition')}
          </p>

          <div className="p-3 bg-themed-tertiary rounded-lg">
            <p className="text-xs text-themed-muted leading-relaxed">
              <strong>{t('management.datasources.modal.startFromBeginning')}:</strong>{' '}
              {t('management.datasources.modal.beginningDescription')}
              <br />
              <strong>{t('management.datasources.modal.startFromEnd')}:</strong>{' '}
              {t('management.datasources.modal.endDescription')}
            </p>
          </div>

          {resetError !== null && (
            <Alert key={resetError.attempt} color="error" title={resetError.title}>
              {resetError.text}
            </Alert>
          )}

          {/* A removal that starts while the dialog is already open. */}
          {isUnmappedRemovalRunning && (
            <Alert color="warning">
              <p className="text-sm">{unmappedRemovalReason}</p>
            </Alert>
          )}

          <div className="flex flex-col gap-3">
            <Button
              variant="filled"
              color="run"
              onClick={() => handleResetPosition('top')}
              awaitPermissions
              loading={runningResets.isSelected(`${shownResetTarget}:top`)}
              disabled={isUnmappedRemovalRunning}
              fullWidth
            >
              {t('management.datasources.modal.startFromBeginning')}
            </Button>
            <Button
              variant="default"
              onClick={() => handleResetPosition('bottom')}
              awaitPermissions
              loading={runningResets.isSelected(`${shownResetTarget}:bottom`)}
              disabled={isUnmappedRemovalRunning}
              fullWidth
            >
              {t('management.datasources.modal.startFromEnd')}
            </Button>
            <Button variant="filled" color="secondary" onClick={closeResetModal} fullWidth>
              {t('common.cancel')}
            </Button>
          </div>
        </div>
      </Modal>
    </>
  );
};

export default DatasourcesManager;
