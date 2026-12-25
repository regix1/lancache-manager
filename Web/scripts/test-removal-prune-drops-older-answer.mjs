import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { eventHub, hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import {
  bindLifted,
  findSoleNode,
  liftHookCallback,
  make,
  parseSource
} from './transpile-module.mjs';

/**
 * A finished removal drops the removed game or service from the lists on screen at once. A list
 * read that left before the removal ended answers with that entry still in it, and that answer
 * must not bring it back; the scheduled reload that follows the removal reads the list again. The
 * dropped read can no longer end its own loading or clear its failure, so the prune does both.
 *
 * The shipped pruning hook runs on the shared hook store with a stand-in hub. Each page's list
 * read and its call to the hook are lifted out of the page as shipped and share one set of state.
 */

const HELPERS = 'src/components/features/management/game-detection/cacheRemovalHelpers.ts';
const PRUNERS = 'src/components/features/management/game-detection/cacheDetectionData.ts';
const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const STORAGE = 'src/components/features/management/sections/StorageSection.tsx';

const REMOVED = { service_name: 'wsus' };
const KEPT = { service_name: 'steam' };

/**
 * The page's own `useCompletedRemovalPruning({ ... })` call, as an arrow over its free names. A
 * property the page passes by name brings that name's declaration along.
 */
const pruningCall = (path) => {
  const source = parseSource(path, typescript.ScriptKind.TSX);
  const call = findSoleNode(
    source,
    'the pruning call',
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(source) === 'useCompletedRemovalPruning'
  );
  const passedNames = call.arguments[0].properties
    .filter(
      (property) =>
        typescript.isPropertyAssignment(property) && typescript.isIdentifier(property.initializer)
    )
    .map((property) => property.initializer.getText(source));
  const declarations = passedNames.flatMap((name) => {
    const found = [];
    const visit = (node) => {
      if (
        typescript.isVariableStatement(node) &&
        node.declarationList.declarations.some(
          (declaration) => declaration.name.getText(source) === name
        )
      ) {
        found.push(node.getText(source));
      }
      typescript.forEachChild(node, visit);
    };
    visit(source);
    return found;
  });
  return `() => {\n${declarations.join('\n')}\n${call.getText(source)};\n}`;
};

/** The shipped pruning hook on `hooks`, hearing `hub`. */
const pruningHook = (hooks, hub) =>
  make(
    HELPERS,
    'useCompletedRemovalPruning',
    withStubs(HELPERS, {
      ...hooks,
      useSignalR: () => hub,
      useNotifications: () => ({ runs: [] }),
      pruneGamesByRemovalTarget: make(PRUNERS, 'pruneGamesByRemovalTarget', withStubs(PRUNERS, {})),
      pruneServicesByRemovalTarget: make(
        PRUNERS,
        'pruneServicesByRemovalTarget',
        withStubs(PRUNERS, {})
      )
    })
  );

/** State slots written through setters that take a value or an update, as React's do. */
const stateOf = (initial) => {
  const state = { ...initial };
  const setter = (key) => (next) => {
    state[key] = typeof next === 'function' ? next(state[key]) : next;
  };
  return { state, setter };
};

test('game detection: a read older than a service removal does not bring the service back', async () => {
  const { state, setter } = stateOf({
    games: [],
    services: [KEPT, REMOVED],
    unmappedServices: null,
    lastDetectionTime: null,
    loadError: 'The last read failed'
  });
  const setters = {
    setGames: setter('games'),
    setServices: setter('services'),
    setUnmappedServices: setter('unmappedServices'),
    setLastDetectionTime: setter('lastDetectionTime'),
    setLoadError: setter('loadError')
  };
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const reads = [];
  const cachedDetectionRequestRef = { current: 0 };
  const lift = (contains) => liftHookCallback(DETECTOR, 'useCallback', contains);
  const applyCachedDetectionSnapshot = bindLifted(lift('setGames(snapshot.games)'), setters);
  const clearCachedDetectionSnapshot = bindLifted(lift('setLastDetectionTime(null)'), setters);
  const syncCachedDetection = bindLifted(lift('A superseded read still answers'), {
    ...setters,
    cachedDetectionRequestRef,
    loadCachedDetectionSnapshot: () => new Promise((resolve) => reads.push(resolve)),
    applyCachedDetectionSnapshot,
    clearCachedDetectionSnapshot,
    invalidateImageCache: undefined,
    notifyError: () => undefined,
    t: (key) => key
  });
  const page = bindLifted(pruningCall(DETECTOR), {
    ...hooks,
    ...setters,
    cachedDetectionRequestRef,
    useCompletedRemovalPruning: pruningHook(hooks, hub)
  });

  try {
    draw(page);
    const answered = syncCachedDetection('a read the removal overtakes', {
      onError: (error) => setters.setLoadError(error.message)
    });
    hub.deliver('ServiceRemovalComplete', { success: true, serviceName: REMOVED.service_name });
    reads[0]({
      hasCachedResults: true,
      games: [],
      services: [KEPT, REMOVED],
      unmappedServices: null,
      lastDetectionTime: null
    });
    await answered;

    assert.deepEqual(
      { services: state.services, loadError: state.loadError },
      { services: [KEPT], loadError: null }
    );
  } finally {
    unmount();
  }
});

test('evicted items: a read older than an eviction removal does not bring the item back', async () => {
  const { state, setter } = stateOf({
    evictedGames: [],
    evictedServices: [KEPT, REMOVED],
    evictedItemsLoading: true,
    evictedItemsRetrying: true,
    evictedItemsError: 'The last read failed'
  });
  const setters = {
    setEvictedGames: setter('evictedGames'),
    setEvictedServices: setter('evictedServices'),
    setEvictedItemsLoading: setter('evictedItemsLoading'),
    setEvictedItemsRetrying: setter('evictedItemsRetrying'),
    setEvictedItemsError: setter('evictedItemsError')
  };
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const reads = [];
  const asked = [];
  let reload = null;
  const evictedItemsRequestRef = { current: 0 };
  const removalTargetRef = { current: { serviceName: REMOVED.service_name } };
  const fetchEvictedItems = bindLifted(
    liftHookCallback(STORAGE, 'useCallback', 'getEvictedServices(snapshot.services)'),
    {
      ...setters,
      evictedItemsRequestRef,
      hasLoadedEvictedItemsRef: { current: true },
      mockMode: false,
      loadCachedDetectionSnapshot: (changedAt) => {
        asked.push(changedAt);
        return new Promise((resolve) => reads.push(resolve));
      },
      getEvictedGames: (games) => games,
      getEvictedServices: (services) => services,
      getErrorMessage: (error) => error.message,
      notifyError: () => undefined,
      t: (key) => key
    }
  );
  const page = bindLifted(pruningCall(STORAGE), {
    ...hooks,
    ...setters,
    evictedItemsRequestRef,
    isAnyEvictedRemovalRunningRef: { current: false },
    scheduleEvictedItemsRefresh: (read) => {
      reload = read;
    },
    fetchEvictedItems,
    removalTargetRef,
    useCompletedRemovalPruning: pruningHook(hooks, hub)
  });

  try {
    draw(page);
    const answered = fetchEvictedItems();
    const endedAt = performance.now();
    hub.deliver('EvictionRemovalComplete', { success: true });
    reads[0]({ games: [], services: [KEPT, REMOVED] });
    await answered;

    assert.deepEqual(
      {
        evictedServices: state.evictedServices,
        evictedItemsLoading: state.evictedItemsLoading,
        evictedItemsRetrying: state.evictedItemsRetrying,
        evictedItemsError: state.evictedItemsError
      },
      {
        evictedServices: [KEPT],
        evictedItemsLoading: false,
        evictedItemsRetrying: false,
        evictedItemsError: null
      }
    );
    reload();
    assert.equal(asked[0], undefined);
    assert.ok(asked[1] >= endedAt, 'the reload may join a read from before the removal ended');
  } finally {
    unmount();
  }
});
