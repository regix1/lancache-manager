import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub } from './component-hooks.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * A database reset empties the game detection lists. A detection read that was already out when
 * the reset finished answers with the games from before it, and that answer must not put them
 * back. The dropped read can no longer clear the section's failure, so the reset clears it.
 *
 * The page's read, its snapshot writers and its reset handler are lifted out of the component as
 * shipped and share one request counter, one set of state and a stand-in hub.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const lift = (hookName, contains) => liftHookCallback(DETECTOR, hookName, contains);

const PRE_RESET = {
  hasCachedResults: true,
  games: [{ game_name: 'Before the reset' }],
  services: [{ service_name: 'steam' }],
  unmappedServices: [{ service_name: 'unknown' }],
  lastDetectionTime: '2026-11-24T10:00:00Z'
};

test('an older detection answer after a database reset leaves the lists empty and the failure cleared', async () => {
  const state = {
    games: PRE_RESET.games,
    services: PRE_RESET.services,
    unmappedServices: PRE_RESET.unmappedServices,
    lastDetectionTime: PRE_RESET.lastDetectionTime,
    loadError: 'The last read failed'
  };
  const setters = {
    setGames: (value) => (state.games = value),
    setServices: (value) => (state.services = value),
    setUnmappedServices: (value) => (state.unmappedServices = value),
    setLastDetectionTime: (value) => (state.lastDetectionTime = value),
    setLoadError: (value) => (state.loadError = value)
  };
  const hub = eventHub();
  const reads = [];
  const cachedDetectionRequestRef = { current: 0 };

  const applyCachedDetectionSnapshot = bindLifted(
    lift('useCallback', 'setGames(snapshot.games)'),
    setters
  );
  const clearCachedDetectionSnapshot = bindLifted(
    lift('useCallback', 'setLastDetectionTime(null)'),
    setters
  );
  const syncCachedDetection = bindLifted(lift('useCallback', 'A superseded read still answers'), {
    ...setters,
    cachedDetectionRequestRef,
    loadCachedDetectionSnapshot: () =>
      new Promise((resolve) => {
        reads.push(resolve);
      }),
    applyCachedDetectionSnapshot,
    clearCachedDetectionSnapshot,
    invalidateImageCache: undefined,
    notifyError: () => undefined,
    t: (key) => key
  });
  const subscribe = bindLifted(lift('useEffect', 'handleDatabaseResetComplete'), {
    ...setters,
    cachedDetectionRequestRef,
    clearCachedDetectionSnapshot,
    syncCachedDetection,
    getErrorMessage: (error) => error.message,
    failedResetIncludes: () => false,
    SHOWN_TABLES: [],
    mockMode: false,
    refreshSetupStatus: () => undefined,
    on: hub.on,
    off: hub.off
  });
  const unsubscribe = subscribe();

  try {
    const answered = syncCachedDetection('a read the reset overtakes', {
      onError: (error) => setters.setLoadError(error.message)
    });
    hub.deliver('DatabaseResetComplete', { success: true });
    reads[0](PRE_RESET);
    await answered;

    assert.deepEqual(
      {
        games: state.games,
        services: state.services,
        unmappedServices: state.unmappedServices,
        loadError: state.loadError
      },
      { games: [], services: [], unmappedServices: null, loadError: null }
    );
  } finally {
    unsubscribe();
  }
});

test('a reset that failed after its delete asks for a read from after it', () => {
  const asked = [];
  const hub = eventHub();
  const subscribe = bindLifted(lift('useEffect', 'handleDatabaseResetComplete'), {
    syncCachedDetection: async (_context, options) => asked.push(options.changedAt),
    failedResetIncludes: () => true,
    SHOWN_TABLES: [],
    mockMode: false,
    on: hub.on,
    off: hub.off
  });
  const unsubscribe = subscribe();
  try {
    const failedAt = performance.now();
    hub.deliver('DatabaseResetProgress', { status: 'failed' });
    assert.equal(asked.length, 1);
    assert.ok(asked[0] >= failedAt, 'the read may join one from before the delete');
  } finally {
    unsubscribe();
  }
});
