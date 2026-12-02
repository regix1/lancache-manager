import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, inert, passThrough, withStubs } from './component-tree.mjs';
import { compileTree, make, ordersOf } from './transpile-module.mjs';

/**
 * Switching `CorruptionScanHistory` into `mockMode` must clear any earlier `listError` and retire
 * any in-flight real `getCorruptionScanHistory` read so neither an old error block nor a late real
 * scan response appears under mock mode.
 */

const HISTORY = 'src/components/features/management/cache/CorruptionScanHistory.tsx';

const [validation, projection] = await Promise.all([
  import(
    await compileTree('../src/components/features/management/cache/corruptionHistoryValidation.ts')
  ),
  import(
    await compileTree('../src/components/features/management/cache/corruptionCountProjection.ts')
  )
]);

const SERVER_SCAN = {
  scans: [
    {
      scanId: '6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b',
      detectionMethod: 'structural',
      isCurrent: true,
      completedAtUtc: '2026-10-04T20:00:00Z',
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
    }
  ]
};

const mountHistory = () => {
  const store = hookStore();
  const reads = [];
  const ErrorBlock = inert('ErrorBlock');
  const EmptyState = inert('EmptyState');
  const AccordionSection = ({ badge, children }) => React.createElement('div', { badge }, children);
  const translate = (key) => key;
  const notifyError = () => undefined;
  const notifySuccess = () => undefined;
  const Component = make(HISTORY, 'CorruptionScanHistory', {
    ...withStubs(HISTORY, {}),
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
    validateCorruptionScanHistory: validation.validateCorruptionScanHistory,
    validateCorruptionHistoryDetails: validation.validateCorruptionHistoryDetails,
    projectCorruptionCounts: projection.projectCorruptionCounts,
    AccordionSection,
    CollapsibleRegion: passThrough,
    ErrorBlock,
    EmptyState,
    ApiService: {
      getCorruptionScanHistory: () =>
        new Promise((resolve, reject) => {
          reads.push({ resolve, reject });
        })
    }
  });

  const props = {
    authMode: 'authenticated',
    mockMode: false,
    refreshKey: 0,
    deletionLocked: false,
    onCurrentSnapshotDeleted: () => undefined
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
    draw,
    settle,
    unmount: store.unmount,
    ErrorBlock,
    EmptyState
  };
};

test('mockMode clears an earlier scan-history error and drops in-flight real reads whether they succeed or fail', async () => {
  const wrong = [];

  // Case 1: failed real read before mockMode turns on (and both orders of a failed read vs mockMode).
  for (const order of ordersOf(['failRead', 'enableMockMode'])) {
    const view = mountHistory();
    try {
      view.draw();
      await view.settle();
      assert.equal(view.reads.length, 1, 'initial real scan history read started');
      const pendingRead = view.reads.shift();

      for (const step of order) {
        if (step === 'failRead') {
          pendingRead.reject(new Error('HTTP 500: history read failed'));
        } else {
          view.props.mockMode = true;
        }
        await view.settle();
      }

      const tree = view.draw();
      const errorBlocks = elementsIn(tree).filter((el) => el.type === view.ErrorBlock);
      const emptyStates = elementsIn(tree).filter((el) => el.type === view.EmptyState);
      if (errorBlocks.length > 0) {
        wrong.push(
          `${order.join(' -> ')}: ErrorBlock("${errorBlocks[0].props.message}") stayed visible under mockMode`
        );
      }
      if (emptyStates.length === 0) {
        wrong.push(`${order.join(' -> ')}: EmptyState did not render under mockMode`);
      }
    } finally {
      view.unmount();
    }
  }

  // Case 2: in-flight real read resolves with real scan entries after mockMode turns on.
  for (const order of ordersOf(['resolveRead', 'enableMockMode'])) {
    const view = mountHistory();
    try {
      view.draw();
      await view.settle();
      assert.equal(view.reads.length, 1, 'initial real scan history read started');
      const pendingRead = view.reads.shift();

      for (const step of order) {
        if (step === 'resolveRead') {
          pendingRead.resolve(SERVER_SCAN);
        } else {
          view.props.mockMode = true;
        }
        await view.settle();
      }

      const tree = view.draw();
      const emptyStates = elementsIn(tree).filter((el) => el.type === view.EmptyState);
      if (emptyStates.length === 0) {
        wrong.push(`${order.join(' -> ')}: real scan row(s) overwrote empty mockMode history`);
      }
    } finally {
      view.unmount();
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `CorruptionScanHistory leaked real error or real rows into mockMode: ${wrong.join('; ')}`
  );
});
