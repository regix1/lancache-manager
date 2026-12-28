// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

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
import {
  getChangeErrorMessage,
  getErrorMessage,
  isAbortError,
  isUnansweredError
} from '@utils/error';
import { saveInTurn, unfinishedSave } from '@utils/saveQueue';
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
  // The last resolver pick until its save has ended, a new object for each pick, so a save can tell
  // that a newer pick replaced it. The page then shows the picked mode before the server holds it.
  const savingModeRef = useRef<{ mode: StatusCheckResolverMode } | null>(null);
  // The mode the server last named, which a failed pick puts back. Only an announcement replaces the
  // object, so a save that finds another object knows that a mode was announced while it was out.
  const savedModeRef = useRef<{ mode: StatusCheckResolverMode }>({
    mode: status?.resolverMode ?? 'auto'
  });
  // False once the page is left: a pick that still waits is saved then, but starts no check.
  const mountedRef = useRef(true);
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

  // Asks again while a newer state was applied during the read, so an answer never replaces it.
  const readCurrentStatus = useCallback(async (): Promise<StatusCheckStatusResponse> => {
    let asked: number;
    let current: StatusCheckStatusResponse;
    do {
      asked = statusVersionRef.current;
      current = await ApiService.getStatusCheck();
    } while (statusVersionRef.current !== asked);
    statusVersionRef.current += 1;
    savedModeRef.current.mode = current.resolverMode;
    return current;
  }, []);

  // While a save is out, the picked mode stays on the page; `savedModeRef` keeps the stored one.
  const keepPickedMode = useCallback(
    (current: StatusCheckStatusResponse): StatusCheckStatusResponse => ({
      ...current,
      resolverMode: savingModeRef.current?.mode ?? current.resolverMode
    }),
    []
  );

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
            keepPickedMode(
              domainsSourceFromList
                ? { ...statusResult.value, domainsSource: domainsSourceFromList }
                : statusResult.value
            )
          );
          statusApplied = true;
          savedModeRef.current.mode = statusResult.value.resolverMode;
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
      // The announcement of another person's mode can be lost while the connection is down, and this
      // read cannot tell whether the save landed before or after it, so the server is asked again.
      const save = savingModeRef.current && unfinishedSave('statusCheckResolverMode');
      if (save) {
        await save;
        return loadAll(signal);
      }
    },
    [mockMode, clearCancel, keepPickedMode]
  );

  useEffect(() => {
    const controller = new AbortController();
    void loadAll(controller.signal);
    return () => controller.abort();
  }, [loadAll]);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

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
      // Only a new run makes the reads already out older than the page. If every event did, a read
      // would be asked again for as long as the check runs.
      if (currentOperationRef.current !== event.operationId) {
        statusVersionRef.current += 1;
        setRunError(null);
      }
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
      savedModeRef.current = { mode: event.resolverMode };
      // The change that got no answer has landed, also while the read after it is still out.
      setRunError((previous) =>
        previous && 'unansweredMode' in previous && previous.unansweredMode === event.resolverMode
          ? null
          : previous
      );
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
      const stageKey = isUnansweredError(error)
        ? 'common.errors.changeNoAnswer'
        : `${keys}.sweepFailed`;
      const finishedAtRead = lastFinishedOperationRef.current;
      try {
        const current = await readCurrentStatus();
        // Read before that sweep's completion arrived and answered after it: the completion is newer.
        if (
          current.isRunning &&
          current.operationId !== null &&
          finishedOperationIdsRef.current.has(current.operationId)
        )
          return;
        setStatus(keepPickedMode(current));
        setIsRunning(current.isRunning);
        currentOperationRef.current = current.operationId;
        clearCancel(current.operationId);
        // A sweep ended while the refused start, or the read after a failed one, was out, and its
        // completion drew its own ending.
        if (
          !current.isRunning &&
          lastFinishedOperationRef.current !== (conflict ? finishedAtClick : finishedAtRead)
        )
          return;
        setRunError(!current.isRunning && !conflict ? { stageKey, error } : null);
      } catch {
        setRunError({ stageKey, error });
      }
    }
  }, [clearCancel, keepPickedMode, readCurrentStatus]);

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
      const unanswered = isUnansweredError(error);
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
    savingModeRef.current === null &&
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
      // While a save is out, the announcement of an earlier pick can move the shown mode.
      if (mode === (savingModeRef.current?.mode ?? resolverMode)) return;
      const pick = { mode };
      savingModeRef.current = pick;
      statusVersionRef.current += 1;
      setStatus((previous) => (previous ? { ...previous, resolverMode: mode } : previous));
      let announced = savedModeRef.current;
      let sent = false;
      let failure: unknown;
      // The server keeps the mode that arrives last, so the saves go out one after another.
      const answer = await saveInTurn('statusCheckResolverMode', async () => {
        if (savingModeRef.current !== pick) return 'failed';
        sent = true;
        announced = savedModeRef.current;
        try {
          const result = await ApiService.setStatusCheckResolverMode(mode);
          // A mode announced while this save was out is as new as this answer or newer, so it stays.
          if (savedModeRef.current === announced) announced.mode = result.resolverMode;
          return 'saved';
        } catch (error) {
          failure = error;
          return isUnansweredError(error) ? 'noAnswer' : 'failed';
        }
      });
      // A newer pick owns the shown mode, the error text and the check.
      if (savingModeRef.current !== pick) return;
      const showSavedMode = (): void => {
        const { mode: savedMode } = savedModeRef.current;
        savingModeRef.current = null;
        statusVersionRef.current += 1;
        setStatus((previous) => (previous ? { ...previous, resolverMode: savedMode } : previous));
      };
      if (answer === 'saved') {
        setRunError(null);
        showSavedMode();
        if (mountedRef.current && !isRunning) await handleRun();
        return;
      }
      // The queue sends nothing for a session that has ended.
      if (!sent) {
        showSavedMode();
        return;
      }
      if (answer === 'failed') {
        setRunError({ stageKey: `${keys}.resolverMode.saveFailed`, error: failure });
      } else if (savedModeRef.current === announced || savedModeRef.current.mode !== mode) {
        setRunError({
          stageKey: 'common.errors.changeNoAnswer',
          error: failure,
          unansweredMode: mode
        });
      }
      // Persist failed - resync the authoritative mode instead of leaving the optimistic one.
      try {
        const current = await readCurrentStatus();
        if (savingModeRef.current !== pick) return;
        savingModeRef.current = null;
        setStatus(current);
      } catch {
        if (savingModeRef.current === pick) showSavedMode();
      }
    },
    [resolverMode, isRunning, handleRun, readCurrentStatus]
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
        unanswered: isUnansweredError(error) ? { fetchedAtUtc } : null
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
                refreshUnanswered={Boolean(refreshError?.unanswered)}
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
