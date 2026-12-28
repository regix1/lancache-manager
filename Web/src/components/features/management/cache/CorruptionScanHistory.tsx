// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { ChevronDown, CircleCheck, History } from 'lucide-react';
import '../managementSectionContent.css';
import ApiService from '@services/api.service';
import { ApiError } from '@services/apiError';
import { type AuthMode } from '@services/auth.service';
import { useErrorHandler, useNotifySuccess } from '@/hooks/useErrorHandler';
import { useFormattedDateTime } from '@/hooks/useFormattedDateTime';
import { useHeldValue } from '@hooks/useHeldValue';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { formatCount } from '@utils/formatters';
import { AccordionSection } from '@components/ui/AccordionSection';
import { HelpPopover, HelpSection } from '@components/ui/HelpPopover';
import { useAccordionGroupItem } from '@contexts/AccordionGroupContext';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { HeldHeight } from '@components/ui/HeldHeight';
import { SectionErrorChip } from '@components/ui/SectionHeaderActions';
import { Modal } from '@components/ui/Modal';
import Badge from '@components/ui/Badge';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { EmptyState, LoadingState } from '@components/ui/ManagerCard';
import CorruptionChunkList from './CorruptionChunkList';
import { projectCorruptionCounts } from './corruptionCountProjection';
import {
  validateCorruptionHistoryDetails,
  validateCorruptionScanHistory
} from './corruptionHistoryValidation';
import type {
  CorruptedChunkDetail,
  CorruptionDetectionMethod,
  CorruptionScanHistoryEntry
} from '@/types';

interface CorruptionScanHistoryProps {
  authMode: AuthMode;
  mockMode: boolean;
  /** Bump to refetch the list (scan/removal terminal events). */
  refreshKey: number;
  /** True while corruption scan/removal work is active; deletion stays disabled. */
  deletionLocked: boolean;
  onCurrentSnapshotDeleted: (scanId: string, method: CorruptionDetectionMethod) => void;
}

const methodLabelKey = (method: CorruptionDetectionMethod) =>
  method === 'structural'
    ? 'management.corruption.methods.structural.label'
    : 'management.corruption.methods.repeatedMiss.label';

const compareNewestFirst = (a: CorruptionScanHistoryEntry, b: CorruptionScanHistoryEntry) =>
  Date.parse(b.completedAtUtc) - Date.parse(a.completedAtUtc) || b.scanId.localeCompare(a.scanId);

interface HistoryRowProps {
  entry: CorruptionScanHistoryEntry;
  deleteDisabled: boolean;
  deleting: boolean;
  onView: () => void;
  onDelete: () => void;
}

const HistoryRow: React.FC<HistoryRowProps> = ({
  entry,
  deleteDisabled,
  deleting,
  onView,
  onDelete
}) => {
  const { t } = useTranslation();
  const formattedDate = useFormattedDateTime(entry.completedAtUtc, true);

  const metaParts: string[] = [];
  if (entry.detectionMethod === 'repeated_miss') {
    if (typeof entry.settings.threshold === 'number') {
      metaParts.push(
        t('management.corruption.history.thresholdMeta', { threshold: entry.settings.threshold })
      );
    }
    if (typeof entry.settings.lookbackDays === 'number') {
      metaParts.push(
        t('management.corruption.evidenceWindow', { days: entry.settings.lookbackDays })
      );
    }
  } else if (entry.scanMode) {
    metaParts.push(
      t(
        entry.scanMode === 'incremental'
          ? 'management.corruption.incrementalScan'
          : 'management.corruption.fullScan'
      )
    );
  }
  metaParts.push(
    t('management.corruption.history.serviceCount', { count: entry.totalServicesWithCorruption })
  );
  metaParts.push(
    t('management.corruption.flaggedCount', {
      count: entry.totalCorruptedChunks,
      formattedCount: formatCount(entry.totalCorruptedChunks)
    })
  );

  return (
    <div className="mgmt-row flex-wrap">
      <div className="mgmt-row__body">
        <p className="mgmt-row__title tabular-nums">{formattedDate}</p>
        <p className="mgmt-row__meta">{metaParts.join(' · ')}</p>
      </div>
      <div className="mgmt-row__actions mgmt-corruption-actions flex-wrap justify-end">
        <Badge variant={entry.isCurrent ? 'info' : 'neutral'}>
          {t(
            entry.isCurrent
              ? 'management.corruption.history.currentBadge'
              : 'management.corruption.history.historicalBadge'
          )}
        </Badge>
        <Button variant="filled" color="secondary" size="xs" onClick={onView}>
          {t('management.corruption.history.view')}
        </Button>
        <Button
          variant="filled"
          color="destructive"
          size="xs"
          loading={deleting}
          disabled={deleteDisabled}
          onClick={onDelete}
        >
          {t('management.corruption.history.deleteSavedScan')}
        </Button>
      </div>
    </div>
  );
};

interface HistoryEntrySummaryProps {
  entry: CorruptionScanHistoryEntry;
}

const HistoryEntrySummary: React.FC<HistoryEntrySummaryProps> = ({ entry }) => {
  const { t } = useTranslation();
  const formattedDate = useFormattedDateTime(entry.completedAtUtc, true);
  return (
    <div className="flex flex-wrap items-center gap-2">
      <p className="mgmt-scanmeta">
        {t(methodLabelKey(entry.detectionMethod))} · {formattedDate} ·{' '}
        {t('management.corruption.history.serviceCount', {
          count: entry.totalServicesWithCorruption
        })}{' '}
        ·{' '}
        {t('management.corruption.flaggedCount', {
          count: entry.totalCorruptedChunks,
          formattedCount: formatCount(entry.totalCorruptedChunks)
        })}
      </p>
    </div>
  );
};

const CorruptionScanHistory: React.FC<CorruptionScanHistoryProps> = ({
  authMode,
  mockMode,
  refreshKey,
  deletionLocked,
  onCurrentSnapshotDeleted
}) => {
  const { t } = useTranslation();
  const { notifyError } = useErrorHandler();
  const { notifySuccess } = useNotifySuccess();

  const [expanded, setExpanded] = useState(false);
  useAccordionGroupItem('storage-corruption-history', expanded, () =>
    setExpanded((current) => !current)
  );
  const [entries, setEntries] = useState<CorruptionScanHistoryEntry[] | null>(null);
  const [listLoading, setListLoading] = useState(false);
  const [listError, setListError] = useState<string | null>(null);
  const listRequestSeqRef = useRef(0);
  const listInFlightRef = useRef(0);

  const [viewEntry, setViewEntry] = useState<CorruptionScanHistoryEntry | null>(null);
  const [expandedDetailService, setExpandedDetailService] = useState<string | null>(null);
  const [detailChunks, setDetailChunks] = useState<Record<string, CorruptedChunkDetail[]>>({});
  const [detailLoadingService, setDetailLoadingService] = useState<string | null>(null);
  const [detailErrorServices, setDetailErrorServices] = useState<Record<string, string>>({});
  const detailRequestSeqRef = useRef(0);

  const [pendingDelete, setPendingDelete] = useState<CorruptionScanHistoryEntry | null>(null);
  const shownDelete = useHeldValue(pendingDelete);
  const [deletingScanId, setDeletingScanId] = useState<string | null>(null);
  const [deleteError, setDeleteError] = useState<ChangeFailure | null>(null);
  // Scans whose delete got no answer, by scan id; a later list without one shows the server deleted it.
  const unansweredDeletesRef = useRef(new Map<string, CorruptionScanHistoryEntry>());

  const loadHistory = useCallback(async () => {
    const seq = ++listRequestSeqRef.current;
    // Mock mode has no scan history behind it, and deleting one is already blocked there.
    if (mockMode) {
      unansweredDeletesRef.current.clear();
      setEntries([]);
      setListError(null);
      setListLoading(false);
      return;
    }
    // A failure on screen stays until this read answers, so its Retry keeps the box.
    setListLoading(true);
    try {
      const response = await ApiService.getCorruptionScanHistory();
      if (seq !== listRequestSeqRef.current) return;
      const validated = validateCorruptionScanHistory(response);
      if (!validated) {
        setListError(t('common.errors.invalidJsonResponse'));
        notifyError(t('management.corruption.history.loadError'), undefined, {
          silent: true,
          logLabel: '[CorruptionScanHistory] History response failed contract validation'
        });
        return;
      }
      setEntries(validated);
      setListError(null);
    } catch (error: unknown) {
      if (seq !== listRequestSeqRef.current) return;
      setListError(getErrorMessage(error));
      notifyError(t('management.corruption.history.loadError'), error, {
        silent: true,
        logLabel: '[CorruptionScanHistory] Failed to load scan history'
      });
    } finally {
      if (seq === listRequestSeqRef.current) setListLoading(false);
    }
  }, [mockMode, notifyError, t]);

  const startHistoryLoad = useCallback(async () => {
    listInFlightRef.current += 1;
    try {
      await loadHistory();
    } finally {
      listInFlightRef.current -= 1;
    }
  }, [loadHistory]);

  useEffect(() => {
    void startHistoryLoad();
  }, [startHistoryLoad, mockMode, refreshKey]);

  // Closes what still shows a scan the server no longer has, and tells the card its results are gone.
  const forgetScan = useCallback(
    (entry: CorruptionScanHistoryEntry) => {
      unansweredDeletesRef.current.delete(entry.scanId);
      setPendingDelete((current) => (current?.scanId === entry.scanId ? null : current));
      setViewEntry((current) => (current?.scanId === entry.scanId ? null : current));
      if (entry.isCurrent) onCurrentSnapshotDeleted(entry.scanId, entry.detectionMethod);
    },
    [onCurrentSnapshotDeleted]
  );

  useEffect(() => {
    if (entries === null) return;
    for (const entry of [...unansweredDeletesRef.current.values()]) {
      if (entries.some((candidate) => candidate.scanId === entry.scanId)) continue;
      forgetScan(entry);
      notifySuccess(t('management.corruption.history.deleteSuccess'));
    }
  }, [entries, forgetScan, notifySuccess, t]);

  const grouped = useMemo(() => {
    const byMethod = (method: CorruptionDetectionMethod) =>
      (entries ?? []).filter((entry) => entry.detectionMethod === method).sort(compareNewestFirst);
    return { repeatedMiss: byMethod('repeated_miss'), structural: byMethod('structural') };
  }, [entries]);

  const viewProjection = useMemo(
    () => projectCorruptionCounts(viewEntry?.corruptionCounts ?? {}),
    [viewEntry]
  );

  const openView = (entry: CorruptionScanHistoryEntry) => {
    detailRequestSeqRef.current += 1;
    setViewEntry(entry);
    setExpandedDetailService(null);
    setDetailChunks({});
    setDetailErrorServices({});
    setDetailLoadingService(null);
  };

  const closeView = () => {
    detailRequestSeqRef.current += 1;
    setViewEntry(null);
    setExpandedDetailService(null);
    setDetailChunks({});
    setDetailErrorServices({});
    setDetailLoadingService(null);
  };

  const loadHistoryDetails = useCallback(
    async (entry: CorruptionScanHistoryEntry, service: string) => {
      const seq = ++detailRequestSeqRef.current;
      // A failure on screen stays until this read answers, so its Retry keeps the box.
      setDetailLoadingService(service);
      try {
        const details = await ApiService.getCorruptionHistoryDetails(entry.scanId, service);
        if (seq !== detailRequestSeqRef.current) return;
        const validated = validateCorruptionHistoryDetails(details, entry.detectionMethod);
        if (!validated || validated.length === 0) {
          setDetailErrorServices((current) => ({
            ...current,
            [service]: t('management.corruption.errors.unsafeDetails')
          }));
          notifyError(t('management.corruption.errors.unsafeDetails'), undefined, {
            silent: true,
            logLabel: '[CorruptionScanHistory] History detail response failed validation'
          });
          return;
        }
        setDetailChunks((current) => ({ ...current, [service]: validated }));
        setDetailErrorServices((current) => {
          const next = { ...current };
          delete next[service];
          return next;
        });
      } catch (error: unknown) {
        if (seq !== detailRequestSeqRef.current) return;
        setDetailErrorServices((current) => ({ ...current, [service]: getErrorMessage(error) }));
        notifyError(
          t('management.corruption.errors.loadDetails', {
            service: formatServiceLabel(service)
          }),
          error,
          { silent: true, logLabel: '[CorruptionScanHistory] Failed to load history details' }
        );
      } finally {
        if (seq === detailRequestSeqRef.current) setDetailLoadingService(null);
      }
    },
    [notifyError, t]
  );

  const toggleDetailService = (service: string) => {
    if (!viewEntry) return;
    if (expandedDetailService === service) {
      setExpandedDetailService(null);
      return;
    }
    setExpandedDetailService(service);
    if (!detailChunks[service]) void loadHistoryDetails(viewEntry, service);
  };

  // History deletion is a database-only mutation: it needs full auth but never
  // cache/log write permissions. It stays locked while scan/removal work runs so
  // it cannot race an active operation's scan identity.
  const deleteBlocked = mockMode || authMode !== 'authenticated' || deletionLocked;
  const deleteDisabled = deleteBlocked || deletingScanId !== null;

  const finishDelete = (entry: CorruptionScanHistoryEntry) => {
    const hadInFlightRead = listInFlightRef.current > 0;
    // Retire any list read started before this delete so its answer cannot put the row back.
    // When one was in flight, start a replacement read so concurrent updates it carried are
    // not dropped; when none was in flight, listLoading is already false.
    listRequestSeqRef.current += 1;
    setEntries((current) =>
      current ? current.filter((candidate) => candidate.scanId !== entry.scanId) : current
    );
    if (hadInFlightRead) {
      void startHistoryLoad();
    }
    forgetScan(entry);
    notifySuccess(t('management.corruption.history.deleteSuccess'));
  };

  const confirmDelete = async () => {
    if (!pendingDelete || deletingScanId !== null) return;
    const entry = pendingDelete;
    setDeletingScanId(entry.scanId);
    try {
      await ApiService.deleteCorruptionScanHistory(entry.scanId);
      finishDelete(entry);
    } catch (error: unknown) {
      // A delete that got no answer is not a refusal: the server takes no request token, so it
      // may still remove the row. The list is read again to show what the server kept.
      const title = t('management.corruption.history.deleteError');
      if (isUnansweredError(error)) {
        unansweredDeletesRef.current.set(entry.scanId, entry);
        setDeleteError(failedWith(changeFailure(title, error)));
        void startHistoryLoad();
        return;
      }
      // An earlier delete that got no answer, or another browser, already removed it.
      if (error instanceof ApiError && error.body?.stageKey === 'errors.corruption.scanNotFound') {
        finishDelete(entry);
        return;
      }
      // The confirmation stays open and says why, with the row intact, so the user can retry.
      setDeleteError(failedWith(changeFailure(title, error)));
      notifyError(title, error, {
        silent: true,
        logLabel: '[CorruptionScanHistory] Failed to delete saved scan'
      });
    } finally {
      setDeletingScanId(null);
    }
  };

  const renderGroup = (labelKey: string, groupEntries: CorruptionScanHistoryEntry[]) => (
    <div className="space-y-2">
      <p className="mgmt-subhead caps-label">{t(labelKey)}</p>
      {groupEntries.length === 0 ? (
        <p className="mgmt-scanmeta">{t('management.corruption.history.methodEmpty')}</p>
      ) : (
        <div className="mgmt-list">
          {groupEntries.map((entry) => (
            <HistoryRow
              key={entry.scanId}
              entry={entry}
              deleteDisabled={deleteDisabled}
              deleting={deletingScanId === entry.scanId}
              onView={() => openView(entry)}
              onDelete={() => {
                setDeleteError(null);
                setPendingDelete(entry);
              }}
            />
          ))}
        </div>
      )}
    </div>
  );

  const helpAccessory = (
    <HelpPopover position="left" width={320} aria-label={t('common.help')}>
      <HelpSection title={t('management.corruption.history.help.aboutTitle')}>
        {t('management.corruption.history.description')}
      </HelpSection>
    </HelpPopover>
  );

  const loadErrorBlock =
    listError === null ? null : (
      <ErrorBlock
        title={t('management.corruption.history.loadError')}
        message={listError}
        retryLabel={t('common.retry')}
        onRetry={() => startHistoryLoad()}
        retrying={listLoading}
      />
    );
  const loadingRows = (
    <div role="status" aria-live="polite" aria-busy="true">
      <span className="sr-only">{t('management.corruption.history.loading')}</span>
      <div className="mgmt-list" aria-hidden="true">
        {Array.from({ length: 4 }).map((_, i) => (
          <div key={i} className="mgmt-row flex-wrap">
            <div className="mgmt-row__body">
              <div
                className={`skeleton-shimmer rounded h-3.5 ${i % 2 === 0 ? 'w-2/5' : 'w-1/2'}`}
              />
              <div className="skeleton-shimmer rounded h-3 w-3/5 mt-1.5" />
            </div>
            <div className="mgmt-row__actions mgmt-corruption-actions flex-wrap justify-end">
              <div className="skeleton-shimmer rounded-full h-5 w-16" />
              <div className="skeleton-shimmer rounded h-7 w-14" />
              <div className="skeleton-shimmer rounded h-7 w-24" />
            </div>
          </div>
        ))}
      </div>
    </div>
  );

  return (
    <>
      <AccordionSection
        title={t('management.corruption.history.title')}
        titleAccessory={helpAccessory}
        icon={History}
        isExpanded={expanded}
        onToggle={() => setExpanded((current) => !current)}
        surface="well"
        badge={listError !== null && !expanded && <SectionErrorChip />}
      >
        {listLoading && entries === null && !listError ? (
          loadingRows
        ) : entries !== null && entries.length > 0 ? (
          <div className="space-y-4">
            {loadErrorBlock}
            {renderGroup('management.corruption.methods.repeatedMiss.label', grouped.repeatedMiss)}
            {renderGroup('management.corruption.methods.structural.label', grouped.structural)}
          </div>
        ) : (
          <HeldHeight loading={loadingRows}>
            {loadErrorBlock ??
              (entries !== null && (
                <EmptyState variant="text" title={t('management.corruption.history.empty')} />
              ))}
          </HeldHeight>
        )}
      </AccordionSection>

      <Modal
        opened={viewEntry !== null}
        onClose={closeView}
        size="xl"
        title={t('management.corruption.history.detailTitle')}
      >
        {viewEntry && (
          <div className="space-y-4">
            <HistoryEntrySummary entry={viewEntry} />
            <Alert color="info">
              <p className="text-sm">{t('management.corruption.history.viewOnlyNotice')}</p>
            </Alert>
            {viewProjection.rows.length === 0 ? (
              <EmptyState
                icon={CircleCheck}
                title={t('management.corruption.history.zeroResultTitle')}
                subtitle={t('management.corruption.history.zeroResultSubtitle')}
              />
            ) : (
              <div className="mgmt-list">
                {viewProjection.rows.map(({ service, count }) => {
                  const isDetailExpanded = expandedDetailService === service;
                  return (
                    <div key={`history-${service}`}>
                      <div className="mgmt-row flex-wrap">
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
                          <Button
                            type="button"
                            variant="accordion"
                            size="sm"
                            open={isDetailExpanded}
                            className="btn-icon-square btn-icon-square--sm pointer-target-44"
                            onClick={() => toggleDetailService(service)}
                            aria-label={
                              isDetailExpanded
                                ? t('management.corruption.collapseDetails', {
                                    service: formatServiceLabel(service)
                                  })
                                : t('management.corruption.expandDetails', {
                                    service: formatServiceLabel(service)
                                  })
                            }
                            aria-expanded={isDetailExpanded}
                          >
                            <ChevronDown
                              className={`w-4 h-4 transition duration-200 ease-out${
                                isDetailExpanded
                                  ? ' rotate-180 text-themed-accent'
                                  : ' rotate-0 text-themed-muted'
                              }`}
                            />
                          </Button>
                        </div>
                      </div>
                      <CollapsibleRegion open={isDetailExpanded} contentClassName="mgmt-row-detail">
                        {detailErrorServices[service] !== undefined ? (
                          <ErrorBlock
                            title={t('management.corruption.errors.loadDetails', {
                              service: formatServiceLabel(service)
                            })}
                            message={detailErrorServices[service]}
                            retryLabel={t('common.retry')}
                            onRetry={() => loadHistoryDetails(viewEntry, service)}
                            retrying={detailLoadingService === service}
                          />
                        ) : detailLoadingService === service ? (
                          <LoadingState message={t('management.corruption.loadingDetails')} />
                        ) : detailChunks[service]?.length > 0 ? (
                          <CorruptionChunkList chunks={detailChunks[service]} />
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
            )}
          </div>
        )}
      </Modal>

      <ConfirmationModal
        opened={pendingDelete !== null}
        onClose={() => setPendingDelete(null)}
        onConfirm={() => void confirmDelete()}
        title={t('management.corruption.history.deleteTitle')}
        confirmLabel={t('management.corruption.history.deleteSavedScan')}
        confirmColor="red"
        loading={deletingScanId !== null}
        confirmDisabled={deleteBlocked}
      >
        {shownDelete && (
          <div className="space-y-3 text-themed-secondary">
            <p>
              {t('management.corruption.history.deleteConfirmBody', {
                method: t(methodLabelKey(shownDelete.detectionMethod))
              })}
            </p>
            <HistoryEntrySummary entry={shownDelete} />
            <p>{t('management.corruption.history.deleteScope')}</p>
            {shownDelete.isCurrent && <p>{t('management.corruption.history.deleteCurrentNote')}</p>}
          </div>
        )}
        {deleteError !== null && (
          <Alert key={deleteError.attempt} color="error" icon={null} title={deleteError.title}>
            {deleteError.text}
          </Alert>
        )}
      </ConfirmationModal>
    </>
  );
};

export default CorruptionScanHistory;
