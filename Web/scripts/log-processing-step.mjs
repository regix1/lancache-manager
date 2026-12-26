import assert from 'node:assert/strict';
import React from 'react';
import ts from 'typescript';
import { hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import {
  ApiError as ShippedApiError,
  isTimeoutError,
  isUnansweredError
} from './failure-attempt.mjs';
import { bindLifted, compileToUrl, findSoleNode, make, parseSource } from './transpile-module.mjs';

const { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } = await import(
  await compileToUrl('../src/utils/statusVariant.ts')
);

/**
 * The setup wizard's log step run for real on a stand-in server. Moved unchanged from `test-wizard-log-cancel.mjs`.
 */

const stepFile = 'src/components/initialization/steps/LogProcessingStep.tsx';
export const source = parseSource(stepFile, ts.ScriptKind.TSX);

// The component runs for real below: its hooks, timers and clock are replaced by a small renderer with a fake clock,
// so the watchdog's 5 second ticks are stepped instead of waited for.
const elements = (tree) =>
  !tree || typeof tree !== 'object'
    ? []
    : [tree, ...(tree.props?.children ?? []).flatMap(elements)];
const settle = () => new Promise((resolve) => setImmediate(resolve));

const mount = (name, extra) => {
  const slots = [];
  const passive = new Map();
  const timers = new Map();
  let cursor = 0;
  let dirty = false;
  let tree;
  let props = {};
  let now = 0;
  let nextTimer = 0;
  const equal = (a, b) =>
    a !== undefined &&
    b !== undefined &&
    a.length === b.length &&
    a.every((value, index) => Object.is(value, b[index]));
  const useState = (initial) => {
    const index = cursor++;
    slots[index] ??= { value: typeof initial === 'function' ? initial() : initial };
    return [
      slots[index].value,
      (update) => {
        const value = typeof update === 'function' ? update(slots[index].value) : update;
        if (!Object.is(value, slots[index].value)) {
          slots[index].value = value;
          dirty = true;
        }
      }
    ];
  };
  const useRef = (initial) => {
    const index = cursor++;
    slots[index] ??= { current: initial };
    return slots[index];
  };
  const useEffect = (setup, deps) => {
    const index = cursor++;
    const slot = (slots[index] ??= {});
    if (!equal(slot.deps, deps)) {
      slot.deps = deps;
      passive.set(index, setup);
    }
  };
  const setInterval = (callback, delay) => {
    const id = ++nextTimer;
    timers.set(id, { callback, due: now + delay, interval: delay });
    return id;
  };
  const clearInterval = (id) => timers.delete(id);
  const React = {
    createElement: (type, attributes, ...children) => ({
      type,
      props: { ...attributes, children: children.flat(Infinity) }
    }),
    // The log step reads its refs through `React.useRef`.
    useRef
  };
  const bindings = {
    React,
    useState,
    useEffect,
    setInterval,
    clearInterval,
    Date: { now: () => now },
    ...extra
  };
  const component = bindLifted(
    findSoleNode(
      source,
      `${name} declaration`,
      (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === name
    ).initializer.getText(source),
    bindings,
    { jsx: ts.JsxEmit.React }
  );
  const commit = () => {
    let passes = 0;
    do {
      assert.ok(++passes < 30, 'updates settle');
      dirty = false;
      cursor = 0;
      tree = component(props);
    } while (dirty);
    return tree;
  };
  const flushPassive = () => {
    let passes = 0;
    while (passive.size || dirty) {
      assert.ok(++passes < 30, 'passive updates settle');
      const pending = [...passive];
      passive.clear();
      for (const [index, setup] of pending) {
        slots[index].cleanup?.();
        slots[index].cleanup = setup();
      }
      if (dirty) commit();
    }
    return tree;
  };
  return {
    get tree() {
      return tree;
    },
    get now() {
      return now;
    },
    render(next = props) {
      flushPassive();
      props = next;
      return commit();
    },
    event(callback) {
      flushPassive();
      callback();
      return commit();
    },
    flushPassive,
    advance(ms) {
      flushPassive();
      const end = now + ms;
      for (;;) {
        const next = [...timers].sort((a, b) => a[1].due - b[1].due || a[0] - b[0])[0];
        if (!next || next[1].due > end) break;
        now = next[1].due;
        next[1].due += next[1].interval;
        next[1].callback();
        if (dirty) commit();
        flushPassive();
      }
      now = end;
      return tree;
    },
    dispose() {
      flushPassive();
      slots.forEach((slot) => slot.cleanup?.());
    }
  };
};

// The server stub copies the real endpoints. The tracker drops a completed or canceled run 10 seconds after it ends
// (UnifiedOperationTracker.cs) and keeps a failed one; a dropped run still answers its status for 5 minutes after the
// drop, and after that GET /api/operations/{id} answers 200 with no status (OperationsController.cs); POST /api/operations/{id}/force-kill answers 404 "Operation not found or already
// completed" once the run is gone (OperationsController.cs, OperationCancellationService.cs). The real ApiError
// carries the HTTP status (apiError.ts).
class ApiError extends ShippedApiError {
  constructor(status, message) {
    super({ status, message, kind: 'http', body: { error: message } });
  }
}

export async function startWizard(overrides) {
  const server = {
    processing: true,
    // One entry per run id: `{ status, endedAt, nextOperationId? }`, as the tracker keeps each run by its own id.
    runs: new Map([['op', { status: 'running', endedAt: 0 }]]),
    asked: [],
    statusReads: 0,
    killed: [],
    runGone: false,
    endingOnForceStop: 'canceled',
    operationId: 'op',
    ...overrides
  };
  const ref = {};
  const handlers = new Map();
  let runGate = null;
  // The hook returns the same objects on every render, so the step's effects run once, as in the app.
  const translation = { t: (key) => key };
  const hub = {
    on: (event, handler) => handlers.set(event, handler),
    off: () => undefined
  };
  const runner = mount('LogProcessingStep', {
    useTranslation: () => translation,
    useSignalR: () => hub,
    useConfig: () => ({ config: { dataSources: [] } }),
    useSelectionSet: () => ({ selected: new Set(), toggle: () => undefined }),
    // Marks a translated key the way the real helper sends a known key through i18n; a sentence with no key
    // reads as the fallback key it is given.
    // The datasource texts name a value, so the real helper falls back when none is passed.
    translateRecoveryStage: (message, context, fallbackKey) => {
      const stageKey = message;
      const values = context && Object.keys(context).length > 0 ? context : undefined;
      return (stageKey.startsWith('signalr.') || stageKey.startsWith('errors.')) &&
        !(stageKey.includes('failedForDatasource') && !values)
        ? `translated ${stageKey}${values ? ` ${JSON.stringify(values)}` : ''}`
        : fallbackKey;
    },
    datasourceFailureValues: (datasource) => (datasource ? { datasource } : undefined),
    ApiError: ShippedApiError,
    ApiService: {
      getProcessingStatus: () => {
        server.statusReads += 1;
        // Both reads sit behind the AccountHolder policy, so an ended session answers 401 or 403 (apiError.ts).
        if (server.refusal?.read === 'status') {
          return Promise.reject(new ApiError(server.refusal.status, 'Unauthorized'));
        }
        return Promise.resolve(
          server.processing
            ? {
                isProcessing: true,
                operationId: server.operationId,
                percentComplete: 40,
                status: 'processing'
              }
            : { isProcessing: false, operationId: null, status: 'idle' }
        );
      },
      getTrackedOperation: (id) => {
        server.asked.push(id);
        if (server.refusal?.read === 'run') {
          return Promise.reject(new ApiError(server.refusal.status, 'Unauthorized'));
        }
        const run = server.runs.get(id);
        // A dropped run is kept for 5 minutes after the 10 second drop, then the id answers 200 with no status.
        const forgotten =
          !run ||
          ((run.status === 'completed' || run.status === 'canceled') &&
            ref.runner.now - run.endedAt >= 310000);
        // The REST answer omits null fields, so a run without an error has no `error` key.
        const body = forgotten
          ? { id, active: false, percentComplete: 100 }
          : {
              id,
              active: false,
              status: run.status,
              ...(run.nextOperationId ? { nextOperationId: run.nextOperationId } : {}),
              ...(run.status === 'failed'
                ? { error: 'error' in run ? run.error : 'Database unavailable' }
                : {}),
              ...(run.failedDatasource ? { failedDatasource: run.failedDatasource } : {}),
              ...(run.databaseError ? { databaseError: run.databaseError } : {}),
              ...(run.context ? { context: run.context } : {})
            };
        return runGate ? runGate.then(() => body) : Promise.resolve(body);
      },
      forceKillOperation: (id) => {
        server.killed.push(id);
        // The stop never reached the server, so the pass runs on.
        if (server.lostStop) return Promise.reject(server.lostStop);
        if (server.forceKillError) {
          server.processing = false;
          const status = server.endingOnForceStop;
          server.runs.set(server.operationId, {
            status,
            endedAt: status === 'completed' || status === 'canceled' ? ref.runner.now : 0
          });
          return Promise.reject(server.forceKillError);
        }
        if (server.runGone) {
          return Promise.reject(new ApiError(404, 'Operation not found or already completed'));
        }
        server.processing = false;
        const status = server.endingOnForceStop;
        server.runs.set(server.operationId, {
          status,
          endedAt: status === 'completed' || status === 'canceled' ? ref.runner.now : 0
        });
        return Promise.resolve({ operationId: server.operationId });
      },
      resetLogPosition: () => Promise.resolve(),
      // The start endpoints answer the new pass's id (OperationResponse.operationId); a queued start answers the queued
      // run's id with `status: 'queued'` (OperationStartResponse.cs), and the processing status still names the run in front.
      processAllLogs: () =>
        Promise.resolve(server.startAnswer ?? { operationId: server.operationId }),
      getLogPositions: () => Promise.resolve([])
    },
    getErrorMessage: (error) => error.message,
    isTimeoutError,
    isUnansweredError,
    formatCount: String,
    Button: 'Button',
    ProgressBar: 'ProgressBar',
    Tooltip: 'Tooltip',
    Badge: 'Badge',
    CollapsibleRegion: 'CollapsibleRegion',
    LoadingSpinner: 'LoadingSpinner',
    ConfirmationModal: 'ConfirmationModal',
    FileText: 'FileText',
    CheckCircle: 'CheckCircle',
    FolderOpen: 'FolderOpen',
    ChevronDown: 'ChevronDown',
    ChevronUp: 'ChevronUp',
    PlayCircle: 'PlayCircle',
    XCircle: 'XCircle',
    STATUS_SURFACE_CLASSES,
    VARIANT_BY_STATUS
  });
  ref.runner = runner;
  const flush = async () => {
    for (let i = 0; i < 5; i++) await settle();
    runner.render();
  };
  runner.render({ onComplete: () => undefined, onSkip: () => undefined });
  runner.flushPassive();
  await flush();
  return {
    server,
    view: () => {
      const found = elements(runner.tree);
      return {
        spinner: found.some((node) => node.type === 'LoadingSpinner'),
        continueButton: found.some(
          (node) => node.type === 'Button' && node.props.color === 'secondary'
        ),
        processAllButton: found.some(
          (node) =>
            node.type === 'Button' &&
            node.props.children.includes('initialization.logProcessing.processAllLogs')
        ),
        texts: found
          .filter((node) => node.type === 'p')
          .flatMap((node) => node.props.children)
          .filter((child) => typeof child === 'string')
      };
    },
    /** The Cancel button's `loading`, or undefined when the step draws none. */
    cancelButton: () => {
      const button = elements(runner.tree).find(
        (node) => node.type === 'Button' && node.props.color === 'stop'
      );
      return button && { loading: button.props.loading };
    },
    forceStop: async () => {
      runner.event(() =>
        elements(runner.tree)
          .find((node) => node.type === 'ConfirmationModal')
          .props.onConfirm()
      );
      await flush();
    },
    emit: async (event, completion) => {
      runner.event(() => handlers.get(event)(completion));
      await flush();
    },
    processAll: async () => {
      runner.event(() =>
        elements(runner.tree)
          .find(
            (node) =>
              node.type === 'Button' &&
              node.props.children.includes('initialization.logProcessing.processAllLogs')
          )
          .props.onClick()
      );
      await flush();
    },
    // Holds every run read until the returned function releases them, as a slow request would.
    holdRunReads: () => {
      let release;
      runGate = new Promise((resolve) => {
        release = resolve;
      });
      return async () => {
        runGate = null;
        release();
        await flush();
      };
    },
    // Time passes in the watchdog's own 5 second ticks, reading the run the way each tick would.
    advanceTo: async (seconds) => {
      while (runner.now < seconds * 1000) {
        runner.advance(Math.min(5000, seconds * 1000 - runner.now));
        await flush();
      }
    },
    dispose: () => runner.dispose()
  };
}

/**
 * A configured datasource named `alpha` whose folders cannot be written, with `overrides` laid over
 * it. Moved from `test-log-step-full-disk-tooltips.mjs`.
 */
export const datasource = (overrides) => ({
  name: 'alpha',
  cachePath: '/cache',
  logsPath: '/logs',
  enabled: true,
  cacheWritable: false,
  cacheDiskFull: false,
  logsWritable: false,
  logsDiskFull: false,
  ...overrides
});

/**
 * The log step drawn once, its effects not run, with `sources` configured: the drawn tree.
 * Moved from `test-log-step-full-disk-tooltips.mjs`, which read only its tooltips.
 */
export const drawLogStep = (sources) => {
  const { hooks, draw, unmount } = hookStore({ effects: false });
  const Step = make(
    stepFile,
    'LogProcessingStep',
    withStubs(stepFile, {
      React: { ...React, ...hooks },
      ...hooks,
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined }),
      useConfig: () => ({ config: { dataSources: sources } }),
      useSelectionSet: () => ({ selected: new Set(), toggle: () => undefined })
    })
  );
  try {
    return draw(() => Step({ onComplete: () => undefined, onSkip: () => undefined }));
  } finally {
    unmount();
  }
};
