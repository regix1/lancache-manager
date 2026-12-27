import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

const DETECTOR_PATH = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const SYNC_SOURCE = liftHookCallback(
  DETECTOR_PATH,
  'useCallback',
  'A superseded read still answers'
);

const mountSync = () => {
  const reads = [];
  const cachedDetectionRequestRef = { current: 0 };
  const imagesOwedRef = { current: false };
  const imagesRequestRef = { current: 0 };
  let invalidated = 0;
  const syncCachedDetection = bindLifted(SYNC_SOURCE, {
    cachedDetectionRequestRef,
    imagesOwedRef,
    imagesRequestRef,
    loadCachedDetectionSnapshot: () => {
      const read = deferred();
      reads.push(read);
      return read.promise;
    },
    applyCachedDetectionSnapshot: () => undefined,
    clearCachedDetectionSnapshot: () => undefined,
    setLoadError: () => undefined,
    setLastDetectionTime: () => undefined,
    invalidateImageCache: () => {
      invalidated += 1;
    },
    notifyError: () => undefined,
    t: (key) => key
  });
  return {
    syncCachedDetection,
    reads,
    imagesOwedRef,
    invalidated: () => invalidated
  };
};

test('an older picture read failing after a newer picture read succeeded leaves nothing owed', async () => {
  await quietConsole(async () => {
    const detector = mountSync();
    const older = detector.syncCachedDetection('older picture read', { invalidateImages: true });
    const newer = detector.syncCachedDetection('newer picture read', { invalidateImages: true });
    assert.equal(detector.reads.length, 2);

    detector.reads[1].resolve({ hasCachedResults: false });
    await newer;
    assert.equal(detector.invalidated(), 1);
    assert.equal(detector.imagesOwedRef.current, false);

    detector.reads[0].reject(new Error('older read failed'));
    await older;
    assert.equal(
      detector.imagesOwedRef.current,
      false,
      'an older picture read failing after a newer picture read succeeded must not mark pictures owed again'
    );
  });
});

test('a picture read failing behind a non-picture read still marks pictures owed', async () => {
  await quietConsole(async () => {
    const detector = mountSync();
    const pictureRead = detector.syncCachedDetection('picture read', { invalidateImages: true });
    const plainRead = detector.syncCachedDetection('load previous results');
    assert.equal(detector.reads.length, 2);

    detector.reads[1].resolve({ hasCachedResults: false });
    await plainRead;
    assert.equal(detector.invalidated(), 0);

    detector.reads[0].reject(new Error('picture read failed'));
    await pictureRead;
    assert.equal(
      detector.imagesOwedRef.current,
      true,
      'a non-picture read must not prevent a failed picture read from marking pictures owed'
    );
  });
});
