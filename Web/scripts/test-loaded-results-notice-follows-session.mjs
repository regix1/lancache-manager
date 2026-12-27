import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

const CORRUPTION_PATH = 'src/components/features/management/cache/CorruptionManager.tsx';
const DETECTOR_PATH = 'src/components/features/management/game-detection/GameCacheDetector.tsx';

const makeSessionStore = () => {
  const entries = new Map();
  return {
    entries,
    getItem: (key) => entries.get(key) ?? null,
    setItem: (key, value) => entries.set(key, value)
  };
};

const runCorruptionLoad = async (sessionStore, sessionId) => {
  let notices = 0;
  const load = bindLifted(
    liftHookCallback(CORRUPTION_PATH, 'useCallback', 'const loaded = applyCachedScan'),
    {
      mockMode: false,
      resultEpochRef: { current: 1 },
      cachedReadRef: { current: 0 },
      pickedSettingsRef: { current: null },
      beginLoad: () => undefined,
      ApiService: {
        getCachedCorruptionDetection: async () => ({
          hasCachedResults: true,
          corruptionCounts: { steam: 2 }
        })
      },
      setHiddenScanId: () => undefined,
      markLoaded: () => undefined,
      applyCachedScan: () => true,
      projectCorruptionCounts: () => ({ total: 2, serviceTotal: 1 }),
      sessionStore,
      sessionId,
      addNotification: () => {
        notices += 1;
      },
      notifySuccess: () => undefined,
      notifyError: () => undefined,
      setCachedLoadError: () => undefined,
      getErrorMessage: (err) => String(err),
      markFailed: () => undefined,
      detectionMethod: 'structural',
      t: (key) => key,
      formatCount: String
    }
  );
  await load(false);
  return notices;
};

const runDetectorLoad = async (sessionStore, sessionId) => {
  let notices = 0;
  let resolveDone;
  const done = new Promise((resolve) => {
    resolveDone = resolve;
  });
  const effect = bindLifted(liftHookCallback(DETECTOR_PATH, 'useEffect', 'const loadCachedGames'), {
    mockMode: false,
    setLoadError: () => undefined,
    setIsLoadingInitialCache: (value) => {
      if (!value) resolveDone();
    },
    imagesOwedRef: { current: false },
    syncCachedDetection: async () => ({ hasCachedResults: true }),
    getErrorMessage: (err) => String(err),
    sessionStore,
    sessionId,
    LOADED_RESULTS_SESSION_KEY: 'gameCacheDetector_loadedNotificationShown',
    loading: false,
    scanType: null,
    buildLoadedResultsSummary: () => '1 game',
    addNotification: () => {
      notices += 1;
    },
    t: (key) => key
  });
  effect();
  await done;
  return notices;
};

for (const [name, run] of [
  ['CorruptionManager', runCorruptionLoad],
  ['GameCacheDetector', runDetectorLoad]
]) {
  test(`${name} loaded-results notice shows once per session and again after switching sessions`, async () => {
    const store = makeSessionStore();

    assert.equal(await run(store, 'session-a'), 1, 'first load in session-a should notify');
    assert.equal(await run(store, 'session-a'), 0, 'second load in session-a should stay quiet');
    assert.equal(
      await run(store, 'session-b'),
      1,
      'switching to session-b in the same tab must notify again'
    );
    assert.equal(await run(store, 'session-b'), 0, 'second load in session-b should stay quiet');
    assert.equal(
      await run(store, null),
      1,
      'switching to null sessionId should differ from session-b'
    );
    assert.equal(await run(store, null), 0, 'second load with null sessionId should stay quiet');
    assert.equal(
      await run(store, 'session-c'),
      1,
      'switching from null sessionId to session-c should notify again'
    );
    for (const value of store.entries.values()) {
      assert.notEqual(value, 'true', 'stored marker must be the session id, never "true"');
    }
  });
}
