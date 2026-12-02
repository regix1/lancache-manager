import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * Exercises the real useCompletedRemovalPruning and the real pruneGamesByRemovalTarget, both
 * compiled from product source.
 *
 * Two Xbox editions can share a title and differ only by their game key. A finished removal of
 * one edition must leave the other listed. A finished removal is matched by its Steam id, Epic id
 * or game key only, never by title.
 */

const halo = [
  { game_name: 'Halo', service: 'xbox', xbox_app_id: '9N1', steam_app_id: 0 },
  { game_name: 'Halo', service: 'xbox', xbox_app_id: '9N2', steam_app_id: 0 },
  { game_name: 'Halo', service: 'blizzard', battle_net_app_id: 'hal', steam_app_id: 0 }
];

const loadHook = async (nonce, runs, removalTargetRef, games = halo) => {
  const notificationsUrl = moduleUrl(`// ${nonce}
export const useNotifications = () => ({ runs: ${JSON.stringify(runs)} });`);

  const reactUrl = moduleUrl(`// ${nonce}
export const __effects = [];
export const useCallback = (fn) => fn;
export const useEffect = (fn) => {
  __effects.push(fn);
};`);

  const signalRUrl = moduleUrl(`// ${nonce}
export const handlers = {};
export const useSignalR = () => ({
  on: (name, fn) => {
    handlers[name] = fn;
  },
  off: () => {}
});`);

  const apiUrl = moduleUrl(`// ${nonce}
export default {};`);

  const i18nUrl = moduleUrl(`// ${nonce}
export default { t: (key) => key };`);

  const constantsUrl = moduleUrl(`// ${nonce}
export const FAILED_TO_REMOVE_GAME_I18N_KEY = 'failed';
export const FULL_PROGRESS_PERCENT = 100;`);

  const timeoutUrl = moduleUrl(`// ${nonce}
export const useTimeoutCallback = () => () => {};`);

  const gameDetectionUrl = await compileToUrl('../src/utils/gameDetection.ts');

  const detectionUrl = await compileToUrl(
    '../src/components/features/management/game-detection/cacheDetectionData.ts',
    {
      '@/i18n': i18nUrl,
      '@services/api.service': apiUrl,
      '@utils/gameDetection': gameDetectionUrl
    }
  );

  const filtersUrl = moduleUrl(`// ${nonce}
export const FULL_REMOVAL_REFRESH_DELAY_MS = 0;`);

  const classifyUrl = moduleUrl(`// ${nonce}
export const classifyGameFromCacheInfo = () => 'steam';`);

  const hookUrl = await compileToUrl(
    '../src/components/features/management/game-detection/cacheRemovalHelpers.ts',
    {
      react: reactUrl,
      '@services/api.service': apiUrl,
      '@contexts/notifications/constants': constantsUrl,
      '@contexts/SignalRContext/useSignalR': signalRUrl,
      '@contexts/notifications': notificationsUrl,
      '@/hooks/useTimeoutCallback': timeoutUrl,
      './cacheDetectionData': detectionUrl,
      './cacheEntityFilters': filtersUrl,
      './gameRemovalEntity': classifyUrl
    }
  );

  const react = await import(reactUrl);
  const signalR = await import(signalRUrl);
  const { useCompletedRemovalPruning } = await import(hookUrl);

  const list = {
    games,
    services: [{ service_name: 'xbox' }]
  };
  useCompletedRemovalPruning({
    setGames: (update) => {
      list.games = update(list.games);
    },
    setServices: (update) => {
      list.services = update(list.services);
    },
    removalTargetRef,
    dropOlderReads: () => undefined
  });
  react.__effects.forEach((effect) => effect());

  return { handlers: signalR.handlers, list };
};

// The run row the started event's getDetails writes for a live removal.
const liveRun = (detailOverrides = {}) => ({
  id: 'n1',
  type: 'game_removal',
  status: 'running',
  details: {
    operationId: 'r1',
    gameName: 'Halo',
    service: 'xbox',
    gameKey: '9N1',
    ...detailOverrides
  }
});

// The run row recovery.ts rebuilds from the server's active operations after a page reload: this
// page never saw the started event.
const recoveredRun = {
  id: 'n2',
  type: 'game_removal',
  status: 'running',
  details: {
    operationId: 'r1',
    gameName: 'Halo',
    service: 'xbox',
    gameKey: '9N1',
    stageKey: 'signalr.namedRemove.starting',
    filesDeleted: 0,
    bytesFreed: 0
  }
};

const complete = (overrides = {}) => ({
  operationId: 'r1',
  success: true,
  steamAppId: null,
  epicAppId: null,
  gameName: 'Halo',
  ...overrides
});

const keysLeft = (games) =>
  games.map(
    (game) => `${game.service}:${game.battle_net_app_id ?? game.riot_app_id ?? game.xbox_app_id}`
  );

// Steam rows carry no Epic id, so each card reads as its Epic id or its Steam id.
const storeIdsLeft = (games) => games.map((game) => game.epic_app_id ?? game.steam_app_id);

test('a finished removal of one keyed edition leaves the other edition listed', async () => {
  const { handlers, list } = await loadHook('keyed', [liveRun()]);

  handlers.GameRemovalComplete(complete());

  assert.deepEqual(keysLeft(list.games), ['xbox:9N2', 'blizzard:hal']);
});

test('reloaded mid-removal, then the removal completes: the other edition stays listed', async () => {
  const { handlers, list } = await loadHook('reloaded', [recoveredRun]);

  handlers.GameRemovalComplete(complete());

  assert.deepEqual(keysLeft(list.games), ['xbox:9N2', 'blizzard:hal']);
});

test('a finished removal with no key leaves every card of that name listed', async () => {
  const { handlers, list } = await loadHook('keyless', [liveRun({ gameKey: undefined })]);

  handlers.GameRemovalComplete(complete());

  assert.deepEqual(keysLeft(list.games), ['xbox:9N1', 'xbox:9N2', 'blizzard:hal']);
});

test('a finished Steam removal leaves cards of the same title from other stores and other app ids listed', async () => {
  const portal = [
    { game_name: 'Portal 2', service: 'steam', steam_app_id: 620 },
    { game_name: 'Portal 2', service: 'steam', steam_app_id: 2 },
    { game_name: 'Portal 2', service: 'epicgames', epic_app_id: 'p2e', steam_app_id: 0 }
  ];
  const { handlers, list } = await loadHook('steam', [], undefined, portal);

  handlers.GameRemovalComplete(complete({ steamAppId: 620, gameName: 'Portal 2' }));

  assert.deepEqual(storeIdsLeft(list.games), [2, 'p2e']);
});

test('a finished Epic removal leaves the other Epic edition of the same title listed', async () => {
  const fortnite = [
    { game_name: 'Fortnite', service: 'epicgames', epic_app_id: 'fA', steam_app_id: 0 },
    { game_name: 'Fortnite', service: 'epicgames', epic_app_id: 'fB', steam_app_id: 0 }
  ];
  const run = liveRun({ gameName: 'Fortnite', service: 'epicgames', gameKey: undefined });
  const { handlers, list } = await loadHook('epic', [run], undefined, fortnite);

  handlers.GameRemovalComplete(complete({ epicAppId: 'fA', gameName: 'Fortnite' }));

  assert.deepEqual(storeIdsLeft(list.games), ['fB']);
});

test('a finished evicted removal of one keyed edition leaves the other edition listed', async () => {
  const removalTargetRef = {
    current: { serviceName: 'xbox', gameKey: '9N1' }
  };
  const { handlers, list } = await loadHook('evicted', [], removalTargetRef);

  handlers.EvictionRemovalComplete({ operationId: 'e1', success: true });

  assert.deepEqual(keysLeft(list.games), ['xbox:9N2', 'blizzard:hal']);
  assert.deepEqual(list.services, [{ service_name: 'xbox' }]);
  assert.equal(removalTargetRef.current, null);
});
