import assert from 'node:assert/strict';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, inert, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileTree, make } from './transpile-module.mjs';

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
      useBulkRemoval: () => ({ isBatchRunning: false, enqueueLogBatch: () => undefined }),
      ...bindings
    })
  );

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
      getCachedCorruptionDetection: async () => ({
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
      }),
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
