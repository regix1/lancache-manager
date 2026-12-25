import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import './StatusCheckSection.css';
import { useTranslation } from 'react-i18next';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { TogglePill } from '@components/ui/TogglePill';
import { SegmentedControl } from '@components/ui/SegmentedControl';
import { LoadingState } from '@components/ui/ManagerCard';
import { AccordionGroupToggle } from '@components/ui/AccordionGroupToggle';
import { GroupHeading } from '@components/ui/GroupHeading';
import { TabPanel } from '@components/features/management/TabPanel';
import ApiService, {
  type StatusCheckDomainGroup,
  type StatusCheckResolverMode,
  type StatusCheckServiceResult,
  type StatusCheckStatusResponse
} from '@services/api.service';
import { ApiError } from '@services/apiError';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useMockMode } from '@contexts/useMockMode';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useSelectionSet } from '@hooks/useSelectionSet';
import { getChangeErrorMessage, getErrorMessage, isAbortError, isTimeoutError } from '@utils/error';
import VerdictCard from './VerdictCard';
import ServiceResultsList from './ServiceResultsList';
import ClientProbeCard from './ClientProbeCard';
import TestDomainCard from './TestDomainCard';
import DomainSourceFooter from './DomainSourceFooter';
import { useClientProbe } from './useClientProbe';
import { isProbeHostHeartbeatVerified, prefersReducedMotion } from './helpers';
import { isVisibleWithProblemsOnly } from './contentPathHelpers';
import { CLIENT_PROBE_HOST, RESOLVER_MODE_OPTIONS } from './constants';
import {
  getCachedDomainGroups,
  getCachedStatus,
  setCachedDomainGroups,
  setCachedStatus
} from './statusCheckCache';
import type {
  CacheDomainsRefreshedEvent,
  RibbonSegment,
  RibbonSegmentStatus,
  StatusCheckCompleteEvent,
  StatusCheckProgressEvent,
  StatusCheckResolverModeChangedEvent,
  StatusCheckRunError
} from './types';

// Problems first; unverified (can't compare - hero already warns) before healthy;
// disabled services (intentionally not cached) sort last.
const SERVICE_STATUS_WEIGHT: Record<StatusCheckServiceResult['status'], number> = {
  unresolved: 0,
  partial: 1,
  unverified: 2,
  resolved: 3,
  disabled: 4
};

// A failed list refresh. After no answer it also holds the download time the page showed when the
// refresh was sent, because that refresh can still land.
interface RefreshFailure {
  text: string;
  unanswered: { fetchedAtUtc: string | null | undefined } | null;
}

const StatusCheckSection: React.FC = () => {
  const { t } = useTranslation();
  const keys = 'management.sections.statusCheck';
  const { on, off, isConnected } = useSignalR();
  const { mockMode } = useMockMode();

  // Seed from the module-level cache so a reopen paints the last result instantly
  // (stale-while-revalidate): no full-page spinner when we already have a cached snapshot.
  const [status, setStatus] = useState<StatusCheckStatusResponse | null>(() => getCachedStatus());
  const [statusError, setStatusError] = useState<string | null>(null);
  const [isLoading, setIsLoading] = useState(() => getCachedStatus() === null);
  const [domainGroups, setDomainGroups] = useState<StatusCheckDomainGroup[] | null>(() =>
    getCachedDomainGroups()
  );
  // Seed isRunning FALSE, never from the cached snapshot: a settled first paint is the whole
  // point (crit 10). The authoritative GET + SignalR progress establish "running" within a
  // round-trip if a sweep really is in flight, so seeding from a possibly-stale cache would
  // only risk a phantom scan-replay on reopen (and a stuck one if that GET fails).
  const [isRunning, setIsRunning] = useState(false);
  const [canceling, setCanceling] = useState(false);
  const [progress, setProgress] = useState<StatusCheckProgressEvent | null>(null);
  const [runError, setRunError] = useState<StatusCheckRunError | null>(null);
  const [problemsOnly, setProblemsOnly] = useState(false);
  const { selected: expandedServices, toggle: toggleService, setMany } = useSelectionSet<string>();
  const [refreshingDomains, setRefreshingDomains] = useState(false);
  const [refreshError, setRefreshError] = useState<RefreshFailure | null>(null);
  const [reloadError, setReloadError] = useState<string | null>(null);

  const serviceRowRefs = useRef<Map<string, HTMLDivElement>>(new Map());
  // Guards against out-of-order SignalR events: a delayed progress event arriving after its
  // sweep completed, or a stale complete event from a previous sweep, must not flip run state.
  // Every finished id is kept, because one slow status read can outlive several sweeps.
  // Starts empty rather than from the cached status: that sweep may have ended while the page was
  // closed, and its id would then hide the ending of the next sweep. The mount read sets it.
  const currentOperationRef = useRef<string | null>(null);
  // The run a cancel was sent for; a second click on that run sends nothing.
  const canceledOperationRef = useRef<string | null>(null);
  const lastFinishedOperationRef = useRef<string | null>(null);
  const finishedOperationIdsRef = useRef<Set<string>>(new Set());
  // Counts the newer states the page applied (a run, a completion, a domain reload, a mode change).
  // A status read sent before one of them is older than the page, so it is read again rather than
  // applied.
  const statusVersionRef = useRef(0);
  // True while a resolver save is out: the page then shows the picked mode before the server holds it.
  const savingModeRef = useRef(false);
  // Last domain-list read started, and newest domain-list read whose list or error is shown.
  const domainsRequestRef = useRef(0);
  const domainsShownRef = useRef(0);
  const { state: probeState, retry: retryProbe, retrying: retryingProbe } = useClientProbe();

  const reloadDomains = useCallback(async () => {
    const request = ++domainsRequestRef.current;
    try {
      const domains = await ApiService.getCacheDomains();
      if (request < domainsShownRef.current) return;
      domainsShownRef.current = request;
      statusVersionRef.current += 1;
      setDomainGroups(domains.services);
      setStatus((previous) =>
        previous ? { ...previous, domainsSource: domains.domainsSource } : previous
      );
      setReloadError(null);
    } catch (error) {
      if (request < domainsShownRef.current) return;
      domainsShownRef.current = request;
      setReloadError(getErrorMessage(error));
    }
  }, []);

  // The canceled run itself keeps Cancel busy until its result arrives; any other run, or no
  // argument (the shown run ended), ends the cancel.
  const clearCancel = useCallback((operationId?: string | null) => {
    if (operationId === canceledOperationRef.current) return;
    canceledOperationRef.current = null;
    setCanceling(false);
  }, []);

  const loadAll = useCallback(
    async (signal?: AbortSignal) => {
      // Mock mode has no resolver or cache host behind it, so the section shows its empty state
      // rather than a real machine's DNS and reachability answers.
      if (mockMode) {
        setStatus(null);
        setDomainGroups([]);
        setIsRunning(false);
        setStatusError(null);
        setIsLoading(false);
        return;
      }
      const version = statusVersionRef.current;
      const domainsRequest = ++domainsRequestRef.current;
      const [statusResult, domainsResult] = await Promise.allSettled([
        ApiService.getStatusCheck(signal),
        ApiService.getCacheDomains(signal)
      ]);
      if (signal?.aborted) return;
      if (statusVersionRef.current !== version) return loadAll(signal);
      const domainsCurrent =
        domainsResult.status === 'fulfilled' && domainsRequest >= domainsShownRef.current;
      const domainsSourceFromList =
        domainsCurrent && domainsResult.value.domainsSource
          ? domainsResult.value.domainsSource
          : null;
      let statusApplied = false;
      if (statusResult.status === 'fulfilled') {
        // Read before that sweep's completion arrived and answered after it: the completion is newer.
        if (
          !(
            statusResult.value.isRunning &&
            statusResult.value.operationId !== null &&
            finishedOperationIdsRef.current.has(statusResult.value.operationId)
          )
        ) {
          setStatus(
            domainsSourceFromList
              ? { ...statusResult.value, domainsSource: domainsSourceFromList }
              : statusResult.value
          );
          statusApplied = true;
          // The shown run ended or another run took over without its completion event, so its error goes with it.
          // With no run held, a failure told by its own event stays until a new run is going.
          if (
            currentOperationRef.current === null
              ? statusResult.value.isRunning
              : !statusResult.value.isRunning ||
                statusResult.value.operationId !== currentOperationRef.current
          ) {
            setRunError(null);
          }
          setIsRunning(statusResult.value.isRunning);
          currentOperationRef.current = statusResult.value.operationId;
          clearCancel(statusResult.value.operationId);
        }
        setStatusError(null);
      } else if (!isAbortError(statusResult.reason)) {
        setStatusError(getErrorMessage(statusResult.reason));
      }
      // A failed domain list is non-fatal: the test dropdown renders its unavailable state.
      if (domainsCurrent) {
        domainsShownRef.current = domainsRequest;
        setDomainGroups(domainsResult.value.services);
        if (domainsSourceFromList && !statusApplied) {
          setStatus((previous) =>
            previous ? { ...previous, domainsSource: domainsSourceFromList } : previous
          );
        }
        setReloadError(null);
      }
      setIsLoading(false);
    },
    [mockMode, clearCancel]
  );

  useEffect(() => {
    const controller = new AbortController();
    void loadAll(controller.signal);
    return () => controller.abort();
  }, [loadAll]);

  // Keep the seed cache fresh on EVERY status change - GET refresh, SignalR completion, and
  // resolver-mode change all flow through setStatus - so the next reopen paints the newest data.
  useEffect(() => {
    if (status) setCachedStatus(status);
  }, [status]);

  useEffect(() => {
    if (domainGroups) setCachedDomainGroups(domainGroups);
  }, [domainGroups]);

  useEffect(() => {
    const handleProgress = (event: StatusCheckProgressEvent): void => {
      if (finishedOperationIdsRef.current.has(event.operationId)) return;
      if (currentOperationRef.current !== event.operationId) setRunError(null);
      currentOperationRef.current = event.operationId;
      clearCancel(event.operationId);
      setIsRunning(true);
      setProgress(event);
    };
    const handleComplete = (event: StatusCheckCompleteEvent): void => {
      lastFinishedOperationRef.current = event.operationId;
      finishedOperationIdsRef.current.add(event.operationId);
      if (currentOperationRef.current && currentOperationRef.current !== event.operationId) {
        return; // a previous sweep's completion arriving late - not the run we're showing
      }
      statusVersionRef.current += 1;
      currentOperationRef.current = null;
      setIsRunning(false);
      setProgress(null);
      if (event.success) {
        setRunError(null);
        setStatus((previous) => ({
          lastResult: event.result,
          domainsSource: previous?.domainsSource ?? null,
          isRunning: false,
          operationId: null,
          resolverMode: previous?.resolverMode ?? 'auto'
        }));
      } else {
        setRunError(
          event.canceled
            ? { stageKey: event.stageKey, canceled: true }
            : { stageKey: event.stageKey, context: event.context ?? {} }
        );
      }
    };
    const handleDomainsRefreshed: (event: CacheDomainsRefreshedEvent) => void = () => {
      void reloadDomains();
    };
    // The count makes a status read sent before this change ask again instead of putting the old mode back.
    const handleResolverModeChanged = (event: StatusCheckResolverModeChangedEvent): void => {
      statusVersionRef.current += 1;
      setStatus((previous) =>
        previous ? { ...previous, resolverMode: event.resolverMode } : previous
      );
    };
    on('StatusCheckProgress', handleProgress);
    on('StatusCheckComplete', handleComplete);
    on('CacheDomainsRefreshed', handleDomainsRefreshed);
    on('StatusCheckResolverModeChanged', handleResolverModeChanged);
    return () => {
      off('StatusCheckProgress', handleProgress);
      off('StatusCheckComplete', handleComplete);
      off('CacheDomainsRefreshed', handleDomainsRefreshed);
      off('StatusCheckResolverModeChanged', handleResolverModeChanged);
    };
  }, [on, off, reloadDomains, clearCancel]);

  // A reconnect can swallow the completion event of a sweep that finished while
  // the socket was down - resync from the server whenever the connection returns.
  useReconnectRefetch(isConnected, loadAll);
  useReconnectRefetch(!isRunning, clearCancel);

  const handleRun = useCallback(async () => {
    const finishedAtClick = lastFinishedOperationRef.current;
    try {
      const run = await ApiService.runStatusCheck();
      statusVersionRef.current += 1;
      // The sweep starts before the reply is written, so its completion can arrive first.
      if (finishedOperationIdsRef.current.has(run.operationId)) return;
      setRunError(null);
      currentOperationRef.current = run.operationId;
      clearCancel(run.operationId);
      setIsRunning(true);
      setProgress(null);
    } catch (error) {
      // A 409 means a sweep is already running elsewhere: show it, or its result if it has finished.
      const conflict = error instanceof ApiError && error.kind === 'conflict';
      const stageKey = isTimeoutError(error)
        ? 'common.errors.changeNoAnswer'
        : `${keys}.sweepFailed`;
      try {
        const current = await ApiService.getStatusCheck();
        statusVersionRef.current += 1;
        // Read before that sweep's completion arrived and answered after it: the completion is newer.
        if (
          current.isRunning &&
          current.operationId !== null &&
          finishedOperationIdsRef.current.has(current.operationId)
        )
          return;
        setStatus(current);
        setIsRunning(current.isRunning);
        currentOperationRef.current = current.operationId;
        clearCancel(current.operationId);
        // The other sweep ended while this request was out, and its completion drew its own ending.
        if (conflict && !current.isRunning && lastFinishedOperationRef.current !== finishedAtClick)
          return;
        setRunError(!current.isRunning && !conflict ? { stageKey, error } : null);
      } catch {
        setRunError({ stageKey, error });
      }
    }
  }, [clearCancel]);

  const handleCancel = useCallback(async () => {
    const operationId = currentOperationRef.current;
    if (!operationId || canceledOperationRef.current === operationId) return;
    canceledOperationRef.current = operationId;
    setCanceling(true);
    // The answer ends only this run's cancel: a newer run canceled meanwhile keeps its own.
    const endCancel = (): void => {
      if (canceledOperationRef.current === operationId) clearCancel();
    };
    try {
      const result = await ApiService.cancelOperation(operationId);
      // The run had already ended, so no canceled result follows: read its outcome instead.
      if (result.alreadyFinished === true) {
        endCancel();
        void loadAll();
      } else if (currentOperationRef.current === operationId) {
        setRunError(null);
      }
    } catch (error) {
      // With no answer the stop may never have arrived, so Cancel goes idle and can be sent again.
      const unanswered = isTimeoutError(error);
      endCancel();
      // The tracker no longer holds the run, so it has ended: read its outcome, as above.
      if (error instanceof ApiError && error.status === 404) {
        void loadAll();
        return;
      }
      // A canceled result that already arrived stays on screen.
      if (
        !finishedOperationIdsRef.current.has(operationId) &&
        currentOperationRef.current === operationId
      ) {
        setRunError({
          stageKey: unanswered
            ? 'common.errors.changeNoAnswer'
            : 'common.notifications.cancelOperationFailed',
          error
        });
      }
    }
  }, [clearCancel, loadAll]);

  const resolverMode: StatusCheckResolverMode = status?.resolverMode ?? 'auto';

  // A change without an answer landed once the page shows it as stored, so its failure goes.
  if (
    !savingModeRef.current &&
    runError &&
    'unansweredMode' in runError &&
    runError.unansweredMode === status?.resolverMode
  ) {
    setRunError(null);
  }
  if (
    refreshError?.unanswered &&
    refreshError.unanswered.fetchedAtUtc !== status?.domainsSource?.fetchedAtUtc
  ) {
    setRefreshError(null);
  }

  const resolverModeOptions = useMemo(
    () =>
      RESOLVER_MODE_OPTIONS.map((option) => ({
        value: option.value,
        label: t(`${keys}.resolverMode.${option.labelKey}`),
        tooltip: t(`${keys}.resolverMode.${option.tooltipKey}`),
        disabled: isRunning
      })),
    [t, isRunning]
  );

  // The mode only steers the NEXT sweep, so persist it and immediately kick off a
  // fresh check (unless one is already running) so the user sees the effect.
  const handleResolverModeChange = useCallback(
    async (mode: StatusCheckResolverMode) => {
      if (mode === resolverMode) return;
      statusVersionRef.current += 1;
      const version = statusVersionRef.current;
      savingModeRef.current = true;
      setStatus((previous) => (previous ? { ...previous, resolverMode: mode } : previous));
      try {
        const result = await ApiService.setStatusCheckResolverMode(mode);
        savingModeRef.current = false;
        setRunError(null);
        // A mode announced while this save was out is as new as this answer or newer, so it stays.
        if (statusVersionRef.current === version) {
          setStatus((previous) =>
            previous ? { ...previous, resolverMode: result.resolverMode } : previous
          );
        }
        statusVersionRef.current += 1;
      } catch (error) {
        const unanswered = isTimeoutError(error);
        if (!unanswered) {
          setRunError({ stageKey: `${keys}.resolverMode.saveFailed`, error });
        }
        // Persist failed - resync the authoritative mode instead of leaving the optimistic one.
        try {
          let asked: number;
          let current: StatusCheckStatusResponse;
          do {
            asked = statusVersionRef.current;
            current = await ApiService.getStatusCheck();
            // A change announced meanwhile is newer than this answer, so the status is asked again.
          } while (statusVersionRef.current !== asked);
          statusVersionRef.current += 1;
          setStatus(current);
        } catch {
          setStatus((previous) => (previous ? { ...previous, resolverMode } : previous));
        }
        savingModeRef.current = false;
        // Told only after the read, which shows whether the save landed anyway.
        if (unanswered) {
          setRunError({
            stageKey: 'common.errors.changeNoAnswer',
            error,
            unansweredMode: mode
          });
        }
        return;
      }
      if (!isRunning) await handleRun();
    },
    [resolverMode, isRunning, handleRun]
  );

  const sortedServices = useMemo(() => {
    const services = status?.lastResult?.services ?? [];
    return [...services].sort(
      (a, b) =>
        SERVICE_STATUS_WEIGHT[a.status] - SERVICE_STATUS_WEIGHT[b.status] ||
        a.service.localeCompare(b.service)
    );
  }, [status?.lastResult]);

  const ribbonSegments = useMemo<RibbonSegment[]>(() => {
    if (isRunning) {
      // Live sweep: the backend walks services in list order and names the one it is on in
      // every progress event - fill segments by position relative to it. (completedDomains
      // cannot drive the fill: its denominator excludes DISABLE_*-skipped services, which the
      // list rendered here still contains.)
      const serviceNames =
        domainGroups?.map((group) => group.name) ??
        status?.lastResult?.services.map((service) => service.service) ??
        [];
      const currentIndex = progress?.currentService
        ? serviceNames.indexOf(progress.currentService)
        : -1;
      return serviceNames.map((service, index) => {
        let segmentStatus: RibbonSegmentStatus;
        if (currentIndex < 0) {
          segmentStatus = 'pending';
        } else if (index < currentIndex) {
          segmentStatus = 'scanned';
        } else if (index === currentIndex) {
          segmentStatus = 'scanning';
        } else {
          segmentStatus = 'pending';
        }
        return { service, status: segmentStatus };
      });
    }
    return sortedServices.map((service) => ({ service: service.service, status: service.status }));
  }, [isRunning, progress, domainGroups, sortedServices, status?.lastResult]);

  const registerServiceRef = useCallback((service: string, element: HTMLDivElement | null) => {
    if (element) {
      serviceRowRefs.current.set(service, element);
    } else {
      serviceRowRefs.current.delete(service);
    }
  }, []);

  const handleRibbonSegmentClick = useCallback(
    (service: string) => {
      const target = sortedServices.find((entry) => entry.service === service);
      if (!target) return;
      if (problemsOnly && !isVisibleWithProblemsOnly(target, status?.lastResult?.contentReport)) {
        setProblemsOnly(false);
      }
      setMany([service], true);
      // Let the filter change / accordion expansion mount before scrolling.
      setTimeout(() => {
        serviceRowRefs.current.get(service)?.scrollIntoView({
          behavior: prefersReducedMotion() ? 'auto' : 'smooth',
          block: 'start'
        });
      }, 60);
    },
    [sortedServices, problemsOnly, status?.lastResult?.contentReport, setMany]
  );

  const fetchedAtUtc = status?.domainsSource?.fetchedAtUtc;
  const handleRefreshDomains = useCallback(async () => {
    setRefreshingDomains(true);
    try {
      await ApiService.refreshCacheDomains();
      setRefreshError(null);
      await reloadDomains();
    } catch (error) {
      setRefreshError({
        text: getChangeErrorMessage(error),
        unanswered: isTimeoutError(error) ? { fetchedAtUtc } : null
      });
    } finally {
      setRefreshingDomains(false);
    }
  }, [reloadDomains, fetchedAtUtc]);

  const sectionShell = (children: React.ReactNode): React.ReactElement => (
    <TabPanel tabId="status-check">{children}</TabPanel>
  );

  if (isLoading) {
    return sectionShell(<LoadingState shape="status" rows={4} />);
  }

  if (statusError && !status) {
    return sectionShell(
      <ErrorBlock
        title={t(`${keys}.loadFailed`)}
        message={statusError}
        retryLabel={t('common.retry')}
        onRetry={() => loadAll()}
      />
    );
  }

  const lastResult = status?.lastResult ?? null;
  const hostHeartbeatVerified = isProbeHostHeartbeatVerified(lastResult, CLIENT_PROBE_HOST);

  // Drawn beside Run Check at the same height; each option's tooltip explains its strategy, so
  // no hint paragraph floats in the layout.
  const resolverControl = status ? (
    <SegmentedControl
      size="md"
      showLabels
      options={resolverModeOptions}
      value={resolverMode}
      onChange={(value) => void handleResolverModeChange(value as StatusCheckResolverMode)}
    />
  ) : null;

  return sectionShell(
    <>
      {statusError && status && (
        <ErrorBlock
          title={t(`${keys}.loadFailed`)}
          message={statusError}
          retryLabel={t('common.retry')}
          onRetry={() => loadAll()}
          className="mb-4"
        />
      )}
      <div className="space-y-8">
        <section>
          <VerdictCard
            lastResult={lastResult}
            isRunning={isRunning}
            progress={progress}
            runError={runError}
            ribbonSegments={ribbonSegments}
            ribbonInteractive={!isRunning && sortedServices.length > 0}
            onRibbonSegmentClick={handleRibbonSegmentClick}
            onRun={() => void handleRun()}
            canceling={canceling}
            onCancel={() => void handleCancel()}
            resolverControl={resolverControl}
          />
        </section>

        {(lastResult || isRunning) && (
          <section>
            <GroupHeading
              label={t(`${keys}.serverLane`)}
              actions={
                // Takes the rest of the heading's line and wraps its own buttons there, so the
                // first one stays beside the label on a phone.
                <div className="flex flex-1 flex-wrap items-center justify-end gap-2">
                  {lastResult && (
                    <TogglePill
                      size="md"
                      active={problemsOnly}
                      onClick={() => setProblemsOnly((previous) => !previous)}
                    >
                      {t(`${keys}.showOnlyProblems`)}
                    </TogglePill>
                  )}
                  <AccordionGroupToggle />
                </div>
              }
            />
            {lastResult ? (
              <ServiceResultsList
                services={sortedServices}
                expandedServices={expandedServices}
                onToggle={toggleService}
                problemsOnly={problemsOnly}
                contentReport={lastResult.contentReport}
                registerRef={registerServiceRef}
              />
            ) : (
              <p className="text-sm text-themed-muted">{t(`${keys}.serverLanePending`)}</p>
            )}
          </section>
        )}

        <section>
          <GroupHeading label={t(`${keys}.deviceLane`)} />
          <ClientProbeCard
            state={probeState}
            onRetry={retryProbe}
            retrying={retryingProbe}
            hostHeartbeatVerified={hostHeartbeatVerified}
          />
        </section>

        <section>
          <GroupHeading label={t(`${keys}.testLane`)} />
          {/* The list's source and Refresh list sit in the card that browses that list. */}
          <TestDomainCard
            groups={domainGroups}
            footer={
              <DomainSourceFooter
                source={status?.domainsSource ?? null}
                onRefresh={() => void handleRefreshDomains()}
                refreshing={refreshingDomains}
                refreshError={refreshError?.text ?? null}
                reloadError={reloadError}
              />
            }
          />
        </section>
      </div>
    </>
  );
};

export default StatusCheckSection;
