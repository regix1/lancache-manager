// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useRef, useState, useCallback, useEffect } from 'react';
import {
  type HubConnection,
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel
} from '@microsoft/signalr';
import ApiService from '@services/api.service';
import { hubConnectionOptions } from '@services/hubConnection';
import { API_BASE, APP_EVENTS, SIGNALR_BASE, STORAGE_KEYS } from '@utils/constants';
import { sessionStore } from '@utils/storage';
import { formatTimeRemaining, type PrefillSessionDto, type SessionStartResponse } from '../types';
import type { DaemonAuthState } from '@/types/operations';
import type { GameServiceId } from '@/types/gameService';
import type { LogEntryType } from '../ActivityLog.utils';
import i18n from '@/i18n';
import { getErrorMessage, isUnansweredError } from '@utils/error';
import { resetPersistentLoginState } from '@components/features/management/schedules/scheduled-prefill/persistentLoginStore';
import { prefillServiceConfig } from './prefillServiceConfig';
import { getPrefillLoginKey, registerPrefillEventHandlers } from './usePrefillEventHandlers';
import { InfiniteBackoffRetryPolicy } from '@contexts/SignalRContext/retryPolicy';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useErrorHandler } from '@hooks/useErrorHandler';
import {
  applyPrefillRunProgress,
  canStartPrefill,
  dropUnlistedFinishedRuns,
  isPrefillRunActive,
  mergePrefillRuns,
  supportsConcurrentPrefill,
  type PrefillRun,
  type PrefillProgress
} from './prefillTypes';

// The hub's create answer: the session, or the key and values of the refusal.
type CreateSessionResult =
  | { session: PrefillSessionDto; stageKey: null; context: null }
  | { session: null; stageKey: string; context: Record<string, unknown> | null };

const START_POLL_INTERVAL_MS = 3000;
const START_CALL_TIMEOUT_MS = 10000;
const START_REBUILD_SILENCE_MS = 30000;
const START_GIVE_UP_SILENCE_MS = 120000;
// Refusals that retrying cannot clear; every other refusal keeps Retry in the error box.
const NON_RETRYABLE_CREATE_STAGE_KEYS = new Set([
  'errors.prefill.banned',
  'errors.prefill.accessEnded',
  'errors.prefill.sessionStopped'
]);

// Rejects with TimeoutError once timeoutMs elapses so a silent socket cannot hold a card open.
function waitWithTimeout<T>(promise: Promise<T>, label: string, timeoutMs: number): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | null = null;
  const timeout = new Promise<never>((_resolve, reject) => {
    timer = setTimeout(() => {
      reject(new DOMException(`${label} timed out after ${timeoutMs} ms.`, 'TimeoutError'));
    }, timeoutMs);
  });
  return Promise.race([promise, timeout]).finally(() => {
    if (timer !== null) clearTimeout(timer);
  });
}

// Invokes one hub method with a TimeoutError deadline so a silent connection cannot hold a card open.
function invokeWithin<T>(
  connection: HubConnection,
  method: string,
  args: unknown[],
  timeoutMs: number
): Promise<T> {
  return waitWithTimeout(connection.invoke<T>(method, ...args), `Hub call ${method}`, timeoutMs);
}

interface UsePrefillSignalROptions {
  onSessionEnd?: () => void;
  addLog: (type: LogEntryType, message: string, details?: string) => void;
  onAuthStateChanged: (state: DaemonAuthState) => void;
  clearAllPrefillStorage: () => void;
  /** Hub path override (default: "/steam-daemon") */
  hubPath?: string;
  /** Service identifier for service-specific event routing */
  serviceId?: GameServiceId;
}

interface UsePrefillSignalRReturn {
  runs: PrefillRun[];
  runErrors: Record<string, string>;
  canStart: boolean;
  refreshRuns: () => Promise<void>;
  // Connection
  hubConnection: React.RefObject<HubConnection | null>;
  isConnecting: boolean;
  isConnected: boolean;
  hubConnectFailed: boolean;
  retryConnection: () => Promise<void>;

  // Session
  session: PrefillSessionDto | null;
  setSession: React.Dispatch<React.SetStateAction<PrefillSessionDto | null>>;
  sessionRef: React.RefObject<PrefillSessionDto | null>;
  endSession: () => void;
  timeRemaining: number;
  setTimeRemaining: React.Dispatch<React.SetStateAction<number>>;
  isLoggedIn: boolean;
  setIsLoggedIn: React.Dispatch<React.SetStateAction<boolean>>;
  isInitializing: boolean;
  isCreating: boolean;
  start: SessionStartResponse | null;
  startResultLost: boolean;

  // Progress
  isPrefillActive: boolean;

  // Session management
  createSession: (clearLogs: () => void) => Promise<void>;

  // Error
  /** The last session-create or subscribe failure's reason on a live connection; null once a new attempt starts or the session is subscribed. */
  createSessionError: string | null;
  createSessionErrorRetryable: boolean;

  // Cancel orchestration
  cancelPrefill: (runId: string) => Promise<void>;
  endReconnectingRun: (runId: string) => Promise<void>;
  endingRunIds: string[];
}

export function usePrefillSignalR(options: UsePrefillSignalROptions): UsePrefillSignalRReturn {
  const {
    onSessionEnd,
    addLog,
    hubPath = '/steam-daemon',
    serviceId = 'steam',
    onAuthStateChanged,
    clearAllPrefillStorage
  } = options;
  const t = i18n.t.bind(i18n);
  // Resolved through t() at call time so log lines follow the active language.
  const { serviceNameKey, serviceBasePath, requiresLogin } = prefillServiceConfig(serviceId);

  // Connection refs
  const hubConnection = useRef<HubConnection | null>(null);
  const initializationAttempted = useRef(false);
  const connectInFlightRef = useRef<Promise<HubConnection | null> | null>(null);
  const connectGenerationRef = useRef(0);
  const cancelConnectRef = useRef<(() => void) | null>(null);
  const initGenerationRef = useRef(0);
  // False once the hook unmounts, so a connect still in flight stops its socket instead of keeping it.
  const mountedRef = useRef(true);
  // The connection whose session lookup the server answered: one it closes later is rebuilt, while
  // one it refused at connect gets the Retry box.
  const acceptedConnectionRef = useRef<HubConnection | null>(null);
  const rebuildTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const rebuildRef = useRef<() => void>(() => undefined);

  // Session ref for SignalR handlers
  const sessionRef = useRef<PrefillSessionDto | null>(null);

  const { notifyError } = useErrorHandler();

  // State
  const [session, setSession] = useState<PrefillSessionDto | null>(null);
  const [runs, setRuns] = useState<PrefillRun[]>([]);
  const [runErrors, setRunErrors] = useState<Record<string, string>>({});
  const runsRef = useRef<PrefillRun[]>([]);
  // Keyed by session id, so a read for the next session never joins or clears the last session's read.
  const runsRequestRef = useRef<Map<string, Promise<void>>>(new Map());
  const runsAgainRef = useRef(new Set<string>());
  const cancelRunsRef = useRef(new Set<string>());
  // Runs whose Cancel got no answer. Their text is over once a list of the server shows the cancel or
  // the run's end; the text an End left on the same run is not in here.
  const unansweredCancelsRef = useRef(new Set<string>());
  const clearSettledCancels = useCallback((listed: PrefillRun[]) => {
    const settled = listed.filter(
      (run) =>
        unansweredCancelsRef.current.has(run.runId) &&
        (run.cancelRequested || !isPrefillRunActive(run))
    );
    if (settled.length === 0) return;
    for (const run of settled) unansweredCancelsRef.current.delete(run.runId);
    setRunErrors((errors) => ({
      ...errors,
      ...Object.fromEntries(settled.map((run) => [run.runId, '']))
    }));
  }, []);
  const endingRunsRef = useRef(new Set<string>());
  const [endingRunIds, setEndingRunIds] = useState<string[]>([]);
  const pendingProgressRef = useRef(new Map<string, PrefillProgress>());
  const updateRuns = useCallback((incoming: PrefillRun[]) => {
    const currentSessionId = sessionRef.current?.id;
    runsRef.current = mergePrefillRuns(
      runsRef.current.filter((run) => run.sessionId === currentSessionId),
      incoming.filter((run) => run.sessionId === currentSessionId)
    );
    for (const progress of pendingProgressRef.current.values()) {
      runsRef.current = applyPrefillRunProgress(runsRef.current, progress);
      if (runsRef.current.some((run) => run.runId === progress.operationId))
        pendingProgressRef.current.delete(progress.operationId!);
    }
    setRuns(runsRef.current);
  }, []);
  useEffect(() => {
    runsRef.current = runsRef.current.filter((run) => run.sessionId === session?.id);
    setRuns(runsRef.current);
    setRunErrors({});
    cancelRunsRef.current.clear();
    unansweredCancelsRef.current.clear();
    endingRunsRef.current.clear();
    setEndingRunIds([]);
  }, [session?.id]);
  // Only a list the server sent runs this: the same runs merged again would undo a newer read.
  useEffect(() => {
    if (!session?.runs) return;
    clearSettledCancels(session.runs);
    updateRuns(session.runs);
  }, [session?.runs, clearSettledCancels, updateRuns]);
  const [isConnecting, setIsConnecting] = useState(false);
  // Reactive "the hub socket is up" flag, driven by the connection lifecycle below. Consumers
  // depend on it to re-run one-shot reads (e.g. the size estimate) once the socket returns.
  const [isConnected, setIsConnected] = useState(false);
  const [isCreating, setIsCreating] = useState(false);
  const [start, setStart] = useState<SessionStartResponse | null>(null);
  const [startResultLost, setStartResultLost] = useState(false);
  const startFollowingRef = useRef(false);
  const startGenerationRef = useRef(0);
  const startStopPollingRef = useRef(false);
  const startEmptyCountRef = useRef(0);
  const startTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const [isInitializing, setIsInitializing] = useState(true);
  const [hubConnectFailed, setHubConnectFailed] = useState(false);
  const [createSessionError, setCreateSessionError] = useState<string | null>(null);
  const [createSessionErrorRetryable, setCreateSessionErrorRetryable] = useState(true);
  const [timeRemaining, setTimeRemaining] = useState<number>(0);
  const [isLoggedIn, setIsLoggedIn] = useState(false);

  // Keep refs in sync
  useEffect(() => {
    sessionRef.current = session;
  }, [session]);

  // Drops a session the server has ended, whether it said so or no longer lists it for this page.
  const endSession = useCallback(() => {
    const key = getPrefillLoginKey(serviceId, sessionRef.current?.id ?? null);
    if (key !== null) resetPersistentLoginState(key);
    setSession(null);
    // Let go at once, so an event for the ended session that lands before the next draw is not
    // matched to it.
    sessionRef.current = null;
    setIsLoggedIn(false);
    clearAllPrefillStorage();
    onSessionEnd?.();
  }, [clearAllPrefillStorage, onSessionEnd, serviceId]);

  // Reads the session's run list and binds the live bar; called after subscribe, on reconnect and on
  // visibilitychange so the bar does not wait for the next broadcast tick. It is an HTTP read, so a
  // size estimate or a cache clear on the hub never holds up run-list refreshes.
  const rehydratePrefillProgress = useCallback(
    async (sessionId: string): Promise<void> => {
      if (supportsConcurrentPrefill(sessionRef.current) || runsRef.current.length > 0) {
        const inFlight = runsRequestRef.current.get(sessionId);
        if (inFlight) {
          runsAgainRef.current.add(sessionId);
          return inFlight;
        }
        const request = (async () => {
          try {
            do {
              runsAgainRef.current.delete(sessionId);
              try {
                // The hub client ends a silent connection after 30 s; a fetch has no limit, so without
                // this timeout a hung read keeps command buttons off and blocks later reads for this session.
                const response = await fetch(
                  `${API_BASE}/${serviceBasePath}/sessions/${sessionId}/runs`,
                  ApiService.getFetchOptions({ signal: AbortSignal.timeout(30000) })
                );
                const currentRuns = await ApiService.handleResponse<PrefillRun[]>(response);
                if (sessionRef.current?.id !== sessionId) return;
                runsRef.current = dropUnlistedFinishedRuns(runsRef.current, currentRuns);
                clearSettledCancels(currentRuns);
                updateRuns(currentRuns);
              } catch (error: unknown) {
                if (sessionRef.current?.id !== sessionId) return;
                updateRuns(
                  runsRef.current.map((run) =>
                    isPrefillRunActive(run) ? { ...run, recovering: true } : run
                  )
                );
                console.warn('Prefill run refresh:', getErrorMessage(error));
              }
            } while (runsAgainRef.current.has(sessionId));
          } finally {
            runsRequestRef.current.delete(sessionId);
          }
        })();
        runsRequestRef.current.set(sessionId, request);
        return request;
      }
    },
    [updateRuns, clearSettledCancels, serviceBasePath]
  );

  const refreshRuns = useCallback(async () => {
    const currentSession = sessionRef.current;
    if (currentSession) await rehydratePrefillProgress(currentSession.id);
  }, [rehydratePrefillProgress]);

  const applyRunProgress = useCallback(
    (progress: PrefillProgress) => {
      const existing = runsRef.current.find((run) => run.runId === progress.operationId);
      if (!existing) {
        const previous = pendingProgressRef.current.get(progress.operationId!);
        if (!previous || (progress.sequence ?? -1) > (previous.sequence ?? -1))
          pendingProgressRef.current.set(progress.operationId!, progress);
        void refreshRuns();
        return;
      }
      runsRef.current = applyPrefillRunProgress(runsRef.current, progress);
      setRuns(runsRef.current);
      if (['completed', 'failed', 'canceled'].includes(progress.state)) void refreshRuns();
    },
    [refreshRuns]
  );

  // Cancels one run: marks it canceling, sends the cancel, and reads the run list again.
  const cancelPrefill = useCallback(
    async (runId: string): Promise<void> => {
      const currentSession = sessionRef.current;
      if (!currentSession) return;

      const run = runsRef.current.find((item) => item.runId === runId);
      if (
        !run ||
        !isPrefillRunActive(run) ||
        cancelRunsRef.current.has(runId) ||
        run.cancelRequested
      )
        return;
      cancelRunsRef.current.add(runId);
      updateRuns([{ ...run, cancelRequested: true }]);
      try {
        await ApiService.cancelPrefillRun(currentSession.id, runId, serviceBasePath);
        unansweredCancelsRef.current.delete(runId);
        setRunErrors((errors) => ({ ...errors, [runId]: '' }));
        await refreshRuns();
      } catch (error: unknown) {
        if (sessionRef.current?.id !== currentSession.id) return;
        runsRef.current = runsRef.current.map((item) =>
          item.runId === runId ? { ...item, cancelRequested: false } : item
        );
        setRuns(runsRef.current);
        const unanswered = isUnansweredError(error);
        const text = unanswered
          ? t('common.errors.changeNoAnswer')
          : t('prefill.log.failedCancelPrefill');
        setRunErrors((errors) => ({ ...errors, [runId]: text }));
        console.warn('Prefill cancellation:', getErrorMessage(error));
        if (unanswered) {
          unansweredCancelsRef.current.add(runId);
          // The server may have accepted the cancel before the limit ended.
          void refreshRuns();
        } else unansweredCancelsRef.current.delete(runId);
      } finally {
        cancelRunsRef.current.delete(runId);
      }
    },
    [t, updateRuns, refreshRuns, serviceBasePath]
  );

  // Ends one run the server still shows reconnecting. It has its own ref, so a pending Cancel never
  // swallows the End click, and it runs after a recorded cancel.
  const endReconnectingRun = useCallback(
    async (runId: string): Promise<void> => {
      const currentSession = sessionRef.current;
      if (!currentSession) return;

      const run = runsRef.current.find((item) => item.runId === runId);
      if (!run || !isPrefillRunActive(run) || !run.recovering || endingRunsRef.current.has(runId))
        return;
      endingRunsRef.current.add(runId);
      setEndingRunIds([...endingRunsRef.current]);
      try {
        await ApiService.endReconnectingPrefillRun(currentSession.id, runId, serviceBasePath);
        unansweredCancelsRef.current.delete(runId);
        setRunErrors((errors) => ({ ...errors, [runId]: '' }));
        await refreshRuns();
      } catch (error: unknown) {
        if (sessionRef.current?.id !== currentSession.id) return;
        unansweredCancelsRef.current.delete(runId);
        const text = isUnansweredError(error)
          ? t('common.errors.changeNoAnswer')
          : t('prefill.log.failedEndRun');
        setRunErrors((errors) => ({ ...errors, [runId]: text }));
        console.warn('Prefill end:', getErrorMessage(error));
      } finally {
        endingRunsRef.current.delete(runId);
        setEndingRunIds([...endingRunsRef.current]);
      }
    },
    [t, refreshRuns, serviceBasePath]
  );

  const connectToHub = useCallback(
    async (timeoutMs?: number): Promise<HubConnection | null> => {
      // Serialize concurrent connection attempts - only one connection should be created
      if (connectInFlightRef.current) {
        if (timeoutMs === undefined) {
          return await connectInFlightRef.current;
        }
        try {
          return await waitWithTimeout(connectInFlightRef.current, 'Hub connect', timeoutMs);
        } catch {
          cancelConnectRef.current?.();
          return null;
        }
      }

      const myGeneration = ++connectGenerationRef.current;
      const connectPromise = (async (): Promise<HubConnection | null> => {
        // Reuse existing connection if already connected
        if (hubConnection.current?.state === 'Connected') {
          return hubConnection.current;
        }

        // Stop any existing connection before creating a new one. The ref is cleared first, because
        // stopping a reconnecting connection runs its close callback at once, which would read as the
        // server ending it.
        const previous = hubConnection.current;
        if (previous) {
          hubConnection.current = null;
          try {
            await previous.stop();
          } catch {
            // Ignore errors stopping old connection
          }
        }

        setIsConnecting(true);

        const connectionOptions =
          timeoutMs !== undefined
            ? { ...hubConnectionOptions, timeout: timeoutMs }
            : hubConnectionOptions;
        let connection: HubConnection | null = null;
        try {
          connection = new HubConnectionBuilder()
            .withUrl(`${SIGNALR_BASE}${hubPath}`, connectionOptions)
            // The default policy stops after four tries (~30s) and nothing here rebuilds a closed
            // connection, so a container restart left prefill progress dead until a page reload.
            // Always-visible rather than the main hub's page-visibility check: that check pauses
            // retries while the tab is hidden and relies on the visibility handler to reconnect,
            // and this hub's handler re-syncs an already-Connected socket instead of rebuilding one.
            .withAutomaticReconnect(new InfiniteBackoffRetryPolicy(() => true))
            // Information would write the address of each connect, with its token, to the console.
            .configureLogging(LogLevel.Warning)
            .build();
          const built = connection;
          cancelConnectRef.current = () => {
            if (connectGenerationRef.current !== myGeneration) return;
            connectGenerationRef.current += 1;
            connectInFlightRef.current = null;
            cancelConnectRef.current = null;
            setIsConnecting(false);
            built.stop().catch((error: unknown) => console.warn('Hub cleanup:', error));
          };

          // Register all event handlers
          registerPrefillEventHandlers(built, {
            applyRunProgress,
            addLog,
            // The held session keeps the newest state, so a page still loading never goes back to an older one.
            onAuthStateChanged: (authState) => {
              if (sessionRef.current) sessionRef.current = { ...sessionRef.current, authState };
              setSession((current) => current && { ...current, authState });
              onAuthStateChanged(authState);
            },
            setSession,
            setTimeRemaining,
            setIsLoggedIn,
            setCreateSessionError,
            endSession,
            sessionRef,
            serviceId,
            rehydratePrefillProgress
          });

          // Keep the reactive isConnected flag in step with the socket. These handlers are
          // additive to the ones registerPrefillEventHandlers registers, so both run.
          built.onreconnecting(() => {
            setIsConnected(false);
            updateRuns(
              runsRef.current.map((run) =>
                isPrefillRunActive(run) ? { ...run, recovering: true } : run
              )
            );
          });
          // While a start is followed, wait for GetStart to answer before clearing connectionLost.
          built.onreconnected(() => {
            if (!startFollowingRef.current) setIsConnected(true);
          });
          // Every stop the hook asks for clears the ref first, so a close of the current connection is
          // the server ending it, and that close forbids the client's own reconnect. A connection the
          // server accepted is built again after 10 s, the main hub's failed-start step, or sooner once
          // this window has read the browser's new session; one it refused at connect shows Retry.
          built.onclose(() => {
            if (!mountedRef.current || hubConnection.current !== built) return;
            setIsConnected(false);
            if (acceptedConnectionRef.current !== built) {
              if (rebuildTimerRef.current) {
                clearTimeout(rebuildTimerRef.current);
                rebuildTimerRef.current = null;
              }
              setHubConnectFailed(true);
              if (startFollowingRef.current) {
                initGenerationRef.current += 1;
                setIsInitializing(false);
                startGenerationRef.current += 1;
                startFollowingRef.current = false;
                startStopPollingRef.current = false;
                startEmptyCountRef.current = 0;
                if (startTimerRef.current !== null) {
                  clearTimeout(startTimerRef.current);
                  startTimerRef.current = null;
                }
                setStart(null);
                setIsCreating(false);
              }
              return;
            }
            // followStart already rebuilds on its own cadence while a start runs.
            if (startFollowingRef.current) return;
            if (rebuildTimerRef.current) clearTimeout(rebuildTimerRef.current);
            rebuildTimerRef.current = setTimeout(() => {
              rebuildTimerRef.current = null;
              rebuildRef.current();
            }, 10000);
          });

          const startPromise = built.start();
          // Observe a late rejection after timeout so Promise.race never emits an unhandled error.
          startPromise.catch(() => undefined);
          if (timeoutMs !== undefined) {
            await waitWithTimeout(startPromise, 'Hub connect', timeoutMs);
          } else {
            await startPromise;
          }
          if (!mountedRef.current || connectGenerationRef.current !== myGeneration) {
            if (connectGenerationRef.current === myGeneration) {
              built.stop().catch((error: unknown) => console.warn('Hub cleanup:', error));
            }
            return null;
          }
          cancelConnectRef.current = null;
          hubConnection.current = built;
          setIsConnecting(false);
          if (!startFollowingRef.current) setIsConnected(true);
          return built;
        } catch {
          if (connectGenerationRef.current !== myGeneration) {
            return null;
          }
          cancelConnectRef.current = null;
          connection?.stop().catch((error: unknown) => console.warn('Hub cleanup:', error));
          if (!startFollowingRef.current) setHubConnectFailed(true);
          setIsConnecting(false);
          setIsConnected(false);
          return null;
        }
      })();

      connectInFlightRef.current = connectPromise;
      const result = await connectPromise;
      if (connectGenerationRef.current === myGeneration) {
        connectInFlightRef.current = null;
        cancelConnectRef.current = null;
      }
      return result;
    },
    [
      addLog,
      onAuthStateChanged,
      endSession,
      serviceId,
      hubPath,
      rehydratePrefillProgress,
      applyRunProgress,
      updateRuns
    ]
  );

  const stopStartTracking = useCallback(() => {
    startGenerationRef.current += 1;
    startFollowingRef.current = false;
    startStopPollingRef.current = false;
    startEmptyCountRef.current = 0;
    if (startTimerRef.current !== null) {
      clearTimeout(startTimerRef.current);
      startTimerRef.current = null;
    }
    setStart(null);
  }, []);

  const takeCreatedSession = useCallback(
    async (createdSession: PrefillSessionDto, connection: HubConnection, generation?: number) => {
      if (generation !== undefined && startGenerationRef.current !== generation) return;
      stopStartTracking();
      setStartResultLost(false);
      setHubConnectFailed(false);
      setIsConnected(true);
      acceptedConnectionRef.current = connection;
      // Held at once, so an event for it that lands before the next draw is matched to it.
      setSession(createdSession);
      sessionRef.current = createdSession;
      setTimeRemaining(
        Math.max(0, Math.floor((Date.parse(createdSession.expiresAt) - Date.now()) / 1000))
      );

      setIsLoggedIn(createdSession.authState === 'Authenticated');

      // A new session of a service without a login also starts authenticated, so only a sign-in
      // tells that the session was there before.
      const isExistingSession = requiresLogin && createdSession.authState === 'Authenticated';
      if (isExistingSession) {
        addLog(
          'success',
          t('prefill.log.connectedExistingSession'),
          t('prefill.log.containerDetail', { name: createdSession.containerName })
        );
        addLog('info', t('prefill.log.alreadyLoggedIn', { service: t(serviceNameKey) }));
      } else {
        addLog(
          'success',
          t('prefill.log.sessionCreated'),
          t('prefill.log.containerDetail', { name: createdSession.containerName })
        );
        if (requiresLogin) {
          addLog('info', t('prefill.log.loginBeforePrefill', { service: t(serviceNameKey) }));
        }
      }
      // An existing session handed back after its expiry gets no "expires in" line.
      const secondsLeft = Math.floor((Date.parse(createdSession.expiresAt) - Date.now()) / 1000);
      if (secondsLeft > 0) {
        addLog(
          'info',
          t('prefill.log.sessionExpiresIn', { time: formatTimeRemaining(secondsLeft) })
        );
      }

      try {
        await invokeWithin(
          connection,
          'SubscribeToSessionAsync',
          [createdSession.id],
          START_CALL_TIMEOUT_MS
        );
      } finally {
        setIsCreating(false);
      }
    },
    [stopStartTracking, addLog, requiresLogin, serviceNameKey, t]
  );

  const followStart = useCallback(
    async (generation: number) => {
      let lastNewsAt = Date.now();
      let nextRebuildAt = lastNewsAt + START_REBUILD_SILENCE_MS;
      let unansweredCount = 0;

      const wait = (ms: number) =>
        new Promise<void>((resolve) => {
          if (startTimerRef.current !== null) clearTimeout(startTimerRef.current);
          startTimerRef.current = setTimeout(() => {
            startTimerRef.current = null;
            resolve();
          }, ms);
        });

      const isCurrent = () =>
        mountedRef.current &&
        startFollowingRef.current &&
        startGenerationRef.current === generation;

      const remainingTimeout = (wokePastGiveUp: boolean): number => {
        if (wokePastGiveUp) return START_CALL_TIMEOUT_MS;
        return Math.max(
          0,
          Math.min(START_CALL_TIMEOUT_MS, lastNewsAt + START_GIVE_UP_SILENCE_MS - Date.now())
        );
      };

      const giveUp = () => {
        if (rebuildTimerRef.current) {
          clearTimeout(rebuildTimerRef.current);
          rebuildTimerRef.current = null;
        }
        cancelConnectRef.current?.();
        initGenerationRef.current += 1;
        setIsInitializing(false);
        stopStartTracking();
        setHubConnectFailed(true);
        setIsCreating(false);
      };

      const rebuildNow = async (timeoutMs: number): Promise<HubConnection | null> => {
        if (rebuildTimerRef.current) {
          clearTimeout(rebuildTimerRef.current);
          rebuildTimerRef.current = null;
        }
        const old = hubConnection.current;
        if (old) {
          // Clear the ref first so connectToHub does not wait on the silent socket's stop.
          hubConnection.current = null;
          setIsConnected(false);
          old.stop().catch((error: unknown) => console.warn('Hub cleanup:', error));
        }
        nextRebuildAt = Date.now() + START_REBUILD_SILENCE_MS;
        return await connectToHub(timeoutMs);
      };

      while (isCurrent()) {
        const waitStartedAt = Date.now();
        await wait(START_POLL_INTERVAL_MS);
        if (!isCurrent()) return;

        if (startStopPollingRef.current) {
          continue;
        }

        const nowBeforeAsk = Date.now();
        // A phone suspend jumps past the 3 s timer; normal silence arriving at 120 s gives up immediately.
        const wokePastGiveUp =
          nowBeforeAsk - waitStartedAt > START_POLL_INTERVAL_MS * 2 &&
          nowBeforeAsk - lastNewsAt >= START_GIVE_UP_SILENCE_MS;

        let connection = hubConnection.current;
        if (!connection || connection.state !== HubConnectionState.Connected) {
          if (!connection || connection.state !== 'Reconnecting' || nowBeforeAsk >= nextRebuildAt) {
            const connectTimeoutMs = remainingTimeout(wokePastGiveUp);
            if (!wokePastGiveUp && connectTimeoutMs <= 0) {
              giveUp();
              return;
            }
            connection = await rebuildNow(connectTimeoutMs);
            if (!isCurrent()) return;
            if (!connection || connection.state !== HubConnectionState.Connected) {
              if (wokePastGiveUp || Date.now() - lastNewsAt >= START_GIVE_UP_SILENCE_MS) {
                giveUp();
                return;
              }
              continue;
            }
          } else {
            continue;
          }
        }

        const callTimeoutMs = remainingTimeout(wokePastGiveUp);
        if (!wokePastGiveUp && callTimeoutMs <= 0) {
          giveUp();
          return;
        }

        try {
          const answer = await invokeWithin<SessionStartResponse | undefined>(
            connection,
            'GetStart',
            [],
            callTimeoutMs
          );
          if (!isCurrent()) return;
          setHubConnectFailed(false);
          setIsConnected(true);
          acceptedConnectionRef.current = connection;
          if (startStopPollingRef.current) continue;

          const now = Date.now();
          nextRebuildAt = now + START_REBUILD_SILENCE_MS;

          if (answer?.session) {
            await takeCreatedSession(answer.session, connection, generation).catch(() => {
              if (
                mountedRef.current &&
                hubConnection.current === connection &&
                connection.state === HubConnectionState.Connected
              ) {
                rebuildRef.current();
              }
            });
            return;
          }
          if (answer?.step) {
            lastNewsAt = now;
            unansweredCount = 0;
            startEmptyCountRef.current = 0;
            setStart(answer);
            continue;
          }

          startEmptyCountRef.current += 1;
          if (startEmptyCountRef.current >= 2) {
            stopStartTracking();
            setStartResultLost(true);
            setIsCreating(false);
            return;
          }
        } catch {
          if (!isCurrent()) return;
          if (startStopPollingRef.current) continue;
          unansweredCount += 1;
          // One slow or missed poll does not claim the connection dropped; two in a row do.
          if (unansweredCount >= 2) {
            setIsConnected(false);
          }
          const now = Date.now();
          if (wokePastGiveUp || now - lastNewsAt >= START_GIVE_UP_SILENCE_MS) {
            giveUp();
            return;
          }
          if (now >= nextRebuildAt) {
            await rebuildNow(remainingTimeout(false));
          }
        }
      }
    },
    [connectToHub, stopStartTracking, takeCreatedSession]
  );

  const initializeSession = useCallback(async () => {
    if (initializationAttempted.current) return;
    initializationAttempted.current = true;
    const initGeneration = ++initGenerationRef.current;
    const isInitCurrent = () => initGenerationRef.current === initGeneration;
    // A connection box already on screen stays until the hub answers, so a Retry keeps its box.
    setIsInitializing(true);

    // Declared outside the try so the catch can read the state of the connection that failed.
    let connection: HubConnection | null = null;
    try {
      connection = await connectToHub();
      if (!isInitCurrent()) return;
      if (!connection) {
        setIsInitializing(false);
        return;
      }

      // Adoption of an already-running server session runs once on mount. A transient hub hiccup
      // here (common on mobile, where the socket has just come up) used to be swallowed silently,
      // permanently missing an existing active session until the page was reloaded. Retry the
      // lookup a bounded number of times on a THROW (never on a legitimately empty result, so a
      // user with no session still reaches the home page immediately) before giving up.
      let existingSessions: PrefillSessionDto[] | undefined;
      for (let attempt = 0; ; attempt++) {
        try {
          existingSessions = await invokeWithin<PrefillSessionDto[]>(
            connection,
            'GetMySessions',
            [],
            START_CALL_TIMEOUT_MS
          );
          break;
        } catch (err) {
          if (!isInitCurrent()) return;
          // Retry through a transient outage regardless of state: a mobile hiccup flips the
          // socket to 'Reconnecting' (invoking then throws), and withAutomaticReconnect usually
          // restores it within this window - so back off and try again rather than bailing on the
          // non-Connected state, which used to permanently miss an existing session.
          if (attempt >= 4) throw err;
          await new Promise((resolve) => setTimeout(resolve, 500 * (attempt + 1)));
          if (!isInitCurrent()) return;
        }
      }
      if (!isInitCurrent()) return;
      setHubConnectFailed(false);
      setIsConnected(true);
      acceptedConnectionRef.current = connection;
      const activeSession = existingSessions.find((s) => s.status === 'Active');

      if (activeSession) {
        startStopPollingRef.current = true;
        addLog(
          'info',
          t('prefill.log.reconnectingExistingSession'),
          t('prefill.log.sessionDetail', { id: activeSession.id })
        );
        const heldBefore = sessionRef.current;
        await invokeWithin(
          connection,
          'SubscribeToSessionAsync',
          [activeSession.id],
          START_CALL_TIMEOUT_MS
        );
        if (!isInitCurrent()) return;

        // The server sends the session as it is now before it answers the subscribe, and a sign-in state can
        // follow it. Both are newer than the listed session, so they stay.
        const pushed = sessionRef.current;
        const adopted =
          pushed && pushed !== heldBefore && pushed.id === activeSession.id
            ? pushed
            : activeSession;
        if (adopted === activeSession) {
          setSession(activeSession);
          sessionRef.current = activeSession;
          setTimeRemaining(
            Math.max(0, Math.floor((Date.parse(activeSession.expiresAt) - Date.now()) / 1000))
          );
          setIsLoggedIn(activeSession.authState === 'Authenticated');
        }
        if (startFollowingRef.current) {
          stopStartTracking();
          setIsCreating(false);
        }

        // Server truth: a prefill is already running on the daemon. Seed the runs the session
        // carries, then read the run list. This is what fixes the "already-running prefill shows
        // no bar / no cancel" core bug.
        if (supportsConcurrentPrefill(adopted)) {
          updateRuns(adopted.runs ?? []);
          await rehydratePrefillProgress(adopted.id);
          return;
        }

        addLog(
          'success',
          t('prefill.log.reconnectedExistingSession'),
          t('prefill.log.containerDetail', { name: adopted.containerName })
        );
        // A session with no time left gets no "expires in" line; the expired panel says it.
        const secondsLeft = Math.floor((Date.parse(adopted.expiresAt) - Date.now()) / 1000);
        if (secondsLeft > 0) {
          addLog(
            'info',
            t('prefill.log.sessionExpiresIn', { time: formatTimeRemaining(secondsLeft) })
          );
        }

        // A service without a login gets no line about one.
        if (requiresLogin && adopted.authState === 'Authenticated') {
          addLog('info', t('prefill.log.alreadyLoggedIn', { service: t(serviceNameKey) }));
        } else if (requiresLogin) {
          addLog('info', t('prefill.log.loginPrompt', { service: t(serviceNameKey) }));
        }
      } else if (
        sessionRef.current &&
        !existingSessions.some((entry: PrefillSessionDto) => entry.id === sessionRef.current?.id)
      ) {
        // A rebuild after the server closed the socket: only a server that no longer lists the
        // session this page holds has ended it.
        addLog('warning', t('prefill.log.sessionEndedOnServer'));
        endSession();
      } else if (!sessionRef.current) {
        let startAnswer: SessionStartResponse | undefined;
        let startCheckFailed = false;
        try {
          startAnswer = await invokeWithin<SessionStartResponse | undefined>(
            connection,
            'GetStart',
            [],
            START_CALL_TIMEOUT_MS
          );
        } catch {
          startCheckFailed = true;
        }
        if (!isInitCurrent()) return;
        if (startAnswer?.session) {
          await takeCreatedSession(startAnswer.session, connection);
          return;
        }
        if (startAnswer?.step) {
          setStart(startAnswer);
          setIsCreating(true);
          if (!startFollowingRef.current) {
            const generation = ++startGenerationRef.current;
            startFollowingRef.current = true;
            startStopPollingRef.current = false;
            startEmptyCountRef.current = 0;
            void followStart(generation);
          }
          return;
        }
        if (!startCheckFailed && !startFollowingRef.current) {
          // No active session found and no start runs: check for stale storage data from a
          // previous session. This happens when the server was stopped/restarted and cleared sessions.
          const hasStaleStorage =
            sessionStore.getItem(STORAGE_KEYS.PREFILL_SESSION_ID) ||
            sessionStore.getItem('prefill_activity_log');
          if (hasStaleStorage) {
            clearAllPrefillStorage();
          }
        }
      } else {
        // The held session ended in an error or was terminated while the socket was down, so the
        // push saying so never came: the page shows it with its listed status and keeps its
        // Activity Log.
        const heldSession = existingSessions.find((s) => s.id === sessionRef.current?.id);
        if (heldSession) {
          // A session that is not Active runs nothing, so a run still shown as running ended with
          // it; the runs the session lists merge in when it is set
          runsRef.current = runsRef.current.filter((run: PrefillRun) => !isPrefillRunActive(run));
          setRuns(runsRef.current);
          setSession(heldSession);
          sessionRef.current = heldSession;
          setIsLoggedIn(heldSession.authState === 'Authenticated');
        }
      }
    } catch (err) {
      if (!isInitCurrent()) return;
      // Background session-reconciliation on mount/reconnect - a hub-closed/access-denied scenario
      // is expected and stays silent. A genuine failure means a running session may have been
      // missed, so it shows the connection box with Retry instead of empty platform cards. A close
      // (unmount or reconnect stops the hub mid-invoke) leaves the connection no longer Connected.
      const isExpectedHubClose =
        connection !== null && connection.state !== HubConnectionState.Connected;
      if (isExpectedHubClose) {
        if (startFollowingRef.current) {
          startStopPollingRef.current = false;
        }
      } else {
        console.error('[usePrefillSignalR] Failed to initialize session:', getErrorMessage(err));
        setHubConnectFailed(true);
        if (startFollowingRef.current) {
          stopStartTracking();
          setIsCreating(false);
        }
      }
    } finally {
      if (isInitCurrent()) {
        setIsInitializing(false);
      }
    }
  }, [
    connectToHub,
    addLog,
    clearAllPrefillStorage,
    endSession,
    requiresLogin,
    serviceNameKey,
    t,
    rehydratePrefillProgress,
    updateRuns,
    stopStartTracking,
    takeCreatedSession,
    followStart
  ]);

  // Retry reconnects and adopts a running session, the same as the first mount.
  const retryConnection = useCallback(() => {
    initializationAttempted.current = false;
    return initializeSession();
  }, [initializeSession]);
  rebuildRef.current = () => void retryConnection();

  // The window event AuthContext fires once this window has read its session: a rebuild still
  // waiting on its timer starts now, with the cookie that read carried.
  useEffect(() => {
    const handleAuthSessionUpdated = () => {
      if (rebuildTimerRef.current === null) return;
      clearTimeout(rebuildTimerRef.current);
      rebuildTimerRef.current = null;
      void retryConnection();
    };
    window.addEventListener(APP_EVENTS.AUTH_SESSION_UPDATED, handleAuthSessionUpdated);
    return () =>
      window.removeEventListener(APP_EVENTS.AUTH_SESSION_UPDATED, handleAuthSessionUpdated);
  }, [retryConnection]);

  const createSession = useCallback(
    async (clearLogs: () => void) => {
      // The hub call below does not pass ApiService, which refuses every other change.
      if (ApiService.mockMode) return;
      setIsCreating(true);
      setHubConnectFailed(false);
      setCreateSessionError(null);
      setCreateSessionErrorRetryable(true);
      setStartResultLost(false);
      setStart(null);
      clearLogs();

      // Declared outside the try so the catch can read the state of the connection that failed.
      let connection: HubConnection | null = null;
      let generation: number | undefined;
      try {
        connection = hubConnection.current;
        if (!connection || connection.state !== 'Connected') {
          connection = await connectToHub();
        }

        if (!connection) {
          // connectToHub's failure already shows the connection box with Retry, the one notice for it.
          setIsCreating(false);
          return;
        }

        addLog('info', t('prefill.log.creatingSession'));
        generation = ++startGenerationRef.current;
        startFollowingRef.current = true;
        startStopPollingRef.current = false;
        startEmptyCountRef.current = 0;
        setStart({ step: 'Preparing', downloadedBytes: null, session: null });
        void followStart(generation);

        const created = await connection.invoke<CreateSessionResult>('OpenSessionAsync');
        if (startGenerationRef.current !== generation) return;
        // The server answered, a refusal included, so a later close of this connection is rebuilt.
        acceptedConnectionRef.current = connection;
        if (created.stageKey !== null) {
          stopStartTracking();
          // A refused create carries its reason as a key and values; the text is built from the key here.
          const refusal = t(created.stageKey, created.context ?? {});
          setCreateSessionError(refusal);
          setCreateSessionErrorRetryable(!NON_RETRYABLE_CREATE_STAGE_KEYS.has(created.stageKey));
          addLog('error', refusal);
          setIsCreating(false);
          return;
        }
        await takeCreatedSession(created.session, connection, generation);
      } catch (err) {
        if (generation !== undefined && startGenerationRef.current !== generation) return;
        // A dropped hub is not a failed create: the card stays while the loop checks and rebuilds,
        // and the reconnecting line in the log already reports the drop.
        if (connection !== null && connection.state !== HubConnectionState.Connected) {
          return;
        }
        stopStartTracking();
        const failure = t('prefill.errors.failedCreateSession');
        setCreateSessionError(failure);
        setCreateSessionErrorRetryable(true);
        notifyError(failure, err);
        addLog('error', failure);
        setIsCreating(false);
      }
    },
    [connectToHub, addLog, t, notifyError, followStart, stopStartTracking, takeCreatedSession]
  );

  // Initialize on mount, cleanup on unmount
  useEffect(() => {
    initializeSession();

    return () => {
      mountedRef.current = false;
      cancelConnectRef.current?.();
      initGenerationRef.current += 1;
      startGenerationRef.current += 1;
      startFollowingRef.current = false;
      // An answer that arrives after leaving the page must not clear the stored log of the next session.
      sessionRef.current = null;
      if (startTimerRef.current !== null) {
        clearTimeout(startTimerRef.current);
        startTimerRef.current = null;
      }
      if (rebuildTimerRef.current) clearTimeout(rebuildTimerRef.current);
      if (hubConnection.current) {
        hubConnection.current.stop().catch((error: unknown) => console.warn('Hub cleanup:', error));
        hubConnection.current = null;
      }
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // If the socket genuinely reconnects and we still never adopted a server session (the initial
  // GetMySessions lost the race on a flaky mobile connect and its bounded retries gave up),
  // re-run adoption now that the hub is healthy. Fires once per connect, and does nothing unless
  // adoption never completed. An already-adopted session is reconciled by the onreconnected
  // handler, so this only acts when there is no current session and initialization is not already
  // in flight.
  useReconnectRefetch(isConnected, () => {
    if (!sessionRef.current && !isInitializing && !startFollowingRef.current) {
      initializationAttempted.current = false;
      void initializeSession();
    }
  });

  // Re-sync when the tab becomes visible again (handles backgrounded tab / mobile suspend where
  // the socket stays nominally alive so onreconnected never fires). Mirrors the visibilitychange
  // pattern in SpeedContext/SignalRContext: re-subscribe, then re-read the run list. Small delay
  // lets any pending SignalR reconnect settle first.
  useEffect(() => {
    // V8: track the inner 500ms timeout so it can be cleared on unmount (and on re-fire) — without
    // this a post-unmount callback could invoke hub methods / setState after teardown.
    let visibilityTimeoutId: ReturnType<typeof setTimeout> | null = null;

    const handleVisibilityChange = () => {
      if (document.hidden) return;
      const connection = hubConnection.current;
      const currentSession = sessionRef.current;
      if (!connection || connection.state !== 'Connected' || !currentSession) return;

      if (visibilityTimeoutId !== null) {
        clearTimeout(visibilityTimeoutId);
      }
      visibilityTimeoutId = setTimeout(() => {
        visibilityTimeoutId = null;
        const conn = hubConnection.current;
        const sess = sessionRef.current;
        if (!conn || conn.state !== 'Connected' || !sess) return;
        void (async () => {
          try {
            await conn.invoke('SubscribeToSessionAsync', sess.id);
          } catch {
            // A failed or slow reply does not end the session; only a server that no longer lists it has
            // ended it. A session it still lists is subscribed once more, because run events go only to
            // subscribers.
            if (conn.state !== 'Connected') return;
            try {
              const listed = await conn.invoke<PrefillSessionDto[]>('GetMySessions');
              if (!listed.some((entry: PrefillSessionDto) => entry.id === sess.id)) {
                addLog('warning', t('prefill.log.sessionEndedOnServer'));
                endSession();
                return;
              }
              await conn.invoke('SubscribeToSessionAsync', sess.id);
            } catch {
              // The next reconnect or visibility change tries again.
              return;
            }
          }
          try {
            await rehydratePrefillProgress(sess.id);
          } catch {
            // Non-critical: next live tick will resync.
          }
        })();
      }, 500);
    };

    document.addEventListener('visibilitychange', handleVisibilityChange);
    return () => {
      document.removeEventListener('visibilitychange', handleVisibilityChange);
      if (visibilityTimeoutId !== null) {
        clearTimeout(visibilityTimeoutId);
        visibilityTimeoutId = null;
      }
    };
  }, [rehydratePrefillProgress, t, addLog, endSession]);

  return {
    runs,
    runErrors,
    canStart:
      !!session &&
      isConnected &&
      canStartPrefill({
        ...session,
        runs,
        activeRunCount:
          runs.length > 0 ? runs.filter(isPrefillRunActive).length : session.activeRunCount
      }),
    refreshRuns,
    // Connection
    hubConnection,
    isConnecting,
    isConnected,
    hubConnectFailed,
    retryConnection,

    // Session
    session,
    setSession,
    sessionRef,
    endSession,
    timeRemaining,
    setTimeRemaining,
    isLoggedIn,
    setIsLoggedIn,
    isInitializing,
    isCreating,
    start,
    startResultLost,

    // Progress
    isPrefillActive: runs.some(isPrefillRunActive),

    // Session management
    createSession,

    // Error
    createSessionError,
    createSessionErrorRetryable,

    // Cancel orchestration
    cancelPrefill,
    endReconnectingRun,
    endingRunIds
  };
}
