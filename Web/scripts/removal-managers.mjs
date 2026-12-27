import assert from 'node:assert/strict';
import React from 'react';
import { eventHub, heldPage, hookStore, readsSentBy, turn, turns } from './component-hooks.mjs';
import { elementsIn, inert, ofType, passThrough, withStubs } from './component-tree.mjs';
import {
  ApiError,
  changeFailure,
  failedAttempt,
  failedWith,
  isUnansweredError
} from './failure-attempt.mjs';
import { shippedUtils } from './lifted-handlers.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileTree, make, operationBusyFor } from './transpile-module.mjs';

/**
 * The bindings the Corruption and Log Removal managers are drawn with in a test, and the timers
 * their pending hook arms, held until the test fires them.
 */

const OPTIMISTIC_PENDING = 'src/hooks/useOptimisticPending.ts';
const CORRUPTION_MANAGER = 'src/components/features/management/cache/CorruptionManager.tsx';
const LOG_REMOVAL = 'src/components/features/management/log-processing/LogRemovalManager.tsx';
const HISTORY = 'src/components/features/management/cache/CorruptionScanHistory.tsx';
const historyUtil = await shippedUtils(HISTORY);

const { projectCorruptionCounts } = await import(
  await compileTree('../src/components/features/management/cache/corruptionCountProjection.ts')
);
const corruptionValidation = await import(
  await compileTree('../src/components/features/management/cache/corruptionContractValidation.ts')
);
const historyValidation = await import(
  await compileTree('../src/components/features/management/cache/corruptionHistoryValidation.ts')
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
    /** Fires the timer that comes due first; false when none is armed. */
    fireNext: () => {
      const [first] = [...held.entries()].sort(([, a], [, b]) => a.delay - b.delay);
      if (!first) return false;
      held.delete(first[0]);
      first[1].callback();
      return true;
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
  getChangeErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
  isAbortError: (error) => error?.name === 'AbortError',
  isUnansweredError,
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
      useAuth: () => ({ sessionId: 'session-1' }),
      sessionStore: { getItem: () => 'session-1', setItem: () => undefined },
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useNotifySuccess: () => ({ notifySuccess: () => undefined }),
      useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
      useCacheScanBlocked: () => ({ blocked: false, reason: '' }),
      useFormattedDateTime: () => '2026-11-28',
      useRepairEnd: () => undefined,
      ...bindings,
      // A run goes on until the test ends it.
      useNotifications: () => ({
        waitForRunEnd: () => new Promise(() => undefined),
        ...(bindings.useNotifications?.() ?? {
          runs: [],
          addNotification: () => undefined,
          isAnyRemovalRunning: false
        })
      })
    })
  );

/** One valid saved structural scan, as the history list reply carries it. */
export const scanRow = (scanId, completedAtUtc, isCurrent) => ({
  scanId,
  detectionMethod: 'structural',
  isCurrent,
  completedAtUtc,
  settings: { minStableAgeSeconds: 600, maxPrefixBytes: 65_535 },
  contractVersion: 4,
  corruptionCounts: { steam: 1 },
  detectionCounts: { structural: 1 },
  coverage: {
    filesSeen: 100,
    filesChecked: 100,
    consistent: 99,
    bytesRead: 65_535,
    sparseFiles: 0,
    skippedByReason: {},
    ioErrors: 0
  },
  totalServicesWithCorruption: 1,
  totalCorruptedChunks: 1,
  scanMode: 'full'
});

/**
 * The saved-scan history list, drawn with every list read and every delete held in `reads` and
 * `deletes` until the test answers it. `notified` lists the error popups it raised and `succeeded`
 * the success ones.
 */
export const mountHistory = ({ onCurrentSnapshotDeleted = () => undefined } = {}) => {
  const store = hookStore();
  const reads = [];
  const deletes = [];
  const ErrorBlock = inert('ErrorBlock');
  const EmptyState = inert('EmptyState');
  const ConfirmationModal = inert('ConfirmationModal');
  const AccordionSection = ({ badge, children }) => React.createElement('div', { badge }, children);
  const translate = (key) => key;
  const notified = [];
  const notifyError = (message, _error, options) => {
    if (!options?.silent) notified.push(message);
  };
  const succeeded = [];
  const notifySuccess = (message) => succeeded.push(message);
  const Component = make(HISTORY, 'CorruptionScanHistory', {
    ...withStubs(HISTORY, {}),
    ApiError,
    changeFailure,
    failedWith,
    useHeldValue: make('src/hooks/useHeldValue.ts', 'useHeldValue', store.hooks),
    isUnansweredError: historyUtil('isUnansweredError'),
    React: { ...React, ...store.hooks },
    ...store.hooks,
    useTranslation: () => ({ t: translate }),
    useErrorHandler: () => ({ notifyError }),
    useNotifySuccess: () => ({ notifySuccess }),
    useFormattedDateTime: (value) => value,
    useAccordionGroupItem: () => undefined,
    formatServiceLabel: (service) => service,
    getErrorMessage: (error) => error.message,
    formatCount: (count) => String(count),
    validateCorruptionScanHistory: historyValidation.validateCorruptionScanHistory,
    validateCorruptionHistoryDetails: historyValidation.validateCorruptionHistoryDetails,
    projectCorruptionCounts,
    AccordionSection,
    CollapsibleRegion: passThrough,
    ErrorBlock,
    EmptyState,
    ConfirmationModal,
    ApiService: {
      getCorruptionScanHistory: () =>
        new Promise((resolve, reject) => {
          reads.push({ resolve, reject });
        }),
      deleteCorruptionScanHistory: (scanId) =>
        new Promise((resolve, reject) => {
          deletes.push({ scanId, resolve, reject });
        })
    }
  });

  const props = {
    authMode: 'authenticated',
    mockMode: false,
    refreshKey: 0,
    deletionLocked: false,
    onCurrentSnapshotDeleted
  };
  const draw = () => store.draw(() => Component(props));
  const settle = async () => {
    for (let step = 0; step < 6; step += 1) {
      await turn();
      draw();
    }
  };
  return {
    props,
    reads,
    deletes,
    notified,
    succeeded,
    draw,
    settle,
    unmount: store.unmount,
    ErrorBlock,
    EmptyState,
    ConfirmationModal
  };
};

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
    getChangeErrorMessage: (err) => String(err),
    isSkippedRun: () => false,
    failedResetIncludes: () => false,
    ...bindings
  });

/** Saved detection results as `loadCachedDetectionSnapshot` returns them: none, and one game. */
export const EMPTY = { hasCachedResults: false, games: [], services: [], unmappedServices: null };
export const FOUND = {
  hasCachedResults: true,
  games: [{ game_name: 'Dota 2', total_size_bytes: 1, datasources: [] }],
  services: [],
  unmappedServices: null,
  lastDetectionTime: null,
  totalGamesDetected: 1,
  totalServicesDetected: 0
};

/** The mounted detection section with every read of its saved results held until the test answers it. */
export const mountDetector = (bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const counts = { pictures: 0 };
  const askForPictures = () => {
    counts.pictures += 1;
  };
  const props = { isAdmin: true, mockMode: false, refreshKey: 0 };
  let due = null;
  let page;
  const Detector = detectorOn(hooks, {
    loadCachedDetectionSnapshot: (...args) => page.held('results')(...args),
    buildLoadedResultsSummary: () => null,
    useSignalR: () => hub,
    useInvalidateImages: () => askForPictures,
    useOperationBusy: () => false,
    useCompletedRemovalPruning: () => undefined,
    useNotifications: () => ({ addNotification: () => 'n1', runs: [] }),
    // One timer, as shipped: a new schedule replaces the one that waits.
    useTimeoutCallback: () => (callback) => {
      due = callback;
    },
    ...bindings
  });
  page = heldPage(() => draw(() => Detector(props)), unmount);
  const body = () => {
    const tree = page.drawOnce();
    const names = ['LoadingState', 'EmptyState', 'ErrorBlock', 'GamesList'];
    return names.filter((name) => ofType(tree, name).length > 0);
  };
  const timerWaits = () => due !== null;
  /** Runs the waiting timer and returns the read it sent. */
  const timerFires = () => {
    assert.ok(due, 'no read was scheduled');
    const before = page.reads.length;
    const callback = due;
    due = null;
    callback();
    assert.equal(page.reads.length, before + 1, 'the timer sent no read');
    return page.reads.at(-1);
  };
  return { ...page, hub, props, body, counts, timerWaits, timerFires };
};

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

/** A single Log Removal datasource row, either queued or counted with `steam` entries. */
export const countsRow = (countQueued, steam = 1200) => ({
  datasource: 'alpha',
  logsPath: '/logs/alpha',
  logsWritable: true,
  logsDiskFull: false,
  enabled: true,
  countFailed: false,
  countQueued,
  serviceCounts: countQueued ? {} : { steam },
  unreadableLogs: []
});

/** The read `event` sends on `page`; fails the case when it sends none. */
export const readSentOn = async (page, event) => {
  const [read] = await readsSentBy(page, () => page.hub.deliver(event, {}));
  assert.ok(read, `${event} sent no read, so this case proves nothing`);
  return read;
};

/** Log Removal: the first counts read answered, then an event and a reconnect send two reads. */
export const twoCountReads = async (card) => {
  await card.answer([card.reads[0]], [countsRow(false, 1200)]);
  const older = await readSentOn(card, 'ServiceCountsChanged');
  const [newer] = await readsSentBy(card, () => card.reconnect());
  assert.ok(newer, 'reconnect sent no read, so this case proves nothing');
  return { older, newer };
};

/**
 * The shipped Log Removal card whose counts reads are held until the test answers them.
 *
 * @param {Record<string, unknown>} [bindings] Imported names that replace the mount's stand-ins.
 * @returns {object} The card's `heldPage` (its `reads` are the held counts reads), its `hub`,
 *   its held `timers`, and its `reconnect` trigger.
 */
export const mountLogRemoval = (bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const timers = heldTimers();
  const timerBindings = { setTimeout: timers.setTimeout, clearTimeout: timers.clearTimeout };
  let reconnectCallback = () => undefined;
  let card;
  const Manager = logRemovalManagerOn(hooks, timers, {
    useSignalR: () => hub,
    useReconnectRefetch: (_connected, callback) => {
      reconnectCallback = callback;
    },
    ...timerBindings,
    window: timerBindings,
    useTimeoutCallback: make('src/hooks/useTimeoutCallback.ts', 'useTimeoutCallback', {
      ...hooks,
      ...timerBindings
    }),
    ApiService: {
      getServiceLogCountsByDatasource: (...args) => card.held('counts')(...args)
    },
    ...bindings
  });
  const drawOnce = () =>
    draw(() => Manager({ authMode: 'authenticated', mockMode: false, onError: () => undefined }));
  card = { ...heldPage(drawOnce, unmount), hub, timers, reconnect: () => reconnectCallback() };
  return card;
};

/** Reads the Log Removal card's loading state, Queued badge, total badge, and service rows. */
export const inspectLogRemoval = (card) => {
  const tree = card.drawOnce();
  const [item] = ofType(tree, 'DatasourceListItem');
  const queuedBadge = item?.props.statusIcons
    ? ofType(item.props.statusIcons, 'Badge').some(
        (element) => element.props.children === 'status.words.queued'
      )
    : false;
  const serviceRows = item?.props.children ? ofType(item.props.children, 'ServiceRow') : [];
  return {
    loading: ofType(tree, 'DatasourceListSkeleton').length > 0,
    queuedBadge,
    statusBadge: item?.props.statusBadge,
    serviceRows
  };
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
