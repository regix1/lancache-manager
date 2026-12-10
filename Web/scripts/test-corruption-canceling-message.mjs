import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { detectorOn, drawCorruptionCard, spinnerIn } from './removal-managers.mjs';
import { operationBusyFor } from './transpile-module.mjs';

const drawCorruptionSpinner = async (runs) => spinnerIn(await drawCorruptionCard(runs));

const drawDetectorSpinner = async (runs) => {
  const { hooks, draw, unmount } = hookStore();
  const loadCachedDetectionSnapshot = async () => ({
    hasCachedResults: false,
    games: [],
    services: []
  });
  const GameCacheDetector = detectorOn(hooks, {
    ApiService: { getCachedGameDetection: loadCachedDetectionSnapshot },
    loadCachedDetectionSnapshot,
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useNotifications: () => ({
      runs,
      notifications: [],
      addNotification: () => 'n1',
      updateNotification: () => undefined,
      removeNotification: () => undefined
    }),
    useOperationBusy: (options) => operationBusyFor(options, runs),
    useTimeoutCallback: () => () => undefined,
    useCompletedRemovalPruning: () => undefined
  });
  const render = () => draw(() => GameCacheDetector({ isAdmin: true, mockMode: false }));
  try {
    render();
    for (let step = 0; step < 4; step += 1) {
      await turns(1);
      render();
    }
    return spinnerIn(elementsIn(render(), () => undefined));
  } finally {
    unmount();
  }
};

test('the corruption card shows the canceling message while a scan is canceling', async () => {
  const cancelingSpinner = await drawCorruptionSpinner([
    {
      id: 'scan',
      type: 'corruption_detection',
      status: 'canceling',
      details: { operationId: 'scan', detectionMethod: 'repeated_miss' }
    }
  ]);
  assert.ok(cancelingSpinner, 'the corruption card drew no scan spinner while canceling');
  assert.equal(cancelingSpinner.props.message, 'common.notifications.canceling');

  const runningSpinner = await drawCorruptionSpinner([
    {
      id: 'scan',
      type: 'corruption_detection',
      status: 'running',
      details: { operationId: 'scan', detectionMethod: 'repeated_miss' }
    }
  ]);
  assert.ok(runningSpinner, 'the corruption card drew no scan spinner while running');
  assert.equal(runningSpinner.props.message, 'management.corruption.scanningRepeatedMissMessage');

  const queuedAheadSpinner = await drawCorruptionSpinner([
    {
      id: 'next',
      type: 'corruption_detection',
      status: 'queued',
      details: { operationId: 'next', detectionMethod: 'repeated_miss' }
    },
    {
      id: 'scan',
      type: 'corruption_detection',
      status: 'canceling',
      details: { operationId: 'scan', detectionMethod: 'repeated_miss' }
    }
  ]);
  assert.ok(queuedAheadSpinner, 'the corruption card drew no scan spinner with a queued run ahead');
  assert.equal(queuedAheadSpinner.props.message, 'common.notifications.canceling');
});

test('the game detection card shows the canceling message while a detection is canceling', async () => {
  const cancelingSpinner = await drawDetectorSpinner([
    { id: 'detect', type: 'game_detection', status: 'canceling' }
  ]);
  assert.ok(cancelingSpinner, 'the game detection card drew no spinner while canceling');
  assert.equal(cancelingSpinner.props.message, 'common.notifications.canceling');

  const runningSpinner = await drawDetectorSpinner([
    { id: 'detect', type: 'game_detection', status: 'running' }
  ]);
  assert.ok(runningSpinner, 'the game detection card drew no spinner while running');
  assert.equal(runningSpinner.props.message, 'management.gameDetection.scanningSingle');
});
