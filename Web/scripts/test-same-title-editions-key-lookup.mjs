import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl } from './transpile-module.mjs';

// gameDetection.ts imports nothing but types, so it compiles to a data URL with no alias to substitute.
const { buildDetectionLookupMaps, downloadGameKey, resolveGameDetection } = await import(
  await compileToUrl('../src/utils/gameDetection.ts')
);

// Two Xbox editions share the title "Halo" and are two detection rows with their own product ids and
// sizes; an Epic game is found by its app id. Each download row must find its own edition's size by key.
const detection = {
  hasCachedResults: true,
  games: [
    {
      steam_app_id: 0,
      game_name: 'Halo',
      xbox_app_id: '9N1',
      service: 'xbox',
      cache_files_found: 1,
      total_size_bytes: 100
    },
    {
      steam_app_id: 0,
      game_name: 'Halo',
      xbox_app_id: '9N2',
      service: 'xbox',
      cache_files_found: 2,
      total_size_bytes: 200
    },
    {
      steam_app_id: 0,
      game_name: 'Fortnite',
      epic_app_id: 'fortnite',
      service: 'epicgames',
      cache_files_found: 3,
      total_size_bytes: 300
    }
  ],
  services: [{ service_name: 'xbox', cache_files_found: 9, total_size_bytes: 900 }],
  games_on_disk_bytes: 600,
  games_on_disk_count: 3,
  identified_cache_bytes: 1500,
  identified_service_bytes: 900
};

function detectionRowFor(download, detectionResponse) {
  const { byAppId, byKey, byService } = buildDetectionLookupMaps(detectionResponse);
  return resolveGameDetection(
    download.steamAppId,
    downloadGameKey(download),
    byAppId,
    byKey,
    download.service,
    byService
  );
}

function shownSize(download) {
  return detectionRowFor(download, detection)?.total_size_bytes;
}

test('each Xbox edition download shows its own edition size', () => {
  assert.equal(shownSize({ service: 'xbox', gameName: 'Halo', xboxAppId: '9N2' }), 200);
  assert.equal(shownSize({ service: 'xbox', gameName: 'Halo', xboxAppId: '9N1' }), 100);
});

test('an Epic download finds its detection row by Epic id', () => {
  const epicRow = { steam_app_id: 0, service: 'epicgames', epic_app_id: 'e1' };
  const epicOnly = { ...detection, games: [epicRow], services: [] };

  assert.equal(detectionRowFor({ service: 'epicgames', epicAppId: 'e1' }, epicOnly), epicRow);
});

test('an Epic download finds its game by Epic app id', () => {
  assert.equal(
    shownSize({ service: 'epicgames', gameName: 'Fortnite', epicAppId: 'fortnite' }),
    300
  );
});

test('an Xbox download with no product id shows the service total', () => {
  assert.equal(shownSize({ service: 'xbox', gameName: 'Halo' }), 900);
});
