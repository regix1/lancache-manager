// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { useAuth } from '@contexts/useAuth';
import { useSteamAuth } from '@contexts/useSteamAuth';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type { DaemonSessionTerminatedEvent } from '@contexts/SignalRContext/types';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useNewestRead } from '@hooks/useNewestRead';
import {
  getChangeErrorMessage,
  getErrorMessage,
  isAbortError,
  isUnansweredError
} from '@utils/error';
import { failedAttempt, failedWith, type FailureAttempt } from '@utils/failureAttempt';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import {
  dropUnlistedFinishedRuns,
  isPrefillRunActive,
  mergePrefillRuns
} from '@components/features/prefill/hooks/prefillTypes';
import { PERSISTENT_PREFILL_SERVICES } from '@components/features/prefill/persistentPrefillConstants';
import type {
  PersistentIntegrationLoginAvailability,
  PersistentPrefillContainerDto,
  PersistentPrefillServiceId
} from '@components/features/prefill/persistentPrefillTypes';
import {
  SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS,
  SCHEDULED_PREFILL_SERVICE_RUN_ORDER,
  SCHEDULED_PREFILL_TRANSIENT_STOP_GRACE_MS
} from './constants';
import {
  getPersistentServiceId,
  isScheduledPrefillAccountService
} from './scheduledPrefillPlatformUi';
import { usePersistentPrefillContainerSignalR } from './usePersistentPrefillContainerSignalR';
import { usePersistentLoginChallengeSignalR } from './usePersistentLoginChallengeSignalR';
import {
  endPersistentLogin,
  getPersistentLoginEpoch,
  getPersistentLoginSessionId,
  getPersistentLoginStartRequest,
  getPersistentLoginState,
  hasActivePersistentLogin,
  isPersistentLoginIntegrationReuse,
  isPersistentLoginDismissed,
  markPersistentLoginAuthenticated,
  noteSavedLogin,
  persistentLoginMessages,
  readPersistentLoginClock,
  reconcilePersistentLoginFromServer,
  requestPersistentLoginAttempt,
  resetPersistentLoginState,
  restorePersistentLoginClock,
  setPersistentLoginStartSessionId,
  updatePersistentLoginState,
  usePersistentLoginStoreVersion
} from './persistentLoginStore';
import { normalizePersistentLoginClearResults } from './persistentLoginClearResult';
import type {
  ScheduledPrefillPersistentActionFailure,
  ScheduledPrefillPersistentActionState
} from './scheduledPrefillPersistentTypes';
import type { ScheduledPrefillServiceKey } from './types';
import { getIntegrationReasonKey } from '../../../../../types';

/**
 * Ends with `load`, or after one read's time limit. A load asked for during a read waits for the
 * read after it, so a button that waited for the load itself could stay busy for two limits. The
 * read goes on and fills the list when it answers.
 */
function waitForContainerList(
  load: Promise<PersistentPrefillContainerDto[] | null>
): Promise<void> {
  return new Promise((resolve) => {
    const limit = setTimeout(resolve, SAVE_TIMEOUT_MS);
    void load.then(() => {
      clearTimeout(limit);
      resolve();
    });
  });
}

export function useScheduledPrefillContainers(activeService: ScheduledPrefillServiceKey | null) {
  const { t } = useTranslation();
  const {
    accountId,
    authMode,
    sessionId,
    authenticationEnabled,
    isLoading: authLoading
  } = useAuth();
  const { revision } = useSteamAuth();
  const { on, off, isConnected } = useSignalR();

  const opened = true;
  const [persistentContainers, setPersistentContainers] = useState<
    PersistentPrefillContainerDto[] | null
  >(null);
  const persistentContainersRef = useRef<PersistentPrefillContainerDto[] | null>(null);
  persistentContainersRef.current = persistentContainers;
  const [loadingPersistentContainers, setLoadingPersistentContainers] = useState(false);
  const [retryingPersistentContainers, setRetryingPersistentContainers] = useState(false);
  const [integrationLoginAvailabilityByService, setIntegrationLoginAvailabilityByService] =
    useState<Map<ScheduledPrefillServiceKey, PersistentIntegrationLoginAvailability>>(new Map());
  const [integrationLoginAvailabilityIdentity, setIntegrationLoginAvailabilityIdentity] =
    useState('');
  const integrationLoginAvailabilityIdentityRef = useRef('');
  integrationLoginAvailabilityIdentityRef.current = integrationLoginAvailabilityIdentity;
  const [loadingIntegrationLoginAvailability, setLoadingIntegrationLoginAvailability] =
    useState(false);
  const [integrationLoginErrors, setIntegrationLoginErrors] = useState<
    Partial<Record<ScheduledPrefillServiceKey, FailureAttempt>>
  >({});
  const [integrationLoginErrorsIdentity, setIntegrationLoginErrorsIdentity] = useState('');
  const integrationLoginErrorsIdentityRef = useRef('');
  integrationLoginErrorsIdentityRef.current = integrationLoginErrorsIdentity;
  const [persistentError, setPersistentError] = useState<FailureAttempt | null>(null);
  const [actions, setActions] = useState<
    Partial<Record<ScheduledPrefillServiceKey, ScheduledPrefillPersistentActionState['action']>>
  >({});
  const [cancelingRunIds, setCancelingRunIds] = useState<string[]>([]);
  const cancelingRunsRef = useRef(new Set<string>());
  // Runs whose Cancel got no answer. Their text is over once a list of the server shows the cancel or
  // the run's end.
  const unansweredCancelsRef = useRef(new Set<string>());
  const [endingRunIds, setEndingRunIds] = useState<string[]>([]);
  const endingRunsRef = useRef(new Set<string>());
  const [runErrors, setRunErrors] = useState<Record<string, FailureAttempt | null>>({});

  const [persistentLoginTarget, setPersistentLoginTarget] =
    useState<ScheduledPrefillServiceKey | null>(null);
  const [, setAdmissionRevision] = useState(0);
  const login = useRef(
    new Map<
      ScheduledPrefillServiceKey,
      {
        serviceKey: ScheduledPrefillServiceKey;
        sessionId: string;
        identity: string;
        visible: boolean;
      }
    >()
  );
  const baseKey = 'management.schedules.services.scheduledPrefill.config';
  const privateAvailabilityIdentity = `${authenticationEnabled}:${authMode}:${accountId ?? ''}:${sessionId ?? ''}`;
  const privateAvailabilityIdentityRef = useRef(privateAvailabilityIdentity);
  privateAvailabilityIdentityRef.current = privateAvailabilityIdentity;
  const canUseSavedLogin =
    !authLoading &&
    (authenticationEnabled === false ||
      (authMode === 'authenticated' && Boolean(accountId && sessionId)));
  const requiresIndividualAccount =
    authenticationEnabled !== false && authMode === 'authenticated' && !accountId;

  const persistentContainersRequestRef = useRef<{
    controller: AbortController;
    again: boolean;
    // Callers waiting for the read that starts next, each given that read's list, or null when it
    // failed or was dropped.
    waiting: ((listed: PersistentPrefillContainerDto[] | null) => void)[];
  } | null>(null);

  const loadPersistentContainers = useCallback(async (signal?: AbortSignal) => {
    if (signal?.aborted) return null;
    // A load asked while one is out only queues another fetch; the answer in flight still applies.
    // The caller waits for that next read alone, never for reads asked for after it, so a push that
    // lands during every read cannot hold an awaiting action open.
    const inFlight = persistentContainersRequestRef.current;
    if (inFlight && !inFlight.controller.signal.aborted) {
      inFlight.again = true;
      return new Promise<PersistentPrefillContainerDto[] | null>((resolve) =>
        inFlight.waiting.push(resolve)
      );
    }

    const controller = new AbortController();
    const abort = () => controller.abort();
    signal?.addEventListener('abort', abort, { once: true });
    const waiting: ((listed: PersistentPrefillContainerDto[] | null) => void)[] = [];
    const request = { controller, again: false, waiting };
    const firstRead = new Promise<PersistentPrefillContainerDto[] | null>((resolve) =>
      request.waiting.push(resolve)
    );
    persistentContainersRequestRef.current = request;
    setLoadingPersistentContainers(persistentContainersRef.current === null);
    setRetryingPersistentContainers(true);
    void (async () => {
      try {
        do {
          request.again = false;
          const readers = request.waiting;
          request.waiting = [];
          let listed: PersistentPrefillContainerDto[] | null = null;
          try {
            const nextContainers = await ApiService.getPersistentPrefillContainers(
              controller.signal
            );
            if (controller.signal.aborted || persistentContainersRequestRef.current !== request)
              return;
            setPersistentContainers((current) => {
              const next = nextContainers.map((container) => {
                const previous = current?.find((item) => item.sessionId === container.sessionId);
                return previous?.runs && container.runs
                  ? {
                      ...container,
                      runs: mergePrefillRuns(
                        dropUnlistedFinishedRuns(previous.runs, container.runs),
                        container.runs
                      )
                    }
                  : container;
              });
              persistentContainersRef.current = next;
              return next;
            });
            const settled = nextContainers
              .flatMap((container) => container.runs ?? [])
              .filter(
                (run) =>
                  unansweredCancelsRef.current.has(run.runId) &&
                  (run.cancelRequested || !isPrefillRunActive(run))
              );
            if (settled.length > 0) {
              for (const run of settled) unansweredCancelsRef.current.delete(run.runId);
              setRunErrors((errors) => ({
                ...errors,
                ...Object.fromEntries(settled.map((run) => [run.runId, null]))
              }));
            }
            setPersistentError(null);
            listed = nextContainers;
          } catch (error: unknown) {
            if (
              !controller.signal.aborted &&
              persistentContainersRequestRef.current === request &&
              !request.again &&
              !isAbortError(error)
            ) {
              setPersistentError(failedAttempt(getErrorMessage(error)));
            }
          } finally {
            for (const resolve of readers) resolve(listed);
          }
        } while (request.again && !controller.signal.aborted);
      } finally {
        signal?.removeEventListener('abort', abort);
        // An abort ends the loop before the read these callers asked for.
        for (const resolve of request.waiting) resolve(null);
        if (persistentContainersRequestRef.current === request) {
          persistentContainersRequestRef.current = null;
          setLoadingPersistentContainers(false);
          setRetryingPersistentContainers(false);
        }
      }
    })();

    return firstRead;
  }, []);

  const integrationLoginRequestRef = useRef<AbortController | null>(null);
  const readIntegrationLoginAvailability = useCallback(
    async (signal?: AbortSignal) => {
      if (signal?.aborted) return;
      integrationLoginRequestRef.current?.abort();
      const controller = new AbortController();
      integrationLoginRequestRef.current = controller;
      const requestIdentity = privateAvailabilityIdentityRef.current;
      const isCurrent = () =>
        integrationLoginRequestRef.current === controller &&
        !controller.signal.aborted &&
        requestIdentity === privateAvailabilityIdentityRef.current;
      if (!canUseSavedLogin) {
        if (isCurrent()) {
          setIntegrationLoginAvailabilityByService(
            new Map(
              requiresIndividualAccount
                ? SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS.map((serviceKey) => [
                    serviceKey,
                    { available: false, account: null, reason: 'account-required' }
                  ])
                : []
            )
          );
          setIntegrationLoginAvailabilityIdentity(requestIdentity);
          setIntegrationLoginErrors({});
          setIntegrationLoginErrorsIdentity(requestIdentity);
          setLoadingIntegrationLoginAvailability(false);
        }
        return;
      }

      const abort = () => controller.abort();
      signal?.addEventListener('abort', abort, { once: true });
      if (isCurrent())
        setLoadingIntegrationLoginAvailability(
          integrationLoginAvailabilityIdentityRef.current !== requestIdentity
        );
      try {
        const availability = await Promise.all(
          SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS.map(async (serviceKey) => {
            try {
              const result = await ApiService.getPersistentIntegrationLoginAvailability(
                getPersistentServiceId(serviceKey),
                controller.signal
              );
              return { serviceKey, result } as const;
            } catch (error: unknown) {
              if (isAbortError(error)) {
                throw error;
              }
              return { serviceKey, error: getErrorMessage(error) } as const;
            }
          })
        );
        if (isCurrent()) {
          for (const entry of availability) {
            if (entry.result !== undefined)
              noteSavedLogin(getPersistentServiceId(entry.serviceKey), entry.result);
          }
          setIntegrationLoginAvailabilityByService((current) => {
            const next =
              integrationLoginAvailabilityIdentityRef.current === requestIdentity
                ? new Map(current)
                : new Map<ScheduledPrefillServiceKey, PersistentIntegrationLoginAvailability>();
            for (const entry of availability) {
              if ('result' in entry && entry.result !== undefined)
                next.set(entry.serviceKey, entry.result);
            }
            return next;
          });
          setIntegrationLoginErrors((current) => {
            const next =
              integrationLoginErrorsIdentityRef.current === requestIdentity ? { ...current } : {};
            for (const entry of availability) {
              if (entry.error !== undefined)
                next[entry.serviceKey] = failedAttempt(entry.error)(next[entry.serviceKey] ?? null);
              else delete next[entry.serviceKey];
            }
            return next;
          });
          setIntegrationLoginAvailabilityIdentity(requestIdentity);
          setIntegrationLoginErrorsIdentity(requestIdentity);
        }
      } catch (error: unknown) {
        if (!isAbortError(error) && isCurrent()) {
          setIntegrationLoginErrors((current) =>
            Object.fromEntries(
              SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS.map((serviceKey) => [
                serviceKey,
                failedAttempt(getErrorMessage(error))(current[serviceKey] ?? null)
              ])
            )
          );
          setIntegrationLoginAvailabilityIdentity(requestIdentity);
          setIntegrationLoginErrorsIdentity(requestIdentity);
        }
      } finally {
        signal?.removeEventListener('abort', abort);
        if (isCurrent()) {
          setLoadingIntegrationLoginAvailability(false);
        }
      }
    },
    [canUseSavedLogin, requiresIndividualAccount]
  );
  const { read: loadIntegrationLoginAvailability } = useNewestRead(
    readIntegrationLoginAvailability
  );

  const visibleIntegrationLoginErrors = useMemo(
    () =>
      integrationLoginErrorsIdentity === privateAvailabilityIdentity ? integrationLoginErrors : {},
    [integrationLoginErrors, integrationLoginErrorsIdentity, privateAvailabilityIdentity]
  );
  const visibleIntegrationLoginAvailabilityByService = useMemo(() => {
    if (integrationLoginAvailabilityIdentity !== privateAvailabilityIdentity)
      return new Map<ScheduledPrefillServiceKey, PersistentIntegrationLoginAvailability>();
    return new Map(
      [...integrationLoginAvailabilityByService].filter(
        ([serviceKey]) => visibleIntegrationLoginErrors[serviceKey] === undefined
      )
    );
  }, [
    integrationLoginAvailabilityByService,
    integrationLoginAvailabilityIdentity,
    privateAvailabilityIdentity,
    visibleIntegrationLoginErrors
  ]);

  const privateAvailabilityIdentityAppliedRef = useRef(privateAvailabilityIdentity);
  useEffect(() => {
    if (privateAvailabilityIdentityAppliedRef.current === privateAvailabilityIdentity) {
      return;
    }

    privateAvailabilityIdentityAppliedRef.current = privateAvailabilityIdentity;
    const revokedKeys: ScheduledPrefillServiceKey[] = [];
    for (const [serviceKey, admitted] of login.current) {
      if (admitted.identity === privateAvailabilityIdentity) continue;
      admitted.visible = false;
      const serviceId = getPersistentServiceId(serviceKey);
      const storeSession =
        getPersistentLoginState(serviceId).sessionId ??
        getPersistentLoginStartRequest(serviceId)?.sessionId;
      // A store pinned to no session holds only an ended attempt's failure, which belongs to the
      // account that is leaving.
      if (!storeSession || storeSession === admitted.sessionId)
        resetPersistentLoginState(serviceId);
      login.current.delete(serviceKey);
      revokedKeys.push(serviceKey);
    }
    if (revokedKeys.length > 0) {
      setPersistentLoginTarget((current) =>
        current && revokedKeys.includes(current) ? null : current
      );
    }
    const privateReuseServiceKeys = SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS.filter((serviceKey) =>
      isPersistentLoginIntegrationReuse(getPersistentServiceId(serviceKey))
    );
    for (const serviceKey of privateReuseServiceKeys) {
      resetPersistentLoginState(getPersistentServiceId(serviceKey));
    }
    setPersistentLoginTarget((current) =>
      current &&
      isScheduledPrefillAccountService(current) &&
      privateReuseServiceKeys.includes(current)
        ? null
        : current
    );
  }, [privateAvailabilityIdentity]);

  useEffect(() => {
    if (!opened) {
      integrationLoginRequestRef.current?.abort();
      return;
    }

    const controller = new AbortController();
    void loadIntegrationLoginAvailability(controller.signal);
    return () => {
      controller.abort();
      integrationLoginRequestRef.current?.abort();
    };
  }, [opened, privateAvailabilityIdentity, revision, loadIntegrationLoginAvailability]);

  // `revision` follows the Steam login and every other sign-in that ends with IntegrationLoginEnded. An Xbox
  // sign-in has its own event, and so has the sign-out of Epic and of Xbox.
  useEffect(() => {
    if (!opened) return;
    const reload = () => void loadIntegrationLoginAvailability();
    on('XboxMappingAuthStateChanged', reload);
    on('XboxAuthStatusChanged', reload);
    on('EpicAuthStatusChanged', reload);
    return () => {
      off('XboxMappingAuthStateChanged', reload);
      off('XboxAuthStatusChanged', reload);
      off('EpicAuthStatusChanged', reload);
    };
  }, [opened, on, off, loadIntegrationLoginAvailability]);

  const persistentContainerByService = useMemo(
    () =>
      new Map<PersistentPrefillServiceId, PersistentPrefillContainerDto>(
        (persistentContainers ?? []).map((container) => [container.service, container])
      ),
    [persistentContainers]
  );

  const persistentContainerByServiceRef = useRef(persistentContainerByService);
  persistentContainerByServiceRef.current = persistentContainerByService;

  const persistentReconcileSignature = useMemo(
    () =>
      (persistentContainers ?? [])
        .map(
          (container) =>
            `${container.service}:${container.isRunning ? 1 : 0}:${
              container.isAuthenticated ? 1 : 0
            }:${container.sessionId}`
        )
        .join('|'),
    [persistentContainers]
  );

  useEffect(() => {
    const admitted =
      persistentLoginTarget === null ? undefined : login.current.get(persistentLoginTarget);
    if (
      !opened ||
      admitted === undefined ||
      !admitted.visible ||
      activeService !== admitted.serviceKey ||
      admitted.identity !== privateAvailabilityIdentityRef.current
    ) {
      return;
    }

    const serviceId = getPersistentServiceId(admitted.serviceKey);
    const container = persistentContainerByServiceRef.current.get(serviceId);
    if (
      !container?.isRunning ||
      container.isAuthenticated ||
      container.sessionId !== admitted.sessionId ||
      hasActivePersistentLogin(serviceId) ||
      isPersistentLoginDismissed(serviceId)
    ) {
      return;
    }

    const controller = new AbortController();

    const reconcile = async () => {
      const result = await reconcilePersistentLoginFromServer(
        serviceId,
        admitted.sessionId,
        persistentLoginMessages(t),
        (ending) => t(ending.stageKey, ending.context ?? {})
      );
      if (
        controller.signal.aborted ||
        login.current.get(admitted.serviceKey) !== admitted ||
        !admitted.visible ||
        admitted.identity !== privateAvailabilityIdentityRef.current ||
        activeRef.current !== admitted.serviceKey ||
        persistentContainerByServiceRef.current.get(serviceId)?.sessionId !== admitted.sessionId
      ) {
        return;
      }

      if (
        (result === 'challenge' || result === 'unavailable') &&
        !isPersistentLoginDismissed(serviceId)
      ) {
        setPersistentLoginTarget(admitted.serviceKey);
      }
    };

    void reconcile();

    return () => {
      controller.abort();
    };
  }, [opened, persistentLoginTarget, persistentReconcileSignature, activeService, t]);

  const containersByServiceKey = useMemo(
    () =>
      new Map(
        SCHEDULED_PREFILL_SERVICE_RUN_ORDER.flatMap((serviceKey) => {
          const container = persistentContainerByService.get(getPersistentServiceId(serviceKey));
          return container ? [[serviceKey, container] as const] : [];
        })
      ),
    [persistentContainerByService]
  );
  const stopCleanupTimersRef = useRef<
    Map<PersistentPrefillServiceId, ReturnType<typeof setTimeout>>
  >(new Map());

  useEffect(
    () => () => {
      stopCleanupTimersRef.current.forEach((timer) => clearTimeout(timer));
      stopCleanupTimersRef.current.clear();
    },
    []
  );

  useEffect(() => {
    if (!opened || persistentContainers === null) {
      return;
    }
    const messages = persistentLoginMessages(t);
    let added = false;

    for (const serviceKey of SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS) {
      const serviceId = getPersistentServiceId(serviceKey);
      const container = persistentContainerByService.get(serviceId);
      if (!container?.isRunning || container.isAuthenticated) continue;
      const existing = login.current.get(serviceKey);
      if (
        existing &&
        existing.sessionId === container.sessionId &&
        existing.identity === privateAvailabilityIdentityRef.current
      ) {
        continue;
      }

      const liveForSession =
        hasActivePersistentLogin(serviceId) &&
        getPersistentLoginSessionId(serviceId) === container.sessionId;
      const restored =
        !liveForSession && restorePersistentLoginClock(serviceId, container.sessionId, messages);
      if (!liveForSession && !restored) continue;

      const admitted = {
        serviceKey,
        sessionId: container.sessionId,
        identity: privateAvailabilityIdentityRef.current,
        visible: false
      };
      login.current.set(serviceKey, admitted);
      added = true;
      // A start still in flight before its first prompt has no attempt number to read yet.
      if (getPersistentLoginState(serviceId).loginAttempt === null) continue;
      const readVersion = getPersistentLoginEpoch(serviceId);
      void reconcilePersistentLoginFromServer(serviceId, container.sessionId, messages, (ending) =>
        t(ending.stageKey, ending.context ?? {})
      ).then(async (result) => {
        if (
          login.current.get(serviceKey) !== admitted ||
          admitted.identity !== privateAvailabilityIdentityRef.current ||
          persistentContainerByServiceRef.current.get(serviceId)?.sessionId !== container.sessionId
        ) {
          return;
        }
        if (result === 'none' || result === 'authenticated' || result === 'ended') {
          if (result === 'none' && !hasActivePersistentLogin(serviceId)) {
            login.current.delete(serviceKey);
            setAdmissionRevision((value) => value + 1);
            setPersistentLoginTarget((current) => (current === serviceKey ? null : current));
          }
          return;
        }
        if (result !== 'empty') return;
        try {
          const sessions = await ApiService.getActivePrefillSessions();
          if (
            login.current.get(serviceKey) !== admitted ||
            getPersistentLoginEpoch(serviceId) !== readVersion
          ) {
            return;
          }
          const listed = sessions.find((candidate) => candidate.id === container.sessionId);
          if (listed?.authState === 'NotAuthenticated') {
            login.current.delete(serviceKey);
            resetPersistentLoginState(serviceId);
            setAdmissionRevision((value) => value + 1);
            setPersistentLoginTarget((current) => (current === serviceKey ? null : current));
          }
        } catch {
          // A failed session list read leaves the sign-in running until a push or its clock ends.
        }
      });
    }

    if (added) setAdmissionRevision((value) => value + 1);
  }, [opened, persistentContainers, persistentContainerByService, privateAvailabilityIdentity, t]);

  useEffect(() => {
    if (!opened || persistentContainers === null) {
      return;
    }

    const timers = stopCleanupTimersRef.current;

    const clearPendingTimer = (serviceId: PersistentPrefillServiceId) => {
      const pending = timers.get(serviceId);
      if (pending) {
        clearTimeout(pending);
        timers.delete(serviceId);
      }
    };

    const retire = (
      serviceKey: ScheduledPrefillServiceKey,
      serviceId: PersistentPrefillServiceId,
      authenticated = false,
      sessionId?: string
    ) => {
      const admitted = login.current.get(serviceKey);
      if (admitted) {
        admitted.visible = false;
        login.current.delete(serviceKey);
      }
      if (authenticated) markPersistentLoginAuthenticated(serviceId, sessionId);
      else resetPersistentLoginState(serviceId);
      setPersistentLoginTarget((current) => (current === serviceKey ? null : current));
    };

    for (const service of PERSISTENT_PREFILL_SERVICES) {
      const container = persistentContainerByService.get(service.service);
      const admitted = login.current.get(service.key);
      if (admitted && container?.isRunning && container.sessionId !== admitted.sessionId) {
        clearPendingTimer(service.service);
        retire(service.key, service.service);
        continue;
      }
      const authenticatedElsewhere = container?.isRunning && container.isAuthenticated;
      const stoppedOrMissing = !container?.isRunning;

      if (!authenticatedElsewhere && !stoppedOrMissing) {
        clearPendingTimer(service.service);
        continue;
      }

      if (authenticatedElsewhere) {
        clearPendingTimer(service.service);
        const storeSession =
          getPersistentLoginState(service.service).sessionId ??
          getPersistentLoginStartRequest(service.service)?.sessionId ??
          readPersistentLoginClock(service.service)?.sessionId;
        retire(
          service.key,
          service.service,
          storeSession === container.sessionId,
          container.sessionId
        );
        continue;
      }

      if (!hasActivePersistentLogin(service.service)) {
        clearPendingTimer(service.service);
        retire(service.key, service.service);
        continue;
      }

      if (!timers.has(service.service)) {
        const pendingAdmission = login.current.get(service.key);
        const timer = setTimeout(() => {
          timers.delete(service.service);
          if (pendingAdmission && login.current.get(service.key) !== pendingAdmission) return;
          if (persistentContainerByServiceRef.current.get(service.service)?.isRunning) return;
          retire(service.key, service.service);
        }, SCHEDULED_PREFILL_TRANSIENT_STOP_GRACE_MS);
        timers.set(service.service, timer);
      }
    }
  }, [opened, persistentContainers, persistentContainerByService]);

  const shouldWatchPersistentAuth = useMemo(
    () =>
      (persistentContainers ?? []).some(
        (container) => container.isRunning && !container.isAuthenticated
      ) || persistentLoginTarget !== null,
    [persistentContainers, persistentLoginTarget]
  );

  const { signalR } = usePersistentPrefillContainerSignalR({
    enabled: opened,
    onRefresh: () => {
      void loadPersistentContainers();
    }
  });

  usePersistentLoginChallengeSignalR({
    enabled: shouldWatchPersistentAuth,
    containersByService: persistentContainerByService
  });

  usePersistentLoginStoreVersion();
  const authenticatingServiceKeys = SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS.filter((serviceKey) => {
    const serviceId = getPersistentServiceId(serviceKey);
    const container = persistentContainerByService.get(serviceId);
    const admitted = login.current.get(serviceKey);
    return (
      container?.isRunning &&
      !container.isAuthenticated &&
      admitted?.sessionId === container.sessionId &&
      admitted.identity === privateAvailabilityIdentity &&
      hasActivePersistentLogin(serviceId) &&
      !isPersistentLoginDismissed(serviceId)
    );
  });

  const [errors, setErrors] = useState<
    Partial<Record<ScheduledPrefillServiceKey, ScheduledPrefillPersistentActionFailure>>
  >({});
  // Which action wrote each entry in `errors`, so a Services row shows only its own Start failure.
  const [errorActions, setErrorActions] = useState<
    Partial<Record<ScheduledPrefillServiceKey, ScheduledPrefillPersistentActionState['action']>>
  >({});
  // A running container means someone started it after this tab's Start failed, so that failure
  // no longer describes the row and must not return when the container later stops.
  useEffect(() => {
    const stale = SCHEDULED_PREFILL_SERVICE_RUN_ORDER.filter(
      (serviceKey) =>
        errorActions[serviceKey] === 'start' && containersByServiceKey.get(serviceKey)?.isRunning
    );
    if (stale.length === 0) return;
    const cleared = Object.fromEntries(stale.map((serviceKey) => [serviceKey, undefined]));
    setErrors((previous) => ({ ...previous, ...cleared }));
    setErrorActions((previous) => ({ ...previous, ...cleared }));
  }, [containersByServiceKey, errorActions]);
  // The session each Stop attempt was sent for. A failed Stop keeps its error while the list no
  // longer shows that session, so the error leaves when a different session is listed for
  // the service or the teardown of that session ends. A reconnect refetch with no row for the
  // service also clears it, because a restart or a missed event reaches the tab only through a
  // reconnect.
  const errorActionsRef = useRef(errorActions);
  errorActionsRef.current = errorActions;
  const [stoppedSessions, setStoppedSessions] = useState<
    Partial<Record<ScheduledPrefillServiceKey, string>>
  >({});
  const clearErrors = useCallback((serviceKeys: readonly ScheduledPrefillServiceKey[]) => {
    const cleared = Object.fromEntries(serviceKeys.map((serviceKey) => [serviceKey, undefined]));
    setErrors((previous) => ({ ...previous, ...cleared }));
    setErrorActions((previous) => ({ ...previous, ...cleared }));
  }, []);
  useEffect(() => {
    const replaced = SCHEDULED_PREFILL_SERVICE_RUN_ORDER.filter((serviceKey) => {
      const listed = containersByServiceKey.get(serviceKey)?.sessionId;
      return (
        errorActions[serviceKey] === 'stop' &&
        listed !== undefined &&
        listed !== stoppedSessions[serviceKey]
      );
    });
    if (replaced.length > 0) clearErrors(replaced);
  }, [containersByServiceKey, errorActions, stoppedSessions, clearErrors]);
  // The services whose last Log out began signed in. Its error is over once the account is signed out,
  // because a Log out that ran out of time can still land. A Log out that ends a running sign-in began
  // signed out, so its error stays. A status that could not be read says nothing about the account.
  const signedInLogoutsRef = useRef(new Set<ScheduledPrefillServiceKey>());
  useEffect(() => {
    const ended = SCHEDULED_PREFILL_SERVICE_RUN_ORDER.filter((serviceKey) => {
      const container = containersByServiceKey.get(serviceKey);
      return (
        errorActions[serviceKey] === 'logout' &&
        signedInLogoutsRef.current.has(serviceKey) &&
        container?.isAuthenticated === false &&
        !container.authUnknown
      );
    });
    if (ended.length > 0) clearErrors(ended);
  }, [containersByServiceKey, errorActions, clearErrors]);
  useEffect(() => {
    const kept = SCHEDULED_PREFILL_SERVICE_RUN_ORDER.filter(
      (serviceKey) => errorActions[serviceKey] === 'stop'
    );
    if (kept.length === 0) return;
    const terminatedEvents = [
      'DaemonSessionTerminated',
      'EpicDaemonSessionTerminated',
      'XboxDaemonSessionTerminated',
      'BattleNetDaemonSessionTerminated',
      'RiotDaemonSessionTerminated'
    ];
    const handleTerminated = (event: DaemonSessionTerminatedEvent) => {
      const ended = kept.filter((serviceKey) => stoppedSessions[serviceKey] === event.sessionId);
      if (ended.length > 0) clearErrors(ended);
    };
    for (const eventName of terminatedEvents) signalR.on(eventName, handleTerminated);
    return () => {
      for (const eventName of terminatedEvents) signalR.off(eventName, handleTerminated);
    };
  }, [signalR, errorActions, stoppedSessions, clearErrors]);
  const attempts = useRef(
    new Map<
      ScheduledPrefillServiceKey,
      { action: ScheduledPrefillPersistentActionState['action'] }
    >()
  );
  const activeRef = useRef(activeService);
  activeRef.current = activeService;
  const view = useRef({ service: activeService });
  if (view.current.service !== activeService) view.current = { service: activeService };
  useEffect(() => {
    const controller = new AbortController();
    const admissions = login.current;
    void loadPersistentContainers(controller.signal);
    return () => {
      controller.abort();
      persistentContainersRequestRef.current?.controller.abort();
      for (const admitted of admissions.values()) admitted.visible = false;
      admissions.clear();
    };
  }, [loadPersistentContainers]);
  useReconnectRefetch(isConnected, () => {
    void loadPersistentContainers().then((listed) => {
      if (listed === null) return;
      const ended = SCHEDULED_PREFILL_SERVICE_RUN_ORDER.filter(
        (serviceKey) =>
          errorActionsRef.current[serviceKey] === 'stop' &&
          !listed.some((container) => container.service === getPersistentServiceId(serviceKey))
      );
      if (ended.length > 0) clearErrors(ended);
    });
    void loadIntegrationLoginAvailability();
  });
  const act = async (
    serviceKey: ScheduledPrefillServiceKey,
    action: ScheduledPrefillPersistentActionState['action'],
    run: (current: () => boolean) => Promise<void>
  ) => {
    if (privateAvailabilityIdentity !== privateAvailabilityIdentityRef.current) return;
    const running = attempts.current.get(serviceKey);
    if (running) {
      // The running action's own button is busy, so only a press on another one is answered. The
      // message is no action's failure, so no entry in `errorActions` may take it away early; it
      // leaves with the running action.
      if (running.action !== action) {
        setErrors((previous) => ({
          ...previous,
          [serviceKey]: failedAttempt(t('errors.conflict.duplicate'))(previous[serviceKey] ?? null)
        }));
        setErrorActions((previous) => ({ ...previous, [serviceKey]: undefined }));
      }
      return;
    }
    const attempt = { action };
    const identity = privateAvailabilityIdentity;
    const opening = view.current;
    const session = persistentContainerByServiceRef.current.get(
      getPersistentServiceId(serviceKey)
    )?.sessionId;
    attempts.current.set(serviceKey, attempt);
    const current = () => {
      const listed = persistentContainerByServiceRef.current.get(
        getPersistentServiceId(serviceKey)
      )?.sessionId;
      // A session being torn down leaves the server's list before its removal ends, so a Stop
      // is superseded only by a different session, not by its own session going missing.
      return (
        attempts.current.get(serviceKey) === attempt &&
        identity === privateAvailabilityIdentityRef.current &&
        (action !== 'login' || view.current === opening) &&
        (action === 'start' || session === listed || (action === 'stop' && listed === undefined))
      );
    };
    setActions((value) => ({ ...value, [serviceKey]: action }));
    // The last error stays on the card while this attempt runs; its outcome replaces it.
    try {
      await run(current);
      await waitForContainerList(loadPersistentContainers());
      setErrors((previous) => ({ ...previous, [serviceKey]: undefined }));
      setErrorActions((previous) => ({ ...previous, [serviceKey]: undefined }));
    } catch (error: unknown) {
      const failed = current();
      setErrors((previous) => ({
        ...previous,
        [serviceKey]: failed
          ? failedWith({
              text: getChangeErrorMessage(error),
              unanswered: isUnansweredError(error)
            })(previous[serviceKey] ?? null)
          : undefined
      }));
      setErrorActions((previous) => ({ ...previous, [serviceKey]: failed ? action : undefined }));
    } finally {
      if (attempts.current.get(serviceKey) === attempt) {
        attempts.current.delete(serviceKey);
        setActions((value) => ({ ...value, [serviceKey]: undefined }));
      }
    }
  };
  const handleStartPersistent = (serviceKey: ScheduledPrefillServiceKey) =>
    act(serviceKey, 'start', async () => {
      const serviceId = getPersistentServiceId(serviceKey);
      resetPersistentLoginState(serviceId);
      await ApiService.startPersistentPrefillContainer(serviceId);
    });
  const handleStopPersistent = (serviceKey: ScheduledPrefillServiceKey) => {
    const container = containersByServiceKey.get(serviceKey);
    if (!container) return Promise.resolve();
    return act(serviceKey, 'stop', async (current) => {
      setStoppedSessions((previous) => ({ ...previous, [serviceKey]: container.sessionId }));
      await ApiService.stopPersistentPrefillContainer(container.sessionId);
      if (
        current() &&
        persistentContainerByServiceRef.current.get(container.service)?.sessionId ===
          container.sessionId
      ) {
        const admitted = login.current.get(serviceKey);
        if (admitted) {
          admitted.visible = false;
          login.current.delete(serviceKey);
        }
        resetPersistentLoginState(container.service);
        setPersistentLoginTarget((value) => (value === serviceKey ? null : value));
      }
    });
  };
  const handleLogoutPersistent = (serviceKey: ScheduledPrefillServiceKey) => {
    const container = containersByServiceKey.get(serviceKey);
    if (!container) return Promise.resolve();
    if (container.isAuthenticated) signedInLogoutsRef.current.add(serviceKey);
    else signedInLogoutsRef.current.delete(serviceKey);
    return act(serviceKey, 'logout', async (current) => {
      const serviceId = getPersistentServiceId(serviceKey);
      if (hasActivePersistentLogin(serviceId)) {
        let refusal: unknown = null;
        const canceled = await endPersistentLogin(
          serviceId,
          container.sessionId,
          undefined,
          (error) => {
            refusal = error;
          }
        );
        if (!canceled) {
          // The sign-in is over on this card either way, so the Logout's failure replaces its
          // last failure.
          if (current()) resetPersistentLoginState(serviceId);
          throw isUnansweredError(refusal)
            ? refusal
            : new Error(t('prefill.persistent.cancelLoginFailed'));
        }
      } else {
        const { forgotten } = await ApiService.logoutPersistentPrefillContainer(
          serviceId,
          container.sessionId
        );
        if (!forgotten) {
          throw new Error(t('management.auth.errors.logoutFailed'));
        }
      }
      if (current()) {
        const admitted = login.current.get(serviceKey);
        if (admitted) {
          admitted.visible = false;
          login.current.delete(serviceKey);
        }
        resetPersistentLoginState(serviceId);
        setPersistentLoginTarget((value) => (value === serviceKey ? null : value));
      }
    });
  };
  const handlePersistentLogin = (
    serviceKey: ScheduledPrefillServiceKey,
    reuseIntegration: boolean
  ) =>
    act(serviceKey, 'login', async (current) => {
      const serviceId = getPersistentServiceId(serviceKey);
      const container = persistentContainerByServiceRef.current.get(serviceId);
      const availability = visibleIntegrationLoginAvailabilityByService.get(serviceKey);
      if (!current() || activeRef.current !== serviceKey) return;
      if (
        reuseIntegration &&
        (!canUseSavedLogin ||
          availability?.available !== true ||
          visibleIntegrationLoginErrors[serviceKey] !== undefined)
      ) {
        throw new Error(
          availability?.available === false
            ? t(getIntegrationReasonKey(availability.reason))
            : t('errors.integration.statusUnavailable')
        );
      }
      if (!container?.isRunning)
        throw new Error(t(`${baseKey}.selectedGames.requiresPersistentContainer`));
      const previous = login.current.get(serviceKey);
      const sameAdmission =
        previous !== undefined &&
        previous.sessionId === container.sessionId &&
        previous.identity === privateAvailabilityIdentity;
      const ownedAttempt =
        sameAdmission &&
        (hasActivePersistentLogin(serviceId) ||
          getPersistentLoginStartRequest(serviceId) !== undefined);
      if (
        !ownedAttempt &&
        (hasActivePersistentLogin(serviceId) || getPersistentLoginStartRequest(serviceId))
      ) {
        resetPersistentLoginState(serviceId);
      }
      for (const [otherKey, otherAdmission] of login.current) {
        if (otherKey !== serviceKey) otherAdmission.visible = false;
      }
      const admitted = {
        serviceKey,
        sessionId: container.sessionId,
        identity: privateAvailabilityIdentity,
        visible: true
      };
      login.current.set(serviceKey, admitted);
      if (!hasActivePersistentLogin(serviceId)) {
        setPersistentLoginStartSessionId(serviceId, container.sessionId, reuseIntegration);
      }
      setPersistentLoginTarget(serviceKey);
      requestPersistentLoginAttempt(serviceId);
    });

  const renderedLogin =
    persistentLoginTarget === null ? undefined : login.current.get(persistentLoginTarget);
  const handleDismissPersistentLogin = useCallback(() => {
    const admitted = renderedLogin;
    if (
      admitted === undefined ||
      login.current.get(admitted.serviceKey) !== admitted ||
      admitted.identity !== privateAvailabilityIdentityRef.current ||
      persistentContainerByServiceRef.current.get(getPersistentServiceId(admitted.serviceKey))
        ?.sessionId !== admitted.sessionId
    ) {
      return;
    }

    admitted.visible = false;
    const serviceId = getPersistentServiceId(admitted.serviceKey);
    if (hasActivePersistentLogin(serviceId)) {
      updatePersistentLoginState(serviceId, (current) => ({
        ...current,
        dismissed: true
      }));
    }
    setPersistentLoginTarget((current) => (current === admitted.serviceKey ? null : current));
  }, [renderedLogin]);

  const visiblePersistentLoginTarget = (() => {
    if (persistentLoginTarget === null) return null;
    const admitted = login.current.get(persistentLoginTarget);
    if (
      admitted === undefined ||
      !admitted.visible ||
      admitted.identity !== privateAvailabilityIdentity ||
      persistentContainerByService.get(getPersistentServiceId(admitted.serviceKey))?.sessionId !==
        admitted.sessionId
    ) {
      return null;
    }
    return persistentLoginTarget;
  })();
  const handleCancelPersistentDownload = async (
    serviceKey: ScheduledPrefillServiceKey,
    runId: string
  ) => {
    const serviceId = getPersistentServiceId(serviceKey);
    const container = persistentContainerByService.get(serviceId);
    const run = container?.runs?.find((item) => item.runId === runId);
    if (
      !container?.isRunning ||
      cancelingRunsRef.current.has(runId) ||
      (run && (!isPrefillRunActive(run) || run.cancelRequested))
    ) {
      return;
    }
    cancelingRunsRef.current.add(runId);
    setCancelingRunIds([...cancelingRunsRef.current]);

    try {
      await ApiService.cancelPersistentPrefill(serviceId, container.sessionId, runId);
      unansweredCancelsRef.current.delete(runId);
      setRunErrors((errors) => ({ ...errors, [runId]: null }));
      setPersistentContainers(
        (current) =>
          current?.map((item) =>
            item.sessionId === container.sessionId
              ? {
                  ...item,
                  runs: item.runs?.map((itemRun) =>
                    itemRun.runId === runId ? { ...itemRun, cancelRequested: true } : itemRun
                  )
                }
              : item
          ) ?? current
      );
      await waitForContainerList(loadPersistentContainers());
    } catch (error: unknown) {
      setRunErrors((errors) => ({
        ...errors,
        [runId]: failedAttempt(getChangeErrorMessage(error))(errors[runId] ?? null)
      }));
      if (isUnansweredError(error)) {
        unansweredCancelsRef.current.add(runId);
        // The server may have accepted the cancel before the limit ended.
        void loadPersistentContainers();
      } else unansweredCancelsRef.current.delete(runId);
    } finally {
      cancelingRunsRef.current.delete(runId);
      setCancelingRunIds([...cancelingRunsRef.current]);
    }
  };

  // Ends a run the server still shows reconnecting. A recorded cancel does not stop it: that run
  // still needs ending by hand.
  const handleEndReconnectingRun = async (
    serviceKey: ScheduledPrefillServiceKey,
    runId: string
  ) => {
    const serviceId = getPersistentServiceId(serviceKey);
    const container = persistentContainerByService.get(serviceId);
    const run = container?.runs?.find((item) => item.runId === runId);
    if (
      !container?.isRunning ||
      !run ||
      !isPrefillRunActive(run) ||
      !run.recovering ||
      endingRunsRef.current.has(runId)
    ) {
      return;
    }
    endingRunsRef.current.add(runId);
    setEndingRunIds([...endingRunsRef.current]);

    try {
      await ApiService.endReconnectingPersistentRun(serviceId, container.sessionId, runId);
      unansweredCancelsRef.current.delete(runId);
      setRunErrors((errors) => ({ ...errors, [runId]: null }));
      await waitForContainerList(loadPersistentContainers());
    } catch (error: unknown) {
      unansweredCancelsRef.current.delete(runId);
      setRunErrors((errors) => ({
        ...errors,
        [runId]: failedAttempt(getChangeErrorMessage(error))(errors[runId] ?? null)
      }));
    } finally {
      endingRunsRef.current.delete(runId);
      setEndingRunIds([...endingRunsRef.current]);
    }
  };

  const clearLogins = async () => {
    const response = await ApiService.clearPersistentLogins();
    for (const serviceKey of SCHEDULED_PREFILL_SERVICE_RUN_ORDER)
      resetPersistentLoginState(getPersistentServiceId(serviceKey));
    for (const admitted of login.current.values()) admitted.visible = false;
    login.current.clear();
    setPersistentLoginTarget(null);
    // The dialog stays locked until this resolves, so it does not wait for the list reads.
    void loadPersistentContainers();
    void loadIntegrationLoginAvailability();
    return normalizePersistentLoginClearResults(response);
  };
  return {
    persistentContainers,
    containersByServiceKey,
    loadingPersistentContainers,
    retryingPersistentContainers,
    persistentError,
    errors,
    errorActions,
    actions,
    authenticatingServiceKeys,
    visibleIntegrationLoginAvailabilityByService,
    visibleIntegrationLoginErrors,
    loadingIntegrationLoginAvailability:
      loadingIntegrationLoginAvailability ||
      (canUseSavedLogin && integrationLoginAvailabilityIdentity !== privateAvailabilityIdentity),
    persistentLoginTarget: visiblePersistentLoginTarget,
    setPersistentLoginTarget,
    handleDismissPersistentLogin,
    loadPersistentContainers,
    loadIntegrationLoginAvailability,
    handleStartPersistent,
    handleStopPersistent,
    handleLogoutPersistent,
    handlePersistentLogin,
    handleCancelPersistentDownload,
    cancelingRunIds,
    handleEndReconnectingRun,
    endingRunIds,
    runErrors,
    clearLogins,
    privateAvailabilityIdentity
  };
}
