// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useRef, useCallback } from 'react';
import { useTranslation } from 'react-i18next';
import { Server, AlertTriangle, FolderOpen, RefreshCw, Trash2 } from 'lucide-react';
import '../managementSectionContent.css';
import ApiService from '@services/api.service';
import { type AuthMode } from '@services/auth.service';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useConfig } from '@contexts/useConfig';
import { useCacheSize } from '@contexts/useCacheSize';
import { useStats } from '@contexts/DashboardDataContext/hooks';
import { useNotifications } from '@contexts/notifications';
import { useOperationBusy } from '@/hooks/useOperationBusy';
import { useSelectionSet } from '@hooks/useSelectionSet';
import { useDirectoryPermissionsContext } from '@contexts/useDirectoryPermissionsContext';
import { useCacheScanBlocked } from '@hooks/useCacheScanBlocked';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { DiskObjectActionGate } from '@components/features/management/DiskObjectActionGate';
import { Alert } from '@components/ui/Alert';
import Badge from '@components/ui/Badge';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldControl } from '@components/ui/HeldControl';
import { HeldHeight } from '@components/ui/HeldHeight';
import { Button } from '@components/ui/Button';
import { Tooltip } from '@components/ui/Tooltip';
import { isCardDiskActionBlocked } from '@utils/cardDirectoryNotice';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { DatasourceListItem } from '@components/ui/DatasourceListItem';
import { AccordionSection } from '@components/ui/AccordionSection';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { SectionActionsMenu } from '@components/ui/SectionActionsMenu';
import { SectionErrorChip, SectionHeaderActions } from '@components/ui/SectionHeaderActions';
import { ActionMenuItem, ActionMenuDangerItem, ActionMenuDivider } from '@components/ui/ActionMenu';
import { EmptyState } from '@components/ui/ManagerCard';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { formatBytes, formatCount, formatRelativeTime } from '@utils/formatters';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { useSectionExpanded } from '@hooks/useSectionExpanded';

interface CacheManagerProps {
  isAdmin: boolean;
  authMode?: AuthMode;
  mockMode: boolean;
  onError?: (message: string, error?: unknown) => void;
  onSuccess?: (message: string) => void;
}

const CacheManager: React.FC<CacheManagerProps> = ({
  authMode = 'unauthenticated',
  mockMode,
  onError,
  onSuccess
}) => {
  const { t } = useTranslation();
  const {
    cacheReadOnly,
    logsReadOnly,
    cacheDiskFull,
    logsDiskFull,
    cacheExist,
    logsExist,
    checkingPermissions
  } = useDirectoryPermissionsContext();
  const signalR = useSignalR();
  const { config, updateConfig, refreshConfig } = useConfig();
  const scanGate = useCacheScanBlocked();

  // Rsync availability check; null until one answers
  const [rsyncAvailable, setRsyncAvailable] = useState<boolean | null>(null);
  // Part of the card's load, so a failure shows in the card like the size read's, not as a page
  // notice that pushes the page on every visit.
  const [rsyncCheckError, setRsyncCheckError] = useState<string | null>(null);
  const [rsyncProbing, setRsyncProbing] = useState(false);
  // The mount, reconnect and Retry checks can overlap; only the newest one's answer is drawn.
  const rsyncProbeSeqRef = useRef(0);
  const probeRsync = useCallback(() => {
    const seq = ++rsyncProbeSeqRef.current;
    setRsyncProbing(true);
    return ApiService.isRsyncAvailable()
      .then(({ available }: { available: boolean }) => {
        if (seq !== rsyncProbeSeqRef.current) return;
        setRsyncAvailable(available);
        setRsyncCheckError(null);
      })
      .catch((err: unknown) => {
        if (seq !== rsyncProbeSeqRef.current) return;
        setRsyncCheckError(getErrorMessage(err));
      })
      .finally(() => {
        if (seq === rsyncProbeSeqRef.current) setRsyncProbing(false);
      });
  }, []);
  useEffect(() => {
    probeRsync();
  }, [probeRsync]);
  // A probe that failed during an outage would otherwise hide the rsync option until the page
  // is reopened.
  useReconnectRefetch(signalR.isConnected, probeRsync);

  // Cache size from global context (persists across navigation). Mock mode has no scan behind it, so
  // the card shows its empty state rather than a real machine's figures or failure.
  const cacheSizeState = useCacheSize();
  const { hasFetched: hasFetchedCacheSize, fetchCacheSize } = cacheSizeState;
  const cacheSize = mockMode ? null : cacheSizeState.cacheSize;
  const cacheSizeLoading = !mockMode && cacheSizeState.isLoading;
  const cacheSizeError = mockMode ? null : cacheSizeState.error;
  const cacheSizeDenialReason = mockMode ? null : cacheSizeState.denialReason;
  const { cacheInfo: cacheStatus, refreshStats } = useStats();
  const { isAnyRemovalRunning, runs } = useNotifications();

  // The clear the server runs now, whichever window started it; its row names the disk it was asked for.
  const runningClear = runs.find(
    (run) => run.type === 'cache_clearing' && run.status === 'running'
  );
  // Own-card gate: any running OR waiting cache clear (all or per-datasource)
  // disables every Clear button in this card; other cards' removals still enqueue.
  const isCacheClearActive = useOperationBusy({
    types: ['cache_clearing'],
    status: ['running', 'queued']
  });

  // Wait-queue model: a running cache file scan no longer disables the Clear buttons
  // (clicking enqueues; the purple waiting card is the feedback). This flag now only
  // (a) gates the Scan cache size action - it triggers the SAME scan, a meaningless
  // re-click - and (b) drives the "will start after..." tooltip on the Clear buttons.
  const isCacheSizeScanRunning = useOperationBusy({
    types: ['cache_size_scan'],
    status: ['running', 'queued']
  });

  const [showConfirmModal, setShowConfirmModal] = useState(false);
  const showConfirmModalRef = useRef(showConfirmModal);
  showConfirmModalRef.current = showConfirmModal;
  const [clearCacheError, setClearCacheError] = useState<ChangeFailure | null>(null);
  const [actionLoading, setActionLoading] = useState(false);
  // Read from the config on every draw, so a mode saved in another window shows here too.
  const deleteMode = config.cacheDeleteMode as 'preserve' | 'full' | 'rsync';
  const [deleteModeLoading, setDeleteModeLoading] = useState(false);
  // The disk the confirmation dialog asks about, kept while it fades: null = all, string = specific.
  const [clearingDatasource, setClearingDatasource] = useState<string | null>(null);
  // Own-run gate: a running clear-all disables the Clear All button (a re-click is a
  // no-op); a per-datasource clear leaves it clickable so the click can enqueue.
  const isClearAllRunning = runningClear !== undefined && !runningClear.datasource;
  const { selected: expandedDatasources, toggle: toggleExpanded } = useSelectionSet<string>();
  const [sectionExpanded, setSectionExpanded] = useSectionExpanded(
    'management-disk-cache-expanded',
    false
  );
  useAccordionGroupItem('storage-cache', sectionExpanded, () =>
    setSectionExpanded((prev) => !prev)
  );
  const cacheOperationInProgressRef = useRef(false);
  const deleteModeChangeInProgressRef = useRef(false);

  const handleScanCacheSize = useCallback(async () => {
    await fetchCacheSize(true);
    await refreshStats(true);
  }, [fetchCacheSize, refreshStats]);

  // Read the persisted cache-size result once. A valid empty response marks the context as
  // fetched so the empty state cannot turn into a request loop; only Scan cache size starts a scan.
  useEffect(() => {
    if (!mockMode && !hasFetchedCacheSize && !cacheSizeLoading && !cacheSizeError) {
      fetchCacheSize();
    }
  }, [mockMode, hasFetchedCacheSize, cacheSizeLoading, cacheSizeError, fetchCacheSize]);

  // Get estimated time based on current delete mode
  const getEstimatedTime = useCallback(() => {
    if (!cacheSize) return null;
    const times = cacheSize.estimatedDeletionTimes;
    switch (deleteMode) {
      case 'preserve':
        return times.preserveFormatted;
      case 'full':
        return times.fullFormatted;
      case 'rsync':
        return times.rsyncFormatted;
      default:
        return times.preserveFormatted;
    }
  }, [cacheSize, deleteMode]);

  const handleDeleteModeChange = async (newMode: 'preserve' | 'full' | 'rsync') => {
    // Skip if already selected
    if (newMode === deleteMode) {
      return;
    }

    // Prevent double-clicks
    if (deleteModeChangeInProgressRef.current) {
      return;
    }
    deleteModeChangeInProgressRef.current = true;

    setDeleteModeLoading(true);
    try {
      const response = await ApiService.setCacheDeleteMode(newMode);
      updateConfig({ cacheDeleteMode: response.deleteMode });
      // Another admin's newer save can be on screen before this answer comes, so the config is read
      // again and that read decides.
      void refreshConfig();
      const modeDesc =
        newMode === 'rsync'
          ? t('management.cache.deleteModes.rsync')
          : newMode === 'full'
            ? t('management.cache.deleteModes.removeAll')
            : t('management.cache.deleteModes.preserve');
      onSuccess?.(t('management.cache.deleteModeSet', { mode: modeDesc }));
    } catch (err: unknown) {
      console.error('Failed to update delete mode:', err);
      if (isUnansweredError(err))
        onError?.(t('management.cache.deletionMethod'), t('common.errors.changeNoAnswer'));
      else onError?.(t('management.cache.errors.updateDeleteMode'), err);
    } finally {
      setDeleteModeLoading(false);
      deleteModeChangeInProgressRef.current = false;
    }
  };

  const handleClearCache = (datasourceName: string | null = null) => {
    if (authMode !== 'authenticated') {
      onError?.(t('common.fullAuthRequired'));
      return;
    }

    setClearingDatasource(datasourceName);
    setClearCacheError(null);
    setShowConfirmModal(true);
  };

  const startCacheClear = async () => {
    // Prevent double-clicks
    if (cacheOperationInProgressRef.current) {
      return;
    }
    if (clearingTargetMissing) return;
    cacheOperationInProgressRef.current = true;

    setActionLoading(true);

    // Note: NotificationsContext automatically handles cache clearing state via SignalR events
    // (CacheClearingProgress and CacheClearingComplete). No need to manually manage isCacheClearing.

    try {
      // The server's run row opens the card.
      await (clearingDatasource
        ? ApiService.clearDatasourceCache(clearingDatasource)
        : ApiService.clearAllCache());
      setShowConfirmModal(false);
    } catch (err: unknown) {
      console.error('Failed to start cache clear:', err);
      const title = t('management.cache.errors.startCacheClearing');
      if (showConfirmModalRef.current) {
        setClearCacheError(failedWith(changeFailure(title, err)));
      } else {
        onError?.(title, err);
      }
    } finally {
      setActionLoading(false);
      cacheOperationInProgressRef.current = false;
    }
  };

  const datasources = config.dataSources;
  const clearingTarget =
    clearingDatasource === null
      ? null
      : (datasources.find((ds) => ds.name === clearingDatasource) ?? null);
  const clearingTargetMissing = clearingDatasource !== null && clearingTarget === null;
  const directoryNoticeConditions = {
    cacheWrite: true,
    cacheRead: false,
    logsWrite: false,
    nginx: false
  };
  const directoryNoticeLiveState = {
    cacheReadOnly,
    logsReadOnly,
    cacheDiskFull,
    logsDiskFull,
    cacheExist,
    logsExist,
    checkingPermissions,
    nginxReopenGate: { available: true, messageKey: null }
  };
  const diskActionBlocked = isCardDiskActionBlocked(
    directoryNoticeConditions,
    directoryNoticeLiveState
  );
  const hasMultipleDatasources = datasources.length > 1;

  // Header actions
  const headerActions = (
    <SectionHeaderActions>
      {(cacheSizeError !== null || rsyncCheckError !== null) && !sectionExpanded && (
        <SectionErrorChip />
      )}
      <SectionActionsMenu label={t('management.actions.menuLabel')}>
        {(close) => (
          <>
            <DiskObjectActionGate
              available={scanGate.available && !mockMode}
              tooltip={
                mockMode ? t('management.sections.settings.mockModeActive') : scanGate.tooltip
              }
              position="left"
              className="block w-full"
            >
              <ActionMenuItem
                icon={<RefreshCw className="w-3.5 h-3.5" />}
                disabled={
                  cacheSizeLoading || isCacheSizeScanRunning || !scanGate.available || mockMode
                }
                onClick={() => {
                  handleScanCacheSize();
                  close();
                }}
              >
                {t('management.cache.refreshCacheSize')}
              </ActionMenuItem>
            </DiskObjectActionGate>
            {hasMultipleDatasources && (
              <>
                <ActionMenuDivider />
                <ActionMenuDangerItem
                  icon={<Trash2 className="w-3.5 h-3.5" />}
                  disabled={
                    actionLoading ||
                    isCacheClearActive ||
                    mockMode ||
                    authMode !== 'authenticated' ||
                    diskActionBlocked ||
                    isClearAllRunning ||
                    checkingPermissions
                  }
                  onClick={() => {
                    handleClearCache(null);
                    close();
                  }}
                >
                  {isClearAllRunning ? t('common.clearing') : t('common.clearAll')}
                </ActionMenuDangerItem>
              </>
            )}
          </>
        )}
      </SectionActionsMenu>
    </SectionHeaderActions>
  );

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.cache.help.aboutTitle')}>
        {t('management.cache.summary')}
      </HelpSection>
    </HelpPopover>
  );

  const cacheSizeErrorBlock = cacheSizeError && (
    <ErrorBlock
      // Lower than the usual box, so that it fits the height of the tiles.
      className="py-2"
      title={t('management.cache.cacheSizeError')}
      message={cacheSizeError}
      retryLabel={t('common.retry')}
      onRetry={() => fetchCacheSize()}
      retrying={cacheSizeLoading}
    />
  );
  const sizeTile = (label: string, value: string | null, badge?: React.ReactNode) => (
    <div className="mgmt-stat">
      <p className="mgmt-stat__label caps-label caps-label--sm">{label}</p>
      {/* Without a value the line keeps its height. */}
      <p className="mgmt-stat__value">{value ?? '\u00a0'}</p>
      {badge}
    </div>
  );
  const estimatedTime = getEstimatedTime();
  // Before a size is read, the empty tiles only hold their room.
  const sizeTiles = (
    <div className="mgmt-stat-grid">
      {sizeTile(t('management.cache.cacheSize'), cacheSize && formatBytes(cacheSize.totalBytes))}
      {sizeTile(t('management.cache.files'), cacheSize && formatCount(cacheSize.totalFiles))}
      {sizeTile(
        t('management.cache.directories'),
        cacheSize && formatCount(cacheSize.hexDirectories)
      )}
      {(!cacheSize || estimatedTime) &&
        sizeTile(t('management.cache.estDeletionTime'), estimatedTime)}
      {sizeTile(
        cacheSize?.isCached === false
          ? t('management.cache.freshScan')
          : t('management.cache.cachedScan'),
        cacheSize && formatRelativeTime(cacheSize.timestamp),
        cacheSize && cacheStatus?.hasCacheScan && cacheStatus.scanStale && (
          <Badge variant="warning" className="self-start">
            {t('dashboard.cards.staleScanData')}
          </Badge>
        )
      )}
    </div>
  );

  return (
    <>
      <AccordionSection
        title={t('management.cache.title')}
        shortTitle={t('management.cache.titleShort')}
        titleAccessory={helpAccessory}
        icon={Server}
        isExpanded={sectionExpanded}
        onToggle={() => setSectionExpanded((prev) => !prev)}
        badge={headerActions}
      >
        <div className="space-y-3">
          <>
            {/* Cache Size Info */}
            <div className="space-y-3">
              <p className="mgmt-subhead caps-label">{t('management.cache.cacheSize')}</p>

              {/* Only a refresh the server actually refused. A download merely being in flight
                  disables the menu item and explains itself on hover, which is what the corruption,
                  detection and eviction cards do with the same gate - this card used to raise a
                  banner for it as well, and was alone in doing so. */}
              {cacheSizeDenialReason && (
                <Alert color="warning">
                  <p className="text-sm">{cacheSizeDenialReason}</p>
                </Alert>
              )}

              {cacheSize ? (
                <>
                  {cacheSizeErrorBlock}
                  {sizeTiles}
                </>
              ) : (
                <HeldHeight loading={sizeTiles}>
                  {cacheSizeError ? (
                    cacheSizeErrorBlock
                  ) : cacheSizeLoading ? (
                    <div className="flex items-center gap-2 text-xs text-themed-muted">
                      <LoadingSpinner inline size="xs" />
                      <span>{t('management.cache.calculatingSize')}</span>
                    </div>
                  ) : (
                    <EmptyState variant="text" title={t('management.cache.clickScanToCalculate')} />
                  )}
                </HeldHeight>
              )}
            </div>

            {/* Configuration Options */}
            <div className="mgmt-panel">
              {/* Delete Mode Configuration */}
              <div>
                <p className="mgmt-subhead caps-label">{t('management.cache.deletionMethod')}</p>
                <p className="text-xs text-themed-muted mt-1">
                  {deleteMode === 'rsync'
                    ? t('management.cache.deletionMethods.rsyncDesc')
                    : deleteMode === 'full'
                      ? t('management.cache.deletionMethods.fullDesc')
                      : t('management.cache.deletionMethods.preserveDesc')}
                </p>
              </div>
              {rsyncCheckError && (
                <ErrorBlock
                  title={t('management.cache.errors.checkRsync')}
                  message={rsyncCheckError}
                  retryLabel={t('common.retry')}
                  onRetry={probeRsync}
                  retrying={rsyncProbing}
                />
              )}
              <div className="mgmt-segment-row">
                <Tooltip
                  content={cacheReadOnly ? t('management.cache.alerts.readOnly.title') : undefined}
                  position="top"
                  className="flex-1 basis-0"
                >
                  <Button
                    size="sm"
                    className="w-full"
                    variant={deleteMode === 'preserve' ? 'filled' : 'default'}
                    color={deleteMode === 'preserve' ? 'primary' : undefined}
                    onClick={() => handleDeleteModeChange('preserve')}
                    awaitPermissions
                    loading={deleteModeLoading}
                    disabled={
                      mockMode ||
                      isAnyRemovalRunning ||
                      authMode !== 'authenticated' ||
                      cacheReadOnly
                    }
                  >
                    {t('management.cache.deleteModes.preserve')}
                  </Button>
                </Tooltip>
                <Tooltip
                  content={cacheReadOnly ? t('management.cache.alerts.readOnly.title') : undefined}
                  position="top"
                  className="flex-1 basis-0"
                >
                  <Button
                    size="sm"
                    className="w-full"
                    variant={deleteMode === 'full' ? 'filled' : 'default'}
                    color={deleteMode === 'full' ? 'primary' : undefined}
                    onClick={() => handleDeleteModeChange('full')}
                    awaitPermissions
                    loading={deleteModeLoading}
                    disabled={
                      mockMode ||
                      isAnyRemovalRunning ||
                      authMode !== 'authenticated' ||
                      cacheReadOnly
                    }
                  >
                    {t('management.cache.deleteModes.removeAll')}
                  </Button>
                </Tooltip>
                {/* The button's place is held while the first check is out, so the row does not wrap
                    when its answer brings the button. */}
                {(rsyncAvailable || (rsyncAvailable === null && rsyncCheckError === null)) && (
                  <Tooltip
                    content={
                      cacheReadOnly ? t('management.cache.alerts.readOnly.title') : undefined
                    }
                    position="top"
                    className="flex-1 basis-0"
                  >
                    <HeldControl ready={rsyncAvailable !== null}>
                      <Button
                        size="sm"
                        className="w-full"
                        variant={deleteMode === 'rsync' ? 'filled' : 'default'}
                        color={deleteMode === 'rsync' ? 'primary' : undefined}
                        onClick={() => handleDeleteModeChange('rsync')}
                        awaitPermissions
                        loading={deleteModeLoading}
                        disabled={
                          mockMode ||
                          isAnyRemovalRunning ||
                          authMode !== 'authenticated' ||
                          cacheReadOnly
                        }
                      >
                        {t('management.cache.deleteModes.rsync')}
                      </Button>
                    </HeldControl>
                  </Tooltip>
                )}
              </div>
            </div>

            {/* Datasource list */}
            <div className="space-y-3">
              {datasources.length === 0 && (
                <EmptyState
                  variant="text"
                  title={t('management.datasources.noActiveDatasources')}
                />
              )}
              {datasources.map((ds) => (
                <DatasourceListItem
                  key={ds.name}
                  name={ds.name}
                  path={ds.cachePath}
                  isExpanded={expandedDatasources.has(ds.name)}
                  onToggle={() => toggleExpanded(ds.name)}
                  enabled={ds.enabled}
                >
                  {/* Expanded content */}
                  <div className="pt-3 flex justify-end">
                    <Tooltip
                      content={
                        ds.cacheDiskFull
                          ? t('management.cache.clearFreesSpace')
                          : !ds.cacheWritable
                            ? t('management.cache.alerts.readOnly.title')
                            : !isCacheClearActive && (isAnyRemovalRunning || isCacheSizeScanRunning)
                              ? t('common.notifications.willQueueBehindCurrent')
                              : t('management.cache.clearDatasourceCache', {
                                  datasource: ds.name
                                })
                      }
                      position="top"
                    >
                      <Button
                        variant="filled"
                        color="destructive"
                        size="sm"
                        onClick={(e) => {
                          e.stopPropagation();
                          handleClearCache(ds.name);
                        }}
                        awaitPermissions
                        loading={runningClear?.datasource === ds.name}
                        disabled={
                          actionLoading ||
                          isCacheClearActive ||
                          mockMode ||
                          authMode !== 'authenticated' ||
                          diskActionBlocked ||
                          // A clear only deletes, so a full disk keeps the button; it is how space comes back.
                          (!ds.cacheWritable && !ds.cacheDiskFull)
                        }
                      >
                        {t('management.cache.clearCache')}
                      </Button>
                    </Tooltip>
                  </div>
                </DatasourceListItem>
              ))}

              <div className="mt-3">
                <p className="text-xs text-themed-muted flex items-center gap-1.5">
                  <AlertTriangle className="w-3.5 h-3.5 text-themed-accent flex-shrink-0" />
                  <span>{t('management.cache.clearingCacheDeletes')}</span>
                </p>
              </div>
            </div>
          </>
        </div>
      </AccordionSection>

      <ConfirmationModal
        opened={showConfirmModal}
        onClose={() => setShowConfirmModal(false)}
        onConfirm={startCacheClear}
        title={
          clearingDatasource
            ? t('management.cache.confirmClear', { datasource: clearingDatasource })
            : t('management.cache.confirmClearAll')
        }
        confirmLabel={
          clearingDatasource
            ? t('management.cache.modal.deleteDatasourceCache', {
                datasource: clearingDatasource
              })
            : t('management.cache.modal.deleteAllCaches')
        }
        loading={actionLoading}
        confirmDisabled={clearingTargetMissing}
      >
        {clearingTargetMissing ? (
          <Alert color="error" icon={null}>
            <p className="text-sm">
              {t('management.cache.modal.datasourceGone', { datasource: clearingDatasource })}
            </p>
          </Alert>
        ) : clearingTarget ? (
          <p className="text-themed-secondary">
            {t('management.cache.modal.deleteFromDatasource', {
              datasource: clearingTarget.name,
              path: clearingTarget.cachePath
            })}
          </p>
        ) : (
          <>
            <p className="text-themed-secondary">
              {t('management.cache.modal.deleteFromAll', { count: datasources.length })}
            </p>
            <div className="space-y-1.5 p-3 rounded-lg bg-[var(--theme-bg-tertiary-muted)]">
              {datasources.map((ds) => (
                <div key={ds.name} className="flex items-center gap-2 text-xs">
                  <FolderOpen className="w-3.5 h-3.5 text-themed-muted flex-shrink-0" />
                  <span className="font-medium text-themed-primary">{ds.name}:</span>
                  <Tooltip content={ds.cachePath} position="top" className="flex min-w-0">
                    <code className="text-themed-secondary truncate">{ds.cachePath}</code>
                  </Tooltip>
                </div>
              ))}
            </div>
          </>
        )}

        {!clearingTargetMissing && (
          <Alert color="warning" icon={null}>
            <p className="text-sm">{t('management.cache.modal.clearSummary')}</p>
          </Alert>
        )}

        {clearCacheError !== null && (
          <Alert
            key={clearCacheError.attempt}
            color="error"
            icon={null}
            title={clearCacheError.title}
          >
            {clearCacheError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </>
  );
};

export default CacheManager;
