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
 * Two Xbox editions share the title "Halo". Removing the 9N1 card from the Game Cache page, through
 * the single Remove and through the bulk removal alike, sends the card's key, so the server removes
 * that edition and never the other one sharing the title. Each case drives the caller as shipped
 * through the shipped API method, with only `fetch` replaced.
 */

const HELPERS = 'src/components/features/management/game-detection/cacheRemovalHelpers.ts';
const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const API_SERVICE = 'src/services/api.service.ts';

const { classifyGameFromCacheInfo } = await import(
  await compileToUrl('../src/components/features/management/game-detection/gameRemovalEntity.ts', {
    '@utils/gameDetection': await compileToUrl('../src/utils/gameDetection.ts')
  })
);

const HALO_9N1 = { steam_app_id: 0, game_name: 'Halo', service: 'xbox', xbox_app_id: '9N1' };

/** The shipped `ApiService.removeNamedGameFromCache`, sending through `fetch` into `requests`. */
const apiServiceRecording = (requests) => {
  const sourceFile = parseSource(API_SERVICE);
  const method = findSoleNode(
    sourceFile,
    'removeNamedGameFromCache method',
    (node) =>
      ts.isMethodDeclaration(node) && node.name.getText(sourceFile) === 'removeNamedGameFromCache'
  );
  const service = bindLifted(`{ ${method.getText(sourceFile).replace(/^static\s+/, '')} }`, {
    API_BASE: '/api',
    CACHE_FILE_REMOVAL_SCOPE: declaredValue(API_SERVICE, 'CACHE_FILE_REMOVAL_SCOPE'),
    SAVE_TIMEOUT_MS: declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS'),
    fetch: async (url) => {
      requests.push(new URL(url, 'http://lancache.test'));
      return { ok: true };
    }
  });
  service.getFetchOptions = (options) => options;
  service.handleResponse = async () => ({ operationId: 'removal-1' });
  return service;
};

test('the single Remove of one edition sends that edition key', async () => {
  const requests = [];
  const sourceFile = parseSource(HELPERS);
  const declaration = findSoleNode(
    sourceFile,
    'runTrackedGameRemoval function',
    (node) =>
      ts.isFunctionDeclaration(node) && node.name?.getText(sourceFile) === 'runTrackedGameRemoval'
  );
  const runTrackedGameRemoval = bindLifted(
    declaration.getText(sourceFile).replace(/^export\s+/, ''),
    {
      classifyGameFromCacheInfo,
      ApiService: apiServiceRecording(requests),
      FAILED_TO_REMOVE_GAME_I18N_KEY: 'failed'
    }
  );
  const failures = [];

  await runTrackedGameRemoval({
    game: HALO_9N1,
    notifyError: (_message, error) => failures.push(error),
    t: (key) => key,
    scheduleRemovalRefresh: () => undefined,
    onDataRefresh: () => undefined
  });

  assert.deepEqual(failures, []);
  const [request] = requests;
  assert.equal(requests.length, 1);
  assert.equal(request.pathname, '/api/games/named/xbox/Halo');
  assert.equal(request.searchParams.get('gameKey'), '9N1');
});

test('the bulk removal of one edition sends that edition key', async () => {
  const requests = [];
  const sourceFile = parseSource(BULK_CONTEXT, ts.ScriptKind.TSX);
  const request = findSoleNode(
    sourceFile,
    'named game removal request',
    (node) =>
      ts.isPropertyAssignment(node) &&
      node.name.getText(sourceFile) === 'request' &&
      node.initializer.getText(sourceFile).includes('removeNamedGameFromCache')
  );
  const game = HALO_9N1;
  const send = bindLifted(request.initializer.getText(sourceFile), {
    ApiService: apiServiceRecording(requests),
    entity: classifyGameFromCacheInfo(game),
    game
  });

  await send();

  const [sent] = requests;
  assert.equal(requests.length, 1);
  assert.equal(sent.pathname, '/api/games/named/xbox/Halo');
  assert.equal(sent.searchParams.get('gameKey'), '9N1');
});
