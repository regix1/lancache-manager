import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { hookStore, turns } from './component-hooks.mjs';
import { bindLifted, findSoleNode, parseSource } from './transpile-module.mjs';

/**
 * A removal dialog counts the files the removal will delete, and that walk can run for minutes.
 * Switching the app's language while it runs must leave the count alone: no second start, and no
 * cancel of the count already running.
 *
 * The count effect is lifted out of the component as shipped, with its dependency list, and run on
 * the shared hook store, so a draw with a new `t` reruns it exactly when React would.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const source = parseSource(DETECTOR, typescript.ScriptKind.TSX);
const countEffect = findSoleNode(
  source,
  'the count effect',
  (node) =>
    typescript.isCallExpression(node) &&
    node.expression.getText(source) === 'useEffect' &&
    node.arguments[0].getText(source).includes('Could not start the cache file count')
).getText(source);

test('changing the language while a count runs neither starts another nor cancels it', async () => {
  const starts = [];
  const cancels = [];
  const api = {
    startUnmappedCacheFileCount: () => {
      starts.push('unmapped');
      return Promise.resolve({ operationId: `count-${starts.length}` });
    },
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve({ operationId, isProcessing: true, stageKey: 'counting' }),
    stopCacheFileCount: (operationId) => {
      cancels.push(operationId);
      return Promise.resolve();
    }
  };
  const { hooks, draw, unmount } = hookStore();
  const drawWith = (t) =>
    draw(
      bindLifted(`() => ${countEffect}`, {
        useEffect: hooks.useEffect,
        t,
        gameToRemove: null,
        serviceToRemove: null,
        unmappedRemovalOpen: true,
        bulkNeedsUnmappedCount: false,
        countAttempt: 0,
        ApiService: api,
        classifyGameFromCacheInfo: () => {
          throw new Error('only the unmapped count runs here');
        },
        FAILED_TO_REMOVE_GAME_I18N_KEY: 'failed-to-remove-game',
        setCacheFileCount: () => undefined,
        setCountStage: () => undefined,
        setCountPercent: () => undefined,
        setCountFailed: () => undefined,
        setCountStarting: () => undefined,
        setCacheFileBytes: () => undefined,
        setCountRemovalPath: () => undefined,
        setCountExpiryByTarget: () => undefined,
        setBulkCountExpiresAt: () => undefined,
        targetScopeOf: () => null,
        setCountedUnmappedServices: () => undefined,
        setUnmappedRemovalError: () => undefined,
        setCountFailures: () => undefined,
        setBackgroundableCountId: () => undefined,
        backgroundedCountRef: { current: null },
        pollCountRef: { current: null },
        COUNT_POLL_INTERVAL_MS: 60_000,
        COUNT_CANCEL_RETRY_MS: 60_000
      })
    );

  try {
    drawWith((key) => `en:${key}`);
    await turns(3);
    assert.deepEqual(starts, ['unmapped'], 'the dialog did not start its count');

    drawWith((key) => `zh:${key}`);
    await turns(3);
    assert.deepEqual(starts, ['unmapped'], 'the language change started a second count');
    assert.deepEqual(cancels, [], 'the language change canceled the running count');
  } finally {
    unmount();
  }
});
