// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { AccordionSection } from '@components/ui/AccordionSection';
import Badge from '@components/ui/Badge';
import { CollapsibleRegion } from '@components/ui/CollapsibleRegion';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { HeldHeight } from '@components/ui/HeldHeight';
import { EmptyState, LoadingState } from '@components/ui/ManagerCard';
import { Pagination } from '@components/ui/Pagination';
import { SearchInput } from '@components/ui/SearchInput';
import { FormattedTimestamp } from '@components/common/FormattedDateTime';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId
} from '@contexts/SignalRContext/types';
import { useMockMode } from '@contexts/useMockMode';
import { SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY } from '@contexts/notifications/constants';
import { scheduleTitleKey } from '@contexts/notifications/notificationTitleKeys';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import ApiService from '@services/api.service';
import { getErrorMessage, isAbortError } from '@utils/error';
import { formatCount, formatWarningCounts } from '@utils/formatters';
import { rowToggleHandlers } from '@utils/rowToggle';
import { formatServiceLabel } from '@utils/serviceDisplayName';
import { translateRecoveryStage, translateStageKeyMessage } from '@utils/stageKeyMessage';
import { VARIANT_BY_STATUS } from '@utils/statusVariant';
import { SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY } from './scheduled-prefill/constants';
import {
  SCHEDULE_HISTORY_PAGE_SIZE,
  type ScheduleExecutionResponse,
  type ScheduleHistoryQuery,
  type ServiceScheduleInfo
} from './types';
import '../managementSectionContent.css';

/** The reset table whose rows this list shows; a failed reset of it reads again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['ScheduleExecutions'];

export function ScheduleHistory() {
  const { t, i18n } = useTranslation();
  const { on, off, isConnected } = useSignalR();
  const { mockMode } = useMockMode();
  const initialQuery: ScheduleHistoryQuery = {
    page: 1,
    pageSize: SCHEDULE_HISTORY_PAGE_SIZE,
    search: '',
    serviceKey: '',
    status: ''
  };
  const [sectionOpen, setSectionOpen] = useState(false);
  const [confirmed, setConfirmed] = useState<ScheduleExecutionResponse | null>(null);
  const [confirmedQuery, setConfirmedQuery] = useState<ScheduleHistoryQuery | null>(null);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [expandedIds, setExpandedIds] = useState<Set<number>>(() => new Set());
  const [query, setQuery] = useState<ScheduleHistoryQuery>(initialQuery);
  const mountedRef = useRef(false);
  const pageRef = useRef<ScheduleHistoryQuery>(initialQuery);
  const requestRef = useRef({
    loop: null as Promise<void> | null,
    pending: false,
    owner: 0,
    controller: null as AbortController | null
  });

  // A call while the loop runs restarts its read and gets the loop's promise, so a Retry clicked
  // during an event or reconnect read stays busy until the read that replaces the box settles.
  const fetchHistory = useCallback((): Promise<void> => {
    // Mock mode has no scheduler behind it, so the list is empty rather than a real machine's runs.
    if (mockMode) {
      setConfirmed({
        items: [],
        page: 1,
        pageSize: SCHEDULE_HISTORY_PAGE_SIZE,
        totalCount: 0,
        totalPages: 0
      });
      // No read stands behind this list, so leaving mock mode waits for one.
      setConfirmedQuery(null);
      setError(null);
      setLoaded(true);
      return Promise.resolve();
    }
    const request = requestRef.current;
    if (request.loop) {
      request.pending = true;
      request.owner++;
      request.controller?.abort();
      return request.loop;
    }

    request.loop = (async () => {
      try {
        do {
          request.pending = false;
          const owner = ++request.owner;
          const requestedPage = pageRef.current;
          const controller = new AbortController();
          request.controller = controller;

          try {
            const next = await ApiService.getScheduleHistory(requestedPage, controller.signal);
            if (mountedRef.current && owner === request.owner) {
              const acceptedQuery =
                next.page === requestedPage.page
                  ? requestedPage
                  : { ...requestedPage, page: next.page };
              const itemIds = new Set(next.items.map((item) => item.id));
              pageRef.current = acceptedQuery;
              setQuery(acceptedQuery);
              setConfirmed(next);
              setConfirmedQuery(acceptedQuery);
              setExpandedIds((current) => {
                const kept = new Set([...current].filter((id) => itemIds.has(id)));
                return kept.size === current.size ? current : kept;
              });
              setError(null);
              setLoaded(true);
            }
          } catch (requestError: unknown) {
            if (mountedRef.current && owner === request.owner && !isAbortError(requestError)) {
              setError(getErrorMessage(requestError));
              setLoaded(true);
            }
          } finally {
            if (owner === request.owner) {
              request.controller = null;
            }
          }
        } while (request.pending && mountedRef.current);
      } finally {
        request.loop = null;
      }
    })();
    return request.loop;
  }, [mockMode]);

  useEffect(() => {
    const request = requestRef.current;
    mountedRef.current = true;
    void fetchHistory();
    return () => {
      mountedRef.current = false;
      request.pending = false;
      request.controller?.abort();
    };
  }, [fetchHistory]);

  useEffect(() => {
    const handleSchedulesUpdated = (_schedules: ServiceScheduleInfo[]) => {
      void fetchHistory();
    };
    // A reset sends no event of this table's own, and a failed one can still have committed its
    // delete, so both endings read the runs again.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (event.status !== 'completed' && !failedResetIncludes(event, SHOWN_TABLES)) return;
      void fetchHistory();
    };
    on('SchedulesUpdated', handleSchedulesUpdated);
    on('DatabaseResetProgress', handleDatabaseResetProgress);
    return () => {
      off('SchedulesUpdated', handleSchedulesUpdated);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
  }, [fetchHistory, off, on]);

  useReconnectRefetch(isConnected, fetchHistory);

  const toggleRow = (id: number): void => {
    setExpandedIds((current) => {
      const next = new Set(current);
      if (next.has(id)) {
        next.delete(id);
      } else {
        next.add(id);
      }
      return next;
    });
  };

  const changeQuery = useCallback(
    (nextQuery: ScheduleHistoryQuery): void => {
      const current = pageRef.current;
      if (
        nextQuery.page === current.page &&
        nextQuery.pageSize === current.pageSize &&
        nextQuery.search === current.search &&
        nextQuery.serviceKey === current.serviceKey &&
        nextQuery.status === current.status
      ) {
        return;
      }

      pageRef.current = nextQuery;
      setQuery(nextQuery);
      setExpandedIds(new Set());
      setError(null);
      requestRef.current.controller?.abort();
      void fetchHistory();
    },
    [fetchHistory]
  );

  const changePage = useCallback(
    (nextPage: number): void => {
      if (nextPage === pageRef.current.page) return;
      changeQuery({ ...pageRef.current, page: nextPage });
    },
    [changeQuery]
  );

  const getServiceLabel = (serviceKey: string): string => {
    const displayNameKey = `management.schedules.services.${serviceKey}.displayName`;
    if (i18n.exists(displayNameKey)) {
      return t(displayNameKey);
    }

    const titleKey = scheduleTitleKey(serviceKey);
    if (typeof titleKey === 'string' && i18n.exists(titleKey)) {
      return t(titleKey);
    }

    return formatServiceLabel(serviceKey);
  };

  const serviceOptions = [
    { value: '', label: t('downloads.tab.filters.allServices') },
    ...Array.from(
      new Set(
        Object.values(SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY).filter(
          (serviceKey): serviceKey is string => typeof serviceKey === 'string'
        )
      )
    ).map((serviceKey) => ({
      value: serviceKey,
      label: getServiceLabel(serviceKey)
    }))
  ];
  const statusOptions = [
    { value: '', label: t('management.prefillSessions.statusFilters.all') },
    { value: 'completed', label: t('status.words.completed') },
    { value: 'failed', label: t('status.words.failed') },
    { value: 'canceled', label: t('status.words.canceled') },
    { value: 'skipped', label: t('management.schedules.history.status.skipped') }
  ];
  const pageSizeOptions = ([20, 50, 100] as const).map((pageSize) => ({
    value: pageSize.toString(),
    label: pageSize.toString()
  }));
  const confirmedFiltered =
    confirmedQuery !== null &&
    (confirmedQuery.search.trim().length > 0 ||
      confirmedQuery.serviceKey.length > 0 ||
      confirmedQuery.status.length > 0);
  const hasRows = confirmed !== null && confirmed.items.length > 0;
  // The list on hand answers the search and filters on screen. A page or page size does not count:
  // neither turns an empty list into a filled one.
  const answersFilters =
    confirmedQuery !== null &&
    confirmedQuery.search === query.search &&
    confirmedQuery.serviceKey === query.serviceKey &&
    confirmedQuery.status === query.status;
  const awaitingAnswer = error === null && (!loaded || (!mockMode && !answersFilters));
  const loadingRows = <LoadingState shape="rows" rows={5} />;
  const errorBox = error !== null && (
    <ErrorBlock
      title={t('management.schedules.history.fetchError')}
      message={error}
      retryLabel={t('common.retry')}
      onRetry={() => fetchHistory()}
    />
  );

  return (
    <AccordionSection
      title={t('management.schedules.history.title')}
      isExpanded={sectionOpen}
      onToggle={() => setSectionOpen((open) => !open)}
    >
      <div className="schedule-history-content">
        <p className="schedule-history-note">{t('management.schedules.history.waitingNote')}</p>

        <div className="schedule-history-controls">
          <div className="schedule-history-search-row">
            <SearchInput
              size="md"
              value={query.search}
              placeholder={t('management.schedules.history.searchPlaceholder')}
              aria-label={t('common.search')}
              onChange={(event) =>
                changeQuery({ ...pageRef.current, page: 1, search: event.target.value })
              }
              onClear={() => changeQuery({ ...pageRef.current, page: 1, search: '' })}
            />
          </div>
          <div className="schedule-history-filter-row">
            <EnhancedDropdown
              options={serviceOptions}
              value={query.serviceKey}
              onChange={(serviceKey) => changeQuery({ ...pageRef.current, page: 1, serviceKey })}
              className="schedule-history-filter schedule-history-filter--service"
              prefix={t('downloads.tab.filters.showPrefix')}
              variant="button"
              size="md"
            />
            <EnhancedDropdown
              options={statusOptions}
              value={query.status}
              onChange={(status) => {
                if (
                  status === '' ||
                  status === 'completed' ||
                  status === 'failed' ||
                  status === 'canceled' ||
                  status === 'skipped'
                ) {
                  changeQuery({ ...pageRef.current, page: 1, status });
                }
              }}
              className="schedule-history-filter schedule-history-filter--status"
              prefix={t('downloads.tab.filters.showPrefix')}
              variant="button"
              size="md"
            />
            <EnhancedDropdown
              options={pageSizeOptions}
              value={query.pageSize.toString()}
              onChange={(value) => {
                const pageSize = Number(value);
                if (pageSize === 20 || pageSize === 50 || pageSize === 100) {
                  changeQuery({ ...pageRef.current, page: 1, pageSize });
                }
              }}
              className="schedule-history-filter schedule-history-filter--size"
              prefix={t('management.schedules.history.pageSize')}
              variant="button"
              size="md"
            />
          </div>
        </div>

        {hasRows && errorBox}

        {!hasRows &&
          (awaitingAnswer ? (
            loadingRows
          ) : (
            <HeldHeight loading={loadingRows}>
              {errorBox || (
                <EmptyState
                  variant="text"
                  title={t(
                    confirmedFiltered
                      ? 'management.schedules.history.noMatches'
                      : 'management.schedules.history.empty'
                  )}
                />
              )}
            </HeldHeight>
          ))}

        {confirmed && confirmed.items.length > 0 && (
          <div className="schedule-history-list mgmt-list">
            {confirmed.items.map((execution) => {
              const expanded = expandedIds.has(execution.id);
              const elapsedSeconds = Math.max(
                0,
                Math.round(
                  (new Date(execution.completedAt).getTime() -
                    new Date(execution.startedAt).getTime()) /
                    1000
                )
              );
              const capturedName =
                typeof execution.scheduleName === 'string' ? execution.scheduleName.trim() : '';
              const serviceName =
                capturedName.length > 0 ? capturedName : getServiceLabel(execution.serviceKey);
              const triggerKey =
                typeof execution.trigger === 'string' && execution.trigger.trim().length > 0
                  ? `management.schedules.history.triggers.${execution.trigger}`
                  : null;
              const trigger =
                triggerKey !== null && i18n.exists(triggerKey)
                  ? t(triggerKey)
                  : t('management.schedules.history.unknown');
              const platformServiceKey = Object.entries(
                SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY
              ).find(([platform]) => platform === execution.platform)?.[1];
              const platformKey =
                platformServiceKey === undefined
                  ? null
                  : `management.schedules.services.scheduledPrefill.config.services.${platformServiceKey}`;
              const platform =
                platformKey !== null && i18n.exists(platformKey) ? t(platformKey) : null;
              const detail = execution.warning
                ? t(execution.warning.stageKey, formatWarningCounts(execution.warning.context))
                : execution.status === 'failed' && execution.failureReason
                  ? t(
                      execution.failureReason.stageKey,
                      formatWarningCounts(execution.failureReason.context)
                    )
                  : typeof execution.detail === 'string' && execution.detail.trim().length > 0
                    ? execution.status === 'failed'
                      ? translateRecoveryStage(
                          execution.detail,
                          undefined,
                          'signalr.generic.detailsInLog'
                        )
                      : translateStageKeyMessage(execution.detail)
                    : null;

              const statusLabel =
                execution.status === 'skipped'
                  ? t('management.schedules.history.status.skipped')
                  : t(`status.words.${execution.status}`);

              return (
                <div key={execution.id} className="schedule-history-row">
                  <div
                    className="schedule-history-summary"
                    aria-expanded={expanded}
                    {...rowToggleHandlers(() => toggleRow(execution.id))}
                  >
                    <div className="schedule-history-identity">
                      <span className="schedule-history-name">{serviceName}</span>
                      <span className="schedule-history-actor">
                        {execution.actorKind === 'account'
                          ? execution.username
                          : execution.actorKind === 'server'
                            ? t('management.schedules.history.actors.server')
                            : t('management.schedules.history.unknown')}
                      </span>
                    </div>
                    <Badge
                      variant={
                        execution.status === 'completed' && execution.warning
                          ? VARIANT_BY_STATUS.warning
                          : VARIANT_BY_STATUS[execution.status]
                      }
                      ariaLabel={statusLabel}
                    >
                      {statusLabel}
                    </Badge>
                    <span className="schedule-history-time">
                      <FormattedTimestamp timestamp={execution.startedAt} />
                    </span>
                    <span className="schedule-history-duration tabular-nums">
                      {t('management.schedules.history.durationSeconds', {
                        value: formatCount(elapsedSeconds)
                      })}
                    </span>
                  </div>

                  <CollapsibleRegion
                    open={expanded}
                    contentClassName="schedule-history-detail mgmt-row-detail"
                  >
                    <dl className="schedule-history-fields">
                      <div>
                        <dt>{t('management.schedules.history.trigger')}</dt>
                        <dd>{trigger}</dd>
                      </div>
                      {platform !== null && (
                        <div>
                          <dt>{t('management.schedules.history.platform')}</dt>
                          <dd>{platform}</dd>
                        </div>
                      )}
                      <div>
                        <dt>{t('management.schedules.history.completed')}</dt>
                        <dd>
                          <FormattedTimestamp timestamp={execution.completedAt} />
                        </dd>
                      </div>
                    </dl>
                    {detail !== null && (
                      <p className="schedule-history-terminal-detail">{detail}</p>
                    )}
                  </CollapsibleRegion>
                </div>
              );
            })}
          </div>
        )}

        {confirmed && confirmed.totalPages > 1 && (
          <Pagination
            currentPage={confirmed.page}
            totalPages={confirmed.totalPages}
            totalItems={confirmed.totalCount}
            itemsPerPage={confirmed.pageSize}
            itemLabel={t('management.schedules.history.items')}
            onPageChange={changePage}
            showCard={false}
            parentPadding="none"
            className="schedule-history-pagination"
          />
        )}
      </div>
    </AccordionSection>
  );
}
