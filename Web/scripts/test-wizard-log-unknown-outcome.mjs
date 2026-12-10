import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, textsIn, withStubs } from './component-tree.mjs';
import { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } from './status-word-mounts.mjs';
import { make } from './transpile-module.mjs';

/**
 * When the setup wizard's log-processing watchdog wakes after the server has already reaped the
 * pass (tracked status is null, or the start never recorded an operation id), the step must stop
 * spinning and surface an unknown-outcome notice alongside its controls instead of dropping
 * silently back to idle.
 */

const STEP = 'src/components/initialization/steps/LogProcessingStep.tsx';

for (const [label, startOperationId, trackedAnswer] of [
  [
    'tracked operation status is null after reap',
    'op-reaped',
    { operationId: 'op-reaped', status: null }
  ],
  ['active operation id is null', null, null]
]) {
  test(`watchdog shows unknown-outcome notice when ${label}`, async () => {
    const { hooks, draw, unmount } = hookStore();
    let now = 1_000;
    let nextTimer = 0;
    const timers = new Map();

    const Step = make(
      STEP,
      'LogProcessingStep',
      withStubs(STEP, {
        React: { ...React, ...hooks },
        ...hooks,
        STATUS_SURFACE_CLASSES,
        VARIANT_BY_STATUS,
        setInterval: (callback, delay) => {
          const id = ++nextTimer;
          timers.set(id, { callback, delay });
          return id;
        },
        clearInterval: (id) => {
          timers.delete(id);
        },
        Date: { now: () => now },
        useTranslation: () => ({ t: (key) => key }),
        useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
        useConfig: () => ({ config: { dataSources: [] } }),
        useSelectionSet: () => ({ selected: new Set(), toggle: () => undefined }),
        ApiService: {
          getProcessingStatus: async () => ({ isProcessing: false, status: 'idle' }),
          resetLogPosition: async () => undefined,
          processAllLogs: async () => (startOperationId ? { operationId: startOperationId } : {}),
          getTrackedOperation: async () => trackedAnswer,
          getLogPositions: async () => []
        }
      })
    );

    let tree;
    const render = () => {
      tree = draw(() => Step({ onComplete: () => undefined, onSkip: () => undefined }));
      return tree;
    };

    try {
      render();
      const btn = elementsIn(tree).find(
        (el) =>
          el.type?.name === 'Button' &&
          textsIn(el).includes('initialization.logProcessing.processAllLogs')
      );
      assert.ok(btn, 'expected Process All button');
      await btn.props.onClick();
      await turn();
      render();

      now += 35_000;
      for (const timer of [...timers.values()]) {
        await timer.callback();
      }
      await turn();
      render();

      const shown = textsIn(tree);
      assert.ok(
        shown.includes('initialization.logProcessing.outcomeUnknown'),
        `expected unknown-outcome notice, got: ${JSON.stringify(shown)}`
      );
      assert.ok(
        shown.includes('initialization.logProcessing.skipForNow'),
        'Skip for Now button must remain available as a way forward'
      );
      assert.ok(
        shown.includes('initialization.logProcessing.processAllLogs'),
        'Process All button must remain available to re-run'
      );
    } finally {
      unmount();
    }
  });
}

test('en.json and zh.json define initialization.logProcessing.outcomeUnknown', () => {
  const localesDir = path.resolve(import.meta.dirname, '../src/i18n/locales');
  for (const file of ['en.json', 'zh.json']) {
    const json = JSON.parse(fs.readFileSync(path.join(localesDir, file), 'utf8'));
    const value = json.initialization?.logProcessing?.outcomeUnknown;
    assert.equal(
      typeof value,
      'string',
      `${file} must define initialization.logProcessing.outcomeUnknown`
    );
    assert.ok(value.trim().length > 0, `${file} outcomeUnknown must be non-empty`);
  }
});
