import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { mountHistory, scanRow } from './removal-managers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Switching `CorruptionScanHistory` into `mockMode` must clear any earlier `listError` and retire
 * any in-flight real `getCorruptionScanHistory` read so neither an old error block nor a late real
 * scan response appears under mock mode.
 */

const SERVER_SCAN = {
  scans: [scanRow('6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b', '2026-10-04T20:00:00Z', true)]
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
