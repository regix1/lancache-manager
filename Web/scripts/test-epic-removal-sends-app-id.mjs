import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import {
  bindLifted,
  compileToUrl,
  declaredValue,
  findSoleNode,
  parseSource
} from './transpile-module.mjs';

/**
 * Two Epic games can share the title "Fortnite". Removing the A1 card from the Game Cache page,
 * through the single Remove and through the bulk removal alike, and counting its files for the
 * Remove dialog, send the card's Epic app id, so the server selects that game and never the other
 * one sharing the title. A card without an app id sends nothing and fails with the removal error.
 * Each case drives the caller as shipped through the shipped API methods, with only `fetch`
 * replaced.
 */

const HELPERS = 'src/components/features/management/game-detection/cacheRemovalHelpers.ts';
const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const API_SERVICE = 'src/services/api.service.ts';
const FAILED = 'failed-to-remove-game';

const { classifyGameFromCacheInfo: classifyGame } = await import(
  await compileToUrl('../src/components/features/management/game-detection/gameRemovalEntity.ts', {
    '@utils/gameDetection': await compileToUrl('../src/utils/gameDetection.ts')
  })
);

const FORTNITE_A1 = {
  steam_app_id: 0,
  game_name: 'Fortnite',
  service: 'epicgames',
  epic_app_id: 'A1'
};
const FORTNITE_NO_ID = { steam_app_id: 0, game_name: 'Fortnite', service: 'epicgames' };

const shippedMethod = (sourceFile, name) =>
  findSoleNode(
    sourceFile,
    `${name} method`,
    (node) => ts.isMethodDeclaration(node) && node.name.getText(sourceFile) === name
  )
    .getText(sourceFile)
    .replace(/^static\s+(async\s+)?/, '$1');

/** The shipped Epic removal and count methods, sending through `fetch` into `requests`. */
const apiServiceRecording = (requests) => {
  const sourceFile = parseSource(API_SERVICE);
  const service = bindLifted(
    `{ ${shippedMethod(sourceFile, 'removeEpicGameFromCache')}, ${shippedMethod(sourceFile, 'startEpicGameCacheFileCount')} }`,
    {
      API_BASE: '/api',
      CACHE_FILE_REMOVAL_SCOPE: declaredValue(API_SERVICE, 'CACHE_FILE_REMOVAL_SCOPE'),
      SAVE_TIMEOUT_MS: declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS'),
      fetch: async (url) => {
        requests.push(new URL(url, 'http://lancache.test'));
        return { ok: true };
      }
    }
  );
  service.getFetchOptions = (options) => options;
  service.handleResponse = async () => ({ operationId: 'removal-1' });
  service.startCacheFileCount = async (url) => {
    requests.push(new URL(url, 'http://lancache.test'));
    return { operationId: 'count-1' };
  };
  return service;
};

const singleRemove = (requests) => {
  const sourceFile = parseSource(HELPERS);
  const declaration = findSoleNode(
    sourceFile,
    'runTrackedGameRemoval function',
    (node) =>
      ts.isFunctionDeclaration(node) && node.name?.getText(sourceFile) === 'runTrackedGameRemoval'
  );
  return bindLifted(declaration.getText(sourceFile).replace(/^export\s+/, ''), {
    classifyGameFromCacheInfo: classifyGame,
    ApiService: apiServiceRecording(requests),
    FAILED_TO_REMOVE_GAME_I18N_KEY: FAILED
  });
};

const bulkRequest = (requests, game) => {
  const sourceFile = parseSource(BULK_CONTEXT, ts.ScriptKind.TSX);
  const request = findSoleNode(
    sourceFile,
    'Epic game removal request',
    (node) =>
      ts.isPropertyAssignment(node) &&
      node.name.getText(sourceFile) === 'request' &&
      node.initializer.getText(sourceFile).includes('removeEpicGameFromCache')
  );
  return bindLifted(request.initializer.getText(sourceFile), {
    ApiService: apiServiceRecording(requests),
    entity: classifyGame(game),
    game,
    t: (key) => key,
    FAILED_TO_REMOVE_GAME_I18N_KEY: FAILED
  });
};

const removeOnce = async (game) => {
  const requests = [];
  const failures = [];
  await singleRemove(requests)({
    game,
    notifyError: (message, error) => failures.push({ message, error }),
    t: (key) => key,
    scheduleRemovalRefresh: () => undefined,
    onDataRefresh: () => undefined
  });
  return { requests, failures };
};

test('the single Remove of one Epic game sends its app id', async () => {
  const { requests, failures } = await removeOnce(FORTNITE_A1);

  assert.deepEqual(failures, []);
  assert.equal(requests.length, 1);
  assert.equal(requests[0].pathname, '/api/games/epic/Fortnite');
  assert.equal(requests[0].searchParams.get('epicAppId'), 'A1');
});

test('the bulk removal of one Epic game sends its app id', async () => {
  const requests = [];

  await bulkRequest(requests, FORTNITE_A1)();

  assert.equal(requests.length, 1);
  assert.equal(requests[0].pathname, '/api/games/epic/Fortnite');
  assert.equal(requests[0].searchParams.get('epicAppId'), 'A1');
});

test('the Remove dialog counts one Epic game by its app id', async () => {
  const requests = [];

  await apiServiceRecording(requests).startEpicGameCacheFileCount('Fortnite', 'A1');

  assert.equal(requests.length, 1);
  assert.equal(requests[0].pathname, '/api/cache/count/game/epic/Fortnite');
  assert.equal(requests[0].searchParams.get('epicAppId'), 'A1');
});

test('the single Remove of an Epic card without an app id sends nothing and reports the failure', async () => {
  const { requests, failures } = await removeOnce(FORTNITE_NO_ID);

  assert.deepEqual(requests, []);
  assert.equal(failures.length, 1);
  assert.equal(failures[0].message, FAILED);
});

test('the bulk removal of an Epic card without an app id sends nothing and fails the item', async () => {
  const requests = [];

  await assert.rejects(bulkRequest(requests, FORTNITE_NO_ID)(), { message: FAILED });
  assert.deepEqual(requests, []);
});
