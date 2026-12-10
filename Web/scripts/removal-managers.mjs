import assert from 'node:assert/strict';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, inert, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileTree, make, operationBusyFor } from './transpile-module.mjs';

/**
 * The bindings the Corruption and Log Removal managers are drawn with in a test, and the timers
 * their pending hook arms, held until the test fires them.
 */

const OPTIMISTIC_PENDING = 'src/hooks/useOptimisticPending.ts';
const CORRUPTION_MANAGER = 'src/components/features/management/cache/CorruptionManager.tsx';
const LOG_REMOVAL = 'src/components/features/management/log-processing/LogRemovalManager.tsx';

const { projectCorruptionCounts } = await import(
  await compileTree('../src/components/features/management/cache/corruptionCountProjection.ts')
);
const corruptionValidation = await import(
  await compileTree('../src/components/features/management/cache/corruptionContractValidation.ts')
);

const t = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);

/**
 * Timers the pending hook arms, held until the test fires them: all at once, or each one whose
 * delay is at most `elapsed` milliseconds, in the order they come due.
 */
export const heldTimers = () => {
  const held = new Map();
  let next = 1;
  return {
    setTimeout: (callback, delay = 0) => {
      const id = next++;
      held.set(id, { callback, delay });
      return id;
    },
    clearTimeout: (id) => held.delete(id),
    fireAll: () => {
      const timers = [...held.values()];
      held.clear();
      timers.forEach(({ callback }) => callback());
    },
    fireDueBy: (elapsed) => {
      const due = [...held.entries()]
        .filter(([, { delay }]) => delay <= elapsed)
        .sort(([, a], [, b]) => a.delay - b.delay);
      due.forEach(([id]) => held.delete(id));
      due.forEach(([, { callback }]) => callback());
      return due.length;
    }
  };
};

export const bindingsOn = (hooks, timers) => ({
  React: { ...React, ...hooks },
  ...hooks,
  failedAttempt,
  useHeldValue: (value) => value,
  useSelectionSet: make('src/hooks/useSelectionSet.ts', 'useSelectionSet', hooks),
  useOptimisticPending: make(OPTIMISTIC_PENDING, 'useOptimisticPending', {
    ...hooks,
    setTimeout: timers.setTimeout,
    clearTimeout: timers.clearTimeout
  }),
  useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
  useTranslation: () => ({ t }),
  getErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
  isAbortError: (error) => error?.name === 'AbortError',
  formatCount: String,
  formatServiceLabel: (service) => service,
  getNginxReopenGate: () => ({ available: true, reason: '' }),
  useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
  useConfig: () => ({
    config: {
      dataSources: [{ name: 'alpha', cachePath: '/cache', logsPath: '/logs', enabled: true }]
    }
  }),
  useDirectoryPermissionsContext: () => ({
    logsReadOnly: false,
    cacheReadOnly: false,
    logsExist: true,
    cacheExist: true,
    checkingPermissions: false
  }),
  useOperationBusy: () => false,
  useReconnectRefetch: () => undefined,
  useAccordionGroupItem: () => undefined,
  useSectionExpanded: () => [true, () => undefined],
  AccordionSection: inert('AccordionSection')
});

/**
 * CorruptionManager on `hooks` and `timers` with the stand-ins every Corruption page test draws it
 * with; `bindings` give each test's `ApiService`, `fetch` and hooks, and replace any stand-in.
 */
export const corruptionManagerOn = (hooks, timers, bindings) =>
  make(
    CORRUPTION_MANAGER,
    'CorruptionManager',
    withStubs(CORRUPTION_MANAGER, {
      ...bindingsOn(hooks, timers),
      ...corruptionValidation,
      projectCorruptionCounts,
      rowToggleHandlers: () => ({}),
      sessionStore: { getItem: () => 'true', setItem: () => undefined },
      useNotifications: () => ({
        runs: [],
        addNotification: () => undefined,
        isAnyRemovalRunning: false
      }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useNotifySuccess: () => ({ notifySuccess: () => undefined }),
      useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
      useCacheScanBlocked: () => ({ blocked: false, reason: '' }),
      useFormattedDateTime: () => '2026-11-28',
      useRepairEnd: () => undefined,
      ...bindings
    })
  );

/** The last results the Corruption card reads: a repeated-miss scan. */
export const cachedCorruptionScan = {
  hasCachedResults: true,
  contractVersion: 4,
  scanId: '11111111-2222-4333-8444-555555555555',
  detectionMethod: 'repeated_miss',
  settings: { threshold: 3, lookbackDays: 30 },
  detectionCounts: { repeated_miss: 6 },
  corruptionCounts: { steam: 4, epic: 2 },
  totalServicesWithCorruption: 2,
  totalCorruptedChunks: 6,
  lastDetectionTime: '2026-11-28T00:00:00Z'
};

/**
 * The Corruption card drawn over `runs`, with the shipped `useOperationBusy` and a repeated-miss scan as its last
 * results, once its reads have settled; returns every element of the drawn tree. `bindings` replace any of its
 * stand-ins, as `corruptionManagerOn`'s do.
 */
export const drawCorruptionCard = async (runs, bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    useNotifications: () => ({
      runs,
      isAnyRemovalRunning: false,
      addNotification: () => undefined
    }),
    useOperationBusy: (options) => operationBusyFor(options, runs),
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    API_BASE: '/api',
    ApiService: {
      getCachedCorruptionDetection: async () => cachedCorruptionScan,
      getFetchOptions: (options) => options ?? {}
    },
    ...bindings
  });
  const render = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  try {
    render();
    for (let step = 0; step < 6; step += 1) {
      await turns(1);
      render();
    }
    return elementsIn(render(), () => undefined);
  } finally {
    unmount();
  }
};

/** The scan spinner in a drawn tree's `elements`. */
export const spinnerIn = (elements) =>
  elements.find(
    (element) => element.type?.name === 'LoadingState' && element.props.variant === 'spinner'
  );

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';

/**
 * GameCacheDetector on `hooks` with the stand-ins every game detection card test draws it with; `bindings` give each
 * test's cached detection read (`ApiService` and `loadCachedDetectionSnapshot`), `useSignalR`, `useNotifications`
 * and timers, and replace any stand-in.
 */
export const detectorOn = (hooks, bindings) =>
  make(DETECTOR, 'GameCacheDetector', {
    ...withStubs(DETECTOR, {}),
    globalThis: {
      addEventListener: () => undefined,
      removeEventListener: () => undefined
    },
    APP_EVENTS: { OPEN_REMOVE_FOR_TARGET: 'open-remove-for-target' },
    readRemoveJump: () => null,
    clearRemoveJump: () => undefined,
    getNginxReopenGate: () => ({ available: true }),
    React: { ...React, ...hooks },
    ...hooks,
    CACHED_DETECTION_RELOAD_DELAY_MS: 10,
    LOADED_RESULTS_SESSION_KEY: 'loaded-results',
    useTranslation: () => ({ t: (key) => key }),
    useAuth: () => ({ isAdmin: true, authMode: 'authenticated' }),
    useMockMode: () => ({ mockMode: false }),
    useSetupStatus: () => ({
      setupStatus: { hasProcessedLogs: true },
      isSetupStatusKnown: true,
      isLoading: false,
      refreshSetupStatus: () => undefined
    }),
    useDirectoryPermissionsContext: () => ({
      cacheReadOnly: false,
      logsReadOnly: false,
      cacheDiskFull: false,
      logsDiskFull: false,
      cacheExist: true,
      logsExist: true,
      checkingPermissions: false
    }),
    useInvalidateImages: () => () => undefined,
    useSectionExpanded: () => [true, () => undefined],
    useBulkRemoval: () => ({
      runCacheRemoval: async () => undefined
    }),
    useSelectionSet: () => ({
      isSelected: () => false,
      toggle: () => undefined,
      clear: () => undefined,
      selectAll: () => undefined,
      selected: new Set(),
      selectedIds: new Set(),
      count: 0
    }),
    useCacheScanBlocked: () => ({ blocked: false, reason: null }),
    useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
    isCardDiskActionBlocked: () => false,
    getNginxReopenGateForEntities: () => ({ blocked: false }),
    useSteamWebApiStatus: () => ({ status: { isFullyOperational: true } }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useConfig: () => ({ config: { dataSources: [] } }),
    useFormattedDateTime: () => '',
    useReconnectRefetch: () => undefined,
    useScheduledRemovalRefresh: (fn) => fn,
    sessionStore: { getItem: () => null, setItem: () => undefined, removeItem: () => undefined },
    getActiveGames: (items) => items,
    getActiveServices: (items) => items,
    getErrorMessage: (err) => String(err),
    isSkippedRun: () => false,
    failedResetIncludes: () => false,
    ...bindings
  });

/**
 * LogRemovalManager on `hooks` and `timers` with the stand-ins every Log Removal card test draws it
 * with (no run listed, no batch running); `bindings` give each test's `ApiService` and hooks, and
 * replace any stand-in.
 */
export const logRemovalManagerOn = (hooks, timers, bindings) =>
  make(
    LOG_REMOVAL,
    'LogRemovalManager',
    withStubs(LOG_REMOVAL, {
      ...bindingsOn(hooks, timers),
      REMOVAL_TYPES: [],
      NOTIFICATION_TITLE_KEYS: {},
      useNotifications: () => ({
        runs: [],
        isAnyRemovalRunning: false,
        addNotification: () => undefined
      }),
      useBulkRemoval: () => ({ runLogRemoval: async () => undefined, isLogRemovalRunning: false }),
      ...bindings
    })
  );

/** The Log Removal card drawn once its counts read answers with `rows`; returns the drawn tree. */
export const drawLogRemoval = async (rows) => {
  const { hooks, draw, unmount } = hookStore();
  const Manager = logRemovalManagerOn(hooks, heldTimers(), {
    ApiService: { getServiceLogCountsByDatasource: async () => rows }
  });
  const render = () =>
    draw(() => Manager({ authMode: 'authenticated', mockMode: false, onError: () => undefined }));
  try {
    render();
    await turns(4);
    return render();
  } finally {
    unmount();
  }
};

/** A removal request held until the test answers it; `calls` counts the requests sent. */
export const heldRequest = () => {
  const request = { calls: 0, answer: deferred() };
  request.send = () => {
    request.calls += 1;
    return request.answer.promise;
  };
  return request;
};

const REMOVE_ALL_RUN = '/cache/corruption/remove-all/remove-all-run';
export const REMOVING = 'management.corruption.removing';

const ended = { ok: true, status: 200, json: async () => ({ running: false }) };

/**
 * The Corruption page with a cached scan, whose reads of the Remove All run answer `failedRead()`
 * first and "ended" after that; `page.reads` counts them and `page.isConnected` drives the socket.
 */
export const mountCorruptionPage = (failedRead) => {
  const { hooks, draw, unmount } = hookStore();
  const timers = heldTimers();
  const page = { isConnected: true, reads: 0 };
  const fetchRun = async (url) => {
    assert.ok(String(url).endsWith(REMOVE_ALL_RUN), `unexpected read of ${url}`);
    page.reads += 1;
    return page.reads === 1 ? failedRead() : ended;
  };
  const Manager = corruptionManagerOn(hooks, timers, {
    fetch: fetchRun,
    setTimeout: timers.setTimeout,
    clearTimeout: timers.clearTimeout,
    API_BASE: '/api',
    useSignalR: () => ({
      on: () => undefined,
      off: () => undefined,
      isConnected: page.isConnected
    }),
    useReconnectRefetch: make('src/hooks/useReconnectRefetch.ts', 'useReconnectRefetch', hooks),
    useTimeoutCallback: make('src/hooks/useTimeoutCallback.ts', 'useTimeoutCallback', {
      ...hooks,
      setTimeout: timers.setTimeout,
      clearTimeout: timers.clearTimeout
    }),
    ApiService: {
      getCachedCorruptionDetection: async () => cachedCorruptionScan,
      removeAllCorruptedChunks: async () => ({
        started: true,
        operationId: 'remove-all-run'
      }),
      getFetchOptions: (options) => options ?? {}
    }
  });
  const render = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  const removeAllItem = () =>
    elementsIn(render(), () => undefined)
      .filter((el) => el.type?.name === 'ActionMenuDangerItem')
      .find((el) => el.props.children === REMOVING || /removeAll/.test(el.props.children));
  return { page, timers, render, removeAllItem, unmount };
};
